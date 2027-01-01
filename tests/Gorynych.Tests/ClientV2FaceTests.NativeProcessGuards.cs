using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativeProcessLaunchIsExplicitAndConfined()
    {
        var path = TestDirs.New();
        var pipe = "gyn207-" + Guid.NewGuid().ToString("N");
        string[] selected = ["--agents", "codex-acp", "--hosts", "on", "--upstream-acp-v2", "codex-acp", "--no-peers"];
        string[] isolated = ["--pipe", pipe, "--data", path, .. selected];
        string[] follow = ["--native-test-mode", "continue", "--native-test-root", "selected-root"];
        static NativeProcessExperiment? Read(params string[] args)
        {
            var line = CommandLine.Parse(args);
            return NativeProcessExperiment.Read(line, ServiceSettings.FromCommandLine(line));
        }
        Assert.IsNull(Read(isolated));
        Assert.IsTrue(Read(["serve", .. isolated, .. follow]) is { Root: "selected-root", Continue: true });
        Assert.IsTrue(Read([.. isolated, "--native-test-mode", "new"]) is { Root: null, Continue: false });
        foreach (string[] invalid in new string[][]
        {
            [.. selected, .. follow],
            ["--data", path, "--pipe", GorynychProtocol.DefaultPipeName, .. selected, .. follow],
            ["--pipe", pipe, .. selected, .. follow],
            [.. isolated, "--native-test-root", "r"],
            [.. isolated, "--native-test-mode", "continue"],
            [.. isolated, "--native-test-mode", "new", "--native-test-root", "r"],
            [.. isolated, "--native-test-mode", "new-keys", "--native-test-root", "r"],
            [.. isolated, "--native-test-mode", "unknown"],
            [.. isolated, .. follow, "--ahp", "on"],
            ["acp", "--agent", "claude-acp", .. isolated, .. follow],
            ["--pipe", pipe, "--data", path, "--agents", "codex-acp", "--hosts", "off", "--no-peers", .. follow],
            ["--pipe", pipe, "--data", path, "--agents", "codex-acp,claude-acp", "--no-peers", .. follow],
            ["--pipe", pipe, "--data", path, "--agents", "claude-acp", "--upstream-acp-v2", "codex-acp", "--no-peers", .. follow],
        })
            Assert.ThrowsExactly<UsageException>(() => Read(invalid));

        var plain = ServiceSettings.FromCommandLine(CommandLine.Parse([.. isolated, .. follow]));
        Assert.IsFalse(plain.PersistentServiceArguments().Any(a => a.Contains("native-test") || a == "selected-root"));
        Assert.IsFalse(ServiceSettings.Keys.Keys.Any(k => k.StartsWith("nativeTest", StringComparison.Ordinal)));
        var native = plain with { NativeIngressAdapterForTests = "codex-acp" };
        Assert.DoesNotContain("--native-test-ingress", plain.AdapterArguments("codex-acp"));
        Assert.DoesNotContain("--native-test-ingress", native.AdapterArguments("claude-acp"));
        Assert.Contains("--native-test-ingress", native.AdapterArguments("codex-acp"));
        var host = CommandLine.Parse(["host", "--adapter", "codex-acp", "--pipe", pipe, "--data", path,
            .. native.AdapterArguments("codex-acp")]);
        Assert.IsTrue(TestIsolation.Allows(host) && host.Flag("--native-test-ingress"));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["serve", .. isolated, "--native-test-ingress"]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["host", "--adapter", "claude-acp", .. follow]));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessInvalidSelectionLeavesTheDataDirectoryReusable()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        await using var lab = new ProcessLab("codex-acp", home, root);
        var invalid = lab.Command("serve", "new-keys");
        invalid.ArgumentList.Add("--native-test-root");
        invalid.ArgumentList.Add(root);
        using (var attempt = Process.Start(invalid)!)
        {
            var error = attempt.StandardError.ReadToEndAsync();
            try { await attempt.WaitForExitAsync(limit.Token); }
            finally { if (!attempt.HasExited) attempt.Kill(); }
            Assert.AreEqual(CommandLine.UsageExitCode, attempt.ExitCode);
            StringAssert.Contains(await error, "--native-test-root");
        }
        // Even a log file would make the next start refuse an unclaimed folder.
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(lab.Data));
        await lab.StartAsync("read", limit.Token);
        await using (var reader = await lab.ClientAsync("read", false, limit.Token))
            await lab.ListAsync(reader, limit.Token);
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        lab.CheckDisk("same question");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessBridgeReattachesWithoutOpeningTheCompatibilityJournal(string name, bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllLines(Path.Combine(home, "source.jsonl"), [
            """{"sessionUpdate":"user_message","messageId":"fresh-id","content":[{"type":"text","text":"native only"}]}""",
        ]);
        Console.WriteLine($"{name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        // The service has not seen this session. Install only the old local
        // files, independent of the adapter and the service catalog.
        var journal = Path.Combine(lab.Data, "journal", SessionJournal.FileNameFor(root));
        var sidecar = journal + ".prompt-receipts.json";
        var prior = new SessionJournal(journal, 5000, writeV2Records: versioned);
        const string key = "retained-key";
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var at = DateTimeOffset.UtcNow.AddMinutes(-2);
        var receipt = prior.ReservePromptReceipt(digest, at).MessageId;
        prior.UpdatePromptReceipt(digest, receipt, at, SessionJournal.PromptReceiptState.Handed);
        prior.Append(JsonNode.Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"local only"}}""")!);
        var old = File.ReadAllBytes(journal);
        var accepted = File.ReadAllBytes(sidecar);

        await using (var reader = await lab.ClientAsync("continue", true, ct))
        {
            await lab.ListAsync(reader, ct);
            await reader.Resume(root, ct);
            await lab.CheckHostAsync(reader, 1, ct);
            await Rejected(reader);
            await lab.StopAsync(restart: true);
            // The same stdio bridge starts the service again. The link replaces
            // message content by ID and suppresses its internal replay marker.
            await LinkHarness.Until(() => reader.Rows.Count(r => (string?)r["messageId"] == "fresh-id") == 2,
                "same bridge caught up", 45000).WaitAsync(ct);
            await using var other = await lab.ClientAsync("continue", false, ct);
            await other.Resume(root, ct);
            await lab.CheckHostAsync(other, 1, ct);
            await Rejected(reader);
            await Rejected(other);
            // The replacement service must not consult the compatibility
            // journal for a parallel v1 client, even while the root is live.
            await using (var pipe = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromSeconds(10), ct)
                ?? throw new IOException("No isolated service."))
            await using (var legacy = new ProcessReader(null, new JsonRpcConnection(pipe, pipe, "legacy process client")))
            {
                var response = await legacy.Rpc.SendRequestAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "compatibility-test", ["version"] = "1" },
                }, ct);
                Assert.AreEqual(1, (int?)response?["protocolVersion"]);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => legacy.Rpc.SendRequestAsync("session/list",
                    new JsonObject { ["cwd"] = lab.Workspace }, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => legacy.Rpc.SendRequestAsync("session/load",
                    new JsonObject { ["sessionId"] = root, ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => legacy.Rpc.SendRequestAsync("session/prompt", Prompt("wrong", root), ct));
                Assert.IsEmpty(legacy.Rows);
            }
            var prompt = Prompt("a real continuation", root);
            var reply = await reader.Rpc.SendRequestAsync("session/prompt", prompt, ct);
            await Task.WhenAll(reader.WaitForTurn(ct), other.WaitForTurn(ct));
            var rows = NativeMessages(reader.Rows);
            Assert.HasCount(3, rows);
            Assert.AreEqual(("user_message", "fresh-id", "native only"), rows[0]);
            Assert.AreEqual((string?)reply?["messageId"], rows[1].Id);
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            CollectionAssert.AreEqual(rows, NativeMessages(other.Rows));
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/list")); // The restarted process rediscovers the root once.
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/load"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodPromptReceipt));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        CollectionAssert.AreEqual(old, File.ReadAllBytes(journal));
        CollectionAssert.AreEqual(accepted, File.ReadAllBytes(sidecar));

        async Task Rejected(ProcessReader client)
        {
            foreach (var k in new[] { key, "new-key" })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    client.Rpc.SendRequestAsync("session/prompt", Keyed(root, k, "wrong"), ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
                GorynychProtocol.MethodPromptReceipt, new JsonObject { ["sessionId"] = root, ["idempotencyKey"] = key }, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
                GorynychProtocol.MethodSteering, Prompt("wrong", root), ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Resume("unselected", ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync("session/new",
                new JsonObject { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct));
            CollectionAssert.AreEqual(accepted, File.ReadAllBytes(sidecar));
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessIncompleteHistoryCannotGrantInput(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "omit-marker"), "");
        File.WriteAllLines(Path.Combine(home, "source.jsonl"), [
            """{"sessionUpdate":"user_message","messageId":"incomplete","content":[{"type":"text","text":"partial test history"}]}""",
        ]);
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        await using (var ordinary = await lab.ClientAsync("continue", true, ct))
        {
            await lab.ListAsync(ordinary, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.Resume(root, ct));
            Assert.IsEmpty(ordinary.Rows);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("unopened test input", root), ct));
        }
        await lab.StopAsync(false);
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        lab.CheckDisk("partial test history", "unopened test input");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("codex-acp", true, true)]
    [DataRow("claude-acp", false, true)]
    [DataRow("claude-acp", true, true)]
    public async Task NativeProcessInFlightPromptIsNotResent(string name, bool acknowledged, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, acknowledged ? "after-reply" : "before-reply"), "");
        var history = Path.Combine(home, "source.jsonl");
        File.WriteAllText(history, "");
        Console.WriteLine($"{name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        await using (var bridge = await lab.ClientAsync("continue", true, ct))
        {
            await lab.ListAsync(bridge, ct);
            await bridge.Resume(root, ct);
            await lab.CheckHostAsync(bridge, 1, ct);
            var prompt = bridge.Rpc.SendRequestAsync("session/prompt", Prompt("in flight test input", root), ct);
            string? id = null;
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")), "adapter pause", 20000).WaitAsync(ct);
                if (acknowledged) id = (string?)(await prompt)?["messageId"];
                else Assert.IsFalse(prompt.IsCompleted);
                if (crash) await lab.CrashServiceAsync();
                else await lab.StopAsync(restart: true);
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
            if (!acknowledged) await Assert.ThrowsExactlyAsync<JsonRpcException>(() => prompt);
            await LinkHarness.Until(() => NativeMessages(bridge.Rows).Length == 2, "reply after reattachment", 45000).WaitAsync(ct);
            await using var second = await lab.ClientAsync("continue", false, ct);
            await second.Resume(root, ct);
            await lab.CheckHostAsync(second, 1, ct);
            var source = NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
            Assert.HasCount(2, source);
            if (acknowledged) Assert.AreEqual(source[0].Id, id);
            CollectionAssert.AreEqual(source, NativeMessages(bridge.Rows));
            CollectionAssert.AreEqual(source, NativeMessages(second.Rows));
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(2, lab.Calls("session/resume"));
        lab.CheckDisk("in flight test input", "reply-");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessNewKeysRequireTheCreatedOpening(string name, bool keys)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        var history = Path.Combine(home, "source.jsonl");
        File.WriteAllText(history, "");
        const string text = "same short body", key = "test-key-one";
        Console.WriteLine($"{name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        var mode = keys ? "new-keys" : "new";
        await lab.StartAsync(mode, ct);
        await using (var creator = await lab.ClientAsync(mode, false, ct))
        {
            var result = await creator.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(root, (string?)result?["sessionId"]);
            await LinkHarness.Until(() => creator.Rows.Any(r => (string?)r["state"] == "idle"),
                "early state after creation", 15000).WaitAsync(ct);
            await lab.CheckHostAsync(creator, 1, ct);
            await using var bridge = await lab.ClientAsync(mode, true, ct);
            await bridge.Resume(root, ct);
            await Rejected(bridge);
            if (!keys) await Rejected(creator);
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/resume"));

            var first = await Send(keys ? key : null);
            await WaitForBoth(1);
            if (keys)
            {
                Assert.AreEqual(first, await Send(key));
                Assert.AreNotEqual(first, await Send("test-key-two"));
                await WaitForBoth(2);
            }
            var expected = NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
            Assert.HasCount(keys ? 4 : 2, expected);
            Assert.AreEqual(first, expected[0].Id);
            CollectionAssert.AreEqual(expected, NativeMessages(bridge.Rows));
            CollectionAssert.AreEqual(expected, NativeMessages(creator.Rows));

            async Task<string> Send(string? token)
            {
                var response = await creator.Rpc.SendRequestAsync("session/prompt",
                    token is null ? Prompt(text, root) : Keyed(root, token, text), ct);
                return (string)response!["messageId"]!;
            }
            Task WaitForBoth(int count) => LinkHarness.Until(() =>
                creator.Rows.Count(TurnEnd) == count && bridge.Rows.Count(TurnEnd) == count,
                $"terminal {count} on both links", 20000).WaitAsync(ct);
        }
        await lab.StopAsync(true);

        lab.CheckDisk(text, key, "test-key-two");
        // A fresh conductor with the creation switch cannot resume this
        // earlier creation or reserve a service receipt for the same key.
        await lab.StartAsync(mode, ct);
        await using (var later = await lab.ClientAsync(mode, false, ct))
        {
            // Let the surviving host attach and replay its compatibility buffer
            // before the client tries to acquire any session.
            await lab.CheckHostAsync(later, 1, ct);
            var status = await later.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.IsFalse(status!.ToJsonString().Contains(root, StringComparison.Ordinal));
            var list = await later.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
            Assert.AreEqual(0, list?["sessions"]?.AsArray().Count);
            Assert.IsEmpty(lab.Calls("session/list"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => later.Resume(root, ct));
            await Rejected(later);
        }
        await lab.StopAsync(true);
        lab.CheckDisk(text, key, "test-key-two");
        await lab.StartAsync("read", ct);
        await using (var later = await lab.ClientAsync("read", false, ct))
        {
            await later.Resume(root, ct);
            await lab.CheckHostAsync(later, 1, ct);
            await Rejected(later);
            CollectionAssert.AreEqual(NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject())),
                NativeMessages(later.Rows));
        }
        await lab.StopAsync(false);
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        var calls = lab.Calls("session/prompt");
        Assert.HasCount(keys ? 3 : 1, calls);
        Assert.IsTrue(calls.All(c => c["params"]!["_meta"] is null));
        if (keys)
            CollectionAssert.AreEqual(new[] { key, key, "test-key-two" },
                calls.Select(c => (string)c["params"]!["idempotencyKey"]!).ToArray());
        lab.CheckDisk(text, key, "test-key-two");

        Task Rejected(ProcessReader reader) => Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            reader.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessLostKeyReplyGrantsNoRetryAfterServiceCrash(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        var history = Path.Combine(home, "source.jsonl");
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "before-reply"), "");
        File.WriteAllText(history, "");
        const string key = "ambiguous-key-207", text = "keyed input before service crash";
        Console.WriteLine($"{name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("new-keys", ct);
        await using (var creator = await lab.ClientAsync("new-keys", false, ct))
        {
            var result = await creator.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(root, (string?)result?["sessionId"]);
            await LinkHarness.Until(() => creator.Rows.Any(r => (string?)r["state"] == "idle"),
                "early state after creation", 15000).WaitAsync(ct);
            await lab.CheckHostAsync(creator, 1, ct);
            var prompt = creator.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct);
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")), "adapter pause", 20000).WaitAsync(ct);
                Assert.IsFalse(prompt.IsCompleted);
                await lab.CrashServiceAsync();
                await Assert.ThrowsExactlyAsync<IOException>(() => prompt);
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
        }

        // A surviving adapter knows the key. Neither a new creator profile
        // nor a successful native replay transfers that right to the service.
        foreach (var mode in new[] { "new-keys", "continue" })
        {
            await lab.StartAsync(mode, ct);
            await using (var reader = await lab.ClientAsync(mode, false, ct))
            {
                await lab.CheckHostAsync(reader, 1, ct);
                if (mode == "new-keys") await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Resume(root, ct));
                else
                {
                    await reader.Resume(root, ct);
                    var rows = NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
                    Assert.HasCount(2, rows);
                    Assert.AreEqual(text, rows[0].Text);
                    CollectionAssert.AreEqual(rows, NativeMessages(reader.Rows));
                }
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    reader.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct));
            }
            await lab.StopAsync(restart: mode == "new-keys");
            lab.CheckDisk(text, key);
        }
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        var only = lab.Calls("session/prompt").Single();
        Assert.AreEqual(key, (string?)only["params"]!["idempotencyKey"]);
        Assert.IsNull(only["params"]!["_meta"]);
    }
}
