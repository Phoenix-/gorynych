using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Reopen only an existing, completed test session with a recorded
    // parent and child. No prompt, Steer, key lookup or session creation.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY", "GORYNYCH_RECORDED_CLAUDE_TREE")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY", "GORYNYCH_RECORDED_CODEX_TREE")]
    public async Task NativeFollowTreeLiveReadOnly(string name, string variable, string history)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_TREE_READ") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry ||
            Environment.GetEnvironmentVariable(history) is not { Length: > 0 } fixture)
        {
            Assert.Inconclusive($"Requires a stopped test session in {history}, {variable} and explicit live tree reads.");
            return;
        }

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture, "manifest.json")))!;
        var root = (string)manifest["root"]!;
        var cwd = (string)manifest["cwd"]!;
        Assert.AreEqual(name, (string?)manifest["agent"]);
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "gorynych-tests"));
        foreach (var path in new[] { cwd, fixture })
        {
            var absolute = Path.GetFullPath(path);
            Assert.AreEqual(testRoot, Path.GetDirectoryName(absolute));
            Assert.IsTrue(Guid.TryParseExact(Path.GetFileName(absolute), "N", out _));
            Assert.IsTrue(Directory.Exists(absolute));
        }
        var original = File.ReadLines(Path.Combine(fixture, "source-1.jsonl")).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.AreEqual(root, (string?)original[0]["sessionId"]);
        var child = original.Select(row => (string)row["sessionId"]!).Where(id => id != root).Distinct().Single();
        var input = (string)original.First(row => (string?)row["update"]?["sessionUpdate"] == "user_message")["update"]!["messageId"]!;
        var dir = TestDirs.New();
        var ingress = new NativeIngress(4096, 8 << 20);
        var adapter = new LivePromptAdapter(name, entry, cwd, ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        await using (var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "follow-tree", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
            NativeHistoryRootForTests = root, FollowNativeHistoryForTests = true, ReplayNativeWorkForTests = true,
        }, [adapter]))
        {
            hosts.Service = service;
            service.Store.Update(root, name, r => { r.Draft = false; r.Cwd = cwd; }, durable: true);
            await using var a = await ConnectAsync(service, 2, ct, agent: name);
            await using var b = await ConnectAsync(service, 2, ct, agent: name);
            Task Open(V2Wire wire) => wire.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            await Task.WhenAll(Open(a), Open(b)).WaitAsync(ct);
            static string? Type(JsonObject obj) => (string?)obj["sessionUpdate"];
            bool Synced(V2Wire reader) => reader.RoutedRows.Any(r => r.SessionId == child && Type(r.Update) == "state_update") &&
                reader.RoutedRows.Any(r => r.SessionId == root && Type(r.Update) == "subagent_update" && r.Update["state"] is not null);
            // The final child state can be on the live side of the response.
            await LinkHarness.Until(() => Synced(a) && Synced(b), "current child states on both clients").WaitAsync(ct);
            var source = adapter.Native.ToArray();
            Assert.IsTrue(source.All(r => r.SessionId == root && r.OwnerSessionId is null ||
                r.SessionId == child && r.OwnerSessionId == root));
            Assert.IsTrue(source.Any(r => Type(r.Update) == "user_message" && (string?)r.Update["messageId"] == input));
            foreach (var session in new[] { root, child })
            {
                var historyRows = source.Where(r => r.SessionId == session && r.History &&
                    Type(r.Update) is not ("usage_update" or "cursor_update")).Select(r =>
                    {
                        var expected = r.Update.DeepClone().AsObject();
                        if (Type(expected) is "subagent_update" or "terminal_update" or "tool_call_update") expected.Remove("capabilities");
                        if (Type(expected) == "subagent_update") expected.Remove("state");
                        return expected;
                    }).ToArray();
                var current = source.Last(r => r.SessionId == session && Type(r.Update) == "state_update").Update;
                Assert.IsTrue(historyRows.Any(r => Type(r) == "session_message"));
                foreach (var client in new[] { a, b })
                {
                    Assert.IsTrue(client.RoutedRows.All(r => r.SessionId == root || r.SessionId == child));
                    var local = client.RoutedRows.Where(r => r.SessionId == session).Select(r => r.Update).ToArray();
                    Assert.AreEqual(1, local.Count(row => Type(row) == "replay_complete"));
                    Assert.AreEqual(historyRows.Length, Array.FindIndex(local, row => Type(row) == "replay_complete"));
                    for (int i = 0; i < historyRows.Length; ++i)
                        Assert.IsTrue(JsonNode.DeepEquals(historyRows[i], local[i]), $"Different history patch at {i}.");
                    Assert.IsTrue(JsonNode.DeepEquals(current, local.Last(row => Type(row) == "state_update")));
                }
                Console.WriteLine($"native tree {name} root={session == root} history={historyRows.Length} current={current["state"]}");
            }
            Assert.IsNull(service.Store.Get(child));
            Assert.IsEmpty(adapter.Replies);
            Assert.HasCount(1, adapter.Calls.Where(method => method == "session/resume"));
            Assert.IsTrue(adapter.Calls.All(method => method is "initialize" or "session/resume"));
        }
        var folder = Path.Combine(dir, "journal");
        Assert.IsFalse(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
        Assert.IsFalse(adapter.Calls.Any(method => method is not ("initialize" or "session/resume" or "session/close")));
    }
}
