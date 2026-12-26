using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Preview is read-only. Only the ordinary ACP client submits the next turn.
    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public Task NativeHybridNextTurnLive() => NextTurnAsync(false);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public Task NativeHybridConcurrentLive() => NextTurnAsync(true);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public Task NativeHybridSecondRestartLive() => NextTurnAsync(true, restart: true);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public Task NativeHybridPrefixLive() => NextTurnAsync(true, incremental: true);

    static async Task NextTurnAsync(bool concurrent, bool restart = false, bool incremental = false)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is not { Length: > 0 } entry)
        {
            Assert.Inconclusive("Set GORYNYCH_LIVE=1 and GORYNYCH_CODEX_DIALOGUE_ENTRY.");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const string name = "codex-acp";
        var dir = TestDirs.New();
        var cwd = TestDirs.New();
        var path = Path.Combine(dir, "capture.db");
        Console.WriteLine($"Hybrid next turn evidence {dir}");
        var nonce = Guid.NewGuid().ToString("N")[..10];
        var root = await CaptureToolDialogueAsync(name, entry, cwd, dir, path, ct, forReplacement: true,
            steerText: $"Remember the test word {nonce} for my next turn. For now say only done.");
        var scope = new NativeScope(name, root);
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var observed = new ConcurrentQueue<NativeSessionUpdate>();
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress, observed.Enqueue);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var store = new SqliteNativeIngressStore(path);
        var original = SessionFeed.ReadDialogue(scope, store)!;
        var inputs = store.ReadDialogueData(scope);
        void Save(string file, IEnumerable<JsonObject> rows) =>
            File.WriteAllLines(Path.Combine(dir, file + ".jsonl"), rows.Select(x => x.ToJsonString()));
        try
        {
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "live-dialogue", AcpV2 = true,
                Hosts = hosts, HostToken = InProcessHosts.Token,
            }, [adapter]);
            hosts.Service = service;
            await using var opener = await ConnectAsync(service, 2, ct, agent: name);
            await opener.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
            {
                ["sessionId"] = root, ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                ["replayFrom"] = new JsonObject { ["type"] = "start" },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name }
            }, ct);
            Assert.AreEqual(1, opener.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
            // A journal-first resume may answer before the adapter has opened.
            var feed = service.Feed(root);
            await feed.OpenGate.WaitAsync(ct);
            feed.OpenGate.Release();
            Assert.IsNotNull(ingress.ReadReplay(root), "Missing native resume after open");
            var token = store.ReadRoute(scope)!.Value.Token;
            await using var guard = await Writer.OpenAsync(service.Agent(name), root, store, token, ct);
            Assert.IsNotNull(guard);
            var replay = ingress.ReadReplay(root)!;
            var suffix = ingress.Read(root, replay.End);
            Save("resume", replay.History.Select(x => x.Update));
            Save("suffix", suffix.Updates.Select(x => x.Update));
            Assert.IsTrue(CheckToolReplay(original, replay));
            await using var strict = new ObserverWire(guard);
            await strict.InitializeAsync(ct);
            Assert.AreEqual(Writer.Stop.InvalidResponse, await strict.Output.FollowAsync(
                TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), ct));
            await strict.FlushAsync(ct);
            Save("observer", strict.Rows.Select(x => x.Patch));
            Assert.IsEmpty(strict.Rows);
            // Follow closes its attachment on failure. Rebind on the same host.
            var renewed = store.ReadRoute(scope)!.Value.Token;
            await using var writer = await Writer.OpenAsync(service.Agent(name), root, store, renewed, ct);
            Assert.IsNotNull(writer);
            writer.CaptureHybrid = restart || incremental;
            await CheckHybridWireAsync(writer, original, suffix.Updates, ct, dir);
            var journal = Directory.GetFiles(Path.Combine(dir, "journal"), "*.jsonl").Single();
            File.Copy(journal, Path.Combine(dir, "journal-before.jsonl"));
            using var release = new ManualResetEventSlim(!concurrent);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Trace(string direction, string frame)
            {
                if (direction == ">" && frame.Contains(AcpMethods.Client.SessionUpdate) && first.TrySetResult())
                    release.Wait(ct);
            }
            await using var client = await ConnectAsync(service, 2, ct, agent: name, diagnostic: writer, trace: Trace);
            var opening = ResumeHybridAsync(client, root, cwd, original, suffix.Updates, ct, concurrent);
            if (concurrent) await await Task.WhenAny(first.Task, opening).WaitAsync(ct);
            else await opening;
            var offset = original.History.Count + 1 + suffix.Updates.Count;
            var otherStart = opener.Rows.Count;
            var seen = observed.Count;
            Assert.AreEqual(suffix.Next, ingress.Read(root).Next);
            const string question = "Return only the test word I asked you to remember. Do not use any tools.";
            JsonNode? accepted;
            try
            {
                accepted = await (concurrent ? opener : client).Rpc.SendRequestAsync("session/prompt", Prompt(question, root), ct);
                if (concurrent)
                {
                    while (!opener.Rows.Skip(otherStart).Any(x => x["stopReason"] != null)) await Task.Delay(20, ct);
                    Save("concurrent", opener.Rows.Skip(otherStart));
                }
            }
            finally { release.Set(); }
            await opening;
            Save("joined", client.Rows.Take(offset));
            Assert.IsNotNull(accepted?["messageId"]);
            while (!client.RoutedRows.Skip(offset).Any(x =>
                (string?)x.Update["state"] == "idle" && x.Update["stopReason"] != null))
                await Task.Delay(50, ct);
            var wire = client.RoutedRows.Skip(offset).ToArray();
            var source = observed.Skip(seen).ToArray();
            var advance = ingress.Read(root, suffix.Next);
            Save("next-live", wire.Select(x => x.Update));
            Save("next-source", source.Select(x => x.Update));
            Assert.AreEqual((string?)accepted["messageId"], (string?)wire.Single(x =>
                (string?)x.Update["sessionUpdate"] == "user_message_chunk").Update["messageId"]);
            Assert.IsFalse(advance.Gap);
            Assert.AreEqual(suffix.Next.Connection, advance.Next.Connection);
            Assert.AreEqual((long)source.Length, advance.Next.Position - suffix.Next.Position);
            Assert.AreEqual(source.Length, advance.Updates.Count);
            for (int i = 0; i < source.Length; i++)
            {
                Assert.AreEqual(root, source[i].SessionId);
                Assert.IsFalse(source[i].History);
                Assert.IsTrue(JsonNode.DeepEquals(source[i].Update, advance.Updates[i].Update));
            }
            Assert.IsTrue(wire.All(x => x.SessionId == root));
            foreach (var rows in new[] { wire.Select(x => x.Update), source.Select(x => x.Update) })
            {
                var user = rows.Single(x => (string?)x["sessionUpdate"] == "user_message_chunk");
                Assert.AreEqual(question, (string?)user["content"]?["text"]);
                var answer = rows.Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk");
                Assert.AreEqual(nonce, string.Concat(answer.Select(x => (string?)x["content"]?["text"])).Trim());
                Assert.IsFalse(rows.Any(x => x["toolCallId"] != null || (string?)x["sessionUpdate"] == "replay_complete"));
                Assert.AreEqual("end_turn", (string?)rows.Single(x => x["stopReason"] != null)["stopReason"]);
            }
            if (incremental)
            {
                Save("turn-1-source", source.Select(x => x.Update));
                Save("turn-1-live", wire.Select(x => x.Update));
                File.Copy(journal, Path.Combine(dir, "journal-after-1.jsonl"));
                Assert.AreEqual(NativeCommitResult.Committed, await writer.AppendTurnAsync(feed, ct));
                var prefix = new SqliteNativeIngressStore(path).ReadHybridPrefix(scope)!;
                Assert.HasCount(1, prefix.Turns);
                Assert.AreEqual(advance.Next, prefix.Turns[0].End);
                Assert.AreEqual((string?)accepted["messageId"], prefix.Turns[0].Binding.Service);
                Assert.AreEqual(original.Checkpoint, store.ReadCheckpoint(scope));
                Console.WriteLine($"First turn persisted through {advance.Next.Position}");
            }
            else if (concurrent)
            {
                if (restart)
                {
                    Assert.AreEqual(NativeCommitResult.Conflict, await writer.CommitHybridAsync(feed, ct));
                    Assert.IsNull(store.ReadHybrid(scope));
                }
                File.Copy(journal, Path.Combine(dir, "journal-after.jsonl"));
                var regular = opener.Rows.Skip(otherStart).ToArray();
                Assert.AreEqual(regular.Length, wire.Length);
                for (int i = 0; i < regular.Length; i++)
                    Assert.IsTrue(JsonNode.DeepEquals(regular[i], wire[i].Update), $"Concurrent frame {i}");
                int finalStart = client.Rows.Count, nativeStart = observed.Count;
                const string again = "Repeat that same test word once more. Just the word, no tools.";
                var receipt = await client.Rpc.SendRequestAsync("session/prompt", Prompt(again, root), ct);
                while (!client.Rows.Skip(finalStart).Any(x => x["stopReason"] != null)) await Task.Delay(20, ct);
                var final = client.Rows.Skip(finalStart).ToArray();
                var raw = observed.Skip(nativeStart).Select(x => x.Update).ToArray();
                Save("final-live", final);
                Save("final-source", raw);
                Assert.AreNotEqual((string?)accepted["messageId"], (string?)receipt!["messageId"]);
                foreach (var rows in new[] { final, raw })
                {
                    var user = rows.Single(x => (string?)x["sessionUpdate"] == "user_message_chunk");
                    if (rows == final) Assert.AreEqual((string?)receipt["messageId"], (string?)user["messageId"]);
                    Assert.AreEqual(again, (string?)user["content"]?["text"]);
                    Assert.AreEqual(nonce, string.Concat(rows.Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk")
                        .Select(x => (string?)x["content"]?["text"])).Trim());
                    Assert.AreEqual("end_turn", (string?)rows.Single(x => x["stopReason"] != null)["stopReason"]);
                }
                Assert.AreEqual(1, client.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
                Console.WriteLine($"Final turn matched, source={raw.Length}, client={final.Length}");
                if (restart)
                {
                    var second = ingress.Read(root, advance.Next);
                    Assert.IsFalse(second.Gap);
                    Assert.AreEqual(NativeCommitResult.Committed, await writer.CommitHybridAsync(feed, ct));
                    Assert.AreEqual(NativeCommitResult.Unchanged, await writer.CommitHybridAsync(feed, ct));
                    var snapshot = new SqliteNativeIngressStore(path).ReadHybrid(scope)!;
                    Assert.IsNotNull(snapshot);
                    Assert.AreEqual(suffix.Next, snapshot.First.After);
                    Assert.AreEqual(advance.Next, snapshot.First.End);
                    Assert.AreEqual(advance.Next, snapshot.Second.After);
                    Assert.AreEqual(second.Next, snapshot.Second.End);
                    void Verify(SqliteNativeIngressStore.HybridTurn turn, JsonObject[] upstream, JsonObject[] delivered, JsonNode response)
                    {
                        Assert.AreEqual((string?)response["messageId"], turn.Binding.Service);
                        Assert.AreEqual((string?)upstream.Single(x => (string?)x["sessionUpdate"] == "user_message_chunk")["messageId"], turn.Binding.Native);
                        Assert.AreEqual(upstream.Length, turn.Source.Length);
                        Assert.AreEqual(delivered.Length, turn.Wire.Length);
                        for (int i = 0; i < upstream.Length; i++)
                            Assert.IsTrue(JsonNode.DeepEquals(upstream[i], turn.Source[i].Update));
                        for (int i = 0; i < delivered.Length; i++)
                            Assert.IsTrue(JsonNode.DeepEquals(delivered[i], turn.Wire[i]));
                    }
                    Verify(snapshot.First, source.Select(x => x.Update).ToArray(), regular, accepted);
                    Verify(snapshot.Second, raw, final, receipt);
                    File.Copy(journal, Path.Combine(dir, "journal-before-restart.jsonl"));
                    Console.WriteLine($"Verified pair {suffix.Next.Position} -> {advance.Next.Position} -> {second.Next.Position}");
                }
            }
            await using var stale = new ObserverWire(writer);
            await stale.InitializeAsync(ct);
            Assert.IsFalse(await stale.Output.PreviewSettledAsync(ct));
            await stale.FlushAsync(ct);
            Assert.IsEmpty(stale.Rows);
            Assert.IsNull(store.ReadContinuation(scope));
            Assert.AreEqual(original.Checkpoint, store.ReadCheckpoint(scope));
            Assert.AreEqual(inputs, store.ReadDialogueData(scope));
            Assert.AreEqual(original.Digest, SessionFeed.ReadDialogue(scope, store)?.Digest);
            Console.WriteLine($"Next turn matched, source={source.Length}, client={wire.Length}");
        }
        finally { hosts.BreakAll(); }
        if (incremental)
        {
            await ReopenPrefixAsync(entry, cwd, dir, scope, nonce, 1, 2, ct);
            await ReopenPrefixAsync(entry, cwd, dir, scope, nonce, 3, 0, ct);
        }
        if (restart) await VerifySecondRestartAsync(entry, cwd, dir, scope, original, nonce, ct);
    }

    static async Task VerifySecondRestartAsync(string entry, string cwd, string dir, NativeScope scope,
        SessionFeed.HistoricalDialogue original, string nonce, CancellationToken ct)
    {
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, scope.Adapter, ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var store = new SqliteNativeIngressStore(Path.Combine(dir, "capture.db"));
        var root = scope.Root;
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
            await using var owner = await Writer.OpenAsync(service.Agent(scope.Adapter), root, store, store.ReadRoute(scope)!.Value.Token, ct);
            Assert.IsNotNull(owner);
            var saved = store.ReadHybrid(scope);
            Assert.IsNotNull(saved);
            Assert.AreEqual(original.Checkpoint, store.ReadCheckpoint(scope));
            Assert.AreEqual(original.Digest, saved.Preview.Previous.Digest);
            Assert.IsNull(store.ReadContinuation(scope));
            var replay = ingress.ReadReplay(root)!;
            var suffix = ingress.Read(root, replay.End);
            Assert.IsFalse(suffix.Gap);
            Save("restart-history", replay.History.Select(x => x.Update));
            Save("restart-suffix", suffix.Updates.Select(x => x.Update));
            Save("restart-client", client.Rows);
            Assert.AreEqual(1, client.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
            var steer = original.Inputs.Single(x => x.Steer);
            var messages = client.Rows.Where(x => (string?)x["sessionUpdate"] == "user_message_chunk").ToArray();
            CollectionAssert.AreEqual(new[] { original.Inputs[0].Id, steer.Id, saved.First.Binding.Service, saved.Second.Binding.Service },
                messages.Select(x => (string)x["messageId"]!).ToArray());
            Assert.IsTrue(((string)messages[1]["content"]!["text"]!).Contains(nonce, StringComparison.Ordinal));
            var expectedChunks = original.History.Select(x => x.Patch).Concat(saved.First.Wire).Concat(saved.Second.Wire)
                .Where(x => (string?)x["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk").ToArray();
            var replayedChunks = client.Rows.Where(x =>
                (string?)x["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk").ToArray();
            Assert.AreEqual(expectedChunks.Length, replayedChunks.Length);
            for (int i = 0; i < expectedChunks.Length; i++)
            {
                foreach (var key in new[] { "sessionUpdate", "messageId", "content" })
                    Assert.IsTrue(JsonNode.DeepEquals(expectedChunks[i][key], replayedChunks[i][key]), $"Restart chunk {i} {key}");
            }
            var sample = new Gorynych.Service.Hosts.NativeHostRead.ResumeSample(replay, suffix.Next, suffix.Updates);
            Assert.IsTrue(NativeHybridPreview.MatchesRestart(saved, sample), "Second host history mismatch");
            Assert.IsFalse(NativeHybridPreview.MatchesRestart(saved, sample with
                { Replay = replay with { History = replay.History.SkipLast(1).ToArray() } }));
            Console.WriteLine($"Second replacement verified, history={replay.History.Count}, inputs={messages.Length}");
        }
        finally { hosts.BreakAll(); }
    }
}
