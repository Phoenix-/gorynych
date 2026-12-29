using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Keep the user's session open across an abrupt exit of the queue
    // process. Even a fresh writer with permission to send on that same
    // opening must respect what actually survived in the mailbox.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", 1, false)]
    [DataRow("codex-acp", 1, true)]
    [DataRow("codex-acp", 2, false)]
    [DataRow("codex-acp", 2, true)]
    [DataRow("codex-acp", 3, false)]
    [DataRow("codex-acp", 3, true)]
    [DataRow("claude-acp", 1, false)]
    [DataRow("claude-acp", 1, true)]
    [DataRow("claude-acp", 2, false)]
    [DataRow("claude-acp", 2, true)]
    [DataRow("claude-acp", 3, false)]
    [DataRow("claude-acp", 3, true)]
    public async Task NativeProcessMailboxLosesOnlyTheWriter(string name, int write, bool after)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const string mode = "new-keys";
        var root = Guid.NewGuid().ToString();
        var sender = Guid.NewGuid().ToString();
        var id = Guid.NewGuid().ToString("N");
        var payload = "coordinator interruption " + Guid.NewGuid().ToString("N");
        var folder = TestDirs.New();
        var db = TestDirs.StoragePath(Path.Combine(folder, "mailbox.json"));
        var original = new MailboxStore(db);
        var entry = original.Accept(id, sender, root, payload);
        var home = TestDirs.New();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        Console.WriteLine($"NATIVE_WRITER {name} write={write} after={after} source={home} db={db}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync(mode, ct);
        await using var user = await lab.ClientAsync(mode, false, ct);
        var created = await user.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
        }, ct);
        Assert.AreEqual(root, (string?)created?["sessionId"]);
        await LinkHarness.Until(() => user.Rows.Any(r => (string?)r["state"] == "idle"),
            "creator attached", 15000).WaitAsync(ct);
        await lab.CheckHostAsync(user, 1, ct);
        using (var worker = ReportHostProbe.Start("native-mailbox-interrupt", lab.Pipe, name, root,
            Path.GetFileName(folder), write.ToString(System.Globalization.CultureInfo.InvariantCulture), after ? "after" : "before"))
        {
            var errors = worker.StandardError.ReadToEndAsync();
            try { await worker.WaitForExitAsync(ct); }
            finally { if (!worker.HasExited) worker.Kill(); }
            Assert.AreEqual(73, worker.ExitCode, await errors);
        }

        // A claim can survive without a request, and a request without
        // a committed reply. The service and adapter have not restarted.
        var sent = write > 1;
        if (sent) await user.WaitForTurn(ct);
        Assert.HasCount(sent ? 1 : 0, lab.Calls("session/prompt"));
        var store = new MailboxStore(db);
        var row = store.Find(id)!;
        var committed = after ? write : write - 1;
        var claim = MailboxStore.AcpClaimOf(row);
        Assert.AreEqual(committed >= 1, claim is not null);
        Assert.AreEqual(committed >= 2, row["acpSubmission"]?["messageId"] is not null);
        Assert.AreEqual(committed == 3, (bool)row["delivered"]!);
        Assert.IsEmpty(store.Read(sender, 0, 10, true));
        await using (var fresh = await lab.ClientAsync(mode, false, ct))
        {
            await fresh.Resume(root, ct);
            await LinkHarness.Until(() => fresh.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete") &&
                fresh.Rows.Any(r => (string?)r["state"] == "idle"), "reattached writer", 15000).WaitAsync(ct);
            CollectionAssert.AreEqual(NativeMessages(user.Rows), NativeMessages(fresh.Rows));
            if (committed is 1 or 2)
            {
                // A stale local owner still sees the unclaimed head. SQLite
                // must fence its claim before it can call the live adapter.
                var stale = new NativeMailboxClient(original, name, root, fresh.Rpc.SendRequestAsync);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => stale.SubmitHeadAsync(ct));
            }
            var writer = new NativeMailboxClient(store, name, root, fresh.Rpc.SendRequestAsync);
            var offset = fresh.Routed.Count;
            var first = await writer.SubmitHeadAsync(ct);
            if (committed == 0)
            {
                Assert.IsNotNull(first);
                await fresh.WaitForTurn(ct);
                await user.WaitForTurn(ct);
                Assert.IsTrue(writer.Confirm(id, fresh.Routed.Skip(offset), replay: false));
            }
            else
            {
                Assert.IsNull(first);
                Assert.AreEqual(committed >= 2, writer.Confirm(id, fresh.Routed, replay: true));
                if (committed == 1) Assert.IsTrue(store.InterruptAcpClaimForTests(claim!));
            }
            Assert.IsNull(await writer.SubmitHeadAsync(ct));
            await lab.CheckHostAsync(fresh, 1, ct);
        }
        await lab.StopAsync(false);
        var messages = NativeMessages(user.Rows);
        var calls = lab.Calls("session/prompt");
        Assert.HasCount(sent || committed == 0 ? 1 : 0, calls);
        Assert.HasCount(calls.Length * 2, messages);
        Assert.IsEmpty(lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/new"));
        var settled = new MailboxStore(db);
        var final = settled.Find(id)!;
        var finalClaim = MailboxStore.AcpClaimOf(final)!;
        Assert.IsNotNull(finalClaim);
        if (claim is not null) Assert.AreEqual(claim, finalClaim);
        if (calls.Length == 1)
        {
            Assert.AreEqual(finalClaim.Key, (string?)calls[0]["params"]!["idempotencyKey"]);
            Assert.AreEqual(MailboxLetter.Format(entry), messages[0].Text);
        }
        Assert.IsEmpty(settled.Read(root, 0, 10, true));
        Assert.HasCount(committed == 1 ? 1 : 0, settled.Read(sender, 0, 10, true));
        Assert.AreEqual(committed == 1, (bool?)final["handoffUncertain"] == true);
        Assert.AreEqual(committed == 1 ? null : messages[0].Id, (string?)final["acpSubmission"]!["messageId"]);
        lab.CheckDisk([payload, sender, id, finalClaim.Key]);
    }
}
