using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SpawnAssignmentStoreTests
{
    static SessionStore Open(string path)
    {
        var database = Path.Combine(Path.GetDirectoryName(path)!, "gorynych.db");
        return new SessionStore(SqliteSessionBackend.Import(database, path));
    }

    static SessionStore OpenLimited(string path)
    {
        var store = Open(path); store.SpawnAssignmentCapacity = 1; return store;
    }
    static (SessionStore Store, string Path) New()
    {
        var path = System.IO.Path.Combine(TestDirs.New(), "sessions.json"); var store = Open(path);
        store.Update("child", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; }, durable: true);
        store.CommitSpawnAssignment("child", "assignment"); return (store, path);
    }

    [TestMethod]
    [DataRow("User")]
    [DataRow("Delegation")]
    public void LinkedUserAndDelegationReportsCanCompleteSpawnAssignment(string causeName)
    {
        var (store, _) = New(); var reports = new ReportStore(Path.Combine(TestDirs.New(), "reports"));
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        var id = reports.Reserve(new ReportIdentity("turn", "child", "parent", Enum.Parse<ReportCause>(causeName), AssignmentId: "assignment", AssignmentGeneration: generation)).ReportId;
        using (var capture = reports.OpenCapture(id)) { capture.Append("result"); capture.Seal("ended"); reports.Commit(id, capture); }
        var completed = reports.WithAssignmentReport(id, "child", "parent", "child", "assignment", generation, ReportCause.Spawn,
            () => store.TransitionSpawnAssignment("child", "assignment", "child", 1, "op", "completed", "done", id, generation));
        Assert.AreEqual(id, (string?)completed["outcomeReportId"]);
    }

    [TestMethod]
    public void ParentCanCompleteAndRetry()
    {
        var (store, _) = New();
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        Assert.AreEqual("completed", (string?)store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "op", "completed", "done", generation: generation)["status"]);
        Assert.AreEqual("completed", (string?)store.RetrySpawnTransition("child", "assignment", "parent", 1, "op", "completed", "done", null, generation)!["status"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.RetrySpawnTransition("child", "assignment", "intruder", 1, "op", "completed", "done", null, generation));
    }
    [TestMethod]
    public void ContinuationClaimRejectsOldCancelledGenerationAfterReopen()
    {
        var (store, _) = New();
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
    [DataRow("completed")]
    [DataRow("failed")]
    public void ReportSnapshotAcceptsTerminalGenerationButRejectsItAfterReopen(string outcome)
    {
        var (store, _) = New();
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "child", 1, "finish", outcome, "done", generation: generation);
        Assert.IsTrue(store.WithCurrentSpawnAssignment("child", "parent", "assignment", generation, state =>
        {
            Assert.AreEqual(outcome, (string?)state["status"]);
            Assert.AreEqual("done", (string?)state["summary"]);
            Assert.AreEqual(2L, (long?)state["revision"]);
            return true;
        }));
        store.ContinueSpawnAssignment("child", "parent");
        Assert.IsFalse(store.WithCurrentSpawnAssignment("child", "parent", "assignment", generation, _ => true));
    }

    [TestMethod]
    public void AcceptedMessageSurvivesSubsequentCompletion()
    {
        var (store, _) = New(); var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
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
    public void SecondMessageCannotSupersedeAcceptedGenerationAfterReopenFault()
    {
        var (store, _) = New(); var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        var old = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "done", "completed", "done", generation: old);
        var writer = store.BeforeWriteForTests; store.BeforeWriteForTests = _ => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.AcceptSpawnContinuation("child", "parent", a => mailbox.Accept("first", "parent", "child", "one", delegation: true, spawnAssignment: a)));
        var first = mailbox.Find("first")!; store.BeforeWriteForTests = writer;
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
    public void FailedReopenLeavesAcceptedMailboxEntryAndRecoversOnClaim()
    {
        var (store, _) = New();
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: generation);
        var writer = store.BeforeWriteForTests;
        store.BeforeWriteForTests = _ => throw new IOException("reopen fault");
        Assert.ThrowsExactly<IOException>(() => store.AcceptSpawnContinuation("child", "parent", assignment =>
            mailbox.Accept("accepted", "parent", "child", "work", delegation: true, spawnAssignment: assignment)));
        var accepted = mailbox.Find("accepted")!;
        Assert.IsNotNull(accepted);
        Assert.AreEqual("cancelled", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        var resumedGeneration = (string)accepted["assignmentGeneration"]!;
        store.BeforeWriteForTests = writer;
        var prepared = store.PrepareSpawnContinuation("child", "parent", "assignment", (long)accepted["sequence"]!)!;
        Assert.AreEqual(resumedGeneration, (string?)prepared["generation"]);
        Assert.IsTrue(store.ClaimSpawnContinuation("child", "parent", "assignment", resumedGeneration,
            () => mailbox.TryMarkStarted("accepted", "child"), (long)accepted["sequence"]!));
        Assert.AreEqual("open", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        Assert.AreEqual(resumedGeneration, (string?)store.FindSpawnAssignment("assignment", "parent")!["generation"]);
    }

    [TestMethod]
    public void AdmissionClaimAndOutcomeWritesAreCopyOnWrite()
    {
        var (store, path) = New(); var saved = store.BeforeWriteForTests;
        store.BeforeWriteForTests = _ => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        Assert.ThrowsExactly<IOException>(() => store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!));
        Assert.AreEqual("queued", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.AreEqual("queued", (string?)Open(path).FindSpawnAssignment("assignment", "child")!["delivery"]);
        store.BeforeWriteForTests = saved;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var recovered = Open(path).FindSpawnAssignment("assignment", "child")!;
        Assert.AreEqual("cancelled", (string?)recovered["status"]); Assert.AreEqual("suppressed", (string?)recovered["delivery"]);
        Assert.IsNull(store.FindSpawnAssignment("assignment", "intruder"));
    }

    [TestMethod]
    public void RestartBeforeAndAfterClaimPreservesOutcomeAndNeverReclaims()
    {
        var (store, path) = New();
        store = Open(path); store.ReconcileSpawnAssignments();
        Assert.AreEqual("not_started", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var (started, second) = New();
        Assert.IsTrue(started.ClaimSpawnAssignment("child", "assignment", "prompt"));
        started.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)started.Get("child")!.SpawnAssignment!["generation"]!);
        started = Open(second); started.ReconcileSpawnAssignments();
        Assert.AreEqual("uncertain", (string?)started.FindSpawnAssignment("assignment", "child")!["delivery"]);
        Assert.IsFalse(started.ClaimSpawnAssignment("child", "assignment", "prompt"));
        Assert.IsFalse(started.RecordSpawnDelivery("child", "wrong-prompt", "delivered"));
        Assert.IsTrue(started.RecordSpawnDelivery("child", "prompt", "delivered"));
        var after = Open(second).FindSpawnAssignment("assignment", "parent")!;
        Assert.AreEqual("cancelled", (string?)after["status"]); Assert.AreEqual("delivered", (string?)after["delivery"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => started.TransitionSpawnAssignment("child", "assignment", "child", 2, "late", "completed", "done", generation: (string)started.Get("child")!.SpawnAssignment!["generation"]!));
    }

    [TestMethod]
    public void RemovedChildRetainsHiddenAssignmentAndBoundedRetryReceipts()
    {
        var (store, path) = New();
        for (long revision = 1; revision <= 80; revision++)
            store.TransitionSpawnAssignment("child", "assignment", "child", revision, "op-" + revision,
                revision % 2 == 1 ? "blocked" : "open", revision % 2 == 1 ? "waiting" : "", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store.TransitionSpawnAssignment("child", "assignment", "parent", 81, "end", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store.Remove("child"); store.Flush(); store = Open(path);
        Assert.IsTrue(store.Get("child")!.Deleted);
        Assert.AreEqual("cancelled", (string?)store.FindSpawnAssignment("assignment", "parent")!["status"]);
        Assert.AreEqual(82L, (long)store.TransitionSpawnAssignment("child", "assignment", "parent", 81, "end", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!)["revision"]!);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TransitionSpawnAssignment("child", "assignment", "child", 1, "op-1", "blocked", "waiting", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!));
    }
    [TestMethod]
    public void RemovedChildCannotBeClaimedButItsAssignmentRemainsVisible()
    {
        var (store, path) = New(); store.Remove("child");
        Assert.IsFalse(store.ClaimSpawnAssignment("child", "assignment", "prompt"));
        var recovered = Open(path); Assert.IsTrue(recovered.Get("child")!.Deleted);
        Assert.AreEqual("not_started", (string?)recovered.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        recovered.ReconcileSpawnAssignments();
        Assert.AreEqual("not_started", (string?)recovered.FindSpawnAssignment("assignment", "parent")!["delivery"]);
    }

    [TestMethod]
    public void OriginEnrichmentIsMonotonicAndIndependentOfContinuation()
    {
        var (store, path) = New();
        var generation = (string)store.Get("child")!.SpawnAssignment!["generation"]!;
        var initial = new SpawnOrigin("child", "parent", "assignment", generation, null, null, null, null);
        Assert.AreEqual(initial, Open(path).ReadSpawnOrigin("child"));
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: generation);
        var next = store.ContinueSpawnAssignment("child", "parent");
        Assert.AreNotEqual(generation, (string?)next["generation"]);
        var tool = initial with { NativeToolCallId = "tool", ToolEvidenceSource = "rawOutput" };
        Assert.AreEqual(SpawnOriginResult.Unknown, store.TryRecordSpawnOrigin(tool with { ToolEvidenceSource = null }));
        Assert.AreEqual(SpawnOriginResult.Unknown, store.TryRecordSpawnOrigin(tool with { ChildId = "missing" }));
        Assert.AreEqual(SpawnOriginResult.Recorded, store.TryRecordSpawnOrigin(tool));
        Assert.AreEqual(SpawnOriginResult.AlreadyRecorded, store.TryRecordSpawnOrigin(initial));
        Assert.AreEqual(SpawnOriginResult.AlreadyRecorded, store.TryRecordSpawnOrigin(tool));
        var full = tool with { ParentRoute = "root", ParentExecutionId = "execution" };
        foreach (var conflict in new[] { full with { ParentId = "other" }, full with { AssignmentId = "other" },
            full with { Generation = (string)next["generation"]! }, full with { NativeToolCallId = "other" },
            full with { ToolEvidenceSource = "other" } })
            Assert.AreEqual(SpawnOriginResult.Conflict, store.TryRecordSpawnOrigin(conflict));
        Assert.AreEqual(tool, Open(path).ReadSpawnOrigin("child"));
        Assert.AreEqual(SpawnOriginResult.Recorded, store.TryRecordSpawnOrigin(initial with { ParentRoute = "root", ParentExecutionId = "execution" }));
        Assert.AreEqual(full, Open(path).ReadSpawnOrigin("child"));
    }

    [TestMethod]
    public void OriginWriteFailureRollsBackCreationAndEnrichment()
    {
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "sessions.json");
        var store = Open(path);
        store.Update("child", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; }, durable: true);
        void Sql(string sql)
        {
            using var db = StorageDatabase.Open(Path.Combine(dir, "gorynych.db"));
            StorageDatabase.Execute(db, sql);
        }
        Sql("CREATE TRIGGER fail_origin BEFORE INSERT ON spawn_origins BEGIN SELECT RAISE(ABORT,'fault'); END;");
        Assert.ThrowsExactly<IOException>(() => store.CommitSpawnAssignment("child", "assignment"));
        Assert.IsTrue(store.Get("child")!.Draft);
        Assert.IsNull(Open(path).Get("child")!.SpawnAssignment);
        Assert.IsNull(store.ReadSpawnOrigin("child"));
        Sql("DROP TRIGGER fail_origin");
        store.CommitSpawnAssignment("child", "assignment");
        var original = store.ReadSpawnOrigin("child")!;
        Sql("CREATE TRIGGER fail_update BEFORE UPDATE ON spawn_origins BEGIN SELECT RAISE(ABORT,'fault'); END;");
        Assert.ThrowsExactly<IOException>(() => store.TryRecordSpawnOrigin(original with { ParentRoute = "root" }));
        Assert.AreEqual(original, Open(path).ReadSpawnOrigin("child"));
    }

    [TestMethod]
    public void ADeletedChildWithAnOutstandingAssignmentRemainsHiddenAfterLateEvidence()
    {
        var (store, path) = New();
        var original = store.ReadSpawnOrigin("child")!;
        store.Remove("child");
        var recovered = Open(path);
        var evidence = original with { NativeToolCallId = "tool", ToolEvidenceSource = "native" };
        Assert.AreEqual(SpawnOriginResult.Recorded, recovered.TryRecordSpawnOrigin(evidence));
        var after = Open(path);
        Assert.IsTrue(after.Get("child")!.Deleted);
        Assert.IsFalse(after.Get("child")!.Listed);
        Assert.AreEqual("not_started", (string?)after.Get("child")!.SpawnAssignment!["delivery"]);
        Assert.AreEqual(evidence, after.ReadSpawnOrigin("child", original.Generation));
    }

    [TestMethod]
    public void HistoricalOriginCannotBecomeTheOriginOfAReusedChild()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        var store = OpenLimited(path);
        store.Update("parent", "fake", _ => { });
        void Spawn(string child, string assignment)
        {
            store.Update(child, "fake", r => r.ParentSessionId = "parent");
            store.CommitSpawnAssignment(child, assignment);
            store.TransitionSpawnAssignment(child, assignment, "parent", 1, "cancel", "cancelled", "stop",
                generation: store.ReadSpawnOrigin(child)!.Generation);
        }
        Spawn("child", "same");
        var original = store.ReadSpawnOrigin("child")!;
        Spawn("other", "filler");
        Assert.IsNull(store.Get("child")!.SpawnAssignment);
        Assert.AreEqual(original, Open(path).ReadSpawnOrigin("child"));
        store.Remove("child");
        store = OpenLimited(path);
        Assert.IsNull(store.Get("child"));
        Assert.IsNull(store.ReadSpawnOrigin("child"));
        Assert.AreEqual(original, store.ReadSpawnOrigin("child", original.Generation));
        Spawn("child", "same");
        var fresh = store.ReadSpawnOrigin("child")!;
        Assert.AreNotEqual(original.Generation, fresh.Generation);
        var late = original with { NativeToolCallId = "old", ToolEvidenceSource = "native" };
        Assert.AreEqual(SpawnOriginResult.Recorded, store.TryRecordSpawnOrigin(late));
        Assert.AreEqual(fresh, Open(path).ReadSpawnOrigin("child"));
        Assert.AreEqual(late, store.ReadSpawnOrigin("child", original.Generation));
        store.Remove("parent");
        Assert.IsNull(Open(path).ReadSpawnOrigin("child", original.Generation));
        Assert.AreEqual(fresh, store.ReadSpawnOrigin("child"));
    }

    [TestMethod]
    public void CapacityAndEvictionAreAtomicAndDoNotRecreateOldAssignments()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        var store = OpenLimited(path);
        store.Update("one", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.Update("two", "fake", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        store.CommitSpawnAssignment("one", "first");
        store.CommitSpawnAssignment("one", "first");
        Assert.ThrowsExactly<InvalidOperationException>(() => store.CommitSpawnAssignment("two", "second"));
        Assert.IsNull(store.Get("two")!.SpawnAssignment);
        store.TransitionSpawnAssignment("one", "first", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("one")!.SpawnAssignment!["generation"]!);
        var writer = store.BeforeWriteForTests; store.BeforeWriteForTests = _ => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => store.CommitSpawnAssignment("two", "second"));
        Assert.IsNotNull(store.FindSpawnAssignment("first", "parent"));
        Assert.IsNull(store.FindSpawnAssignment("second", "parent"));
        store.BeforeWriteForTests = writer; store.CommitSpawnAssignment("two", "second");
        Assert.IsNull(store.FindSpawnAssignment("first", "parent"));
        Assert.AreEqual("first", store.Get("one")!.SpawnAssignmentId);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.CommitSpawnAssignment("one", "first"));
        var recovered = Open(path);
        Assert.IsNull(recovered.FindSpawnAssignment("first", "parent"));
        Assert.IsNotNull(recovered.FindSpawnAssignment("second", "parent"));
    }

    [TestMethod]
    public void UncertainBecomesNotStartedOnlyWithMatchingRecordedHostReceipt()
    {
        var (store, path) = New();
        Assert.IsTrue(store.ClaimSpawnAssignment("child", "assignment", "prompt", "report"));
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "cancel", "cancelled", "stop", generation: (string)store.Get("child")!.SpawnAssignment!["generation"]!);
        store = Open(path); store.ReconcileSpawnAssignments();
        Assert.AreEqual("uncertain", (string?)store.FindSpawnAssignment("assignment", "parent")!["delivery"]);
        Assert.IsFalse(store.RecordSpawnDelivery("child", "prompt", "not_started"));
        Assert.IsFalse(store.RecordProvenUnstartedSpawn("child", "other-prompt", "report"));
        Assert.IsFalse(store.RecordProvenUnstartedSpawn("child", "prompt", "other-report"));
        Assert.AreEqual("uncertain", (string?)store.FindSpawnAssignment("assignment", "child")!["delivery"]);
        Assert.IsTrue(store.RecordProvenUnstartedSpawn("child", "prompt", "report"));
        var recovered = Open(path).FindSpawnAssignment("assignment", "parent")!;
        Assert.AreEqual("cancelled", (string?)recovered["status"]);
        Assert.AreEqual("not_started", (string?)recovered["delivery"]);
        Assert.AreEqual("report", (string?)recovered["hostRefusalReportId"]);
    }

    [TestMethod]
    public void LateTerminalAfterSettledRecordEvictionIsNoOp()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json"); var store = OpenLimited(path);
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
        Assert.AreEqual("queued", (string?)Open(path).FindSpawnAssignment("second", "parent")!["delivery"]);
    }

    [TestMethod]
    public void RecreatedChildAndReusedSpawnIdRejectOldGenerationAndReport()
    {
        var dir = TestDirs.New(); var path = System.IO.Path.Combine(dir, "sessions.json");
        var store = OpenLimited(path);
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
        store.Remove("child"); store = OpenLimited(path);
        Prepare("child"); store.CommitSpawnAssignment("child", "same");
        var newGeneration = (string)store.FindSpawnAssignment("same", "child")!["generation"]!;
        Assert.AreNotEqual(oldGeneration, newGeneration);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TransitionSpawnAssignment("child", "same", "child", 1, "stale", "completed", "done", generation: oldGeneration));
        Assert.ThrowsExactly<InvalidOperationException>(() => reports.WithAssignmentReport(oldReport, "child", "parent", "child", "same", newGeneration,
            ReportCause.Spawn, () => store.TransitionSpawnAssignment("child", "same", "child", 1, "bad", "completed", "done", oldReport, newGeneration)));
        var freshReport = Publish("fresh", newGeneration);
        reports.WithAssignmentReport(freshReport, "child", "parent", "child", "same", newGeneration,
            ReportCause.Spawn, () => store.TransitionSpawnAssignment("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, newGeneration));
        store = Open(path);
        Assert.AreEqual("completed", (string?)store.RetrySpawnTransition("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, newGeneration)!["status"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.RetrySpawnTransition("child", "same", "child", 1, "fresh-op", "completed", "done", freshReport, oldGeneration));
    }

}
