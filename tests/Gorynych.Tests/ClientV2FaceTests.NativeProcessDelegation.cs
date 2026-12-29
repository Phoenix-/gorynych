using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Two existing local sessions. The fixture supplies their relationship
    // and the child's explicit result and outcome. No model or MCP tool runs.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessDelegationReturnsOneReportAcrossRestart(string parentAgent)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var childAgent = parentAgent == "codex-acp" ? "claude-acp" : "codex-acp";
        var parent = new PilotCase();
        var child = new PilotCase();
        await using var a = parent.Prepare(parentAgent);
        await using var b = child.Prepare(childAgent);
        var relation = new NativeMailRoute(MailTo(parentAgent, parent.First), MailTo(childAgent, child.First));
        var back = new NativeMailRoute(relation.Target, relation.Sender);
        var path = MailDb();
        var directory = TestDirs.New();
        var text = "inspect the fixture " + Guid.NewGuid().ToString("N");
        var stores = Reopen();
        var task = stores.Client.Delegate(relation.Sender, "work", text);
        var sequence = (long)task["sequence"]!;
        var decision = stores.Client.Current("work");
        Assert.AreEqual("queued", Delivery());

        await b.StartAsync(PilotMode, ct);
        MailboxStore.AcpClaim attempt;
        string childResult;
        await using (var user = await b.ClientAsync(PilotMode, true, ct))
        await using (var childWriter = await Open(b, relation))
        {
            await user.Resume(child.First, ct);
            await b.CheckHostAsync(user, 1, ct);
            Assert.IsFalse(childWriter.Approve("work", sequence));
            Assert.IsFalse(childWriter.ApproveAssignment(decision with { Child = relation.Sender.Participant }, sequence));
            Assert.IsFalse(childWriter.ApproveAssignment(decision with { Generation = "obsolete" }, sequence));
            Assert.IsTrue(childWriter.ApproveAssignment(decision, sequence));
            attempt = (await childWriter.SubmitHeadAsync(ct))!;
            Assert.IsNotNull(attempt);
            Assert.AreEqual(decision, attempt.Assignment);
            await user.WaitForTurn(ct);
            childResult = PilotAnswers(user, child.First).Last();
            Assert.AreEqual("Amber reply 2", childResult);
            Assert.AreEqual("started", Delivery());
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                stores.Client.Publish(relation.Target, attempt, "input-2", childResult));
            Assert.IsEmpty(stores.Reports.List(relation.Sender.Participant).Items);
        }
        await b.StopAsync(false);
        var input = b.Calls("session/prompt").Single()["params"]!;
        Assert.AreEqual(relation.Envelope(task), (string?)input["prompt"]![0]!["text"]);
        StringAssert.StartsWith((string)input["prompt"]![0]!["text"]!, "[Delegation · from parent session_id " + parent.First);
        Assert.IsNull(input["idempotencyKey"]);

        stores = Reopen();
        b.PilotWriters = [child.Second];
        b.PilotViewers = [child.First, child.Watch];
        await b.StartAsync(PilotMode, ct);
        await using (var observer = await Open(b, relation))
        {
            Assert.IsFalse(observer.ApproveAssignment(decision, sequence));
            Assert.AreEqual(attempt, MailboxStore.AcpClaimOf(stores.Box.Find("work")!));
            Assert.IsTrue(observer.Confirm("work"));
            Assert.AreEqual("delivered", Delivery());
            Assert.AreEqual("open", Outcome());
        }
        await b.StopAsync(false);
        Assert.HasCount(1, b.Calls("session/prompt"));
        Assert.IsEmpty(b.Calls("session/cancel"));

        var report = stores.Client.Publish(relation.Target, attempt, "input-2", childResult);
        Assert.AreEqual("pending", stores.Reports.GetReport(report).Status);
        Assert.AreEqual("open", Outcome());
        // Fault after accepting the notice, before the report owner records transfer.
        stores.Reports.SqliteForTests.BeforeCommitForTests = () => throw new IOException("lost transfer");
        Assert.ThrowsExactly<IOException>(() => stores.Client.ReconcileNotice(attempt, report));
        stores = Reopen();
        Assert.AreEqual("pending", stores.Reports.GetReport(report).Status);
        var notice = stores.Box.Read(relation.Sender.Participant, 0, 5, true).Single();
        var replySequence = (long)notice["sequence"]!;
        var reply = (string)notice["id"]!;
        Assert.AreEqual("work", (string?)notice["replyTo"]);
        await a.StartAsync(PilotMode, ct);
        await using (var human = await a.ClientAsync(PilotMode, true, ct))
        await using (var sender = await Open(a, back))
        {
            await human.Resume(parent.First, ct);
            await a.CheckHostAsync(human, 1, ct);
            Assert.IsFalse(sender.Approve(reply, replySequence));
            Assert.IsFalse(sender.ApproveNotice(stores.Client, report, replySequence));
            Assert.IsNull(await sender.SubmitHeadAsync(ct));
            Assert.IsEmpty(a.Calls("session/prompt"));
            stores.Client.ReconcileNotice(attempt, report);
            stores.Client.ReconcileNotice(attempt, report);
            Assert.AreEqual("pending", stores.Reports.GetReport(report).Status);
            Assert.AreEqual("open", Outcome());
            Assert.HasCount(1, stores.Box.Read(relation.Sender.Participant, 0, 5, true));
            Assert.IsTrue(sender.ApproveNotice(stores.Client, report, replySequence));
            var returned = await sender.SubmitHeadAsync(ct);
            Assert.IsNotNull(returned);
            Assert.AreEqual(reply, returned.Id);
            await human.WaitForTurn(ct);
            // Both agents chose input-2 and even emitted identical answers.
            Assert.AreEqual(childResult, PilotAnswers(human, parent.First).Last());
            Assert.AreEqual("input-2", (string?)stores.Box.Find(reply)!["acpSubmission"]!["messageId"]);
        }
        await a.StopAsync(false);

        stores = Reopen();
        await a.StartAsync(PilotMode, ct);
        await using (var reader = await Open(a, back))
        {
            Assert.IsFalse(reader.Confirm("work"));
            Assert.IsTrue(reader.Confirm(reply));
            Assert.IsFalse(reader.ApproveNotice(stores.Client, report, replySequence));
            Assert.IsNull(await reader.SubmitHeadAsync(ct));
        }
        await a.StopAsync(false);
        var delivered = a.Calls("session/prompt").Single()["params"]!;
        Assert.AreEqual(back.Envelope(notice), (string?)delivered["prompt"]![0]!["text"]);
        Assert.IsNull(delivered["idempotencyKey"]);
        Assert.IsEmpty(a.Calls("session/cancel"));
        Assert.AreEqual("open", Outcome());
        var result = new StringBuilder();
        string? cursor = null;
        do
        {
            var page = stores.Reports.Read(report, relation.Sender.Participant, cursor, 5);
            result.Append(page.Text);
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.AreEqual(childResult, result.ToString());
        stores.Client.Complete(relation.Target, attempt, report, "finish", "fixture inspected");
        stores = Reopen();
        stores.Client.Complete(relation.Target, attempt, report, "finish", "fixture inspected");
        stores.Client.ReconcileNotice(attempt, report);
        Assert.AreEqual("retained", stores.Reports.GetReport(report).Status);
        Assert.AreEqual("completed", Outcome());
        Assert.AreEqual(2L, stores.Client.Current("work").Revision);
        Assert.AreEqual(report, (string?)Assignment()["outcomeReportId"]);
        Assert.HasCount(1, stores.Reports.List(relation.Sender.Participant).Items);
        Assert.HasCount(1, stores.Box.Read(relation.Sender.Participant, 0, 5));
        Assert.IsEmpty(stores.Box.Read(relation.Sender.Participant, 0, 5, true));
        Assert.IsEmpty(stores.Box.Read(relation.Target.Participant, 0, 5, true));
        foreach (var lab in new[] { a, b }) lab.CheckDisk(text, report, attempt.Key);

        (MailboxStore Box, ReportStore Reports, NativeAssignmentClient Client) Reopen()
        {
            var box = new MailboxStore(path);
            var results = new ReportStore(directory, sqliteDatabase: path);
            return (box, results, new NativeAssignmentClient(box, results, relation));
        }

        JsonObject Assignment() => stores.Box.FindAssignment("work", relation.Target.Participant)!;
        string Delivery() => (string)Assignment()["delivery"]!;
        string Outcome() => (string)Assignment()["status"]!;
        Task<NativeMailboxOpening> Open(ProcessLab lab, NativeMailRoute route) =>
            NativeMailboxOpening.OpenAsync(stores.Box, route, MailMachine, lab.Pipe, ct);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessDelegationRechecksParentCancellation(string name, bool atCommit)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var relation = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        var db = MailDb();
        var box = new MailboxStore(db);
        var reports = new ReportStore(TestDirs.New(), sqliteDatabase: db);
        var client = new NativeAssignmentClient(box, reports, relation);
        var task = client.Delegate(relation.Sender, "task", "stop before dispatch");
        var permit = client.Current("task");
        var sequence = (long)task["sequence"]!;

        void Cancel(MailboxStore owner) => owner.TransitionAssignment("task", permit.Parent, permit.Revision,
            "cancel", "cancelled", "parent withdrew", generation: permit.Generation);

        await lab.StartAsync(PilotMode, ct);
        Exception? error = null;
        await using (var writer = await NativeMailboxOpening.OpenAsync(box, relation, MailMachine, lab.Pipe, ct))
        {
            Assert.IsTrue(writer.ApproveAssignment(permit, sequence));
            if (atCommit) box.SqliteForTests.AfterCommitForTests = () => Cancel(new MailboxStore(db));
            else Cancel(box);
            try { Assert.IsNull(await writer.SubmitHeadAsync(ct)); }
            catch (Exception ex) when (ex is Gorynych.Acp.JsonRpc.JsonRpcException or InvalidOperationException or IOException)
            {
                error = ex;
            }
        }
        await lab.StopAsync(false);
        var recovered = new MailboxStore(db);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        var result = recovered.FindAssignment("task", permit.Parent)!;
        Assert.AreEqual("cancelled", (string?)result["status"]);
        Assert.AreEqual(atCommit ? "started" : "suppressed", (string?)result["delivery"]);
        Assert.IsNull(recovered.ClaimAcpHeadForTests(permit.Child, name, sequence, permit));
        if (atCommit)
        {
            Assert.IsInstanceOfType<Gorynych.Acp.JsonRpc.JsonRpcException>(error);
            var claim = MailboxStore.AcpClaimOf(recovered.Find("task")!)!;
            Assert.IsTrue(recovered.InterruptAcpClaimForTests(claim));
            var final = new MailboxStore(db).FindAssignment("task", permit.Parent)!;
            Assert.AreEqual("uncertain", (string?)final["delivery"]);
            Assert.AreEqual("cancelled", (string?)final["status"]);
        }
        else Assert.IsNull(error);
        Assert.IsEmpty(reports.List(permit.Parent).Items);
        lab.CheckDisk("stop before dispatch");
    }
}
