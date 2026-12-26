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
        string? receipt = null;
        NativeCommitResult Save(string? digest, HybridTurn turn) =>
            Open().AppendHybrid(scope, route.Token, pair.Preview, digest, null, turn, out receipt);
        HybridPrefix Read() => Open().ReadHybridPrefix(scope)!;
        Assert.IsNull(Read());
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.Second));
        Assert.AreEqual(NativeCommitResult.Committed, Save(null, pair.First));
        var one = Read();
        Assert.AreEqual(one.Digest, receipt);
        Assert.AreEqual(1, one.Turns.Length);
        Assert.AreEqual(pair.First.Binding, one.Turns[0].Binding);
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(null, pair.First));
        Assert.AreEqual(one.Digest, receipt);
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.Second));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest, pair.First));
        Assert.IsNull(receipt);
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest,
            pair.Second with { After = pair.First.After }));
        Execute("""
            CREATE TRIGGER fail BEFORE UPDATE ON native_hybrid_heads BEGIN SELECT RAISE(ABORT,'fault'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => Save(one.Digest, pair.Second));
        Assert.AreEqual(one.Digest, Read().Digest);
        Assert.IsNull(receipt);
        Execute("DROP TRIGGER fail");
        Execute("""
            CREATE TRIGGER rewrite AFTER UPDATE ON native_hybrid_heads BEGIN
                UPDATE native_hybrid_turns SET payload=zeroblob(length(payload)) WHERE ordinal=1;
            END;
            """);
        Assert.ThrowsExactly<InvalidDataException>(() => Save(one.Digest, pair.Second));
        Assert.IsNull(receipt);
        Assert.AreEqual(one.Digest, Read().Digest);
        Execute("DROP TRIGGER rewrite");
        Assert.AreEqual(NativeCommitResult.Committed, Save(one.Digest, pair.Second));
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(one.Digest, pair.Second));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(null, pair.First));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(one.Digest,
            pair.Second with { End = pair.Second.End with { Position = pair.Second.End.Position + 1 } }));
        var two = Read();
        Assert.AreEqual(2, two.Turns.Length);
        Assert.AreNotEqual(one.Digest, two.Digest);

        CheckWarmWriter(path, scope, two, route.Token);
        CheckSegments(directory, path, scope, two, route.Token);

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

    static void CheckWarmWriter(string original, NativeScope scope, HybridPrefix two, Guid token)
    {
        foreach (var sql in new[]
        {
            "UPDATE native_hybrid_turns SET payload=zeroblob(length(payload)) WHERE ordinal=1",
            "DELETE FROM native_hybrid_turns WHERE ordinal=4",
            "UPDATE native_hybrid_heads SET digest='other'"
        })
        {
            var path = Path.Combine(TestDirs.New(), "copy.db");
            using (var source = StorageDatabase.OpenReadOnly(original))
            using (var target = StorageDatabase.Open(path)) source.BackupDatabase(target);
            var store = new SqliteNativeIngressStore(path);
            var third = Repeat(two.Turns[^1], 3);
            Assert.AreEqual(NativeCommitResult.Committed, store.AppendHybrid(scope, token, two.Preview, two.Digest, third));
            var digest = store.ReadHybridPrefix(scope)!.Digest;
            var fourth = Repeat(third, 4);
            NativeCommitResult Append() => store.AppendHybrid(scope, token, two.Preview, digest, fourth);
            void Execute(string command)
            {
                using var db = StorageDatabase.Open(path);
                StorageDatabase.Execute(db, command);
            }

            // Roll back after validating the next IDs. A failed append must
            // neither poison the cached identities nor advance the writer.
            Execute("CREATE TRIGGER reject BEFORE UPDATE ON native_hybrid_heads BEGIN SELECT RAISE(ABORT,'fault'); END;");
            Assert.ThrowsExactly<IOException>(() => Append());
            Execute("DROP TRIGGER reject");
            Assert.AreEqual(digest, store.ReadHybridPrefix(scope)!.Digest);
            Assert.AreEqual(NativeCommitResult.Committed, Append());
            var current = store.ReadHybridPrefix(scope)!;
            var fifth = Repeat(fourth, 5);
            Execute(sql);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                store.AppendHybrid(scope, token, two.Preview, current.Digest, fifth));
            Assert.IsNull(store.ReadHybridPrefix(scope));
        }
    }

    static void CheckSegments(string directory, string original, NativeScope scope, HybridPrefix two, Guid token)
    {
        var path = Path.Combine(TestDirs.New(), "copy.db");
        using (var source = StorageDatabase.OpenReadOnly(original))
        using (var target = StorageDatabase.Open(path)) source.BackupDatabase(target);
        SqliteNativeIngressStore Open() => new(path);
        NativeSessionUpdate[] Rows(string name, bool history) =>
            File.ReadLines(Path.Combine(directory, name + ".jsonl"))
                .Select(line => new NativeSessionUpdate(scope.Root, null, JsonNode.Parse(line)!.AsObject())
                    { History = history }).ToArray();
        var rows = Rows("restart-history", true).ToList();
        var tail = Rows("restart-suffix", false);
        var current = two;
        for (int i = 3; i <= 7; i += 2)
        {
            var owner = new NativeRouteChange(scope, token, Guid.NewGuid());
            Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(owner));
            token = owner.Token;
            var marker = new NativeIngress.Cursor(owner.Connection!.Value, scope.Root, rows.Count + 1);
            var next = marker with { Position = marker.Position + tail.Length };
            var preview = new AgentHost.NativeWriter.Preview(two.Preview.Previous,
                new(new(marker, rows.ToArray()), next, tail));
            var last = current.Turns[^1];
            var turn = Repeat(last, i);
            turn = turn with { After = next, End = next with { Position = next.Position + turn.Source.Length },
                Binding = (next.Connection, turn.Binding.Service, turn.Binding.Native) };
            string? segmentDigest = null;
            NativeCommitResult Start() => Open().AppendHybrid(scope, token, preview, current.Digest, last.End, turn,
                out segmentDigest);
            Assert.AreEqual(NativeCommitResult.Conflict, Open().AppendHybrid(scope, token, preview, current.Digest, turn));
            Assert.AreEqual(NativeCommitResult.Conflict, Open().AppendHybridSegment(scope, token, preview,
                current.Digest, last.After, turn));
            var broken = preview with { Sample = preview.Sample with
                { Replay = new(marker, rows.SkipLast(1).ToArray()) } };
            Assert.AreEqual(NativeCommitResult.Conflict, Open().AppendHybridSegment(scope, token, broken,
                current.Digest, last.End, turn));
            Assert.AreEqual(current.Digest, Open().ReadHybridPrefix(scope)!.Digest);
            Assert.AreEqual(NativeCommitResult.Committed, Start());
            var first = Open().ReadHybridPrefix(scope)!;
            Assert.AreEqual(first.Digest, segmentDigest);
            Assert.AreEqual(NativeCommitResult.Unchanged, Start());
            Assert.AreEqual(first.Digest, segmentDigest);
            Assert.IsTrue(first.Preview.SameAs(two.Preview));
            Assert.IsTrue(first.LatestPreview.SameAs(preview));
            var following = Repeat(turn, i + 1);
            Assert.AreEqual(NativeCommitResult.Committed,
                Open().AppendHybrid(scope, token, preview, first.Digest, following));
            Assert.AreEqual(NativeCommitResult.Conflict, Start());
            current = Open().ReadHybridPrefix(scope)!;
            Assert.AreEqual(i + 1, current.Turns.Length);
            foreach (var extra in new[] { turn, following })
                foreach (var role in new[] { "user_message", "agent_message" })
                {
                    var chunks = extra.Source.Where(x => (string?)x.Update["sessionUpdate"] == role + "_chunk").ToArray();
                    rows.Add(new(scope.Root, null, new JsonObject
                    {
                        ["sessionUpdate"] = role, ["messageId"] = (string?)chunks[0].Update["messageId"],
                        ["content"] = new JsonArray()
                    }) { History = true });
                    rows.AddRange(chunks.Select(x => x with { History = true }));
                }
        }
        // Reissuing an old connection does not make it a new replay segment.
        var reuse = new NativeRouteChange(scope, token, two.Turns[0].End.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(reuse));
        Assert.AreEqual(NativeCommitResult.Conflict, Open().AppendHybridSegment(scope, reuse.Token,
            two.Preview, current.Digest, current.Turns[^1].End, two.Turns[0]));
        Assert.AreEqual(current.Digest, Open().ReadHybridPrefix(scope)!.Digest);
    }

    internal static HybridTurn Repeat(HybridTurn prior, int index)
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
