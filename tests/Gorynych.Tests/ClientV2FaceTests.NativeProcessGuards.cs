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
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("_session/steering"));
        CollectionAssert.AreEqual(old, File.ReadAllBytes(journal));
        CollectionAssert.AreEqual(accepted, File.ReadAllBytes(sidecar));

        async Task Rejected(ProcessReader client)
        {
            foreach (var k in new[] { key, "new-key" })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    client.Rpc.SendRequestAsync("session/prompt", Keyed(root, k, "wrong"), ct));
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
            """{"sessionUpdate":"user_message","messageId":"incomplete","content":[{"type":"text","text":"partial"}]}""",
        ]);
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        await using (var ordinary = await lab.ClientAsync("continue", true, ct))
        {
            await lab.ListAsync(ordinary, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.Resume(root, ct));
            Assert.IsEmpty(ordinary.Rows);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("wrong", root), ct));
        }
        await lab.StopAsync(false);
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        lab.CheckDisk("partial", "wrong");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessInFlightPromptIsNotResent(string name, bool acknowledged)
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
            var prompt = bridge.Rpc.SendRequestAsync("session/prompt", Prompt("in flight", root), ct);
            string? id = null;
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")), "adapter pause", 20000).WaitAsync(ct);
                if (acknowledged) id = (string?)(await prompt)?["messageId"];
                else Assert.IsFalse(prompt.IsCompleted);
                await lab.StopAsync(restart: true);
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
        lab.CheckDisk("in flight", "reply-");
    }
}
