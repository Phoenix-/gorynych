using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "chunk")]
    [DataRow("claude-acp", "ack-first")]
    [DataRow("codex-acp", "dropped")]
    [DataRow("claude-acp", "late")]
    [DataRow("codex-acp", "other-turn")]
    [DataRow("claude-acp", "withdraw")]
    public async Task NativeProcessMailboxSteerRequiresAnActiveTarget(string name, string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var path = MailDb();
        var store = new MailboxStore(path);
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        const string id = "steer-letter";
        var entry = route.Accept(store, id, "send this exact letter", steer: true);
        var seq = (long)entry["sequence"]!;
        Assert.IsNull(store.ClaimAcpHeadForTests(route.Target.Participant, name, seq));
        File.WriteAllText(Path.Combine(sample.Home, "steering"), scenario);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.First);
        await lab.StartAsync(PilotMode, ct);
        var delivered = scenario is "chunk" or "ack-first";
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Second, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await using var idle = await Open(store, true);
            await using var plain = await Open(store, false);
            Assert.IsFalse(idle.Approve(id, seq));
            Assert.IsFalse(plain.Approve(id, seq));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await LinkHarness.Until(() => PilotRunning(user, sample.First), "original input").WaitAsync(ct);
            Assert.IsFalse(idle.Approve(id, seq));
            await using var active = await Open(store, true);
            Assert.IsFalse(active.Approve(id, seq + 1));
            Assert.IsTrue(active.Approve(id, seq));
            var offset = user.Routed.Count;
            if (scenario == "withdraw")
            {
                await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = sample.First });
                await LinkHarness.Until(() => active.Withdrawn, "turn boundary").WaitAsync(ct);
                Assert.IsNull(await active.SubmitHeadAsync(ct));
            }
            else if (delivered)
            {
                Assert.IsNotNull(await active.SubmitHeadAsync(ct));
                var message = (string)store.Find(id)!["acpSubmission"]!["messageId"]!;
                await PilotWait(user, sample.First, "received " + message, ct);
                Assert.IsTrue(NativeMailboxEvidence.Matches(user.Routed.Skip(offset), sample.First, message, route.Envelope(entry), replay: false));
                Assert.IsFalse(user.Routed.Any(row => row.Address == sample.Second && (string?)row.Update["messageId"] == message));
                if (scenario == "chunk")
                    await LinkHarness.Until(() => active.Confirm(id), "live receipt and native input").WaitAsync(ct);
            }
            else if (scenario == "late")
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => active.SubmitHeadAsync(ct));
            else
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => active.SubmitHeadAsync(ct));
            Assert.IsNull(await active.SubmitHeadAsync(ct));
            Assert.IsFalse(active.Approve(id, seq));
            await user.WaitForTurn(ct);
        }
        await lab.StopAsync(restart: false);

        var cold = new MailboxStore(path);
        lab.PilotWriters = [];
        lab.PilotViewers = [sample.First];
        await lab.StartAsync(PilotMode, ct);
        await using (var reader = await Open(cold, false))
        {
            // Remember the replacement slot. StopAsync must wait for the
            // host's final log write before CheckDisk reads all files.
            await using var status = await lab.ClientAsync(PilotMode, false, ct);
            await lab.CheckHostAsync(status, 2, ct);
            Assert.IsFalse(reader.Approve(id, seq));
            if (scenario != "chunk") Assert.AreEqual(delivered, reader.Confirm(id));
            Assert.IsNull(await reader.SubmitHeadAsync(ct));
        }
        await lab.StopAsync(restart: false);
        var saved = new MailboxStore(path).Find(id)!;
        Assert.AreEqual("steer", (string?)saved["delivery"]);
        Assert.AreEqual(scenario != "withdraw", (bool?)saved["started"] == true);
        Assert.AreEqual(delivered, (bool?)saved["delivered"] == true);
        Assert.HasCount(scenario == "withdraw" ? 0 : 1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        lab.CheckDisk(id, "send this exact letter");

        Task<NativeMailboxOpening> Open(MailboxStore mailbox, bool steer) =>
            NativeMailboxOpening.OpenAsync(mailbox, route, MailMachine, lab.Pipe, ct, steer);
    }

    // A prior observer follows just one turn. The same text and the
    // same writable root on the same connection never renew that grant.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessMailboxSteerObserverRetiresWithTheTurn(string name, bool competingSteer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var root = sample.First;
        SeedPagedPilot(sample, root);
        var db = MailDb();
        var box = new MailboxStore(db);
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, root));
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        await lab.StartAsync(PilotMode, ct);
        const string id = "turn-bound";
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await using var follower = await NativeMailboxOpening.OpenAsync(box, route, MailMachine, lab.Pipe,
                ct, steer: true, followNext: true);
            var first = await PilotSend(user, root, ct);
            await LinkHarness.Until(() => follower.Following(first), "first turn").WaitAsync(ct);
            var letter = route.Accept(box, id, "hold until approved", steer: true);
            long seq = (long)letter["sequence"]!;
            Assert.IsTrue(follower.ApproveTurn(box, route, lab.Pipe, first, id, seq));
            if (competingSteer)
                Assert.AreEqual("injected", (string?)(await PilotInject(user, root, ct))?["outcome"]);
            else
                await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            await user.WaitForTurn(ct);
            await LinkHarness.Until(() => follower.Withdrawn, "old observer withdrawn").WaitAsync(ct);
            var second = await PilotSend(user, root, ct);
            Assert.AreNotEqual(first, second);
            Assert.IsFalse(follower.Following(second));
            Assert.IsFalse(follower.ApproveTurn(box, route, lab.Pipe, second, id, seq));
            Assert.IsNull(await follower.SubmitHeadAsync(ct));
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            await LinkHarness.Until(() => user.Rows.Count(TurnEnd) == 2, "second turn finished").WaitAsync(ct);
        }
        await lab.StopAsync(false);
        Assert.IsNull(new MailboxStore(db).Find(id)!["started"]);
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.HasCount(competingSteer ? 1 : 0, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(competingSteer ? 1 : 2, lab.Calls("session/cancel"));
        lab.CheckDisk(id, PilotText);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "echo-first")]
    [DataRow("claude-acp", "ack-first")]
    [DataRow("codex-acp", "store-failed")]
    [DataRow("claude-acp", "store-failed")]
    [DataRow("codex-acp", "stored")]
    [DataRow("claude-acp", "stored")]
    public async Task NativeProcessMailboxSteerNeverGuessesAfterInterruption(string name, string point)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        var path = MailDb();
        var store = new MailboxStore(path);
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        const string id = "unsettled-steer";
        var entry = route.Accept(store, id, "during the turn", steer: true);
        var sequence = (long)entry["sequence"]!;
        File.WriteAllText(Marker("steering"), point);
        File.WriteAllText(Marker("await-cancel"), sample.First);
        var held = point is "ack-first" or "echo-first";
        if (held) File.WriteAllText(Marker(point == "ack-first" ? "hold-echo" : "hold-steer-reply"), "");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await PilotSend(user, sample.First, ct);
            await LinkHarness.Until(() => PilotRunning(user, sample.First), "human turn running").WaitAsync(ct);
            int Idles() => user.Rows.Count(r => (string?)r["state"] == "idle");
            await using var active = await NativeMailboxOpening.OpenAsync(store, route, MailMachine, lab.Pipe, ct, steer: true);
            Assert.IsTrue(active.Approve(id, sequence));
            var writes = 0;
            if (point == "store-failed")
                store.SqliteForTests.BeforeCommitForTests = () =>
                {
                    if (++writes == 2) throw new IOException("lost native receipt");
                };
            var sending = active.SubmitHeadAsync(ct);
            int prior;
            try
            {
                if (held)
                {
                    await LinkHarness.Until(() => File.Exists(Marker("paused")), "adapter pause").WaitAsync(ct);
                    if (point == "echo-first") await user.WaitForTurn(ct);
                    Assert.IsFalse(sending.IsCompleted);
                }
                else
                {
                    if (point == "store-failed")
                    {
                        await Assert.ThrowsExactlyAsync<IOException>(() => sending);
                        Assert.AreEqual(2, writes);
                    }
                    else Assert.IsNotNull(await sending);
                    await user.WaitForTurn(ct);
                }
                prior = Idles();
                await lab.CrashServiceAsync();
            }
            finally { File.WriteAllText(Marker("release"), ""); }
            if (held) await Assert.ThrowsAsync<IOException>(() => sending);
            await LinkHarness.Until(() => Idles() > prior, "reattached idle", 30000).WaitAsync(ct);
            await lab.CheckHostAsync(user, 1, ct);
            var fresh = new MailboxStore(path);
            var attempt = MailboxStore.AcpClaimOf(fresh.Find(id)!)!;
            Assert.IsNotNull(attempt);
            await using var recovered = await NativeMailboxOpening.OpenAsync(fresh, route, MailMachine, lab.Pipe, ct);
            // The identical native text exists in every case. Only the
            // stored response binds this particular request to that input.
            var input = user.Rows.First(u => (string?)u["sessionUpdate"] == "user_message" &&
                Guid.TryParse((string?)u["messageId"], out _));
            Assert.AreEqual(route.Envelope(entry), (string?)input["content"]![0]!["text"]);
            Assert.IsFalse(recovered.Approve(id, sequence));
            Assert.IsNull(await recovered.SubmitHeadAsync(ct));
            Assert.AreEqual(point == "stored", recovered.Confirm(id));
            if (point != "stored")
            {
                Assert.IsTrue(fresh.InterruptAcpClaimForTests(attempt));
                Assert.IsFalse(fresh.InterruptAcpClaimForTests(attempt));
            }
        }
        await lab.StopReattachedAsync();
        var item = new MailboxStore(path).Find(id)!;
        Assert.AreEqual(point == "stored", (bool?)item["delivered"] == true && item["error"] is null);
        Assert.AreEqual(point != "stored", (bool?)item["handoffUncertain"] == true);
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(id, "during the turn");
    }
}
