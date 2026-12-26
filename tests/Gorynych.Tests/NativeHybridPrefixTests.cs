using System.Text.Json.Nodes;
using Gorynych.Service;
using static Gorynych.Service.SqliteNativeIngressStore;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHybridPrefixTests
{
    [TestMethod]
    public void HybridAppendChecksEveryPredecessorAndSurvivesInterruptions()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_HYBRID_RESTART_COPY") is not { Length: > 0 } directory)
        {
            Assert.Inconclusive("Set GORYNYCH_HYBRID_RESTART_COPY to the stopped two-replacement fixture.");
            return;
        }
        var path = Path.Combine(TestDirs.New(), "copy.db");
        NativeScope scope;
        using (var original = StorageDatabase.OpenReadOnly(Path.Combine(directory, "capture.db")))
        using (var target = StorageDatabase.Open(path))
        {
            original.BackupDatabase(target);
            using var cmd = target.CreateCommand();
            cmd.CommandText = "SELECT adapter,root FROM native_hybrid_v1";
            using var row = cmd.ExecuteReader();
            Assert.IsTrue(row.Read());
            scope = new(row.GetString(0), row.GetString(1));
            Assert.IsFalse(row.Read());
        }

        SqliteNativeIngressStore Open() => new(path);
        void Execute(string sql)
        {
            using var db = StorageDatabase.Open(path);
            StorageDatabase.Execute(db, sql);
        }
        var pair = Open().ReadHybrid(scope)!;
        var route = new NativeRouteChange(scope, Open().ReadRoute(scope)?.Token, pair.First.After.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(route));
        NativeCommitResult Save(string? digest, HybridTurn turn) =>
            Open().AppendHybrid(scope, route.Token, pair.Preview, digest, turn);
        HybridPrefix Read() => Open().ReadHybridPrefix(scope)!;
        Assert.IsNull(Read());
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.Second));
        Assert.AreEqual(NativeCommitResult.Committed, Save(null, pair.First));
        var one = Read();
        Assert.AreEqual(1, one.Turns.Length);
        Assert.AreEqual(pair.First.Binding, one.Turns[0].Binding);
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(null, pair.First));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.Second));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest, pair.First));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest,
            pair.Second with { After = pair.First.After }));
        Execute("""
            CREATE TRIGGER fail BEFORE UPDATE ON native_hybrid_heads BEGIN SELECT RAISE(ABORT,'fault'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => Save(one.Digest, pair.Second));
        Assert.AreEqual(one.Digest, Read().Digest);
        Execute("DROP TRIGGER fail");
        Assert.AreEqual(NativeCommitResult.Committed, Save(one.Digest, pair.Second));
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(one.Digest, pair.Second));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.First));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest,
            pair.Second with { End = pair.Second.End with { Position = pair.Second.End.Position + 1 } }));
        var two = Read();
        Assert.AreEqual(2, two.Turns.Length);
        Assert.AreNotEqual(one.Digest, two.Digest);

        // Equal user and assistant text is valid on successive turns. Identity
        // is supplied by the binding and the actual reply ID, never by text.
        var last = pair.Second;
        var current = two;
        for (int i = 3; i <= 12; i++)
        {
            var next = Repeat(last, i);
            Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest, next));
            Assert.AreEqual(NativeCommitResult.Committed, Save(current.Digest, next));
            Assert.AreEqual(NativeCommitResult.Unchanged, Save(current.Digest, next));
            current = Read();
            Assert.AreEqual(i, current.Turns.Length);
            Assert.AreEqual(next.Binding, current.Turns[^1].Binding);
            last = next;
        }
        var rebound = new NativeRouteChange(scope, route.Token, route.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(rebound));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(current.Digest, Repeat(last, 13)));
        Assert.AreEqual(NativeCommitResult.Conflict, Open().AppendHybrid(scope, rebound.Token, pair.Preview,
            current.Digest, Repeat(last, 13)));
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(new(scope, rebound.Token, Guid.NewGuid())));
        Assert.AreEqual(current.Digest, Read().Digest);
        Assert.AreEqual(pair.Preview.Previous.Checkpoint, Open().ReadCheckpoint(scope));

        foreach (var sql in new[]
        {
            "DELETE FROM native_hybrid_turns WHERE ordinal=5",
            "DELETE FROM native_hybrid_turns WHERE ordinal=12",
            "UPDATE native_hybrid_turns SET payload=zeroblob(4) WHERE ordinal=1",
            "UPDATE native_hybrid_heads SET digest='other'",
            "DELETE FROM native_hybrid_heads"
        })
        {
            var damaged = Path.Combine(TestDirs.New(), "broken.db");
            using (var source = StorageDatabase.OpenReadOnly(path))
            using (var db = StorageDatabase.Open(damaged))
            {
                source.BackupDatabase(db);
                StorageDatabase.Execute(db, sql);
            }
            Assert.IsNull(new SqliteNativeIngressStore(damaged).ReadHybridPrefix(scope), sql);
        }
    }

    static HybridTurn Repeat(HybridTurn prior, int index)
    {
        var binding = (prior.Binding.Connection, Service: $"service-{index}", Native: $"native-{index}");
        JsonObject Copy(JsonObject row, string input)
        {
            var patch = row.DeepClone().AsObject();
            if ((string?)patch["sessionUpdate"] == "user_message_chunk") patch["messageId"] = input;
            if ((string?)patch["sessionUpdate"] == "agent_message_chunk") patch["messageId"] = $"answer-{index}";
            return patch;
        }
        return new(prior.End, prior.End with { Position = prior.End.Position + prior.Source.Length },
            prior.Source.Select(x => x with { Update = Copy(x.Update, binding.Native) }).ToArray(),
            prior.Wire.Select(x => Copy(x, binding.Service)).ToArray(), binding);
    }
}
