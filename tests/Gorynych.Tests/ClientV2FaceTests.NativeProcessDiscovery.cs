using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string ReadMany = "read-many";
    const string PageTwo = "after/B?+%2F=";

    [TestMethod]
    public void NativeProcessDiscoveryUsesOnlyExplicitReadOnlyRoots()
    {
        string[] options = ["--pipe", "gyn207-" + Guid.NewGuid().ToString("N"), "--data", TestDirs.New(),
            "--agents", "codex-acp", "--hosts", "on", "--upstream-acp-v2", "codex-acp", "--no-peers"];
        static NativeProcessExperiment Read(string[] args)
        {
            var line = CommandLine.Parse(args);
            return NativeProcessExperiment.Read(line, ServiceSettings.FromCommandLine(line))!;
        }

        string[] command = ["--native-test-mode", ReadMany,
            "--native-test-root", "first,opaque", "--native-test-root", "first"];
        string[] launch = ["acp", "--agent", "codex-acp", .. options, .. command];
        var experiment = Read(launch);
        List<string> args = [];
        experiment.ForwardToService(args);
        CollectionAssert.AreEqual(command, args);
        Assert.IsTrue(Read(["serve", .. options, .. args]) is { Continue: false, Keys: false });
        var settings = ServiceSettings.FromCommandLine(CommandLine.Parse(launch));
        Assert.IsFalse(settings.PersistentServiceArguments().Any(a => a.Contains("native-test") || a.Contains("first")));
        foreach (var mode in new[] { "new", "new-keys", "read", "continue" })
            Assert.ThrowsExactly<UsageException>(() => Read([.. options, "--native-test-mode", mode, .. command[2..]]));
        foreach (string[] invalid in new string[][]
        {
            [.. command[..2]], [.. command[..4]], [.. command, "--native-test-root", "first"],
            [.. command, "--native-test-root", "   "],
            [.. command, "--native-test-root"], [.. command[..2], "--native-test-root", .. command[2..]],
            [.. command, .. Enumerable.Range(1, 7).SelectMany(i => new[] { "--native-test-root", i.ToString() })],
        })
            Assert.ThrowsExactly<UsageException>(() => Read([.. options, .. invalid]));
        Assert.ThrowsExactly<UsageException>(() => Read([.. options[..^1], .. command]));
    }

    sealed class DiscoveryCase(string? home = null)
    {
        internal readonly string Home = home ?? TestDirs.New();
        internal string First { get; init; } = Guid.NewGuid().ToString();
        internal string Second { get; init; } = Guid.NewGuid().ToString();
        internal readonly string Outside = Guid.NewGuid().ToString();
        internal string Cwd => Path.Combine(Home, "workspace");

        internal ProcessLab Prepare(string name)
        {
            File.WriteAllText(Path.Combine(Home, "root.txt"), First);
            var lab = new ProcessLab(name, Home, First) { OtherRoots = [Second] };
            Pages();
            History();
            return lab;
        }

        internal void Pages(bool withoutFirst = false)
        {
            JsonObject Info(string id, string cwd) => new()
            {
                ["sessionId"] = id, ["cwd"] = cwd, ["title"] = "same native title",
                ["updatedAt"] = "2026-01-01T00:00:00Z",
                ["_meta"] = new JsonObject { ["gorynych/interactivity"] = "full", ["fixture/source"] = "kept" },
            };
            var first = new JsonArray(Info(Outside, Cwd));
            if (!withoutFirst) first.Add(Info(First, Cwd));
            File.WriteAllLines(Path.Combine(Home, "pages.jsonl"),
            [
                new JsonObject { ["sessions"] = first, ["nextCursor"] = "" }.ToJsonString(),
                new JsonObject { ["sessions"] = new JsonArray(Info(Outside, Cwd)), ["nextCursor"] = PageTwo }.ToJsonString(),
                new JsonObject { ["sessions"] = new JsonArray(Info(Second, Cwd)) }.ToJsonString(),
            ]);
        }

        internal void History(bool both = false, string? active = null)
        {
            using var file = File.CreateText(Path.Combine(Home, "histories.jsonl"));
            foreach (var id in new[] { First, Second })
            {
                void Add(JsonObject update) => file.WriteLine(new JsonObject
                {
                    ["sessionId"] = id, ["update"] = update,
                }.ToJsonString());
                Add(FollowRow("""{"sessionUpdate":"user_message","messageId":"same","content":[{"type":"text","text":"shared question"}]}"""));
                Add(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message", ["messageId"] = "answer",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Answer(id) }),
                });
                bool background = both || id == active;
                if (background)
                    Add(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell","output":{"data":"c3RhcnQK"}}"""));
                Add(FollowRow("""{"sessionUpdate":"replay_complete"}"""));
                Add(FollowRow(background
                    ? """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"shell"}]}"""
                    : """{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
            }
        }

        internal string Answer(string id) => id == First ? "first sample answer" : "second sample answer";
    }

    static async Task<JsonObject> DiscoveryList(ProcessReader client, string? cursor, CancellationToken ct, string? cwd = null)
    {
        var query = new JsonObject();
        if (cwd is not null) query["cwd"] = cwd;
        if (cursor is not null) query["cursor"] = cursor;
        return (await client.Rpc.SendRequestAsync("session/list", query, ct))!.AsObject();
    }

    static void CheckDiscoveryPage(JsonObject page, string? root, string? next)
    {
        Assert.AreEqual(next, (string?)page["nextCursor"]);
        var entries = page["sessions"]!.AsArray();
        if (root is null) { Assert.IsEmpty(entries); return; }
        var item = entries.Single()!;
        Assert.AreEqual(root, (string?)item["sessionId"]);
        Assert.AreEqual("same native title", (string?)item["title"]);
        Assert.AreEqual("2026-01-01T00:00:00Z", (string?)item["updatedAt"]);
        Assert.AreEqual("read-only", (string?)item["_meta"]?["gorynych/interactivity"]);
        Assert.AreEqual("kept", (string?)item["_meta"]?["fixture/source"]);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessDiscoveryPassesTheAdapterPageAndItsExactCursor(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, bridge, ct))
        {
            var cwd = Path.TrimEndingDirectorySeparator(lab.Workspace) + Path.DirectorySeparatorChar;
            var invalid = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(reader, null, ct, "relative"));
            Assert.AreEqual(JsonRpcException.InvalidParams, invalid.Code);
            CheckDiscoveryPage(await DiscoveryList(reader, null, ct, cwd), sample.First, "");
            CheckDiscoveryPage(await DiscoveryList(reader, "", ct, cwd), null, PageTwo);
            CheckDiscoveryPage(await DiscoveryList(reader, PageTwo, ct, cwd), sample.Second, null);
            var listed = lab.Calls("session/list");
            CollectionAssert.AreEqual(new string?[] { null, "", PageTwo },
                listed.Select(c => (string?)c["params"]?["cursor"]).ToArray());
            Assert.IsTrue(listed.All(c => (string?)c["params"]?["cwd"] == cwd));
            await lab.CheckHostAsync(reader, 1, ct);
            CheckDiscoveryPage(await DiscoveryList(reader, null, ct, Path.Combine(lab.Workspace, "elsewhere")), null, "");
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(reader, "bad", ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            File.WriteAllText(Path.Combine(sample.Home, "fail-page"), PageTwo);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(reader, PageTwo, ct));
            File.Delete(Path.Combine(sample.Home, "fail-page"));
            sample.Pages(withoutFirst: true);
            CheckDiscoveryPage(await DiscoveryList(reader, null, ct), null, "");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.First, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/new",
                new JsonObject { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct));
            Assert.IsEmpty(reader.Rows);
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        foreach (string method in new[] { "session/resume", "session/new", "session/prompt", "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
    }

    static void CheckDiscoveryReader(ProcessReader reader, DiscoveryCase sample, string root, int times = 1, int? markers = null,
        string? child = null)
    {
        Assert.IsTrue(reader.Routed.All(r => r.Address == sample.First || r.Address == sample.Second || r.Address == child));
        var rows = reader.Routed.Where(r => r.Address == root).Select(r => r.Update).ToArray();
        Assert.AreEqual(markers ?? times, rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"), root);
        Assert.AreEqual("idle", (string?)rows.Last(r => r["state"] is not null)["state"]);
        var messages = rows.Where(r => r["messageId"] is not null).ToArray();
        Assert.HasCount(2 * times, messages, root);
        foreach (var pair in messages.Chunk(2))
        {
            Assert.AreEqual("user_message", (string?)pair[0]["sessionUpdate"]);
            Assert.AreEqual("same", (string?)pair[0]["messageId"]);
            Assert.AreEqual("shared question", (string?)pair[0]["content"]?[0]?["text"]);
            Assert.AreEqual("agent_message", (string?)pair[1]["sessionUpdate"]);
            Assert.AreEqual("answer", (string?)pair[1]["messageId"]);
            Assert.AreEqual(sample.Answer(root), (string?)pair[1]["content"]?[0]?["text"]);
        }
    }

    static async Task DiscoveryClose(ProcessReader client, string root, CancellationToken ct) =>
        await client.Rpc.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = root }, ct);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessDiscoveryClosesTheEarlierTabOnTheSameConnection(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, bridge, ct))
        {
            await reader.Resume(sample.Second, ct); // cold, no client list
            CollectionAssert.AreEqual(new string?[] { null, "", PageTwo },
                lab.Calls("session/list").Select(c => (string?)c["params"]?["cursor"]).ToArray());
            await reader.Resume(sample.First, ct);
            await lab.CheckHostAsync(reader, 1, ct);
            foreach (var root in new[] { sample.First, sample.Second })
            {
                CheckDiscoveryReader(reader, sample, root);
                var request = Prompt("viewer cannot write", root);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/prompt", request, ct));
                request = Prompt("viewer cannot write", root);
                request["idempotencyKey"] = "viewer cannot reserve";
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/prompt", request, ct));
                await reader.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            }
            await DiscoveryClose(reader, sample.Second, ct);
            Assert.AreEqual(sample.Second, (string?)lab.Calls("session/close").SingleOrDefault()?["params"]?["sessionId"]);
            await reader.Resume(sample.Second, ct);
            CheckDiscoveryReader(reader, sample, sample.Second, times: 2);
            CheckDiscoveryReader(reader, sample, sample.First);
            await DiscoveryClose(reader, sample.First, ct);
            await DiscoveryClose(reader, sample.Second, ct);
            Assert.IsEmpty(reader.ListChanges, "Opening and closing an existing dialog did not change the native list.");
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        CollectionAssert.AreEqual(new[] { sample.Second, sample.First, sample.Second },
            lab.Calls("session/close").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessDiscoveryOverlappingOpensHaveIndependentPages(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        File.WriteAllText(Path.Combine(sample.Home, "overlap"), "two");
        await lab.StartAsync(ReadMany, ct);
        await using (var first = await lab.ClientAsync(ReadMany, false, ct))
        await using (var second = await lab.ClientAsync(ReadMany, true, ct))
        {
            await Task.WhenAll(first.Resume(sample.First, ct), first.Resume(sample.Second, ct),
                second.Resume(sample.Second, ct), second.Resume(sample.First, ct));
            foreach (var reader in new[] { first, second })
            {
                CheckDiscoveryReader(reader, sample, sample.First);
                CheckDiscoveryReader(reader, sample, sample.Second);
            }
            await lab.CheckHostAsync(first, 1, ct);
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        CollectionAssert.AreEqual(new string?[] { null, "", PageTwo },
            lab.Calls("session/list").Select(c => (string?)c["params"]?["cursor"]).ToArray());
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/resume").Select(c => (int)c["pid"]!).Distinct().ToArray());
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessDiscoveryRestoresTheTwoTabsOnOneBridge(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        string[] roots = [sample.First, sample.Second];
        Console.WriteLine($"{name} crash={crash} evidence={sample.Home}");
        var service = await lab.StartAsync(ReadMany, ct);
        await using (var ordinary = await lab.ClientAsync(ReadMany, true, ct))
        {
            await Task.WhenAll(roots.Select(root => ordinary.Resume(root, ct)));
            await lab.CheckHostAsync(ordinary, 1, ct);
            foreach (var root in roots) CheckDiscoveryReader(ordinary, sample, root);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => roots.All(root => ordinary.Routed.Count(r => r.Address == root &&
                (string?)r.Update["sessionUpdate"] == "state_update") >= 2), "both tabs back on one bridge", 25000).WaitAsync(ct);
            var status = await ordinary.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreNotEqual(service, (int)status!["processId"]!);
            await lab.CheckHostAsync(ordinary, 1, ct);
            foreach (var root in roots) CheckDiscoveryReader(ordinary, sample, root, times: 2, markers: 1);
            // Join in reverse order after the automatic reopens. Neither
            // reader may induce a third replay at the native adapter.
            await using (var watcher = await lab.ClientAsync(ReadMany, false, ct))
            {
                foreach (var root in roots.Reverse())
                {
                    await watcher.Resume(root, ct);
                    CheckDiscoveryReader(watcher, sample, root);
                }
                foreach (var root in roots) await DiscoveryClose(watcher, root, ct);
                Assert.IsEmpty(lab.Calls("session/close"));
            }
            foreach (var root in roots) await DiscoveryClose(ordinary, root, ct);
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        var opens = lab.Calls("session/resume");
        Assert.HasCount(4, opens);
        foreach (var root in roots) Assert.AreEqual(2, opens.Count(c => (string?)c["params"]?["sessionId"] == root));
        Assert.HasCount(1, opens.Select(c => (int)c["pid"]!).Distinct().ToArray());
        Assert.HasCount(2, lab.Calls("session/close"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessDiscoveryLatePageFailureOnlyBlocksTheUnprovenTab()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare("codex-acp");
        var fail = Path.Combine(sample.Home, "fail-page");
        File.WriteAllText(fail, PageTwo);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, false, ct))
        {
            await reader.Resume(sample.First, ct);
            CheckDiscoveryReader(reader, sample, sample.First);
            Assert.HasCount(3, lab.Calls("session/list"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.Second, ct));
            Assert.IsFalse(reader.Routed.Any(r => r.Address == sample.Second));
            Assert.HasCount(1, lab.Calls("session/resume"));
            File.Delete(fail);
            await reader.Resume(sample.Second, ct);
            CheckDiscoveryReader(reader, sample, sample.Second);
            CheckDiscoveryReader(reader, sample, sample.First);
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("error")]
    [DataRow("cycle")]
    [DataRow("missing")]
    [DataRow("child")]
    public async Task NativeProcessDiscoveryCannotPromoteAnUnprovenRoot(string reason)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare("codex-acp");
        var pages = Path.Combine(sample.Home, "pages.jsonl");
        var rows = File.ReadAllLines(pages);
        if (reason == "error") File.WriteAllText(Path.Combine(sample.Home, "fail-page"), PageTwo);
        else if (reason == "cycle") rows[^1] = """{"sessions":[],"nextCursor":""}""";
        else if (reason == "missing") rows[^1] = """{"sessions":[]}""";
        else
        {
            var last = JsonNode.Parse(rows[^1])!;
            last["sessions"]![0]!["_meta"]![GorynychProtocol.MetaParentSessionId] = sample.First;
            rows[^1] = last.ToJsonString();
        }
        File.WriteAllLines(pages, rows);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, false, ct))
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.Second, ct));
            Assert.IsEmpty(reader.Rows);
            Assert.HasCount(3, lab.Calls("session/list"));
            Assert.IsEmpty(lab.Calls("session/resume"));
            await reader.Resume(sample.First, ct);
            CheckDiscoveryReader(reader, sample, sample.First);
            sample.Pages();
            if (reason == "error") File.Delete(Path.Combine(sample.Home, "fail-page"));
            await lab.CheckHostAsync(reader, 1, ct);
            await reader.Resume(sample.Second, ct);
            CheckDiscoveryReader(reader, sample, sample.Second);
            CheckDiscoveryReader(reader, sample, sample.First);
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", true, true)]
    public async Task NativeProcessDiscoveryCannotPromoteAChildToASelectedRoot(string name, bool collision, bool alreadyOpen)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        string child = collision ? sample.Second : sample.Outside;
        string Frame(string address, JsonObject update) => new JsonObject
        {
            ["root"] = sample.First, ["sessionId"] = address, ["update"] = update,
        }.ToJsonString();
        string End(string address) => Frame(address, new JsonObject { ["sessionUpdate"] = "replay_complete" });
        var history = Path.Combine(sample.Home, "histories.jsonl");
        File.WriteAllLines(history, new[]
        {
            Frame(sample.First, new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child }),
            Frame(child, FollowRow("""{"sessionUpdate":"agent_message","messageId":"answer","content":[{"type":"text","text":"child answer"}]}""")),
            End(child), End(sample.First),
            Frame(sample.First, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")),
        }.Concat(File.ReadAllLines(history).Where(line => (string?)JsonNode.Parse(line)!["sessionId"] == sample.Second)));
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, false, ct))
        {
            if (alreadyOpen)
            {
                await using var neighbor = await lab.ClientAsync(ReadMany, false, ct);
                await neighbor.Resume(sample.Second, ct);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.First, ct));
                Assert.IsEmpty(reader.Routed);
                CheckDiscoveryReader(neighbor, sample, sample.Second);
                Assert.HasCount(2, lab.Calls("session/resume"));
            }
            else if (collision)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.First, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(sample.Second, ct));
                Assert.IsEmpty(reader.Routed);
                Assert.HasCount(1, lab.Calls("session/resume"));
            }
            else
            {
                await reader.Resume(sample.First, ct);
                await reader.Resume(sample.Second, ct);
                Assert.AreEqual(1, reader.Routed.Count(r => r.Address == child && (string?)r.Update["messageId"] == "answer"));
                CheckDiscoveryReader(reader, sample, sample.Second, child: child);
            }
            // StopAsync can wait for the host's log writer only after
            // this fixture has captured the actual slot from status.
            await lab.CheckHostAsync(reader, 1, ct);
        }
        await lab.StopAsync(false);
        lab.CheckDisk("child answer", sample.Answer(sample.Second));
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessDiscoveryIdleTabBesideBusyTab(string name, bool listed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        sample.History(active: sample.First);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, true, ct))
        {
            int States(string id) => reader.Routed.Count(r => r.Address == id &&
                (string?)r.Update["state"] == "idle" && r.Update["background"] is JsonArray);
            var barrier = Path.Combine(sample.Home, "no-list");
            if (listed)
            {
                CheckDiscoveryPage(await DiscoveryList(reader, null, ct), sample.First, "");
                CheckDiscoveryPage(await DiscoveryList(reader, "", ct), null, PageTwo);
                CheckDiscoveryPage(await DiscoveryList(reader, PageTwo, ct), sample.Second, null);
                File.WriteAllText(barrier, "");
            }
            else await reader.Resume(sample.Second, ct);
            await reader.Resume(sample.First, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, sample.First, ct));
            if (listed) await reader.Resume(sample.Second, ct);
            else File.WriteAllText(barrier, "");
            await lab.CheckHostAsync(reader, 1, ct);
            const int count = 3;
            Assert.HasCount(count, lab.Calls("session/list"));
            await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => States(sample.First) == 2 && States(sample.Second) == 2,
                "busy and idle tabs on one returning host", 18000).WaitAsync(ct);
            await lab.CheckHostAsync(reader, 1, ct);
            Assert.HasCount(count, lab.Calls("session/list"));
            foreach (var root in new[] { sample.First, sample.Second })
                CheckDiscoveryReader(reader, sample, root, times: 2, markers: 1);
            await DiscoveryClose(reader, sample.Second, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, sample.First, ct));
            File.WriteAllText(Path.Combine(sample.Home, "release-first"), "");
            await LinkHarness.Until(() => States(sample.First) == 3, "former busy session idle", 10000).WaitAsync(ct);
            await DiscoveryClose(reader, sample.First, ct);
            File.Delete(barrier);
            CheckDiscoveryPage(await DiscoveryList(reader, null, ct), sample.First, "");
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second));
        var opens = lab.Calls("session/resume");
        Assert.AreEqual(1, opens.Count(c => (string?)c["params"]?["sessionId"] == sample.First));
        Assert.AreEqual(2, opens.Count(c => (string?)c["params"]?["sessionId"] == sample.Second));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public Task NativeProcessDiscoveryRestoresEachBackgroundWithoutOpeningAgain(string name, bool crash) =>
        CheckBackgroundPair(name, crash, staggered: false);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public Task NativeProcessDiscoveryRestoresEachBackgroundWithoutOpeningAgainStaggered(string name, bool crash) =>
        CheckBackgroundPair(name, crash, staggered: true);

    static async Task CheckBackgroundPair(string name, bool crash, bool staggered)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        string[] roots = [sample.First, sample.Second];
        Console.WriteLine($"{name} crash={crash} evidence={sample.Home}");
        sample.History(both: true);
        await lab.StartAsync(ReadMany, ct);
        await using (var reader = await lab.ClientAsync(ReadMany, true, ct))
        {
            int Held(string root) => reader.Routed.Count(r => r.Address == root &&
                (string?)r.Update["state"] == "idle" && r.Update["background"] is JsonArray { Count: 1 });
            int Empty(string root) => reader.Routed.Count(r => r.Address == root &&
                (string?)r.Update["state"] == "idle" && r.Update["background"] is JsonArray { Count: 0 });

            if (staggered)
            {
                // Force the first root to occupy the upstream before the
                // next open. An additional list is already unsafe here.
                await reader.Resume(sample.First, ct);
                Assert.AreEqual(1, Held(sample.First));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, sample.First, ct));
                File.WriteAllText(Path.Combine(sample.Home, "no-list"), "");
                await reader.Resume(sample.Second, ct);
            }
            else await Task.WhenAll(roots.Select(root => reader.Resume(root, ct)));
            await lab.CheckHostAsync(reader, 1, ct);
            foreach (var root in roots)
            {
                Assert.AreEqual(1, Held(root));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, root, ct));
            }
            var initialLists = lab.Calls("session/list").Length;
            Assert.AreEqual(3, initialLists);
            File.WriteAllText(Path.Combine(sample.Home, "no-list"), "");
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => roots.All(root => Held(root) >= 2), "both background holds", 25000).WaitAsync(ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(reader, null, ct));
            Assert.HasCount(initialLists, lab.Calls("session/list"));
            await lab.CheckHostAsync(reader, 1, ct);
            Assert.HasCount(2, lab.Calls("session/resume"));
            foreach (var root in roots)
            {
                CheckDiscoveryReader(reader, sample, root, times: 2, markers: 1);
                Assert.AreEqual(0, Empty(root));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, root, ct));
            }
            Assert.IsEmpty(lab.Calls("session/close"));
            foreach (var root in roots)
            {
                if (root == sample.Second)
                {
                    Assert.AreEqual(0, Empty(root));
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryClose(reader, root, ct));
                }
                File.WriteAllText(Path.Combine(sample.Home, root == sample.First ? "release-first" : "release-second"), "");
                await LinkHarness.Until(() => Empty(root) == 1, "the selected terminal ended", 10000).WaitAsync(ct);
                Assert.AreEqual(1, reader.Routed.Count(r => r.Address == root && r.Update["exitStatus"] is not null));
                await DiscoveryClose(reader, root, ct);
            }
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second), "viewer cannot reserve");
        Assert.HasCount(2, lab.Calls("session/resume"));
        CollectionAssert.AreEqual(roots, lab.Calls("session/close").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }
}
