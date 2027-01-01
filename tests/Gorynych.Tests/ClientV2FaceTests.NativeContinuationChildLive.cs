using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One new external root, one explicit request for one built-in child.
    // Joining and cold readers only resume. A failed submission is never retried.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    public async Task NativeContinuationExternalChildLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_CHILD") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_NATIVE_CHILD={name} and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        var evidence = TestDirs.New();
        var cwd = Path.Combine(evidence, "workspace");
        Directory.CreateDirectory(cwd);
        Console.WriteLine($"{name} evidence={evidence}");
        var seed = "seed" + Guid.NewGuid().ToString("N")[..8];
        var firstPrompt = $"Reply only with the word {seed}. Do not use any tools.";
        var (root, initial) = await ExternalTurn(name, entry, cwd, firstPrompt, seed, ct);
        var word = "spruce" + Guid.NewGuid().ToString("N")[..8];
        var prompt = "Use exactly one built-in " +
            (name == "claude-acp" ? "Agent subagent (general-purpose, model haiku)" : "subagent via spawn_agent") +
            $" for this task: Reply with the single word {word}. No tools, files or further agents. " +
            "Wait for that subagent to finish and reply with just its answer. Use only the built-in tools to start, " +
            "wait for and close that one subagent. Do not retry, touch files or run commands. " +
            "If unavailable reply only UNAVAILABLE.";
        var manifest = new JsonObject
        {
            ["agent"] = name, ["root"] = root, ["initial"] = initial, ["word"] = word, ["seed"] = seed,
        };
        for (int pass = 1; pass <= 2; pass++)
        {
            var ingress = new NativeIngress(4096, 8 << 20);
            var adapter = new LivePromptAdapter(name, entry, cwd, ingress);
            await CaptureExternalPass(evidence, cwd, manifest, adapter, ingress, adapter.Calls, adapter.Native,
                pass == 1 ? prompt : null, ct);
        }
        CheckExternalChild(evidence, name);
    }

    static (JsonObject Manifest, JsonObject[] Native) RecordedExternalTurn(string path, string name)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "manifest.json")))!.AsObject();
        Assert.AreEqual(name, (string?)manifest["agent"]);
        var rows = File.ReadLines(Path.Combine(path, "native-1.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        var root = (string)manifest["root"]!;
        var child = rows.Select(r => (string)r["sessionId"]!).Where(id => id != root).Distinct().Single();
        if (manifest.ContainsKey("child")) Assert.AreEqual((string?)manifest["child"], child);
        manifest["child"] = child;
        Assert.IsTrue(rows.All(r => (string?)r["sessionId"] == root ? r["owner"] is null : (string?)r["owner"] == root));
        Assert.IsTrue(TurnEnd(rows.Last(r => (string?)r["sessionId"] == root &&
            (string?)r["update"]!["sessionUpdate"] == "state_update")["update"]!.AsObject()));
        manifest.Remove("calls1");
        manifest.Remove("calls2");
        return (manifest, rows);
    }

    // This fixture has two turns. The adapter can start the second with
    // either a user message or a foreground state transition.
    static int ExternalTurnStart(JsonObject[] rows, string root, string id)
    {
        int split = Array.FindIndex(rows, r => (string?)r["sessionId"] == root && r["update"] is JsonObject u &&
            ((string?)u["messageId"] == id ||
                (string?)u["sessionUpdate"] == "state_update" && (string?)u["state"] == "running"));
        Assert.IsTrue(split > 0);
        return split;
    }

    // Reproduce an external turn from the source even if the original client
    // disconnected. Only the timing of the reply here is synthetic.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_CHILD_SOURCE")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_CHILD_SOURCE")]
    public async Task NativeContinuationReplaysExternalChildSource(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive($"Requires a captured external turn in {variable}.");
            return;
        }
        var (manifest, rows) = RecordedExternalTurn(path, name);
        var root = (string)manifest["root"]!;
        var id = (string)manifest["inserted"]!;
        var prompt = NativeMessages(rows.Where(r => (string?)r["sessionId"] == root)
            .Select(r => r["update"]!.AsObject())).Single(m => m.Kind == "user_message" && m.Id == id).Text;
        int split = ExternalTurnStart(rows, root, id);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var calls = new ConcurrentQueue<string>();
        var source = new ConcurrentQueue<NativeSessionUpdate>();
        var ingress = new NativeIngress(4096, 8 << 20);
        var adapter = new V2Upstream(new ScriptedAdapter(name, async (peer, req, _) =>
        {
            calls.Enqueue(req.Method);
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method is not ("session/resume" or "session/prompt"))
                throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            bool opening = req.Method == "session/resume";
            foreach (var row in opening ? rows.Take(split) : rows.Skip(split))
                await peer.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = (string)row["sessionId"]!, ["update"] = row["update"]!.DeepClone(),
                });
            return opening ? new JsonObject() : new JsonObject { ["messageId"] = id };
        }), observe: source.Enqueue, ingress: ingress);
        var evidence = TestDirs.New();
        manifest["sourceReplay"] = true;
        await CaptureExternalPass(evidence, evidence, manifest, adapter, ingress, calls, source, prompt, ct);
        Assert.HasCount(rows.Length, source);
        int next = 0;
        foreach (var actual in source)
        {
            var expected = rows[next++];
            Assert.AreEqual((string?)expected["sessionId"], actual.SessionId);
            Assert.AreEqual((string?)expected["owner"], actual.OwnerSessionId);
            Assert.AreEqual((bool)expected["history"]!, actual.History);
            Assert.IsTrue(JsonNode.DeepEquals(expected["update"], actual.Update), $"Source changed at {next}.");
        }
        CheckExternalChild(evidence, name, through: 1);
        Console.WriteLine($"{name} recorded source={rows.Length} evidence={evidence}");
    }

    // Read an existing probe root only. No creation, continuation permission,
    // implicit resend or write to the original evidence directory.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    public async Task NativeContinuationExternalChildColdReadOnly(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_COLD_CHILD_ADAPTER") != name ||
            !Guid.TryParseExact(Environment.GetEnvironmentVariable("GORYNYCH_COLD_CHILD_RECORDING"), "N", out var recording) ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires an external child recording and the matching adapter {name}.");
            return;
        }
        var path = Path.Combine(Path.GetTempPath(), "gorynych-tests", recording.ToString("N"));
        var cwd = Path.Combine(path, "workspace");
        Assert.IsTrue(Directory.Exists(cwd));
        var (manifest, rows) = RecordedExternalTurn(path, name);
        var evidence = TestDirs.New();
        Console.WriteLine($"{name} cold evidence={evidence}");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ingress = new NativeIngress(4096, 8 << 20);
        var adapter = new LivePromptAdapter(name, entry, cwd, ingress);
        manifest["coldFrom"] = recording.ToString("N");
        await CaptureExternalPass(evidence, cwd, manifest, adapter, ingress, adapter.Calls, adapter.Native, null, limit.Token);
        CheckExternalChild(evidence, name, from: 2, previous: rows);
    }

    static async Task CaptureExternalPass(string evidence, string cwd, JsonObject manifest, IAgentAdapter adapter,
        NativeIngress ingress, ConcurrentQueue<string> calls, ConcurrentQueue<NativeSessionUpdate> source,
        string? prompt, CancellationToken ct)
    {
        int pass = prompt is null ? 2 : 1;
        string root = (string)manifest["root"]!, name = adapter.Name;
        void SaveManifest() => File.WriteAllText(Path.Combine(evidence, "manifest.json"), manifest.ToJsonString());
        SaveManifest();
        var dir = Path.Combine(evidence, $"service-{pass}");
        await using var service = ContinuationHost(dir, cwd, root, adapter, ingress, readOnly: prompt is null);
        await using var a = await ConnectAsync(service, 2, ct, agent: name);
        await using var b = await ConnectAsync(service, 2, ct, agent: name);
        await using var late = await ConnectAsync(service, 2, ct, agent: name);
        Task Open(V2Wire reader) => reader.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        try
        {
            await Task.WhenAll(Open(a), Open(b)).WaitAsync(ct);
            await ActiveReaders(service, name, root, 2, ct);
            if (prompt is not null)
            {
                var history = NativeMessages(a.Rows);
                var initial = (string)manifest["initial"]!;
                var seed = (string)manifest["seed"]!;
                var firstPrompt = $"Reply only with the word {seed}. Do not use any tools.";
                Assert.IsTrue(history.Length == 2 && history[0] == ("user_message", initial, firstPrompt) &&
                    history[1].Text == seed && history.SequenceEqual(NativeMessages(b.Rows)));
                int left = a.RoutedRows.Count, right = b.RoutedRows.Count;
                var reply = await b.Rpc.SendRequestAsync("session/prompt", Prompt(prompt, root), ct);
                var inserted = (string)reply!["messageId"]!;
                if (manifest.ContainsKey("inserted")) Assert.AreEqual((string?)manifest["inserted"], inserted);
                manifest["inserted"] = inserted;
                SaveManifest();
                Assert.IsFalse(string.IsNullOrWhiteSpace(inserted) || inserted == initial);
                bool Done(V2Wire client, int offset) => client.RoutedRows.Skip(offset).Any(r =>
                    r.SessionId == root && TurnEnd(r.Update));
                await LinkHarness.Until(() => a.Rpc.IsClosed || b.Rpc.IsClosed || Done(a, left) && Done(b, right),
                    "parent end after one native child", 180000).WaitAsync(ct);
                Assert.IsFalse(a.Rpc.IsClosed || b.Rpc.IsClosed);
                if (adapter is LivePromptAdapter observed)
                {
                    Assert.AreEqual(inserted, observed.Replies.Single().NativeMessageId);
                    Assert.IsNull(observed.Replies.Single().ServiceMessageId);
                }
            }
            else Assert.IsEmpty(((LivePromptAdapter)adapter).Replies);

            var child = source.Where(r => r.SessionId == root && (string?)r.Update["sessionUpdate"] == "subagent_update")
                .Select(r => (string)r.Update["sessionId"]!).Distinct().Single();
            if (manifest.ContainsKey("child")) Assert.AreEqual((string?)manifest["child"], child);
            manifest["child"] = child;
            SaveManifest();
            bool Synced(V2Wire client)
            {
                var latest = source.LastOrDefault(r => r.SessionId == child && !r.History &&
                    (string?)r.Update["sessionUpdate"] == "state_update").Update;
                if ((string?)latest?["state"] is not ("idle" or "unknown")) return false;
                var rows = client.RoutedRows.ToArray();
                var current = rows.LastOrDefault(r => r.SessionId == child && (string?)r.Update["sessionUpdate"] == "state_update");
                var mirror = rows.LastOrDefault(r => r.SessionId == root &&
                    (string?)r.Update["sessionUpdate"] == "subagent_update" && (string?)r.Update["sessionId"] == child &&
                    r.Update.ContainsKey("state"));
                return JsonNode.DeepEquals(current.Update, latest) &&
                    JsonNode.DeepEquals(mirror.Update?["state"]?["state"], latest["state"]);
            }
            await LinkHarness.Until(() => Synced(a) && Synced(b), "current child states on both clients").WaitAsync(ct);
            await Open(late);
            await ActiveReaders(service, name, root, 3, ct);
            await LinkHarness.Until(() => Synced(late), "current child state on join").WaitAsync(ct);
            Assert.IsNull(service.Store.Get(child));
            foreach (var id in new[] { root, child })
                Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(id))));
            Assert.AreEqual(1, calls.Count(m => m == "session/resume"));
            Assert.AreEqual(pass == 1 ? 1 : 0, calls.Count(m => m == "session/prompt"));
            Assert.IsTrue(calls.All(m => m is "initialize" or "session/resume" or "session/prompt"));
        }
        finally
        {
            Console.WriteLine($"pass={pass} calls={string.Join(",", calls)} source={source.Count} " +
                $"first={a.RoutedRows.Count} second={b.RoutedRows.Count} joined={late.RoutedRows.Count}");
            manifest[$"calls{pass}"] = new JsonArray(calls.Select(m => (JsonNode)m).ToArray());
            SaveManifest();
            void Save(string key, IEnumerable<JsonObject> rows) =>
                File.WriteAllLines(Path.Combine(evidence, $"{key}-{pass}.jsonl"), rows.Select(row => row.ToJsonString()));
            Save("native", source.Select(r => new JsonObject
            {
                ["sessionId"] = r.SessionId, ["owner"] = r.OwnerSessionId, ["history"] = r.History,
                ["update"] = r.Update.DeepClone(),
            }));
            foreach (var (key, client) in new[] { ("first", a), ("second", b), ("joined", late) })
                Save(key, client.RoutedRows.Select(r => new JsonObject
                {
                    ["sessionId"] = r.SessionId, ["update"] = r.Update.DeepClone(),
                }));
        }
    }
}
