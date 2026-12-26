using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Service;
using Gorynych.Service.Hosts;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task ReopenPrefixAsync(string entry, string cwd, string dir, NativeScope scope,
        string nonce, int count, int additional, CancellationToken ct)
    {
        var path = Path.Combine(dir, "capture.db");
        var store = new SqliteNativeIngressStore(path);
        var saved = store.ReadHybridPrefix(scope)!;
        Assert.HasCount(count, saved.Turns);
        var root = scope.Root;
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var observed = new ConcurrentQueue<NativeSessionUpdate>();
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, scope.Adapter, ingress, observed.Enqueue);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        void Save(string file, IEnumerable<JsonObject> rows) =>
            File.WriteAllLines(Path.Combine(dir, file + ".jsonl"), rows.Select(x => x.ToJsonString()));

        try
        {
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "live-dialogue", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token
            }, [adapter]);
            hosts.Service = service;
            await using var client = await ConnectAsync(service, 2, ct, agent: scope.Adapter);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(root, cwd), ct);
            var feed = service.Feed(root);
            await feed.OpenGate.WaitAsync(ct);
            feed.OpenGate.Release();
            var replay = ingress.ReadReplay(root)!;
            var suffix = ingress.Read(root, replay.End);
            Assert.IsFalse(suffix.Gap);
            Save($"restart-{count}-history", replay.History.Select(x => x.Update));
            Save($"restart-{count}-suffix", suffix.Updates.Select(x => x.Update));
            Save($"restart-{count}-client", client.Rows);
            Assert.IsTrue(NativeHybridPreview.MatchesRestart(saved, new(replay, suffix.Next, suffix.Updates)));
            Assert.AreEqual(1, client.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
            var old = saved.Preview.Previous;
            var expected = old.History.Select(x => x.Patch).Concat(saved.Turns.SelectMany(t => t.Wire));
            static JsonObject[] Chunks(IEnumerable<JsonObject> rows) => rows.Where(x =>
                (string?)x["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk").ToArray();
            var before = Chunks(expected);
            var actual = Chunks(client.Rows);
            Assert.AreEqual(before.Length, actual.Length);
            for (int i = 0; i < before.Length; i++)
                foreach (var key in new[] { "sessionUpdate", "messageId", "content" })
                    Assert.IsTrue(JsonNode.DeepEquals(before[i][key], actual[i][key]), $"Restart {count}, chunk {i}, {key}");

            await using var writer = await Writer.OpenAsync(service.Agent(scope.Adapter), root, store,
                store.ReadRoute(scope)!.Value.Token, ct);
            Assert.IsNotNull(writer);
            writer.CaptureHybrid = true;
            Assert.IsTrue(await writer.ObservePrefixAsync(feed, ct));
            Assert.AreEqual(NativeCommitResult.Conflict, await writer.AppendTurnAsync(feed, ct));
            Assert.AreEqual(saved.Digest, store.ReadHybridPrefix(scope)?.Digest);
            Console.WriteLine($"Reopened {count} saved turns with {actual.Length} chunks");
            var cursor = suffix.Next;
            var journal = Directory.GetFiles(Path.Combine(dir, "journal"), "*.jsonl").Single();
            for (int i = count + 1; i <= count + additional; i++)
            {
                var sent = client.Rows.Count;
                var seen = observed.Count;
                const string question = "Repeat the test word from the original instruction. Only that word, no tools.";
                var receipt = await client.Rpc.SendRequestAsync("session/prompt", Prompt(question, root), ct);
                while (!client.Rows.Skip(sent).Any(x => x["stopReason"] != null)) await Task.Delay(20, ct);
                var wire = client.Rows.Skip(sent).ToArray();
                var raw = observed.Skip(seen).Select(x => x.Update).ToArray();
                Save($"turn-{i}-source", raw);
                Save($"turn-{i}-live", wire);
                File.Copy(journal, Path.Combine(dir, $"journal-after-{i}.jsonl"));
                var advance = ingress.Read(root, cursor);
                Assert.IsFalse(advance.Gap);
                Assert.AreEqual(raw.Length, advance.Updates.Count);
                Assert.AreEqual(NativeCommitResult.Committed, await writer.AppendTurnAsync(feed, ct));
                var current = new SqliteNativeIngressStore(path).ReadHybridPrefix(scope)!;
                Assert.HasCount(i, current.Turns);
                Assert.AreNotEqual(saved.Digest, current.Digest);
                CollectionAssert.AreEqual(saved.Turns.Select(t => t.Binding).ToArray(),
                    current.Turns.Take(i - 1).Select(t => t.Binding).ToArray());
                var turn = current.Turns[^1];
                Assert.AreEqual(cursor, turn.After);
                Assert.AreEqual(advance.Next, turn.End);
                Assert.AreEqual((string?)receipt!["messageId"], turn.Binding.Service);
                Assert.AreEqual((string?)raw.Single(x => (string?)x["sessionUpdate"] == "user_message_chunk")["messageId"], turn.Binding.Native);
                Assert.AreEqual(raw.Length, turn.Source.Length);
                Assert.AreEqual(wire.Length, turn.Wire.Length);
                for (int j = 0; j < raw.Length; j++) Assert.IsTrue(JsonNode.DeepEquals(raw[j], turn.Source[j].Update));
                for (int j = 0; j < wire.Length; j++) Assert.IsTrue(JsonNode.DeepEquals(wire[j], turn.Wire[j]));
                Assert.AreEqual(nonce, string.Concat(wire.Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk")
                    .Select(x => (string?)x["content"]?["text"])).Trim());
                Assert.AreEqual(old.Checkpoint, store.ReadCheckpoint(scope));
                Assert.IsNull(store.ReadHybrid(scope));
                Assert.IsNull(store.ReadContinuation(scope));
                Console.WriteLine($"Turn {i} persisted at {cursor.Position} -> {advance.Next.Position}");
                saved = current;
                cursor = advance.Next;
            }
        }
        finally { hosts.BreakAll(); }
    }
}
