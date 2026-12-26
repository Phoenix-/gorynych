using System.Text.Json.Nodes;
using Gorynych.Service;
using static Gorynych.Service.SqliteNativeIngressStore;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHybridSnapshotTests
{
    // Use real transcript shapes. The old fixtures did not record host bindings
    // or cursor positions, so supply explicit synthetic evidence for storage tests.
    [TestMethod]
    public void HybridPairSurvivesLostReplyAndSecondReplacement()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_HYBRID_PAIR_COPIES") is not { Length: > 0 } paths)
        {
            Assert.Inconclusive("Set GORYNYCH_HYBRID_PAIR_COPIES to stopped joined-race directories.");
            return;
        }
        foreach (var directory in paths.Split(Path.PathSeparator)) Check(directory);
    }

    static void Check(string directory)
    {
        var path = Path.Combine(TestDirs.New(), "copy.db");
        NativeScope scope;
        using (var original = StorageDatabase.OpenReadOnly(Path.Combine(directory, "capture.db")))
        using (var target = StorageDatabase.Open(path))
        {
            original.BackupDatabase(target);
            using var cmd = target.CreateCommand();
            cmd.CommandText = "SELECT adapter,root FROM native_checkpoints";
            using var row = cmd.ExecuteReader();
            Assert.IsTrue(row.Read());
            scope = new(row.GetString(0), row.GetString(1));
            Assert.IsFalse(row.Read());
        }

        SqliteNativeIngressStore Open() => new(path);
        var previous = SessionFeed.ReadDialogue(scope, Open())!;
        var connection = Guid.NewGuid();
        var route = new NativeRouteChange(scope, Open().ReadRoute(scope)?.Token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(route));
        JsonObject[] Read(string name) => File.ReadLines(Path.Combine(directory, name + ".jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        NativeSessionUpdate[] Rows(string name, bool history = false) => Read(name)
            .Select(x => new NativeSessionUpdate(scope.Root, null, x) { History = history }).ToArray();
        var history = Rows("resume", true);
        var tail = Rows("suffix");
        var marker = new NativeIngress.Cursor(connection, scope.Root, history.Length + 1);
        var next = marker with { Position = marker.Position + tail.Length };
        HybridTurn Turn(string name, NativeIngress.Cursor after)
        {
            var source = Rows(name + "-source");
            var wire = Read(name + "-live");
            var echo = source.Single(x => (string?)x.Update["sessionUpdate"] == "user_message_chunk");
            return new(after, after with { Position = after.Position + source.Length }, source, wire,
                (connection, (string)wire[1]["messageId"]!, (string)echo.Update["messageId"]!));
        }
        var first = Turn("next", next);
        var second = Turn("final", first.End);
        var snapshot = new HybridSnapshot(new(previous, new(new(marker, history), next, tail)), first, second);
        NativeCommitResult Save(HybridSnapshot value) => Open().CommitHybrid(scope, route.Token, value);
        Assert.IsNull(Open().ReadHybrid(scope));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot with { Second = second with { After = next } }));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot with
            { First = first with { Binding = second.Binding } }));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot with
            { Second = second with { Wire = second.Wire[..^1] } }));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot with
            { Preview = snapshot.Preview with { Previous = previous with { Digest = "stale" } } }));

        void Execute(string sql)
        {
            using var db = StorageDatabase.Open(path);
            StorageDatabase.Execute(db, sql);
        }
        Execute("""
            CREATE TABLE native_hybrid_v1(adapter TEXT, root TEXT, payload BLOB, checksum BLOB, PRIMARY KEY(adapter,root));
            CREATE TRIGGER fail AFTER INSERT ON native_hybrid_v1 BEGIN SELECT RAISE(ABORT,'fault'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => Save(snapshot));
        Assert.IsNull(Open().ReadHybrid(scope));
        Assert.AreEqual(previous.Checkpoint, Open().ReadCheckpoint(scope));
        Execute("DROP TRIGGER fail");
        Assert.AreEqual(NativeCommitResult.Committed, Save(snapshot));
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(snapshot));
        var cold = Open().ReadHybrid(scope)!;
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(cold));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot with
            { Second = second with { End = second.End with { Position = second.End.Position + 1 } } }));

        var replacement = new NativeRouteChange(scope, route.Token, Guid.NewGuid());
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(replacement));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(snapshot));
        cold = Open().ReadHybrid(scope)!;
        Assert.IsTrue(cold.Preview.SameAs(snapshot.Preview));
        Assert.AreEqual(previous.Inputs[1].NativeId, cold.Preview.Previous.Inputs[1].NativeId);
        foreach (var (expected, actual) in new[] { (first, cold.First), (second, cold.Second) })
        {
            Assert.AreEqual(expected.Binding, actual.Binding);
            Assert.AreEqual(expected.End, actual.End);
            Assert.AreEqual(NativeRangeProof.Create(expected.After.Position, expected.End, expected.Source),
                NativeRangeProof.Create(actual.After.Position, actual.End, actual.Source));
            Assert.AreEqual(expected.Wire.Length, actual.Wire.Length);
            for (int i = 0; i < expected.Wire.Length; i++)
                Assert.IsTrue(JsonNode.DeepEquals(expected.Wire[i], actual.Wire[i]));
        }
        Execute("UPDATE native_hybrid_v1 SET checksum=zeroblob(32)");
        Assert.IsNull(Open().ReadHybrid(scope));
        Assert.AreEqual(previous.Checkpoint, Open().ReadCheckpoint(scope));
        Assert.IsNull(Open().ReadContinuation(scope));
    }
}
