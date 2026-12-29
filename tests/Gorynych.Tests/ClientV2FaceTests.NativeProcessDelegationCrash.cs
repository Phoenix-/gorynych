using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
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
        var sent = cut is "reply" or "observe" or "done";
        var unknown = cut is "start" or "reply";
        var recorded = cut is "observe" or "done";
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
        var report = reports.List(pair.Sender.Participant).Items.Single();
        Assert.AreEqual("pending", report.Status);
        Assert.AreEqual(cut != "transfer", report.DispositionReason == ReportStore.AcpNoticeForTests);
        Assert.AreEqual("explicit fixture result", reports.Read(report.ReportId, pair.Sender.Participant).Text);

        var notice = queue.Read(pair.Sender.Participant, 0, 5).Single();
        var id = (string)notice["id"]!;
        var seq = (long)notice["sequence"]!;
        Assert.AreEqual(cut != "transfer", (bool?)notice["started"] == true);
        Assert.AreEqual(recorded ? "input-2" : null, (string?)notice["acpSubmission"]?["messageId"]);
        Assert.AreEqual(cut == "done", (bool)notice["delivered"]!);
        resumed.ReconcileNotice(attempt, report.ReportId);
        Assert.AreEqual(seq, (long)queue.Read(pair.Sender.Participant, 0, 5).Single()["sequence"]!);
        await lab.StartAsync(PilotMode, ct);
        await using (var reader = await NativeMailboxOpening.OpenAsync(queue, back, MailMachine, lab.Pipe, ct))
        {
            Assert.AreEqual(recorded, reader.Confirm(id));
            Assert.AreEqual(cut == "transfer", reader.ApproveNotice(resumed, report.ReportId, seq));
            var retry = await reader.SubmitHeadAsync(ct);
            if (cut == "transfer")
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
        lab.CheckDisk(body, report.ReportId, attempt.Key);
    }
}
