using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SpawnAssignmentStoreTests
{
    static SessionStore Open(string path, bool sqlite)
    {
        if (!sqlite) return new SessionStore(path);
        var database = Path.Combine(Path.GetDirectoryName(path)!, "gorynych.db");
        return new SessionStore(path, SqliteSessionBackend.Import(database, path));
    }

    static SessionStore OpenLimited(string path, bool sqlite)
    {
        var store = Open(path, sqlite); store.SpawnAssignmentCapacity = 1; return store;
    }
    static (SessionStore Store, string Path) New(bool sqlite)
    {
        var path = System.IO.Path.Combine(TestDirs.New(), "sessions.json"); var store = Open(path, sqlite);
        store.Update("child", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; }, durable: true);
        store.CommitSpawnAssignment("child", "assignment"); return (store, path);
    }

    [TestMethod]
    [DataRow("User", false)]
    [DataRow("User", true)]
    [DataRow("Delegation", false)]
    [DataRow("Delegation", true)]
    public void LinkedUserAndDelegationReportsCanCompleteSpawnAssignment(string causeName, bool sqlite)
    {
        var (store, _) = New(sqlite); var reports = new ReportStore(Path.Combine(TestDirs.New(), "reports"));
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        var id = reports.Reserve(new ReportIdentity("turn", "child", "parent", Enum.Parse<ReportCause>(causeName), AssignmentId: "assignment", AssignmentGeneration: generation)).ReportId;
        using (var capture = reports.OpenCapture(id)) { capture.Append("result"); capture.Seal("ended"); reports.Commit(id, capture); }
        var completed = reports.WithAssignmentReport(id, "child", "parent", "child", "assignment", generation, ReportCause.Spawn,
            () => store.TransitionSpawnAssignment("child", "assignment", "child", 1, "op", "completed", "done", id, generation));
        Assert.AreEqual(id, (string?)completed["outcomeReportId"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ParentCanCompleteAndRetry(bool sqlite)
    {
        var (store, _) = New(sqlite);
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        Assert.AreEqual("completed", (string?)store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "op", "completed", "done", generation: generation)["status"]);
        Assert.AreEqual("completed", (string?)store.RetrySpawnTransition("child", "assignment", "parent", 1, "op", "completed", "done", null, generation)!["status"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.RetrySpawnTransition("child", "assignment", "intruder", 1, "op", "completed", "done", null, generation));
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ContinuationClaimRejectsOldCancelledGenerationAfterReopen(bool sqlite)
    {
        var (store, _) = New(sqlite);
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        var calls = 0;
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", generation, () => { calls++; return true; }));
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: generation);
        Assert.IsFalse(store.ClaimSpawnContinuation("child", "parent", "assignment", generation, () => { calls++; return true; }));
        var reopened = store.ContinueSpawnAssignment("child", "parent");
        Assert.AreNotEqual(generation, (string?)reopened["generation"]);
        Assert.IsFalse(store.ClaimSpawnContinuation("child", "parent", "assignment", generation, () => { calls++; return true; }));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AcceptedMessageSurvivesSubsequentCompletion(bool sqlite)
    {
        var (store, _) = New(sqlite); var mailbox = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.AcceptSpawnContinuation("child", "parent", a => mailbox.Accept("queued", "parent", "child", "work", delegation: true, spawnAssignment: a));
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "done", "completed", "done", generation: generation);
        var prepared = store.PrepareSpawnContinuation("child", "parent", "assignment", (long)mailbox.Find("queued")!["sequence"]!)!;
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", (string)prepared["generation"]!, () => mailbox.TryMarkStarted("queued", "child")));
        mailbox.MarkDelivered("queued", "child"); Assert.AreEqual(true, (bool?)mailbox.Find("queued")!["delivered"]);
        var bound = store.FindSpawnAssignment("assignment", "child")!;
        Assert.AreEqual("open", (string?)bound["status"], "the delivered continuation must run under an open assignment");
        Assert.AreNotEqual(generation, (string?)bound["generation"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SecondMessageCannotSupersedeAcceptedGenerationAfterReopenFault(bool sqlite)
    {
        var (store, _) = New(sqlite); var mailbox = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        var old = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "done", "completed", "done", generation: old);
        var writer = store.WriteFile; store.WriteFile = (_, _, _) => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.AcceptSpawnContinuation("child", "parent", a => mailbox.Accept("first", "parent", "child", "one", delegation: true, spawnAssignment: a)));
        var first = mailbox.Find("first")!; store.WriteFile = writer;
        var second = store.AcceptSpawnContinuation("child", "parent", a => mailbox.Accept("second", "parent", "child", "two", delegation: true, spawnAssignment: a));
        Assert.AreEqual((string?)first["assignmentGeneration"], (string?)second["assignmentGeneration"]);
        CollectionAssert.AreEqual(new[] { "first", "second" }, mailbox.Read("child", 0, 10, true).Select(row => (string)row["id"]!).ToArray());
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", (string)first["assignmentGeneration"]!, () => mailbox.TryMarkStarted("first", "child"), (long)first["sequence"]!));
        mailbox.MarkDelivered("first", "child");
        Assert.AreEqual("second", (string?)mailbox.Read("child", 0, 10, true).Single()["id"]);
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", (string)second["assignmentGeneration"]!, () => mailbox.TryMarkStarted("second", "child"), (long)second["sequence"]!));
        mailbox.MarkDelivered("second", "child");
        Assert.AreEqual(0, mailbox.Read("child", 0, 10, true).Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedReopenLeavesAcceptedMailboxEntryAndRecoversOnClaim(bool sqlite)
    {
        var (store, _) = New(sqlite);
        var mailbox = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: generation);
        var writer = store.WriteFile;
        store.WriteFile = (_, _, _) => throw new IOException("reopen fault");
        Assert.ThrowsExactly<IOException>(() => store.AcceptSpawnContinuation("child", "parent", assignment =>
            mailbox.Accept("accepted", "parent", "child", "work", delegation: true, spawnAssignment: assignment)));
        var accepted = mailbox.Find("accepted")!;
        Assert.IsNotNull(accepted);
        Assert.AreEqual("cancelled", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        var resumedGeneration = (string)accepted["assignmentGeneration"]!;
        store.WriteFile = writer;
        var prepared = store.PrepareSpawnContinuation("child", "parent", "assignment", (long)accepted["sequence"]!)!;
        Assert.AreEqual(resumedGeneration, (string?)prepared["generation"]);
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", resumedGeneration,
            () => mailbox.TryMarkStarted("accepted", "child"), (long)accepted["sequence"]!));
        Assert.AreEqual("open", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        Assert.AreEqual(resumedGeneration, (string?)store.FindSpawnAssignment("assignment", "parent")!["generation"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AdmissionClaimAndOutcomeWritesAreCopyOnWrite(bool sqlite)
    {
        var (store, path) = New(sqlite); var saved = store.WriteFile;
        store.WriteFile = (_, _, _) => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        Assert.ThrowsExactly<IOException>(() => store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!));
        Assert.AreEqual("queued", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.AreEqual("queued", (string?)Open(path, sqlite).FindSpawnAssignment("assignment", "child")!["delivery"]);
        store.WriteFile = saved;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var recovered = Open(path, sqlite).FindSpawnAssignment("assignment", "child")!;
        Assert.AreEqual("cancelled", (string?)recovered["status"]); Assert.AreEqual("suppressed", (string?)recovered["delivery"]);
        Assert.IsNull(store.FindSpawnAssignment("assignment", "intruder"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RestartBeforeAndAfterClaimPreservesOutcomeAndNeverReclaims(bool sqlite)
    {
        var (store, path) = New(sqlite);
        store = Open(path, sqlite); store.ReconcileSpawnAssignments();
        Assert.AreEqual("not_started", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var (started, second) = New(sqlite);
        Assert.IsTrue(started.ClaimSpawnAssignment("child", "assignment", "prompt"));
        started.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)started.Get("child")!.SpawnAssignment!["generation"]!);
        started = Open(second, sqlite); started.ReconcileSpawnAssignments();
        Assert.AreEqual("uncertain", (string?)started.FindSpawnAssignment("assignment", "child")!["delivery"]);
        Assert.IsFalse(started.ClaimSpawnAssignment("child", "assignment", "prompt"));
        Assert.IsFalse(started.RecordSpawnDelivery("child", "wrong-prompt", "delivered"));
        Assert.IsTrue(started.RecordSpawnDelivery("child", "prompt", "delivered"));
        var after = Open(second, sqlite).FindSpawnAssignment("assignment", "parent")!;
        Assert.AreEqual("cancelled", (string?)after["status"]); Assert.AreEqual("delivered", (string?)after["delivery"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => started.TransitionSpawnAssignment("child", "assignment", "child", 2, "late", "completed", "done", generation: (string)started.Get("child")!.SpawnAssignment!["generation"]!));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RemovedChildRetainsHiddenAssignmentAndBoundedRetryReceipts(bool sqlite)
    {
        var (store, path) = New(sqlite);
        for (long revision = 1; revision <= 80; revision++)
            store.TransitionSpawnAssignment("child", "assignment", "child", revision, "op-" + revision,
                revision % 2 == 1 ? "blocked" : "open", revision % 2 == 1 ? "waiting" : "", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store.TransitionSpawnAssignment("child", "assignment", "parent", 81, "end", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store.Remove("child"); store.Flush(); store = Open(path, sqlite);
        Assert.IsTrue(store.Get("child")!.Deleted);
        Assert.AreEqual("cancelled", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        Assert.AreEqual(82L, (long)store.TransitionSpawnAssignment("child", "assignment", "parent", 81, "end", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!)["revision"]!);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TransitionSpawnAssignment("child", "assignment", "child", 1, "op-1", "blocked", "waiting", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!));
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RemovedChildCannotBeClaimedButItsAssignmentRemainsVisible(bool sqlite)
    {
        var (store, path) = New(sqlite); store.Remove("child");
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var recovered = Open(path, sqlite); Assert.IsTrue(recovered.Get("child")!.Deleted);
        Assert.AreEqual("not_started", (string?)recovered.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        recovered.ReconcileSpawnAssignments();
        Assert.AreEqual("not_started", (string?)recovered.FindSpawnAssignment("assignment", "parent")!["delivery"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CapacityAndEvictionAreAtomicAndDoNotRecreateOldAssignments(bool sqlite)
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        var store = OpenLimited(path, sqlite);
        store.Update("one", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.Update("two", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.CommitSpawnAssignment("one", "first");
        store.CommitSpawnAssignment("one", "first");
        Assert.ThrowsExactly<InvalidOperationException>(() => store.CommitSpawnAssignment("two", "second"));
        Assert.IsNull(store.Get("two")!.SpawnAssignment);
        store.TransitionSpawnAssignment("one", "first", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("one")!.SpawnAssignment!["generation"]!);
        var writer = store.WriteFile; store.WriteFile = (_, _, _) => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.CommitSpawnAssignment("two", "second"));
        Assert.IsNotNull(store.FindSpawnAssignment("first", "parent"));
        Assert.IsNull(store.FindSpawnAssignment("second", "parent"));
        store.WriteFile = writer; store.CommitSpawnAssignment("two", "second");
        Assert.IsNull(store.FindSpawnAssignment("first", "parent"));
        Assert.AreEqual("first", store.Get("one")!.SpawnAssignmentId);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.CommitSpawnAssignment("one", "first"));
        var recovered = Open(path, sqlite);
        Assert.IsNull(recovered.FindSpawnAssignment("first", "parent"));
        Assert.IsNotNull(recovered.FindSpawnAssignment("second", "parent"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UncertainBecomesNotStartedOnlyWithMatchingRecordedHostReceipt(bool sqlite)
    {
        var (store, path) = New(sqlite);
        Assert.IsTrue(store.ClaimSpawnAssignment("child", "assignment", "prompt", "report"));
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store = Open(path, sqlite); store.ReconcileSpawnAssignments();
        Assert.AreEqual("uncertain", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.IsFalse(store.RecordSpawnDelivery("child", "prompt", "not_started"));
        Assert.IsFalse(store.RecordProvenUnstartedSpawn("child", "other-prompt", "report"));
        Assert.IsFalse(store.RecordProvenUnstartedSpawn("child", "prompt", "other-report"));
        Assert.AreEqual("uncertain", (string?)store.FindSpawnAssignment("assignment", "child")!["delivery"]);
        Assert.IsTrue(store.RecordProvenUnstartedSpawn("child", "prompt", "report"));
        var recovered = Open(path, sqlite).FindSpawnAssignment("assignment", "parent")!;
        Assert.AreEqual("cancelled", (string?)recovered["status"]);
        Assert.AreEqual("not_started", (string?)recovered["delivery"]);
        Assert.AreEqual("report", (string?)recovered["hostRefusalReportId"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LateTerminalAfterSettledRecordEvictionIsNoOp(bool sqlite)
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json"); var store = OpenLimited(path, sqlite);
        store.Update("one", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.Update("two", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.CommitSpawnAssignment("one", "first"); store.ClaimSpawnAssignment("one", "first", "prompt", "report");
        store.RecordSpawnDelivery("one", "prompt", "delivered");
        store.TransitionSpawnAssignment("one", "first", "one", 1, "complete", "completed", "done", generation: (string)store.Get("one")!.SpawnAssignment!["generation"]!);
        store.CommitSpawnAssignment("two", "second");
        Assert.IsNull(store.FindSpawnAssignment("first", "parent"));
        Assert.IsFalse(store.RecordSpawnDelivery("one", "prompt", "delivered"));
        Assert.IsFalse(store.RecordProvenUnstartedSpawn("one", "prompt", "report"));
        Assert.IsFalse(store.RecordSpawnDelivery("missing", "prompt", "failed"));
        Assert.AreEqual("queued", (string?)Open(path, sqlite).FindSpawnAssignment("second", "parent")!["delivery"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RecreatedChildAndReusedSpawnIdRejectOldGenerationAndReport(bool sqlite)
    {
        var dir = TestDirs.New(); var path = System.IO.Path.Combine(dir, "sessions.json");
        var store = OpenLimited(path, sqlite);
        void Prepare(string child) => store.Update(child, "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        Prepare("child"); store.CommitSpawnAssignment("child", "same");
        var oldGeneration = (string)store.FindSpawnAssignment("same", "child")!["generation"]!;
        var reports = new ReportStore(System.IO.Path.Combine(dir, "reports"));
        string Publish(string turn, string generation)
        {
            var id = reports.Reserve(new ReportIdentity(turn, "child", "parent", ReportCause.Spawn,
                AssignmentId: "same", AssignmentGeneration: generation)).ReportId;
            using var capture = reports.OpenCapture(id); capture.Append("result"); capture.Seal("ended"); reports.Commit(id, capture); return id;
        }
        var oldReport = Publish("old", oldGeneration);
        store.ClaimSpawnAssignment("child", "same", "prompt"); store.RecordSpawnDelivery("child", "prompt", "delivered");
        store.TransitionSpawnAssignment("child", "same", "child", 1, "complete-old", "completed", "done", generation: oldGeneration);
        Prepare("filler"); store.CommitSpawnAssignment("filler", "filler-id");
        store.TransitionSpawnAssignment("filler", "filler-id", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("filler")!.SpawnAssignment!["generation"]!);
        store.Remove("child"); store = OpenLimited(path, sqlite);
        Prepare("child"); store.CommitSpawnAssignment("child", "same");
        var newGeneration = (string)store.FindSpawnAssignment("same", "child")!["generation"]!;
        Assert.AreNotEqual(oldGeneration, newGeneration);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TransitionSpawnAssignment("child", "same", "child", 1, "stale", "completed", "done", generation: oldGeneration));
        Assert.ThrowsExactly<InvalidOperationException>(() => reports.WithAssignmentReport(oldReport, "child", "parent", "child", "same", newGeneration,
            ReportCause.Spawn, () => store.TransitionSpawnAssignment("child", "same", "child", 1, "bad", "completed", "done", oldReport, newGeneration)));
        var freshReport = Publish("fresh", newGeneration);
        reports.WithAssignmentReport(freshReport, "child", "parent", "child", "same", newGeneration,
            ReportCause.Spawn, () => store.TransitionSpawnAssignment("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, newGeneration));
        store = Open(path, sqlite);
        Assert.AreEqual("completed", (string?)store.RetrySpawnTransition("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, newGeneration)!["status"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.RetrySpawnTransition("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, oldGeneration));
    }

}
