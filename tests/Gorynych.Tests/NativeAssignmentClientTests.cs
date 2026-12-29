using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeAssignmentClientTests
{
    readonly string db = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
    readonly string directory = TestDirs.New();
    int reportLimit = ReportStore.DefaultRecordLimit;
    int bodyLimit = ReportStore.DefaultBodyLimit;
    readonly NativeMailRoute pair = new(new("local", "claude-acp", "parent"), new("local", "codex-acp", "child"));

    (MailboxStore Box, ReportStore Reports, NativeAssignmentClient Client) Open()
    {
        var box = new MailboxStore(db);
        var reports = new ReportStore(directory, bodyLimit: bodyLimit, recordLimit: reportLimit, sqliteDatabase: db);
        return (box, reports, new(box, reports, pair));
    }

    MailboxStore.AcpClaim Start(string id, bool confirm)
    {
        var (box, _, worker) = Open();
        var task = worker.Delegate(pair.Sender, id, "same instruction");
        var permit = worker.Current(id);
        var claim = box.ClaimAcpHeadForTests(permit.Child, pair.Target.Agent, (long)task["sequence"]!, permit)!;
        Assert.IsNotNull(claim);
        Assert.IsTrue(box.RecordAcpReplyForTests(claim, "native-" + id));
        if (confirm) Assert.IsTrue(box.ConfirmAcpInsertionForTests(claim, "native-" + id));
        return claim;
    }

    static void ForceEviction(ReportStore reports)
    {
        var next = new ReportIdentity("pressure", "different", "parent", ReportCause.Native);
        var id = reports.Reserve(next).ReportId;
        reports.AbandonReservation(id, next);
    }

    [TestMethod]
    public void QueuedReportSurvivesCapacityPressureUntilNoticeIsSettled()
    {
        reportLimit = 1;
        var task = Start("work", confirm: true);
        var (_, reports, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.ReconcileNotice(task, id);
        Assert.ThrowsExactly<InvalidOperationException>(() => ForceEviction(reports));
        var cold = Open();
        var pending = cold.Box.Read(pair.Sender.Participant, 0, 5, true).Single();
        Assert.IsTrue(cold.Client.Ready(new(pair.Target, pair.Sender), id, pending));
        Assert.AreEqual("original", cold.Reports.Read(id, pair.Sender.Participant).Text);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AnEvictedResultCannotBecomeAnotherNotice(bool stale)
    {
        reportLimit = 1;
        var task = Start("work", confirm: true);
        var earlier = Open();
        var (box, reports, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.ReconcileNotice(task, id);
        var notice = box.Read(pair.Sender.Participant, 0, 5, true).Single();
        var claim = box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, (long)notice["sequence"]!, notice: id)!;
        Assert.IsTrue(box.RecordAcpReplyForTests(claim, "returned"));
        Assert.IsTrue(box.ConfirmAcpInsertionForTests(claim, "returned"));
        worker.ReconcileNotice(task, id);
        ForceEviction(reports);
        var cold = Open();
        Assert.IsEmpty(cold.Reports.List(pair.Sender.Participant).Items);
        var client = stale ? earlier.Client : cold.Client;
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            client.Publish(pair.Target, task, "native-work", "original"));
        Assert.IsEmpty(Open().Reports.List(pair.Sender.Participant).Items);
        Assert.HasCount(1, cold.Box.Read(pair.Sender.Participant, 0, 5));
        Assert.IsEmpty(cold.Box.Read(pair.Sender.Participant, 0, 5, true));
    }

    [TestMethod]
    [DataRow("mail-before")]
    [DataRow("mail-after")]
    [DataRow("report")]
    public void NotificationReceiptPrecedesEvictionAcrossBothStores(string cut)
    {
        reportLimit = 1;
        var task = Start("work", confirm: true);
        var (box, reports, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.ReconcileNotice(task, id);
        var notice = box.Read(pair.Sender.Participant, 0, 5, true).Single();
        var sequence = (long)notice["sequence"]!;
        Assert.IsNull(box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, sequence));
        Assert.IsNull(box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, sequence, notice: "other"));
        var wrong = notice.DeepClone().AsObject();
        wrong["sequence"] = sequence + 1;
        Assert.IsFalse(worker.Ready(new(pair.Target, pair.Sender), id, wrong));
        var claim = box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, sequence, notice: id)!;
        Assert.IsTrue(box.InterruptAcpClaimForTests(claim));
        static void Fail() => throw new IOException("lost commit response");
        switch (cut)
        {
            case "mail-before": box.SqliteForTests.BeforeCommitForTests = Fail; break;
            case "mail-after":
                box.SqliteForTests.AfterCommitForTests = Fail;
                box.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("unavailable");
                break;
            case "report": reports.SqliteForTests.BeforeCommitForTests = Fail; break;
        }
        Assert.ThrowsExactly<IOException>(() => worker.ReconcileNotice(task, id));
        var cold = Open();
        Assert.AreEqual(cut == "mail-before" ? null : id, (string?)cold.Box.Find("work")!["acpSubmission"]!["reportId"]);
        Assert.AreEqual("pending", cold.Reports.GetReport(id).Status);
        Assert.ThrowsExactly<InvalidOperationException>(() => ForceEviction(cold.Reports));
        cold.Client.ReconcileNotice(task, id);
        cold.Client.ReconcileNotice(task, id);
        Assert.AreEqual(id, (string?)cold.Box.Find("work")!["acpSubmission"]!["reportId"]);
        Assert.AreEqual("retained", cold.Reports.GetReport(id).Status);
        ForceEviction(cold.Reports);
        var after = Open();
        Assert.ThrowsExactly<InvalidOperationException>(() => after.Client.Publish(pair.Target, task, "native-work", "changed"));
        Assert.HasCount(1, after.Box.Read(pair.Sender.Participant, 0, 5));
        Assert.HasCount(1, after.Box.Read(pair.Target.Participant, 0, 5, true));
    }

    [TestMethod]
    public void NotificationKeepsTheAssignmentIfCancelledDuringReservation()
    {
        var task = Start("work", confirm: true);
        var (_, reports, worker) = Open();
        reports.BeforePublishForTests = _ => throw new IOException("lost report reservation");
        Assert.ThrowsExactly<IOException>(() => worker.Publish(pair.Target, task, "native-work", "original"));

        var stopped = Open();
        Assert.IsTrue((bool?)stopped.Box.Find(task.Id)!["acpSubmission"]!["reservingReport"] == true);
        Assert.IsEmpty(stopped.Reports.Inventory().Items);
        var permit = task.Assignment!;
        stopped.Box.TransitionAssignment(task.Id, permit.Parent, permit.Revision, "stop", "cancelled",
            "withdrawn", generation: permit.Generation);
        var cold = Open();
        cold.Box.AssignmentCapacityForTests = 1;
        Assert.ThrowsExactly<InvalidOperationException>(() => cold.Client.Delegate(pair.Sender, "new", "next"));
        Assert.AreEqual(permit.Generation, cold.Client.Current(task.Id).Generation);
        Assert.AreEqual("cancelled", (string?)cold.Box.FindAssignment(task.Id, permit.Parent)!["status"]);
        Assert.IsNull(cold.Box.Find("new"));
        Assert.IsEmpty(cold.Box.Read(permit.Parent, 0, 5, true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NotificationPreservesCompletedAssignmentUntilRelease(bool alternate)
    {
        var task = Start("work", confirm: true);
        var (_, _, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.Complete(pair.Target, task, id, "finish", "complete");
        worker.ReconcileNotice(task, id);
        if (alternate)
        {
            // The newer terminal assignment has no report in flight.
            var other = Start("other", confirm: true).Assignment!;
            Open().Box.TransitionAssignment(other.Id, other.Parent, other.Revision, "cancel", "cancelled",
                "withdrawn", generation: other.Generation);
        }

        var pressure = Open();
        int limit = alternate ? 2 : 1;
        pressure.Box.AssignmentCapacityForTests = limit;
        if (alternate) pressure.Client.Delegate(pair.Sender, "next", "new work");
        else
        {
            var refusal = Assert.ThrowsExactly<InvalidOperationException>(() => pressure.Client.Delegate(pair.Sender, "next", "new work"));
            StringAssert.Contains(refusal.Message, "Assignment storage is full");
        }

        var cold = Open();
        var notice = cold.Box.Read(pair.Sender.Participant, 0, 5, true).Single();
        Assert.IsTrue(cold.Client.Ready(new(pair.Target, pair.Sender), id, notice));
        Assert.AreEqual(task.Assignment!.Generation, cold.Client.Current(task.Id).Generation);
        Assert.AreEqual("completed", (string?)cold.Box.FindAssignment(task.Id, pair.Sender.Participant)!["status"]);
        if (alternate) Assert.IsNull(cold.Box.FindAssignment("other", pair.Sender.Participant));
        var delivery = cold.Box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent,
            (long)notice["sequence"]!, notice: id)!;
        Assert.IsTrue(cold.Box.RecordAcpReplyForTests(delivery, "returned"));
        Assert.IsTrue(cold.Box.ConfirmAcpInsertionForTests(delivery, "returned"));
        cold.Client.ReconcileNotice(task, id);
        Assert.AreEqual("retained", cold.Reports.GetReport(id).Status);
        cold.Box.AssignmentCapacityForTests = limit;
        cold.Client.Delegate(pair.Sender, "last", "unblocked");
        Assert.IsNull(cold.Box.FindAssignment(task.Id, pair.Sender.Participant));
        Assert.IsEmpty(cold.Box.Read(pair.Sender.Participant, 0, 5, true));
    }

    [TestMethod]
    public void NotificationCannotEvictItsSourceWhenOnlyOneLetterFits()
    {
        var task = Start("work", confirm: true);
        var (box, _, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        box.CapacityForTests = 1;
        Assert.ThrowsExactly<InvalidOperationException>(() => worker.ReconcileNotice(task, id));
        var cold = Open();
        Assert.AreEqual(task, MailboxStore.AcpClaimOf(cold.Box.Find("work")!));
        Assert.IsEmpty(cold.Box.Read(pair.Sender.Participant, 0, 5));
        cold.Client.ReconcileNotice(task, id);
        var notice = cold.Box.Read(pair.Sender.Participant, 0, 5, true).Single();
        Assert.IsTrue(cold.Client.Ready(new(pair.Target, pair.Sender), id, notice));
    }

    [TestMethod]
    [DataRow("pending")]
    [DataRow("observed")]
    [DataRow("interrupted")]
    public void NotificationKeepsTheNecessaryLettersAcrossQueuePressure(string phase)
    {
        var task = Start("work", confirm: true);
        var (box, _, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.ReconcileNotice(task, id);
        var notice = box.Read(pair.Sender.Participant, 0, 5, true).Single();
        var sequence = (long)notice["sequence"]!;
        if (phase != "pending")
        {
            var claim = box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, sequence, notice: id)!;
            if (phase == "interrupted") Assert.IsTrue(box.InterruptAcpClaimForTests(claim));
            else
            {
                Assert.IsTrue(box.RecordAcpReplyForTests(claim, "returned"));
                Assert.IsTrue(box.ConfirmAcpInsertionForTests(claim, "returned"));
            }
        }

        var cold = Open();
        cold.Box.CapacityForTests = phase == "interrupted" ? 3 : 2;
        void Accept(string key) => cold.Box.Accept(key, "sender", "recipient", "a different letter");
        Assert.ThrowsExactly<InvalidOperationException>(() => Accept("other"));
        if (phase == "pending")
        {
            Assert.IsTrue(cold.Client.Ready(new(pair.Target, pair.Sender), id, notice));
            return;
        }
        cold.Client.ReconcileNotice(task, id);
        Assert.AreEqual("retained", cold.Reports.GetReport(id).Status);
        Accept("other");
        Accept("more");
        Assert.IsNull(cold.Box.Find("work"));
        Assert.IsNull(cold.Box.Find("report-" + id));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            cold.Client.Publish(pair.Target, task, "native-work", "original"));
    }

    void RejectCompetingLetter()
    {
        var other = new MailboxStore(db, capacity: 1);
        Assert.ThrowsExactly<InvalidOperationException>(() => other.Accept("other", "sender", "recipient", "different"));
        Assert.IsNotNull(other.Find("work"));
        Assert.IsNull(other.Find("other"));
    }

    [TestMethod]
    public void NotificationReservesTheSourceBeforePublishingTheReservation()
    {
        var task = Start("work", confirm: true);
        var (_, reports, worker) = Open();
        bool observed = false;
        reports.BeforePublishForTests = rows =>
        {
            if (observed) return;
            Assert.AreEqual("reserved", (string?)rows.Single()!["status"]);
            RejectCompetingLetter();
            observed = true;
        };
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        Assert.IsTrue(observed);
        Assert.AreEqual(id, reports.List(pair.Sender.Participant).Items.Single().ReportId);
        worker.ReconcileNotice(task, id);
    }

    [TestMethod]
    public void InvalidResultDoesNotStartEitherReservation()
    {
        bodyLimit = 4;
        var task = Start("work", confirm: true);
        var (box, reports, worker) = Open();
        string Publish(string text) => worker.Publish(pair.Target, task, "native-work", text);
        Assert.ThrowsExactly<ArgumentException>(() => Publish("éé!"));
        Assert.IsEmpty(reports.Inventory().Items);
        Assert.Throws<ArgumentException>(() => Publish("\uD800"));
        Assert.IsEmpty(reports.Inventory().Items);
        var row = box.Find("work")!;
        Assert.IsNull(row["acpSubmission"]!["reservingReport"]);
        Assert.IsNull(row["acpSubmission"]!["pendingReport"]);
        var id = Publish("éé");
        Assert.AreEqual("éé", reports.Read(id, pair.Sender.Participant).Text);
    }

    [TestMethod]
    public void ReportCapacityRefusalDoesNotPinAnUnadmittedPublication()
    {
        reportLimit = 1;
        var task = Start("work", confirm: true);
        var (_, reports, worker) = Open();
        var other = new ReportIdentity("another", "different", "parent", ReportCause.Native);
        var id = reports.Reserve(other).ReportId;
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            worker.Publish(pair.Target, task, "native-work", "original"));
        reports.AbandonReservation(id, other);
        var next = new MailboxStore(db, capacity: 1);
        next.Accept("other", "sender", "recipient", "different");
        Assert.IsNull(next.Find("work"));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            worker.Publish(pair.Target, task, "native-work", "original"));
        Assert.IsEmpty(reports.Inventory().Items);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NotificationRestoresReservationAfterLosingTheFirstPinWrite(bool committed)
    {
        var task = Start("work", confirm: true);
        var (box, _, worker) = Open();
        // First hold the source. Interrupt the following binding of its report ID.
        int writes = 0;
        void Fail()
        {
            if (++writes == 2) throw new IOException("lost result association");
        }
        if (committed)
        {
            box.SqliteForTests.AfterCommitForTests = Fail;
            box.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("unknown");
        }
        else box.SqliteForTests.BeforeCommitForTests = Fail;
        Assert.ThrowsExactly<IOException>(() => worker.Publish(pair.Target, task, "native-work", "original"));

        var cold = Open();
        RejectCompetingLetter();
        var prior = (string?)cold.Box.Find("work")!["acpSubmission"]!["pendingReport"];
        Assert.AreEqual(committed, prior is not null);
        Assert.AreEqual(!committed, (bool?)cold.Box.Find("work")!["acpSubmission"]!["reservingReport"] == true);
        var id = cold.Client.Publish(pair.Target, task, "native-work", "original");
        if (committed) Assert.AreEqual(prior, id);
        Assert.IsNull(cold.Box.Find("work")!["acpSubmission"]!["reservingReport"]);
        cold.Client.ReconcileNotice(task, id);
        Assert.AreEqual(id, (string?)cold.Box.Find("work")!["acpSubmission"]!["pendingReport"]);
        Assert.HasCount(1, cold.Box.Read(pair.Sender.Participant, 0, 5, true));
        Assert.HasCount(1, cold.Reports.List(pair.Sender.Participant).Items);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NotificationReleasesOnlyTheReceiptedSourceAfterAnInterruptedCleanup(bool evicted)
    {
        reportLimit = 1;
        var task = Start("work", confirm: true);
        var (box, reports, worker) = Open();
        var id = worker.Publish(pair.Target, task, "native-work", "original");
        worker.ReconcileNotice(task, id);
        var notice = box.Read(pair.Sender.Participant, 0, 5, true).Single();
        var sequence = (long)notice["sequence"]!;
        var claim = box.ClaimAcpHeadForTests(pair.Sender.Participant, pair.Sender.Agent, sequence, notice: id)!;
        Assert.IsTrue(box.RecordAcpReplyForTests(claim, "returned"));
        Assert.IsTrue(box.ConfirmAcpInsertionForTests(claim, "returned"));
        int writes = 0;
        box.SqliteForTests.BeforeCommitForTests = () =>
        {
            if (++writes == 2) throw new IOException("release failed");
        };
        Assert.ThrowsExactly<IOException>(() => worker.ReconcileNotice(task, id));
        Assert.AreEqual("retained", reports.GetReport(id).Status);
        if (evicted) ForceEviction(reports);

        var cold = Open();
        cold.Box.CapacityForTests = 2;
        cold.Box.Accept("other", "sender", "recipient", "different");
        Assert.IsNull(cold.Box.Find("report-" + id));
        Assert.AreEqual(id, (string?)cold.Box.Find("work")!["acpSubmission"]!["pendingReport"]);
        Assert.IsFalse(cold.Box.ReleaseAcpReportForTests(task, "wrong-report"));
        cold.Client.ReconcileNotice(task, id);
        cold.Client.ReconcileNotice(task, id);
        Assert.IsNull(cold.Box.Find("work")!["acpSubmission"]!["pendingReport"]);
        Assert.AreEqual(id, (string?)cold.Box.Find("work")!["acpSubmission"]!["reportId"]);
        Assert.IsEmpty(cold.Box.Read(pair.Sender.Participant, 0, 5));
        cold.Box.Accept("further", "sender", "recipient", "different");
        Assert.IsNull(cold.Box.Find("work"));
    }

    [TestMethod]
    public void PlainDeliveryCannotEscalateOrReuseAnOldAssignmentRevision()
    {
        var (box, _, worker) = Open();
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => worker.Delegate(pair.Target, "work", "task"));
        Assert.ThrowsExactly<InvalidOperationException>(() => worker.Delegate(pair.Sender, "report-old", "task"));
        var row = worker.Delegate(pair.Sender, "work", "task");
        var seq = (long)row["sequence"]!;
        var task = worker.Current("work");
        Assert.IsNull(box.ClaimAcpHeadForTests(task.Child, pair.Target.Agent, seq));
        Assert.IsNull(box.ClaimAcpHeadForTests(task.Child, pair.Target.Agent, seq, task with { Parent = "other" }));
        Assert.IsNull(box.ClaimAcpHeadForTests(task.Child, pair.Target.Agent, seq, task with { Generation = "old" }));
        box.TransitionAssignment(task.Id, task.Child, 1, "b", "blocked", "paused", generation: task.Generation);
        box.TransitionAssignment(task.Id, task.Child, 2, "o", "open", "", generation: task.Generation);
        Assert.IsNull(box.ClaimAcpHeadForTests(task.Child, pair.Target.Agent, seq, task));
        var revised = worker.Current("work");
        Assert.AreEqual(3L, revised.Revision);
        var claim = box.ClaimAcpHeadForTests(task.Child, pair.Target.Agent, seq, revised);
        Assert.IsNotNull(claim);
        Assert.IsFalse(box.RecordAcpReplyForTests(claim with { Assignment = task }, "native"));
        var cold = Open();
        Assert.AreEqual(claim, MailboxStore.AcpClaimOf(cold.Box.Find("work")!));
        Assert.IsTrue(cold.Box.InterruptAcpClaimForTests(claim));
        Assert.ThrowsExactly<InvalidOperationException>(() => cold.Client.Publish(pair.Target, claim, "native", "result"));
        Assert.AreEqual("uncertain", (string?)cold.Box.FindAssignment("work", task.Child)!["delivery"]);
        Assert.IsEmpty(cold.Reports.List(task.Parent).Items);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void InputObservationAndAssignmentDeliveryCommitTogether(bool committed)
    {
        var claim = Start("work", confirm: false);
        var (box, _, _) = Open();
        static void Fail() => throw new IOException("lost commit response");
        if (committed)
        {
            box.SqliteForTests.AfterCommitForTests = Fail;
            box.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("unavailable");
        }
        else box.SqliteForTests.BeforeCommitForTests = Fail;
        Assert.ThrowsExactly<IOException>(() => box.ConfirmAcpInsertionForTests(claim, "native-work"));
        var cold = Open();
        Assert.AreEqual(committed, (bool)cold.Box.Find("work")!["delivered"]!);
        Assert.AreEqual(committed ? "delivered" : "started",
            (string?)cold.Box.FindAssignment("work", pair.Target.Participant)!["delivery"]);
        Assert.IsNull(cold.Box.ClaimAcpHeadForTests(claim.Recipient, claim.Agent, claim.Sequence, claim.Assignment));
        Assert.IsTrue(cold.Box.ConfirmAcpInsertionForTests(claim, "native-work"));
        Assert.AreEqual("delivered", (string?)Open().Box.FindAssignment("work", pair.Target.Participant)!["delivery"]);
    }

    [TestMethod]
    public void AssignmentResultsRequireTheExactParentChildAttemptAndNativeInput()
    {
        var one = Start("one", confirm: true);
        var two = Start("two", confirm: true);
        var (_, reports, worker) = Open();
        string Publish(MailboxStore.AcpClaim claim, string user = "native-one", string result = "résultat") =>
            worker.Publish(pair.Target, claim, user, result);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => worker.Publish(pair.Sender, one, "native-one", "text"));
        Assert.ThrowsExactly<InvalidOperationException>(() => Publish(one, "native-two"));
        Assert.ThrowsExactly<InvalidOperationException>(() => Publish(one with { Assignment = two.Assignment }));
        Assert.ThrowsExactly<InvalidOperationException>(() => Publish(one with { Key = two.Key }));
        Assert.ThrowsExactly<InvalidOperationException>(() => Publish(one with { Agent = pair.Sender.Agent }));
        Assert.IsEmpty(reports.List(pair.Sender.Participant).Items);
        var id = Publish(one);
        Assert.AreEqual(id, Publish(one));
        Assert.ThrowsExactly<InvalidOperationException>(() => Publish(one, result: "different"));
        Assert.ThrowsExactly<InvalidOperationException>(() => worker.ReconcileNotice(two, id));
        Assert.ThrowsExactly<InvalidOperationException>(() => worker.Complete(pair.Target, two, id, "op", "done"));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => worker.Complete(pair.Sender, one, id, "op", "done"));
        var wrong = pair.Sender with { Agent = pair.Target.Agent };
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => reports.Read(id, wrong.Participant));
        Assert.IsEmpty(reports.List(wrong.Participant).Items);
        Assert.AreEqual("résultat", reports.Read(id, pair.Sender.Participant).Text);
        var other = Publish(two, "native-two");
        Assert.AreNotEqual(id, other);
        Assert.HasCount(2, reports.List(pair.Sender.Participant).Items);
        worker.Complete(pair.Target, one, id, "op", "done");
        var cold = Open();
        Assert.ThrowsExactly<InvalidOperationException>(() => cold.Client.Complete(pair.Target, one, id, "op", "different"));
        Assert.AreEqual("open", (string?)cold.Box.FindAssignment("two", pair.Target.Participant)!["status"]);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void PublicationRecoversTheSameExplicitResult(int at)
    {
        var attempt = Start("work", confirm: true);
        var (_, reports, worker) = Open();
        int writes = 0;
        reports.SqliteForTests.BeforeCommitForTests = () =>
        {
            if (++writes == at) throw new IOException("publication interrupted");
        };
        const string body = "Résultat — 結果 🧭";
        Assert.ThrowsExactly<IOException>(() => worker.Publish(pair.Target, attempt, "native-work", body));
        var cold = Open();
        RejectCompetingLetter();
        if (at > 1)
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                cold.Client.Publish(pair.Target, attempt, "native-work", "substituted"));
        }
        var id = cold.Client.Publish(pair.Target, attempt, "native-work", body);
        Assert.IsTrue(cold.Reports.GetReport(id).ProducerAck);
        cold.Client.ReconcileNotice(attempt, id);
        var after = Open();
        Assert.AreEqual(body, after.Reports.Read(id, pair.Sender.Participant).Text);
        Assert.HasCount(1, after.Reports.List(pair.Sender.Participant).Items);
        Assert.HasCount(1, after.Box.Read(pair.Sender.Participant, 0, 10, true));
    }
}
