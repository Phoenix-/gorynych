using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Upstream;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Create the fixture outside the conductor, with no possible Gorynych
    // checkpoint, journal or prompt receipt. Only the test owns this root.
    static async Task<(string Root, string Input)> ExternalTurn(string name, string entry, string cwd,
        string text, string answer, CancellationToken ct)
    {
        await using var native = await new UpstreamAdapter(name, entry, cwd).StartAsync(ct);
        await using var rpc = new JsonRpcConnection(native.Input, native.Output, "external test client");
        var rows = new ConcurrentQueue<JsonObject>();
        rpc.NotificationHandler = (method, args) =>
        {
            if (method == "session/update" && args?["update"] is JsonObject row) rows.Enqueue(row);
            return Task.CompletedTask;
        };
        rpc.Start();
        var init = await rpc.SendRequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 2,
            ["info"] = new JsonObject { ["name"] = "external-test", ["version"] = "1" },
            ["capabilities"] = new JsonObject(),
        }, ct);
        Assert.AreEqual(2, (int?)init?["protocolVersion"]);
        var create = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
        if (name == "claude-acp") create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
        var opened = await rpc.SendRequestAsync("session/new", create, ct);
        var root = (string)opened!["sessionId"]!;
        var offset = rows.Count;
        var reply = await rpc.SendRequestAsync("session/prompt", Prompt(text, root), ct);
        var id = (string)reply!["messageId"]!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(id));
        await LinkHarness.Until(() => rpc.IsClosed || rows.Skip(offset).Any(TurnEnd), "external end", 90000).WaitAsync(ct);
        Assert.IsFalse(rpc.IsClosed);
        Assert.AreEqual("end_turn", (string?)rows.Skip(offset).First(TurnEnd)["stopReason"]);
        var messages = NativeMessages(rows);
        Assert.IsTrue(messages.Length == 2 && messages[0] == ("user_message", id, text) &&
            messages[1].Kind == "agent_message" && messages[1].Text == answer);
        return (root, id);
    }

    static bool TurnEnd(JsonObject row) => (string?)row["sessionUpdate"] == "state_update" &&
        (string?)row["state"] == "idle" && row["stopReason"] is not null;

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeContinuationExternalToolLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_CONTINUATION") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_NATIVE_CONTINUATION={name} and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = limit.Token;
        var evidence = TestDirs.New();
        var cwd = Path.Combine(evidence, "workspace");
        Directory.CreateDirectory(cwd);
        var seed = "seed" + Guid.NewGuid().ToString("N")[..8];
        var firstPrompt = $"Reply only with the word {seed}. Do not use any tools.";
        Console.WriteLine($"{name} evidence={evidence}");
        var (root, initial) = await ExternalTurn(name, entry, cwd, firstPrompt, seed, ct);
        File.WriteAllLines(Path.Combine(evidence, "root.txt"), [root, cwd, name]);
        var secret = "river" + Guid.NewGuid().ToString("N")[..12];
        await File.WriteAllTextAsync(Path.Combine(cwd, "answer.txt"), secret, ct);
        var read = name == "claude-acp" ? "Use the Read tool" : "Use the shell tool with Get-Content -LiteralPath .\\answer.txt";
        var prompt = read + " to read only answer.txt in the current folder. Reply with just the word in it. " +
            "Do not modify anything, use other tools or delegate.";
        string? inserted = null;
        for (int pass = 1; pass <= 2; pass++)
        {
            var dir = Path.Combine(evidence, $"service-{pass}");
            var ingress = new NativeIngress(4096, 8 << 20);
            var adapter = new LivePromptAdapter(name, entry, cwd, ingress);
            await using var service = ContinuationHost(dir, cwd, root, adapter, ingress);
            await using var a = await ConnectAsync(service, 2, ct, agent: name);
            await using var b = await ConnectAsync(service, 2, ct, agent: name);
            Task Resume(V2Wire client) => client.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            try
            {
                await Task.WhenAll(Resume(a), Resume(b));
                await ActiveReaders(service, name, root, 2, ct);
                if (pass == 1)
                {
                    Assert.IsTrue(NativeMessages(a.Rows).SequenceEqual(NativeMessages(b.Rows)));
                    var prior = NativeMessages(a.Rows);
                    Assert.IsTrue(prior.Length == 2 && prior[0] == ("user_message", initial, firstPrompt) &&
                        prior[1].Kind == "agent_message" && prior[1].Text == seed);
                    int left = a.Rows.Count, right = b.Rows.Count;
                    var reply = await b.Rpc.SendRequestAsync("session/prompt", Prompt(prompt, root), ct);
                    inserted = (string)reply!["messageId"]!;
                    Assert.IsFalse(string.IsNullOrWhiteSpace(inserted) || inserted == initial);
                    await LinkHarness.Until(() => a.Rpc.IsClosed || b.Rpc.IsClosed ||
                        a.Rows.Skip(left).Any(TurnEnd) && b.Rows.Skip(right).Any(TurnEnd), "tool turn", 120000).WaitAsync(ct);
                    Assert.IsFalse(a.Rpc.IsClosed || b.Rpc.IsClosed);
                    Assert.AreEqual("end_turn", (string?)a.Rows.Skip(left).First(TurnEnd)["stopReason"]);
                    Assert.AreEqual("end_turn", (string?)b.Rows.Skip(right).First(TurnEnd)["stopReason"]);
                    await LinkHarness.Until(() => adapter.Replies.Count == 1, "adapter receipt").WaitAsync(ct);
                    Assert.AreEqual(inserted, adapter.Replies.Single().NativeMessageId);
                    Assert.IsNull(adapter.Replies.Single().ServiceMessageId);
                }

                var source = adapter.Native.Where(item => item.SessionId == root).Select(item => item.Update).ToArray();
                var messages = NativeMessages(source);
                Assert.IsTrue(messages.Where(m => m.Kind == "user_message").Select(m => m.Id).SequenceEqual([initial, inserted!]));
                Assert.IsTrue(messages.Any(m => m.Kind == "user_message" && m.Text == prompt));
                Assert.IsTrue(messages.Last(m => m.Kind == "agent_message").Text == secret, "Expected the word read from the test file.");
                static bool Work(JsonObject u) => (string?)u["sessionUpdate"] is "tool_call_update" or
                    "tool_call_content_chunk" or "terminal_update" or "terminal_output_chunk";
                var work = source.Where(Work).Select(u =>
                {
                    var visible = u.DeepClone().AsObject();
                    visible.Remove("capabilities");
                    return visible;
                }).ToArray();
                Assert.IsTrue(work.Any(u => (string?)u["sessionUpdate"] == "tool_call_update" && (string?)u["status"] == "completed"));
                foreach (var reader in new[] { a, b })
                {
                    Assert.IsTrue(messages.SequenceEqual(NativeMessages(reader.Rows)));
                    Assert.AreEqual(1, reader.Rows.Count(u => (string?)u["sessionUpdate"] == "replay_complete"));
                    var actual = reader.Rows.Where(Work).ToArray();
                    Assert.HasCount(work.Length, actual);
                    for (int i = 0; i < work.Length; i++)
                        Assert.IsTrue(JsonNode.DeepEquals(work[i], actual[i]), $"Different tool or terminal at {i}.");
                }
                Assert.AreEqual(1, adapter.Calls.Count(m => m == "session/resume"));
                Assert.AreEqual(pass == 1 ? 1 : 0, adapter.Calls.Count(m => m == "session/prompt"));
                Assert.DoesNotContain("session/new", adapter.Calls);
                Assert.DoesNotContain("_session/steering", adapter.Calls);
                Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(root))));
                Console.WriteLine($"pass={pass} matched {messages.Length} messages, {work.Length} work rows and both user IDs on both readers.");
            }
            finally
            {
                Console.WriteLine($"pass={pass} calls={string.Join(",", adapter.Calls)} source=" +
                    string.Join(",", adapter.Native.Select(row => (string?)row.Update["sessionUpdate"])));
                Save("native", adapter.Native.Select(x => x.Update));
                Save("first", a.Rows);
                Save("second", b.Rows);
            }

            void Save(string client, IEnumerable<JsonObject> rows) =>
                File.WriteAllLines(Path.Combine(evidence, $"{client}-{pass}.jsonl"), rows.Select(row =>
                {
                    var copy = row.DeepClone().AsObject();
                    copy.Remove("_meta");
                    return copy.ToJsonString();
                }));
        }
        CheckExternalTool(evidence);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("GORYNYCH_RECORDED_CLAUDE_CONTINUATION")]
    [DataRow("GORYNYCH_RECORDED_CODEX_CONTINUATION")]
    public void NativeContinuationCheckRecordedTool(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires a completed external tool probe in " + variable);
            return;
        }
        CheckExternalTool(path);
    }

    // A cold resume can use different patches to describe a completed read.
    // Compare the actual outcome and identities across openings. Compare all
    // patches (including opaque fields) within each opening independently.
    static void CheckExternalTool(string path)
    {
        var secret = File.ReadAllText(Path.Combine(path, "workspace", "answer.txt"));
        JsonObject[] Read(string file) => File.ReadLines(Path.Combine(path, file))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        JsonObject[]? prior = null;
        for (int pass = 1; pass <= 2; pass++)
        {
            var source = Read($"native-{pass}.jsonl");
            var messages = NativeMessages(source);
            Assert.AreEqual(2, messages.Count(m => m.Kind == "user_message"));
            Assert.IsTrue(messages.Last(m => m.Kind == "agent_message").Text == secret);
            var expected = ReadTools(source);
            Assert.IsNotEmpty(expected);
            foreach (var reader in new[] { "first", "second" })
            {
                var client = Read($"{reader}-{pass}.jsonl");
                Assert.AreEqual(1, client.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                Assert.IsTrue(messages.SequenceEqual(NativeMessages(client)));
                var actual = ReadTools(client);
                Assert.HasCount(expected.Length, actual);
                for (int i = 0; i < expected.Length; i++)
                    Assert.IsTrue(JsonNode.DeepEquals(expected[i], actual[i]), $"Different reader tool at {i}.");
            }

            if (prior is not null)
            {
                Assert.IsTrue(NativeMessages(prior).SequenceEqual(messages));
                var before = ReduceRead(ReadTools(prior));
                var after = ReduceRead(expected);
                foreach (var field in new[] { "toolCallId", "status", "kind", "rawOutput", "content" })
                    Assert.IsTrue(JsonNode.DeepEquals(before[field], after[field]), $"Different retained read {field}.");
            }
            prior = source;
        }

        static JsonObject[] ReadTools(JsonObject[] rows) =>
            rows.Where(r => (string?)r["sessionUpdate"] == "tool_call_update").Select(r =>
            {
                var copy = r.DeepClone().AsObject();
                copy.Remove("capabilities");
                return copy;
            }).ToArray();

        JsonObject ReduceRead(JsonObject[] rows)
        {
            var tools = new Dictionary<string, JsonObject>();
            foreach (var row in rows)
            {
                var id = (string)row["toolCallId"]!;
                if (!tools.TryGetValue(id, out var result)) tools[id] = result = new();
                foreach (var (key, value) in row) result[key] = value?.DeepClone();
            }
            return tools.Values.Single(r => (string?)r["status"] == "completed" && (string?)r["kind"] == "read" &&
                r["content"]?.ToJsonString().Contains(secret, StringComparison.Ordinal) == true);
        }
    }
}
