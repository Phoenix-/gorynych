using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // An editable tab restored by the original host does not carry the
    // old queue writer's authority. A replacement host has no such tab
    // until the user selects it again, even if the native history is intact.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessMailboxRequiresFreshApprovalForACreatedTab(string name, bool keepHost)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var path = MailDb();
        Console.WriteLine($"PILOT_MAIL {name} keep={keepHost} db={path}");
        var original = new MailboxStore(path);
        await lab.StartAsync(PilotMode, ct);
        string created;
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            created = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual("input-1", await PilotSend(user, created, ct));
            await user.WaitForTurn(ct);
        }

        var sender = MailTo(name, sample.Second);
        var destination = new NativeMailRoute(sender, MailTo(name, created));
        var neighbor = new NativeMailRoute(sender, MailTo(name, sample.First));
        const string id = "mail-to-created";
        var letter = destination.Accept(original, id, "test delivery to a new pilot tab");
        var sequence = (long)letter["sequence"]!;
        var envelope = destination.Envelope(letter);
        await using (var stale = await Open(original, destination))
        {
            Assert.IsTrue(stale.Approve(id, sequence));
            if (keepHost) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: false);
            await LinkHarness.Until(() => stale.Disconnected, "previous writer disconnected").WaitAsync(ct);
            await lab.StartAsync(PilotMode, ct);
            Assert.IsNull(await stale.SubmitHeadAsync(ct));
        }

        var reopened = new MailboxStore(path);
        Assert.IsNull(reopened.Find(id)!["started"]);
        if (!keepHost)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Open(reopened, destination));
            await using (var check = await lab.ClientAsync(PilotMode, false, ct))
            {
                var page = await DiscoveryList(check, null, ct);
                Assert.IsFalse(page["sessions"]!.AsArray().Any(row => (string?)row!["sessionId"] == created));
                await lab.CheckHostAsync(check, 2, ct);
            }
            await lab.StopAsync(restart: false);
            lab.PilotWriters = [.. lab.PilotWriters, created];
            await lab.StartAsync(PilotMode, ct);
        }

        // Let the new direct connection be the first to name the tab.
        // On a surviving host there has been no list request from a GUI.
        MailboxStore.AcpClaim attempt;
        await using (var fresh = await Open(reopened, destination))
        await using (var person = await lab.ClientAsync(PilotMode, true, ct))
        {
            await lab.CheckHostAsync(person, keepHost ? 1 : 3, ct);
            Assert.IsNull(await fresh.SubmitHeadAsync(ct));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsTrue(fresh.Approve(id, sequence));
            await person.Resume(created, ct);
            await person.Resume(sample.First, ct);
            Assert.AreEqual("input-2", await PilotSend(person, sample.First, ct, envelope));
            await PilotWait(person, sample.First, "Amber reply 2", ct);
            Assert.IsFalse(fresh.Confirm(id));
            attempt = (await fresh.SubmitHeadAsync(ct))!;
            Assert.IsNotNull(attempt);
            await PilotWait(person, created, "New sample 5 reply 2", ct);
            Assert.AreEqual("input-2", (string?)reopened.Find(id)!["acpSubmission"]!["messageId"]);
            Assert.IsNull(await fresh.SubmitHeadAsync(ct));
            // Leave observation to a fresh read-only client.
        }
        await lab.StopAsync(restart: false);

        lab.PilotWriters = [];
        lab.PilotViewers = [sample.First, created];
        await lab.StartAsync(PilotMode, ct);
        var final = new MailboxStore(path);
        await using (var wrong = await Open(final, neighbor))
        await using (var correct = await Open(final, destination))
        {
            Assert.IsFalse(wrong.Confirm(id));
            Assert.HasCount(1, final.Read(destination.Target.Participant, 0, 1, true));
            Assert.IsTrue(correct.Confirm(id));
            Assert.IsEmpty(final.Read(destination.Target.Participant, 0, 1, true));
            Assert.IsNull(await correct.SubmitHeadAsync(ct));
        }
        await lab.StopAsync(restart: false);
        var saved = new MailboxStore(path).Find(id)!;
        Assert.IsTrue((bool)saved["delivered"]!);
        Assert.IsNull(saved["error"]);
        Assert.IsNull(saved["handoffUncertain"]);
        Assert.AreEqual(attempt, MailboxStore.AcpClaimOf(saved));
        var prompts = lab.Calls("session/prompt");
        CollectionAssert.AreEqual(new[] { created, sample.First, created },
            prompts.Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        CollectionAssert.AreEqual(new[] { PilotText, envelope, envelope },
            prompts.Select(c => (string)c["params"]!["prompt"]![0]!["text"]!).ToArray());
        Assert.IsFalse(prompts.Any(c => c["params"]!.AsObject().ContainsKey("idempotencyKey")));
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, envelope, attempt.Key);

        Task<NativeMailboxOpening> Open(MailboxStore store, NativeMailRoute route) =>
            NativeMailboxOpening.OpenAsync(store, route, MailMachine, lab.Pipe, ct);
    }
}
