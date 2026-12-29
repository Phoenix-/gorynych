using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "hold")]
    [DataRow("claude-acp", "hold")]
    [DataRow("codex-acp", "reserve")]
    [DataRow("claude-acp", "reserve")]
    [DataRow("codex-acp", "publish")]
    [DataRow("claude-acp", "publish")]
    [DataRow("codex-acp", "transfer")]
    [DataRow("claude-acp", "transfer")]
    [DataRow("codex-acp", "start")]
    [DataRow("claude-acp", "start")]
    [DataRow("codex-acp", "reply")]
    [DataRow("claude-acp", "reply")]
    [DataRow("codex-acp", "observe")]
    [DataRow("claude-acp", "observe")]
    [DataRow("codex-acp", "done")]
    [DataRow("claude-acp", "done")]
    [DataRow("codex-acp", "receipt")]
    [DataRow("claude-acp", "receipt")]
    [DataRow("codex-acp", "release")]
    [DataRow("claude-acp", "release")]
    public async Task NativeProcessDelegationRestartsWithoutReissuingAnAttempt(string name, string cut)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var pair = new NativeMailRoute(MailTo(name, sample.First), MailTo(name, sample.Second));
        var back = new NativeMailRoute(pair.Target, pair.Sender);
        var dir = TestDirs.New();
        var db = TestDirs.StoragePath(Path.Combine(dir, "mailbox.json"));
        var resultDir = Path.Combine(dir, "results");
        var body = "worker task " + Guid.NewGuid().ToString("N");
        var unpublished = cut is "hold" or "reserve";
        var unstarted = unpublished || cut is "publish" or "transfer";
        var sent = !unstarted && cut != "start";
        var unknown = cut is "start" or "reply";
        var recorded = sent && !unknown;
        var settled = cut is "receipt" or "release";
        var initial = new NativeAssignmentClient(new MailboxStore(db),
            new ReportStore(resultDir, sqliteDatabase: db), pair);
        initial.Delegate(pair.Sender, "work", body);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Second, ct);
            await lab.CheckHostAsync(user, 1, ct);
            using var worker = ReportHostProbe.Start("native-assignment-interrupt", lab.Pipe, name,
                sample.First, sample.Second, Path.GetFileName(dir), cut);
            var errors = worker.StandardError.ReadToEndAsync();
            try { await worker.WaitForExitAsync(ct); }
            finally { if (!worker.HasExited) worker.Kill(); }
            Assert.AreEqual(73, worker.ExitCode, await errors);
            await PilotWait(user, sample.Second, "Blue reply 2", ct);
            if (sent) await PilotWait(user, sample.First, "Amber reply 2", ct);
            await lab.CheckHostAsync(user, 1, ct);
        }
        await lab.StopAsync(false);
        Assert.HasCount(sent ? 2 : 1, lab.Calls("session/prompt"));
        var queue = new MailboxStore(db);
        var reports = new ReportStore(resultDir, sqliteDatabase: db);
        var resumed = new NativeAssignmentClient(queue, reports, pair);
        var task = queue.Find("work")!;
        var attempt = MailboxStore.AcpClaimOf(task)!;
        Assert.IsTrue((bool)task["delivered"]!);
        Assert.AreEqual("input-2", (string?)task["acpSubmission"]!["messageId"]);
        const string result = "explicit fixture result";
        if (unpublished)
        {
            Assert.IsTrue((bool?)task["acpSubmission"]!["reservingReport"] == true);
            Assert.IsNull(task["acpSubmission"]!["pendingReport"]);
            Assert.IsEmpty(queue.Read(pair.Sender.Participant, 0, 5));
            var other = new MailboxStore(db, capacity: 1);
            Assert.ThrowsExactly<InvalidOperationException>(() => other.Accept("other", "sender", "recipient", "different"));
            var reserved = reports.Inventory().Items.SingleOrDefault();
            if (cut == "hold") Assert.IsNull(reserved);
            else
            {
                Assert.IsNotNull(reserved);
                Assert.AreEqual("reserved", reserved.Status);
                Assert.AreEqual(attempt.Key, reserved.Identity.TurnKey);
                Assert.ThrowsExactly<InvalidOperationException>(() => resumed.ReconcileNotice(attempt, reserved.ReportId));
            }

            // No stored result exists. Only the producer can supply it.
            var published = resumed.Publish(pair.Target, attempt, "input-2", result);
            if (reserved is not null) Assert.AreEqual(reserved.ReportId, published);
            task = queue.Find("work")!;
        }

        Assert.IsNull(task["acpSubmission"]!["reservingReport"]);
        var report = reports.List(pair.Sender.Participant).Items.Single();
        Assert.AreEqual(cut == "release" ? "retained" : "pending", report.Status);
        Assert.AreEqual(!unstarted, report.DispositionReason == ReportStore.AcpNoticeForTests);
        Assert.AreEqual(report.ReportId, (string?)task["acpSubmission"]!["pendingReport"]);
        Assert.AreEqual(settled ? report.ReportId : null, (string?)task["acpSubmission"]!["reportId"]);
        Assert.AreEqual(result, reports.Read(report.ReportId, pair.Sender.Participant).Text);
        Assert.AreEqual(cut != "publish", reports.GetReport(report.ReportId).ProducerAck);
        if (cut == "publish")
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => resumed.ReconcileNotice(attempt, report.ReportId));
            Assert.IsEmpty(queue.Read(pair.Sender.Participant, 0, 5));
            // Only the explicit producer can acknowledge this result.
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                resumed.Publish(pair.Target, attempt, "input-2", "different result"));
            Assert.AreEqual(report.ReportId, resumed.Publish(pair.Target, attempt, "input-2", result));
        }
        if (unpublished || cut == "publish") resumed.ReconcileNotice(attempt, report.ReportId);

        var notice = queue.Read(pair.Sender.Participant, 0, 5).Single();
        var id = (string)notice["id"]!;
        var seq = (long)notice["sequence"]!;
        Assert.AreEqual(!unstarted, (bool?)notice["started"] == true);
        Assert.AreEqual(!unstarted && !settled ? report.ReportId : null, (string?)notice["acpSubmission"]?["pendingReport"]);
        Assert.AreEqual(recorded ? "input-2" : null, (string?)notice["acpSubmission"]?["messageId"]);
        Assert.AreEqual(cut == "done" || settled, (bool)notice["delivered"]!);
        resumed.ReconcileNotice(attempt, report.ReportId);
        Assert.AreEqual(seq, (long)queue.Read(pair.Sender.Participant, 0, 5).Single()["sequence"]!);
        await lab.StartAsync(PilotMode, ct);
        await using (var reader = await NativeMailboxOpening.OpenAsync(queue, back, MailMachine, lab.Pipe, ct))
        {
            Assert.AreEqual(recorded, reader.Confirm(id));
            Assert.AreEqual(unstarted, reader.ApproveNotice(resumed, report.ReportId, seq));
            var retry = await reader.SubmitHeadAsync(ct);
            if (unstarted)
            {
                Assert.IsNotNull(retry);
                Assert.AreEqual(id, retry.Id);
                await LinkHarness.Until(() => reader.Confirm(id), "first report insertion after transfer").WaitAsync(ct);
            }
            else Assert.IsNull(retry);
            if (unknown)
            {
                var incomplete = MailboxStore.AcpClaimOf(notice)!;
                Assert.IsTrue(queue.InterruptAcpClaimForTests(incomplete));
                Assert.IsFalse(queue.InterruptAcpClaimForTests(incomplete));
            }
        }
        await lab.StopAsync(false);
        resumed.ReconcileNotice(attempt, report.ReportId);
        Assert.AreEqual("retained", reports.GetReport(report.ReportId).Status);
        var final = new MailboxStore(db);
        Assert.IsEmpty(final.Read(pair.Sender.Participant, 0, 5, true));
        Assert.AreEqual(report.ReportId, (string?)final.Find("work")!["acpSubmission"]!["reportId"]);
        Assert.IsNull(final.Find("work")!["acpSubmission"]!["pendingReport"]);
        Assert.IsNull(final.Find(id)!["acpSubmission"]!["pendingReport"]);
        Assert.AreEqual(unknown, (bool?)final.Find(id)!["handoffUncertain"] == true);
        Assert.HasCount(unknown ? 1 : 0, final.Read(pair.Target.Participant, 0, 5, true));
        Assert.AreEqual("open", (string?)final.FindAssignment("work", pair.Sender.Participant)!["status"]);
        var calls = lab.Calls("session/prompt");
        Assert.HasCount(cut == "start" ? 1 : 2, calls);
        Assert.AreEqual(sample.Second, (string?)calls[0]["params"]!["sessionId"]);
        Assert.AreEqual(pair.Envelope(task), (string?)calls[0]["params"]!["prompt"]![0]!["text"]);
        if (calls.Length == 2)
        {
            Assert.AreEqual(sample.First, (string?)calls[1]["params"]!["sessionId"]);
            Assert.AreEqual(back.Envelope(notice), (string?)calls[1]["params"]!["prompt"]![0]!["text"]);
        }
        Assert.IsTrue(calls.All(p => p["params"]!["idempotencyKey"] is null));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.IsEmpty(lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/steer"));
        var opens = lab.Calls("session/resume");
        CollectionAssert.AreEqual(new[] { sample.First, sample.Second, sample.First },
            opens.Select(p => (string)p["params"]!["sessionId"]!).ToArray());
        Assert.IsTrue(opens.All(p => (string?)p["params"]!["replayFrom"]!["type"] == "start"));
        lab.CheckDisk(body, report.ReportId, attempt.Key);
    }
}
