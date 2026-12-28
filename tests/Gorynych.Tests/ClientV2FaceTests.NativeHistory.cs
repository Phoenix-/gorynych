using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    public static IEnumerable<object[]> NativeLegacyCases()
    {
        foreach (var adapter in new[] { "codex-acp", "claude-acp" })
        foreach (var versioned in new[] { false, true })
        foreach (var loaded in new[] { false, true })
        {
            foreach (var file in new[] { "intact", "rollback", "missing", "suffix", "edited" })
                yield return [adapter, versioned, loaded, file, "external"];
            foreach (var source in new[] { "short", "empty", "changes", "early-usage", "unavailable", "late-error",
                "evicted", "active", "invalid", "no-marker", "after-marker", "reopened" })
                yield return [adapter, versioned, loaded, "intact", source];
        }
    }

    [TestMethod]
    [DynamicData(nameof(NativeLegacyCases))]
    public Task NativeHistoryWithoutCheckpoint(string adapter, bool versioned, bool loaded, string file, string source) =>
        RunHostJournalLoss(versioned, loaded, oldFirst: loaded, file, "evicted", verify: true, upstream: adapter,
            native: new(source));

    // A valid digest proves the old file stayed put. The harness can still
    // have a longer or shorter history, or be unavailable on this request.
    public static IEnumerable<object[]> NativeCheckpointControls()
    {
        foreach (var adapter in new[] { "codex-acp", "claude-acp" })
        foreach (var versioned in new[] { false, true })
        foreach (var loaded in new[] { false, true })
        foreach (var source in new[] { "external", "short", "unavailable" })
            yield return [adapter, versioned, loaded, source];
    }

    [TestMethod]
    [DynamicData(nameof(NativeCheckpointControls))]
    public Task NativeHistoryWhenOldFileStillMatches(string adapter, bool versioned, bool loaded, string source) =>
        RunHostJournalLoss(versioned, loaded, oldFirst: loaded, "intact", "evicted", verify: true, upstream: adapter,
            native: new(source, checkpoint: true));

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public Task NativeHistoryFromExternalSession(string adapter, bool corrupt)
    {
        var scripted = new NativeHistoryCase("changes");
        return DiscoverNativeHistoryAsync(adapter, scripted.Source(1), scripted.Source(2), corrupt ? "{\"position\":1,broken\n"u8.ToArray() : null);
    }

    // Optional offline control. An adapter crash fixture has a staged read and
    // a separate resume. Only the latter is input to this experiment.
    [TestMethod]
    public async Task NativeHistoryFromCapturedResume()
    {
        var paths = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_HISTORY");
        if (string.IsNullOrWhiteSpace(paths))
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_HISTORY to local adapter crash fixture directories.");
        foreach (var dir in paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string FileAt(string name) => Path.Combine(dir, name);
            var identity = File.ReadAllLines(FileAt("root.txt"));
            Assert.HasCount(3, identity);
            var root = identity[0];
            var adapter = identity[2];
            Assert.IsTrue(adapter is "codex-acp" or "claude-acp");
            var tag = File.Exists(FileAt("source-retained.jsonl")) ? "retained" : "verify";
            CollectionAssert.AreEqual(new[] { "initialize", "_session/read", "session/resume" },
                File.ReadAllLines(FileAt($"calls-{tag}.txt")));
            List<JsonObject> Frames(string prefix) => File.ReadLines(FileAt($"{prefix}-{tag}.jsonl"))
                .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            var updates = Frames("source");
            static bool Marker(JsonObject row) => (string?)row["sessionUpdate"] == "replay_complete";
            Assert.HasCount(2, updates.Where(Marker));
            var index = updates.FindIndex(Marker) + 1;
            while (index < updates.Count && (string?)updates[index]["sessionUpdate"] is "session_info_update" or "_subagent_status")
                index++;
            var replay = updates.GetRange(index, updates.Count - index);
            Assert.AreEqual("user_message", (string?)replay[0]["sessionUpdate"]);
            var cache = File.ReadAllBytes(Path.Combine(dir, "service-" + tag, "journal", SessionJournal.FileNameFor(root)));
            static int Messages(List<JsonObject> rows) => rows.Count(r => (string?)r["sessionUpdate"] is "user_message" or "agent_message");
            await DiscoverNativeHistoryAsync(adapter, replay, replay, cache, root);
            Console.WriteLine($"Native history {Path.GetFileName(dir)} {adapter} {tag}: old={Messages(Frames("first"))} " +
                $"source={Messages(replay)} frames={replay.Count} exact=2");
        }
    }

    static async Task DiscoverNativeHistoryAsync(string adapter, List<JsonObject> first, List<JsonObject> next,
        byte[]? cached, string root = Session, bool follow = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        int resumes = 0;
        var dir = TestDirs.New();
        var database = Path.Combine(dir, "gorynych.db");
        var journal = Path.Combine(dir, "journal", SessionJournal.FileNameFor(root));
        var ingress = new NativeIngress(4096, 8 << 20);
        var source = new ScriptedAdapter(adapter, async (peer, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/list") return new JsonObject
            {
                ["sessions"] = new JsonArray(new JsonObject { ["sessionId"] = root, ["cwd"] = dir, ["title"] = "Outside" }),
            };
            if (req.Method == "session/close") return new JsonObject();
            if (req.Method != "session/resume") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            Assert.AreEqual(root, (string?)req.Params?["sessionId"]);
            Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
            Assert.IsNull(req.Params?["_meta"]?[NativeHostRead.Key]);
            foreach (var row in Interlocked.Increment(ref resumes) == 1 ? first : next)
                await peer.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = root, ["update"] = row.DeepClone(),
                });
            return new JsonObject();
        });
        var adapterHost = new V2Upstream(source, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapterHost) { Ingress = ingress };
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        if (cached is not null) File.WriteAllBytes(journal, cached);
        using (var locked = cached is null ? null : File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.None))
        await using (var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "external", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
            NativeHistoryRootForTests = root, VerifyHostJournalForTests = true,
            FollowNativeHistoryForTests = follow,
        }, [adapterHost]))
        {
            hosts.Service = service;
            Assert.IsNull(service.Store.Get(root));
            await using var a = await ConnectAsync(service, 2, ct);
            await using var b = await ConnectAsync(service, 2, ct);
            await a.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            Assert.IsTrue(service.Store.Get(root) is { Listed: true, HostSeen: null, JournalCheckpoint: null });
            await b.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            NativeHistoryCase.Exact(a, first, root);
            if (follow)
            {
                NativeHistoryCase.Exact(b, first, root);
                var feed = service.Feed(root);
                await LinkHarness.Until(() => feed.Clients().Length == 2, "external readers").WaitAsync(ct);
                Assert.AreEqual(1, resumes);
                await a.Rpc.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = root }, ct);
                await b.Rpc.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = root }, ct);
                Assert.IsEmpty(feed.Clients());
                // Both readers left. A later client starts at the harness
                // again, including work done outside this service.
                await using var reopened = await ConnectAsync(service, 2, ct);
                await reopened.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
                NativeHistoryCase.Exact(reopened, next, root);
            }
            else
            {
                NativeHistoryCase.Exact(b, next, root);
                Assert.IsEmpty(service.Feed(root).Clients());
            }
            Assert.AreEqual(2, resumes);
            lock (source.Methods)
            {
                Assert.Contains("session/list", source.Methods);
                Assert.IsFalse(source.Methods.Any(m => m is "session/new" or "session/prompt" || m.Contains("steer")));
            }
        }
        Assert.IsTrue(new SessionStore(database).Get(root) is { Listed: true, HostSeen: null, JournalCheckpoint: null });
        if (cached is not null) CollectionAssert.AreEqual(cached, File.ReadAllBytes(journal));
        else Assert.IsFalse(File.Exists(journal));
        Assert.IsFalse(File.Exists(journal + ".prompt-receipts.json"));
    }

    [TestMethod]
    public Task NativeHistoryKeepsIndependentMessageKindsAndOrderedPatches()
    {
        List<JsonObject> rows =
        [
            Parse("""{"sessionUpdate":"user_message","messageId":"m","content":[{"type":"text","text":"ask"}]}"""),
            Parse("""{"sessionUpdate":"agent_thought","messageId":"m","content":[]}"""),
            Parse("""{"sessionUpdate":"agent_message","messageId":"m","content":[],"_meta":null}"""),
            Parse("""{"sessionUpdate":"agent_thought_chunk","messageId":"m","content":{"type":"text","text":"note"}}"""),
            Parse("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"partial"}}"""),
            Parse("""{"sessionUpdate":"agent_message","messageId":"m","_meta":{"example/field":true}}"""),
            Parse("""{"sessionUpdate":"agent_message","messageId":"m","content":[{"type":"text","text":"corrected"}]}"""),
            Parse("""{"sessionUpdate":"agent_thought","messageId":"m","content":null}"""),
            Parse("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"!"}}"""),
            Parse("""{"sessionUpdate":"replay_complete"}"""),
            Parse("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""),
        ];
        return DiscoverNativeHistoryAsync("codex-acp", rows, rows, cached: null);

        static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
    }

    [TestMethod]
    [DataRow("foreign")]
    [DataRow("child")]
    [DataRow("interval")]
    [DataRow("unknown")]
    [DataRow("chunk-before-header")]
    [DataRow("wrong-kind")]
    [DataRow("action")]
    [DataRow("background")]
    [DataRow("repeated-marker")]
    [DataRow("no-state")]
    [DataRow("late-history")]
    [DataRow("live-text")]
    [DataRow("missing-id")]
    [DataRow("unsupported-block")]
    public void NativeHistoryRejectsAnUnusableOpening(string fault)
    {
        NativeSessionUpdate Event(string json, bool history = false) =>
            new(Session, null, JsonNode.Parse(json)!.AsObject()) { History = history };
        var user = Event("""{"sessionUpdate":"user_message","messageId":"m","content":[]}""", true);
        var chunk = Event("""{"sessionUpdate":"user_message_chunk","messageId":"m","content":{"type":"text","text":"one"}}""", true);
        var marker = Event("""{"sessionUpdate":"replay_complete"}""");
        var state = Event("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        List<NativeSessionUpdate> rows = [user, chunk, marker, state];
        switch (fault)
        {
            case "foreign": rows[1] = chunk with { SessionId = "other" }; break;
            case "child": rows[1] = chunk with { SessionId = "other", OwnerSessionId = Session }; break;
            case "interval": rows[1] = chunk with { ForegroundInterval = Guid.NewGuid() }; break;
            case "unknown": state.Update["state"] = "unknown"; break;
            case "chunk-before-header": rows.RemoveAt(0); break;
            case "wrong-kind": chunk.Update["sessionUpdate"] = "agent_message_chunk"; break;
            case "action": rows[0] = Event("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"in_progress"}""", true); break;
            case "background": state.Update["background"] = JsonNode.Parse("""[{"type":"terminal","terminalId":"t"}]"""); break;
            case "repeated-marker": rows.Add(marker); break;
            case "no-state": rows.RemoveAt(3); break;
            case "late-history": rows.Add(chunk); break;
            case "live-text": rows.Add(user with { History = false }); break;
            case "missing-id": user.Update.Remove("messageId"); break;
            case "unsupported-block": chunk.Update["content"]!["type"] = "image"; break;
            default: Assert.Fail(fault); break;
        }
        Assert.ThrowsExactly<JsonRpcException>(() => Conductor.NativeHistoryRows(Session, rows));
    }

    sealed class NativeHistoryCase(string mode, bool checkpoint = false, bool follow = false)
    {
        internal bool HasCheckpoint => checkpoint;
        internal bool Follow => follow;
        internal int ExpectedResumes => follow && mode != "unavailable" ? 1 : 2;
        internal readonly NativeIngress Ingress = new(mode == "evicted" ? 4 : 128, 128 * 1024);
        int reads;

        static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

        internal List<JsonObject> Source(int read)
        {
            var rows = new List<JsonObject>();
            void Pair(int number)
            {
                rows.Add(Row($$$"""{"sessionUpdate":"user_message","messageId":"native-{{{number}}}","content":[{"type":"text","text":"work"}]}"""));
                rows.Add(Row($$$"""{"sessionUpdate":"agent_message","messageId":"agent-{{{number}}}","content":[],"_meta":null}"""));
                rows.Add(Row($$$"""{"sessionUpdate":"agent_message_chunk","messageId":"agent-{{{number}}}","content":{"type":"text","text":"reply"}}"""));
            }
            if (mode != "empty")
            {
                Pair(1);
                if (mode != "short")
                {
                    Pair(2);
                    if (mode != "changes" || read == 2) Pair(3);
                }
            }
            if (mode == "invalid") rows.RemoveAt(1); // orphaned chunk
            rows.Add(Row("""{"sessionUpdate":"replay_complete"}"""));
            rows.Add(Row("""{"sessionUpdate":"session_info_update","title":"Native title"}"""));
            rows.Add(Row(mode == "active"
                ? """{"sessionUpdate":"state_update","state":"running","background":[]}"""
                : """{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
            return rows;
        }

        internal async Task<JsonObject> RespondAsync(JsonNode request, Func<string, Task> emit)
        {
            Assert.IsNull(request["_meta"]?[NativeHostRead.Key]);
            Assert.AreEqual("start", (string?)request["replayFrom"]?["type"]);
            var read = Interlocked.Increment(ref reads);
            if (mode == "unavailable") throw new JsonRpcException(-32001, "Unavailable source");
            if (mode == "early-usage" && read == 2)
                await emit("""{"sessionUpdate":"usage_update","used":52,"size":128}""");
            foreach (var row in Source(read))
            {
                if (mode == "no-marker" && (string?)row["sessionUpdate"] == "replay_complete") continue;
                await emit(row.ToJsonString());
            }
            if (mode == "after-marker")
                await emit("""{"sessionUpdate":"user_message","messageId":"late","content":[]}""");
            if (mode == "reopened") Ingress.BeginReplay(Session)();
            if (mode == "late-error") throw new JsonRpcException(-32001, "Unavailable source");
            return new JsonObject { ["_meta"] = new JsonObject { [NativeHostRead.Key] = "forged" } };
        }

        internal static JsonObject Request(string root = Session) => new()
        {
            ["sessionId"] = root, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        };

        internal static void Exact(V2Wire reader, IReadOnlyList<JsonObject> expected, string root = Session)
        {
            var rows = reader.RoutedRows.ToArray();
            Assert.HasCount(expected.Count, rows);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.AreEqual(root, rows[i].SessionId);
                Assert.IsTrue(JsonNode.DeepEquals(expected[i], rows[i].Update),
                    $"Update {i}: expected {expected[i]}, received {rows[i].Update}");
            }
        }

        internal async Task ExerciseAsync(Func<Conductor> start, string path, ScriptedAdapter agent,
            string hostId, long cursor, List<string> marks, bool oldFirst, CancellationToken ct)
        {
            var database = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "gorynych.db");
            const string key = "retained-key";
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            var prior = new SessionJournal(path, 5000);
            var receipt = prior.ReservePromptReceipt(digest, DateTimeOffset.UtcNow);
            prior.UpdatePromptReceipt(digest, receipt.MessageId, DateTimeOffset.UtcNow, SessionJournal.PromptReceiptState.Handed);
            var persisted = new SessionStore(database).Get(Session)!;
            if (HasCheckpoint)
            {
                Assert.IsTrue(persisted.JournalCheckpoint is { Position: > 0, Messages: 4, TextDigest: not null });
                Assert.AreEqual(prior.HostFileDigest(), persisted.JournalCheckpoint.FileDigest);
            }
            else Assert.IsNull(persisted.JournalCheckpoint);
            Assert.AreEqual($"{hostId}/{cursor}", persisted.HostSeen);
            var bytes = Files();
            Assert.IsTrue(bytes.ContainsKey(path + ".prompt-receipts.json"));

            await using (var service = start())
            {
                await LinkHarness.Until(() => service.Agent(agent.Name).IsLive("still-open"), "host reconnected").WaitAsync(ct);
                var feed = service.Feed(Session);
                Assert.IsTrue(feed.NativeHistoryOnly);
                Assert.AreEqual(cursor, feed.HostCursor(hostId));
                await using var old = await ConnectAsync(service, 1, ct, agent: agent.Name);
                await using var first = await ConnectAsync(service, 2, ct);
                await using var second = await ConnectAsync(service, 2, ct);

                async Task RejectPositions()
                {
                    foreach (var mark in marks)
                    {
                        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => old.Rpc.SendRequestAsync("session/resume",
                            new JsonObject { ["sessionId"] = Session, ["_meta"] = new JsonObject
                                { [GorynychProtocol.MetaReplayFrom] = AfterHostMark(mark) } }, ct));
                        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
                    }
                    Assert.IsEmpty(old.Rows);
                }

                if (oldFirst) await RejectPositions();
                int n = 0;
                foreach (var reader in new[] { first, second })
                {
                    n++;
                    var open = reader.Rpc.SendRequestAsync("session/resume", Request(), ct);
                    if (mode is "unavailable" or "late-error" or "evicted" or "active" or "invalid" or
                        "no-marker" or "after-marker" or "reopened")
                    {
                        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => open);
                        Assert.AreEqual(mode is "unavailable" or "late-error" ? -32001 : JsonRpcException.InternalError, error.Code);
                        Assert.IsEmpty(reader.Rows);
                    }
                    else
                    {
                        var response = await open;
                        Assert.IsNull(response?["_meta"]?[GorynychProtocol.MetaPosition]);
                        Assert.IsNull(response?["_meta"]?[NativeHostRead.Key]);
                        Exact(reader, Source(follow ? 1 : n));
                    }
                    var subscribed = follow && mode != "unavailable";
                    if (subscribed)
                        await LinkHarness.Until(() => feed.Clients().Length == n, "active native readers").WaitAsync(ct);
                    else Assert.IsEmpty(feed.Clients());
                    var denied = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                        reader.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct));
                    Assert.AreEqual(subscribed ? JsonRpcException.InvalidParams : -32002, denied.Code);
                    Assert.AreEqual(subscribed ? 1 : n, reads);
                }
                if (!oldFirst) await RejectPositions();
                if (mode == "changes") Exact(first, Source(1));
                if (follow && mode != "unavailable")
                {
                    var route = service.Agent(agent.Name).RouteOf(Session)!;
                    Assert.IsTrue(feed.Clients().All(c => feed.HasNativeSubscription(c, route)));
                    var patch = Row("""{"sessionUpdate":"agent_message","messageId":"offline","content":[{"type":"text","text":"late"}]}""");
                    Ingress.Append(new(Session, null, patch));
                    var expected = Source(1);
                    expected.Add(patch);
                    await LinkHarness.Until(() => first.Rows.Count >= expected.Count && second.Rows.Count >= expected.Count,
                        "both readers caught up after restart").WaitAsync(ct);
                    Exact(first, expected);
                    Exact(second, expected);
                }
                Assert.AreEqual(receipt.MessageId, service.LookupPromptReceipt(Session, key));
            }

            var reopened = new SessionStore(database).Get(Session)!;
            Assert.AreEqual(persisted.JournalCheckpoint, reopened.JournalCheckpoint);
            Assert.AreEqual(persisted.HostSeen, reopened.HostSeen);
            var after = Files();
            CollectionAssert.AreEquivalent(bytes.Keys.ToList(), after.Keys.ToList());
            foreach (var (file, before) in bytes) CollectionAssert.AreEqual(before, after[file], file);
            Assert.AreEqual(receipt.MessageId, new SessionJournal(path, 5000).LookupPromptReceipt(digest, DateTimeOffset.UtcNow));

            Dictionary<string, byte[]> Files() => Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")
                .ToDictionary(file => file, File.ReadAllBytes);
        }
    }
}
