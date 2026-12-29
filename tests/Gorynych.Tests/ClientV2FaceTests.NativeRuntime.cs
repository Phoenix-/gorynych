using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // The scripted adapter cannot service a second request while
    // waiting for an answer or held in the middle of background work.
    static async Task AssertBusyListAsync(ProcessLab lab, ProcessReader reader, CancellationToken ct)
    {
        var request = new JsonObject { ["cwd"] = lab.Workspace };
        var list = await reader.Rpc.SendRequestAsync("session/list", request, ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
        var item = list!["sessions"]!.AsArray().Single()!;
        Assert.AreEqual(lab.Root, (string?)item["sessionId"]);
        Assert.AreEqual(lab.Workspace, (string?)item["cwd"]);
        Assert.IsNull(item["_meta"]?[GorynychProtocol.MetaHost]);
        Assert.HasCount(1, lab.Calls("session/list"));
    }

    [TestMethod]
    public async Task NativeProcessRejectsDurableWorkBeforeChangingTheCatalog()
    {
        await using var lab = new NativeSessionLab(existing: "codex-acp", process: true);
        var runtime = lab.Service;
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = runtime.ReplyMailbox);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = runtime.ReportStorage);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = runtime.Outside);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = runtime.UiMetadata);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = runtime.Feed(Session).Journal);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            runtime.Store.Update(Session, lab.Name, r => r.Title = "should not stick", durable: true));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            runtime.Store.CommitSpawnAssignment(Session, "unknown-assignment"));
        Assert.ThrowsExactly<InvalidOperationException>(runtime.Store.FlushDurable);
        Assert.IsNull(runtime.Store.Get(Session)!.SpawnAssignment);
        Assert.AreNotEqual("should not stick", runtime.Store.Get(Session)!.Title);
        Assert.IsFalse(File.Exists(Path.Combine(lab.Dir, "gorynych.db")));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "gorynych.db")]
    [DataRow("claude-acp", "sessions.json")]
    [DataRow("codex-acp", "gorynych.db-wal")]
    [DataRow("claude-acp", "gorynych.db-shm")]
    [DataRow("claude-acp", "gorynych.db-journal")]
    public async Task NativeProcessDoesNotDelegateKeysFromALegacyCatalog(string name, string catalog)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        await using var lab = new ProcessLab(name, home, root);
        DataFolder.Claim(lab.Data);
        var legacy = Path.Combine(lab.Data, catalog);
        File.WriteAllText(legacy, "unreadable legacy catalog");
        await lab.StartAsync("new-keys", ct);
        await using (var creator = await lab.ClientAsync("new-keys", false, ct))
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => creator.Rpc.SendRequestAsync("session/new",
                new JsonObject { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => creator.Rpc.SendRequestAsync("session/prompt",
                Keyed(root, "legacy", "never send"), ct));
        }
        await lab.StopAsync(false);
        Assert.AreEqual("unreadable legacy catalog", File.ReadAllText(legacy));
        Assert.IsFalse(File.Exists(Path.Combine(home, "calls.jsonl")));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessNoPeersAloneStillRequiresServiceStorage()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var home = TestDirs.New();
        await using var lab = new ProcessLab("codex-acp", home, Guid.NewGuid().ToString());
        DataFolder.Claim(lab.Data);
        var db = Path.Combine(lab.Data, "gorynych.db");
        File.WriteAllText(db, "invalid SQLite database for the isolated startup test");
        var command = lab.Command("serve", "new");
        Assert.IsTrue(command.ArgumentList.Remove("--native-test-mode") && command.ArgumentList.Remove("new"));
        Assert.Contains("--no-peers", command.ArgumentList);
        using var attempt = Process.Start(command)!;
        var error = attempt.StandardError.ReadToEndAsync();
        try { await attempt.WaitForExitAsync(limit.Token); }
        finally { if (!attempt.HasExited) attempt.Kill(); }
        Assert.AreEqual(2, attempt.ExitCode, await error);
        StringAssert.Contains(await error, "SQLite");
        Assert.IsFalse(File.Exists(Path.Combine(lab.Data, "sessions.clean")));
        Assert.IsFalse(File.Exists(Path.Combine(home, "calls.jsonl")));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", ".prompt-receipts.json")]
    [DataRow("claude-acp", ".trimmed")]
    [DataRow("codex-acp", "")]
    public async Task NativeProcessRejectedCreationDoesNotSelectAnOldConversation(string name, string suffix)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        await using var lab = new ProcessLab(name, home, root);
        DataFolder.Claim(lab.Data);
        var folder = Directory.CreateDirectory(Path.Combine(lab.Data, "journal"));
        var evidence = Path.Combine(folder.FullName, SessionJournal.FileNameFor(root) + suffix);
        File.WriteAllText(evidence, "legacy input");
        await lab.StartAsync("new-keys", ct);
        await using (var creator = await lab.ClientAsync("new-keys", false, ct))
        await using (var stranger = await lab.ClientAsync("new-keys", false, ct))
        {
            var empty = await stranger.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
            Assert.AreEqual(0, empty?["sessions"]?.AsArray().Count);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => creator.Rpc.SendRequestAsync("session/new",
                new JsonObject { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct));
            var list = await stranger.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
            Assert.AreEqual(0, list?["sessions"]?.AsArray().Count, "A rejected creation cannot select a session for discovery.");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => stranger.Resume(root, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => stranger.Rpc.SendRequestAsync("session/prompt",
                Keyed(root, "legacy", "never send"), ct));
            Assert.IsEmpty(stranger.Rows);
        }
        await lab.StopAsync(false);
        Assert.AreEqual("legacy input", File.ReadAllText(evidence));
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/list"));
        Assert.IsEmpty(lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }

    [TestMethod]
    [DataRow(false, "prepared")]
    [DataRow(true, "prepared")]
    [DataRow(false, "writing")]
    [DataRow(true, "writing")]
    public Task NativeProcessDiscoveryNeedsTheCreatorsSuccessfulAnswer(bool keys, string phase) =>
        CheckCreationPublication(keys, phase, pilot: false);

    [TestMethod]
    [DataRow("prepared")]
    [DataRow("writing")]
    public Task NativeProcessPilotNeedsTheCreatorsSuccessfulAnswer(string phase) =>
        CheckCreationPublication(false, phase, pilot: true);

    static async Task CheckCreationPublication(bool keys, string phase, bool pilot)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Hold()
        {
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
        await using var lab = new NativeSessionLab(process: true, keys: keys, pilot: pilot,
            answering: _ => phase == "prepared" ? Hold() : Task.CompletedTask);
        var wire = new Wire(lab.Service, "paused creator");
        await using var creator = await lab.Connect(ct, wire);
        await using var other = await lab.Connect(ct);
        var added = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notify = other.Rpc.NotificationHandler!;
        other.Rpc.NotificationHandler = (method, p) =>
        {
            if (method == GorynychProtocol.MethodSessionsChanged && (string?)p?["change"] == "added")
                added.TrySetResult((string?)p?["sessionId"]);
            return notify(method, p);
        };
        if (phase == "writing")
            wire.AfterWriteToLink(line => line.Contains("\"result\"") && line.Contains(Session) ? Hold() : Task.CompletedTask);
        var opening = lab.Create(creator, ct);
        try
        {
            await started.Task.WaitAsync(ct);
            var list = await other.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
            Assert.AreEqual(0, list?["sessions"]?.AsArray().Count);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(other, ct));
            var status = await other.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.IsFalse(added.Task.IsCompleted, "List notification revealed the provisional session.");
            Assert.IsFalse(status!.ToJsonString().Contains(Session, StringComparison.Ordinal), "Status revealed the provisional session.");
            Assert.AreEqual(0, (int?)status["sessions"]);
        }
        finally { release.TrySetResult(); }
        await opening;
        Assert.AreEqual(Session, await added.Task.WaitAsync(ct));
        await lab.Active(1, ct);
        var ready = await other.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
        Assert.AreEqual(Session, (string?)ready?["sessionDetails"]?.AsArray().Single()?["sessionId"]);
        var visible = await other.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
        Assert.AreEqual(Session, (string?)visible?["sessions"]?.AsArray().Single()?["sessionId"]);
        await FollowLab.Open(other, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(0, lab.Resumes);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NativeProcessDiscoveryDoesNotPublishAfterARejectedOpening(bool keys) =>
        CheckUnpublishedCreation(keys, pilot: false, large: false);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NativeProcessPilotDoesNotPublishAnUnusableCreation(bool oversized) =>
        CheckUnpublishedCreation(false, pilot: true, large: oversized);

    static async Task CheckUnpublishedCreation(bool keys, bool pilot, bool large)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(process: true, keys: keys, pilot: pilot, answering: large ? null : _ =>
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "no creation response"));
        if (large) lab.Creating = (_, result) =>
            result["_meta"] = new JsonObject { ["fixture/padding"] = new string('x', 512 << 10) };
        await using var creator = await lab.Connect(ct);
        await using var other = await lab.Connect(ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(creator, ct));
        Assert.AreEqual(1, lab.New);
        var status = await other.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
        Assert.IsFalse(status!.ToJsonString().Contains(Session, StringComparison.Ordinal));
        Assert.AreEqual(0, (int?)status["sessions"]);
        Assert.IsFalse(other.Notifications.Contains(GorynychProtocol.MethodSessionsChanged));
        var list = await other.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
        Assert.AreEqual(0, list?["sessions"]?.AsArray().Count);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(other, ct));
        Assert.AreEqual(0, lab.Resumes);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    // All sentinels are in the fixture's private directory. Opening a domain,
    // trying to migrate it or even creating a journal directory must fail.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "continue")]
    [DataRow("codex-acp", "continue")]
    [DataRow("claude-acp", "read")]
    [DataRow("codex-acp", "read")]
    public async Task NativeProcessNeedsNoCoordinationStorage(string name, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        var source = Path.Combine(home, "source.jsonl");
        File.WriteAllLines(source, [
            """{"sessionUpdate":"user_message","messageId":"u-0","content":[{"type":"text","text":"same question"}]}""",
            """{"sessionUpdate":"agent_message","messageId":"a-0","content":[{"type":"text","text":"earlier answer"}]}""",
        ]);
        await using var lab = new ProcessLab(name, home, root);
        DataFolder.Claim(lab.Data);
        string[] blocked = mode == "continue"
            ? ["gorynych.db", "sessions.json", "sessions.clean", "reports", "mailbox.json", "journal"]
            : ["peers.json", "journal", "service-options.json"];
        foreach (var file in blocked) File.WriteAllText(Path.Combine(lab.Data, file), "unavailable:" + file);
        Console.WriteLine($"{name} {mode} evidence={home}");

        for (var pass = 0; pass < 3; pass++)
        {
            await lab.StartAsync(mode, ct);
            await using (var ordinary = await lab.ClientAsync(mode, true, ct))
            await using (var direct = await lab.ClientAsync(mode, false, ct))
            {
                if (pass == 0) await lab.ListAsync(ordinary, ct);
                await Task.WhenAll(ordinary.Resume(root, ct), direct.Resume(root, ct));
                await lab.CheckHostAsync(direct, pass == 2 ? 2 : 1, ct);
                var status = await direct.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                Assert.IsNull(status?["_meta"]?["gorynych/reportRecovery"]);
                Assert.IsNull(status?["_meta"]?["gorynych/reportDelivery"]);
                Assert.IsNull(status?["machinePeers"]);
                var expected = NativeMessages(File.ReadLines(source).Select(l => JsonNode.Parse(l)!.AsObject()));
                foreach (var reader in new[] { ordinary, direct })
                {
                    Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    CollectionAssert.AreEqual(expected, NativeMessages(reader.Rows));
                    var keyed = Prompt("wrong", root);
                    keyed["idempotencyKey"] = "unowned-key";
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/prompt", keyed, ct));
                }
                if (pass == 0 && mode == "continue")
                {
                    var reply = await ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("same question", root), ct);
                    await Task.WhenAll(ordinary.WaitForTurn(ct), direct.WaitForTurn(ct));
                    var messages = NativeMessages(direct.Rows);
                    Assert.HasCount(4, messages);
                    Assert.AreNotEqual(messages[0].Id, messages[2].Id);
                    Assert.AreEqual((string?)reply?["messageId"], messages[2].Id);
                    CollectionAssert.AreEqual(messages, NativeMessages(ordinary.Rows));
                }
            }
            await lab.StopAsync(restart: pass == 0);
            foreach (var file in blocked)
                CollectionAssert.AreEqual(System.Text.Encoding.UTF8.GetBytes("unavailable:" + file),
                    File.ReadAllBytes(Path.Combine(lab.Data, file)), file);
            Assert.HasCount(mode == "continue" ? 1 : 0, lab.Calls("session/prompt"));
            Assert.HasCount(pass + 1, lab.Calls("session/list"));
            Assert.HasCount(pass + 1, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/new"));
            Assert.IsEmpty(lab.Calls("_session/steering"));
        }
    }
}
