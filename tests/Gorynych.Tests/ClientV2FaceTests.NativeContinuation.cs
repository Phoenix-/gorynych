using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use a real committed predecessor. Supply observations directly to isolate
    // storage failure modes from Runtime's independent overlap checks.
    static void CheckContinuation(string path, NativeScope scope, Guid token, SessionFeed.HistoricalDialogue previous)
    {
        var store = BudgetStore(path);
        var connection = Guid.NewGuid();
        var route = new NativeRouteChange(scope, token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        var marker = new NativeIngress.Cursor(connection, scope.Root, 3);
        var idle = new NativeSessionUpdate(scope.Root, null, new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray()
        });
        NativeSessionUpdate Chunk(string text) => new(scope.Root, null, new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "late",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
        });
        Observation Sample(long end, int skip, params NativeSessionUpdate[] rows)
        {
            var next = marker with { Position = end };
            return new(previous, marker, next, route.Token, NativeRangeProof.Create(3, next, rows),
                rows[skip..], idle.Update);
        }
        void Sql(string sql)
        {
            using var db = StorageDatabase.Open(path);
            StorageDatabase.Execute(db, sql);
        }
        void Check(long end, int count)
        {
            var cold = BudgetStore(path);
            var view = cold.ReadContinuation(scope)!;
            Assert.AreEqual(previous.Checkpoint, cold.ReadCheckpoint(scope));
            Assert.AreEqual(previous.Digest, view.Previous.Digest);
            Assert.AreEqual(marker, view.Marker);
            Assert.AreEqual(marker with { Position = end }, view.End);
            Assert.HasCount(count, view.Rows);
            Assert.IsTrue(JsonNode.DeepEquals(idle.Update, view.LastState));
            foreach (var row in view.Rows.Skip(1))
                Assert.IsTrue(JsonNode.DeepEquals(Chunk("a").Update, row.Update));
        }

        Assert.IsNull(store.ReadContinuation(scope));
        var first = Sample(5, 0, idle, Chunk("a"));
        var more = Sample(6, 2, idle, Chunk("a"), Chunk("a"));
        Assert.AreEqual(NativeCommitResult.Gap, store.CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, first));
        Check(5, 2);
        Sql("CREATE TRIGGER fail_suffix BEFORE UPDATE ON native_continuations BEGIN SELECT RAISE(ABORT,'fail'); END");
        Assert.ThrowsExactly<IOException>(() => store.CommitContinuation(scope, more));
        Sql("DROP TRIGGER fail_suffix");
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            store.CommitContinuation(scope, Sample(6, 2, idle, Chunk("a"), Chunk(new string('x', 1100000)))));
        Check(5, 2);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Unchanged, BudgetStore(path).CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, first));
        Assert.AreEqual(NativeCommitResult.Conflict,
            store.CommitContinuation(scope, Sample(7, 0, idle, Chunk("b"), Chunk("a"))));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, more with { Delta = [Chunk("b")] }));
        var empty = Sample(10, 3, idle, Chunk("a"), Chunk("a"));
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, empty));
        Assert.AreEqual(NativeCommitResult.Unchanged, store.CommitContinuation(scope, empty));
        Sql("UPDATE native_dialogue_v1 SET digest='changed'");
        Assert.AreEqual(previous.Checkpoint, store.ReadCheckpoint(scope));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, empty));
        Assert.IsNull(store.ReadContinuation(scope));
        using (var db = StorageDatabase.Open(path))
        using (var restore = db.CreateCommand())
        {
            restore.CommandText = "UPDATE native_dialogue_v1 SET digest=$original";
            restore.Parameters.AddWithValue("$original", previous.Digest);
            restore.ExecuteNonQuery();
        }
        Check(10, 3);
        var renewed = new NativeRouteChange(scope, route.Token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(renewed));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, empty));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, empty with { Attachment = renewed.Token }));
        var full = Sample(10, 0, idle, Chunk("a"), Chunk("a")) with { Attachment = renewed.Token };
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, full with
        {
            Previous = previous with { Digest = "obsolete" }
        }));
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, full));
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(new(scope, renewed.Token, null)));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, full));
        Check(10, 3);
        Sql("UPDATE native_continuations SET suffix=replace(suffix,'late','fake')");
        Assert.IsNull(BudgetStore(path).ReadContinuation(scope));
        Assert.AreEqual(previous.Digest, SessionFeed.ReadDialogue(scope, BudgetStore(path))!.Digest);
    }
}
