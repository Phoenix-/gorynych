using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use a real committed predecessor. Supply observations directly to isolate
    // storage failure modes from Runtime's independent overlap checks.
    static async Task CheckContinuationAsync(string path, NativeScope scope, Guid token,
        SessionFeed.HistoricalDialogue previous, CancellationToken ct)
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
        Observation Sample(long end, Observation? prior, params NativeSessionUpdate[] rows)
        {
            var next = marker with { Position = end };
            return new(previous, marker, next, route.Token, NativeRangeProof.Create(3, next, rows),
                rows[(prior?.Prefix.Count ?? 0)..], idle.Update)
            {
                PreviousEnd = prior?.Next,
                PreviousPrefix = prior?.Prefix,
            };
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
        var child = new NativeSessionUpdate("child", scope.Root, new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = "running"
        }) { ForegroundInterval = Guid.NewGuid() };
        var childOnly = Sample(4, null, child) with { CurrentState = child.Update };
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, childOnly));
        var first = Sample(5, null, idle, Chunk("a"));
        var more = Sample(6, first, idle, Chunk("a"), Chunk("a"));
        Assert.AreEqual(NativeCommitResult.Gap, store.CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, first));
        Check(5, 2);
        Sql("CREATE TRIGGER fail_suffix BEFORE UPDATE ON native_continuations BEGIN SELECT RAISE(ABORT,'fail'); END");
        Assert.ThrowsExactly<IOException>(() => store.CommitContinuation(scope, more));
        Sql("DROP TRIGGER fail_suffix");
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            store.CommitContinuation(scope, Sample(6, first, idle, Chunk("a"), Chunk(new string('x', 1100000)))));
        Check(5, 2);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Unchanged, BudgetStore(path).CommitContinuation(scope, more));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, first));
        Assert.AreEqual(NativeCommitResult.Conflict,
            store.CommitContinuation(scope, Sample(7, null, idle, Chunk("b"), Chunk("a"))));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, more with { Delta = [Chunk("b")] }));
        var empty = Sample(10, more, idle, Chunk("a"), Chunk("a"));
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, empty));
        Assert.AreEqual(NativeCommitResult.Unchanged, store.CommitContinuation(scope, empty));
        // A competing reader sampled from position 6. The saved row count
        // still matches after the empty advance to 10, but its cursor is stale.
        var stale = Sample(11, more, idle, Chunk("a"), Chunk("a"), Chunk("a"));
        var other = BudgetStore(path);
        Assert.AreEqual(NativeCommitResult.Conflict, other.CommitContinuation(scope, stale));
        Assert.AreEqual(NativeCommitResult.Conflict, other.CommitContinuation(scope,
            Sample(12, more, idle, Chunk("a"), Chunk("a"))));
        var fresh = Sample(11, empty, idle, Chunk("a"), Chunk("a"), Chunk("a"));
        void Reject(Observation candidate) =>
            Assert.AreEqual(NativeCommitResult.Conflict, other.CommitContinuation(scope, candidate));
        Reject(Sample(10, first, idle, Chunk("a"), Chunk("b")));
        Reject(Sample(12, first, idle, Chunk("a"), Chunk("a"), Chunk("a")));
        Reject(Sample(11, null, idle, Chunk("a"), Chunk("a")) with
        {
            PreviousEnd = empty.Next, PreviousPrefix = empty.Prefix
        });
        Reject(fresh with { PreviousEnd = null });
        Reject(fresh with { PreviousPrefix = null });
        Reject(fresh with { PreviousEnd = null, PreviousPrefix = null });
        Reject(fresh with { PreviousPrefix = more.Prefix });
        Reject(fresh with { PreviousEnd = more.Next });
        Reject(fresh with { PreviousPrefix = empty.Prefix with { Count = 2 } });
        Reject(empty with { PreviousPrefix = more.Prefix with { Digest = "wrong" } });
        Check(10, 3);
        Assert.IsNotNull(other.ReadContinuation(scope, empty));
        Assert.IsNull(other.ReadContinuation(scope, more));
        void Miss(Observation sample) => Assert.IsNull(other.ReadContinuation(scope, sample));
        Miss(empty with { Previous = previous with { Digest = "stale" } });
        Miss(empty with { Previous = previous with { Checkpoint = marker } });
        Miss(empty with { Marker = marker with { Position = 2 } });
        Miss(empty with { Next = more.Next });
        Miss(empty with { Next = empty.Next with { Connection = Guid.NewGuid() } });
        Miss(empty with { Prefix = more.Prefix });
        Miss(empty with { CurrentState = new JsonObject() });
        Sql("UPDATE native_dialogue_v1 SET digest='changed'");
        Assert.AreEqual(previous.Checkpoint, store.ReadCheckpoint(scope));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, empty));
        Assert.IsNull(store.ReadContinuation(scope));
        Miss(empty);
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
        var full = Sample(10, null, idle, Chunk("a"), Chunk("a")) with { Attachment = renewed.Token };
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, full with
        {
            Previous = previous with { Digest = "obsolete" }
        }));
        Miss(empty);
        Miss(full); // The new route has not revalidated the stored suffix yet.
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, full));
        Assert.IsNotNull(other.ReadContinuation(scope, full));
        Miss(empty);
        var growth = fresh with { Attachment = renewed.Token };
        Assert.AreEqual(NativeCommitResult.Committed, other.CommitContinuation(scope, growth));
        Assert.AreEqual(NativeCommitResult.Unchanged, store.CommitContinuation(scope, growth));
        Check(11, 4);
        await CheckPublicationBoundaryAsync(scope, other, growth, ct);
        Miss(full);

        // Only live child rows routed through this root can follow the cut.
        Observation WithChild(NativeSessionUpdate row) =>
            Sample(12, growth, idle, Chunk("a"), Chunk("a"), Chunk("a"), row) with { Attachment = renewed.Token };
        Reject(WithChild(child with { OwnerSessionId = null }));
        Reject(WithChild(child with { OwnerSessionId = "other" }));
        Reject(WithChild(child with { SessionId = scope.Root }));
        Reject(WithChild(child with { History = true }));
        Reject(WithChild(child with { Update = new JsonObject { ["sessionUpdate"] = "replay_complete" } }));
        Reject(WithChild(child) with { CurrentState = child.Update });
        var nested = WithChild(child);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, nested));
        Miss(growth);
        var cold = BudgetStore(path).ReadContinuation(scope, nested)!;
        Assert.AreEqual("child", cold.Rows[^1].SessionId);
        Assert.AreEqual(scope.Root, cold.Rows[^1].OwnerSessionId);
        Assert.AreEqual(child.ForegroundInterval, cold.Rows[^1].ForegroundInterval);
        Assert.IsTrue(JsonNode.DeepEquals(child.Update, cold.Rows[^1].Update));
        Assert.IsTrue(JsonNode.DeepEquals(idle.Update, cold.LastState));
        // A valid attachment alone cannot bless damaged stored child rows.
        Sql("UPDATE native_continuations SET suffix=replace(suffix,'running','invalid')");
        Miss(nested);
        Sql("UPDATE native_continuations SET suffix=replace(suffix,'invalid','running')");
        Assert.IsNotNull(other.ReadContinuation(scope, nested));
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(new(scope, renewed.Token, null)));
        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, nested));
        Miss(nested);
        Assert.AreEqual(nested.Next, other.ReadContinuation(scope)!.End);
        Sql("UPDATE native_continuations SET suffix=replace(suffix,'late','fake')");
        Assert.IsNull(BudgetStore(path).ReadContinuation(scope));
        Assert.AreEqual(previous.Digest, SessionFeed.ReadDialogue(scope, BudgetStore(path))!.Digest);
    }
}
