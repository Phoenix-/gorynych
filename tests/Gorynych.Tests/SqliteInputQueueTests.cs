using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteInputQueueTests
{
    static readonly InputChat Chat = new("root", "child", "first");
    static string Database() => Path.Combine(TestDirs.New(), "gorynych.db");

    [TestMethod]
    public void ColdCopyPreservesEditedQueueOrderAndUncertainClaim()
    {
        var path = Database();
        var queue = new SqliteInputQueue(path);
        var s1 = queue.Set(Chat, "s1", "actor", InputKind.Steering, "same")!;
        var draft = queue.Set(Chat, "q1", "actor", InputKind.Queued, "draft")!;
        var s2 = queue.Set(Chat, "s2", "actor", InputKind.Steering, "same")!;
        const string payload = """{"text":"edited","attachment":"ref","model":"small"}""";
        var edited = queue.Set(Chat, "q1", "actor", InputKind.Queued, payload, draft.Revision)!;
        Assert.AreEqual(edited, queue.Set(Chat, "q1", "actor", InputKind.Queued, payload, draft.Revision));
        Assert.IsNull(queue.Set(Chat, "q1", "actor", InputKind.Queued, "late", draft.Revision));
        Assert.IsNull(queue.Set(Chat, "q1", "other", InputKind.Queued, payload, edited.Revision));
        Assert.IsNull(queue.TryClaim(Chat, draft.Revision, InputKind.Queued));
        long[] before = [s1.Revision, edited.Revision, s2.Revision];
        long[] after = [s2.Revision, edited.Revision, s1.Revision];
        Assert.IsFalse(queue.Reorder(Chat, before, [s1.Revision, s1.Revision, edited.Revision]));
        Assert.IsTrue(queue.Reorder(Chat, before, after));
        Assert.IsFalse(queue.Reorder(Chat, before, before));
        var reserved = queue.TryClaim(Chat, s1.Revision, InputKind.Steering, "digest")!;

        var copy = Database();
        using (var db = StorageDatabase.Open(path))
        using (var target = StorageDatabase.Open(copy))
            db.BackupDatabase(target);
        var cold = new SqliteInputQueue(copy);
        var items = cold.Read(Chat);
        CollectionAssert.AreEqual(new[] { s2, edited, reserved }, items);
        Assert.AreEqual("s2", items.Where(i => i.Kind == InputKind.Steering).MaxBy(i => i.Revision)!.Id);
        Assert.IsFalse(cold.Reorder(Chat, after, before));
        Assert.IsFalse(cold.Remove(Chat, s1.Revision));
        Assert.IsNull(cold.Set(Chat, "s1", "actor", InputKind.Queued, "changed", s1.Revision));
        Assert.IsNull(cold.TryClaim(Chat, s1.Revision, InputKind.Steering));
        Assert.IsNull(cold.TryClaim(Chat, s2.Revision, InputKind.Steering, "digest"));
        Assert.IsNull(cold.TryClaim(Chat, s2.Revision, InputKind.Queued));
        var ordinary = cold.TryClaim(Chat, edited.Revision, InputKind.Queued, "digest")!;
        Assert.IsFalse(cold.PromptRequired(Chat, ordinary.Claim!.Attempt));
        Assert.IsTrue(cold.Handed(Chat, reserved.Claim!.Attempt, "native-1"));
        Assert.IsFalse(cold.ProviderConsumed(Chat, reserved.Claim.Attempt, reserved.Claim.ServiceMessageId, "event-1", "wrong"));
        var latest = cold.TryClaim(Chat, s2.Revision, InputKind.Steering)!;
        Assert.IsTrue(cold.ProviderConsumed(Chat, latest.Claim!.Attempt, latest.Claim.ServiceMessageId, "event-2"));
        Assert.IsTrue(cold.Handed(Chat, latest.Claim.Attempt, "native-2"));
        Assert.IsFalse(cold.Drop(Chat, latest.Claim.Attempt));
        var restarted = new SqliteInputQueue(copy);
        CollectionAssert.AreEqual(new[] { ordinary, reserved with { State = InputState.Handed, NativeId = "native-1" } },
            restarted.Read(Chat));
        var receipt = restarted.Read(Chat, receipts: true).Single(i => i.Id == "s2");
        Assert.AreEqual(InputState.Consumed, receipt.State);
        Assert.AreEqual("native-2", receipt.NativeId);
        Assert.AreEqual("", receipt.Envelope);
        Assert.IsNull(restarted.Set(Chat, "s2", "actor", InputKind.Steering, "same"));
    }

    [TestMethod]
    public async Task CompetingWritersAndLateReplyCannotClaimTwice()
    {
        var path = Database();
        var one = new SqliteInputQueue(path);
        var two = new SqliteInputQueue(path);
        var item = one.Set(Chat, "s", "actor", InputKind.Steering, "text")!;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HostedInput?> Claim(SqliteInputQueue queue)
        {
            await start.Task;
            return queue.TryClaim(Chat, item.Revision, InputKind.Steering);
        }
        var both = Task.WhenAll(Claim(one), Claim(two));
        start.SetResult();
        var winner = (await both).Single(i => i != null)!;
        var first = winner.Claim!.Attempt;
        Assert.IsTrue(two.PromptRequired(Chat, first));
        Assert.IsNull(one.TryClaim(Chat, item.Revision, InputKind.Steering));
        var refreshed = one.Read(Chat).Single();
        Assert.AreEqual(first, refreshed.RetryAfter);
        var retry = one.TryClaim(Chat, item.Revision, InputKind.Steering, retryAfter: refreshed.RetryAfter)!;
        Assert.AreNotEqual(first, retry.Claim!.Attempt);
        Assert.IsFalse(two.ProviderConsumed(Chat, first, winner.Claim.ServiceMessageId, "event"));
        Assert.IsFalse(two.PromptRequired(Chat, first));
        Assert.AreEqual(retry, two.Read(Chat).Single());
    }

    [TestMethod]
    public void OnlyTheFirstEligibleQueuedInputMayStart()
    {
        var q = new SqliteInputQueue(Database());
        var first = q.Set(Chat, "1", "a", InputKind.Queued, "q")!;
        var second = q.Set(Chat, "2", "a", InputKind.Queued, "q")!;
        Assert.IsNull(q.TryClaim(Chat, second.Revision, InputKind.Queued));
        var steer = q.Set(Chat, "1", "a", InputKind.Steering, "q", first.Revision)!;
        Assert.IsFalse(q.Remove(Chat, first.Revision));
        var claimed = q.TryClaim(Chat, second.Revision, InputKind.Queued)!;
        var next = q.Set(Chat, "1", "a", InputKind.Queued, "q", steer.Revision)!;
        Assert.IsNull(q.TryClaim(Chat, next.Revision, InputKind.Queued));
        Assert.IsFalse(q.StartedQueuedTurn(Chat, claimed.Claim!.Attempt, "2", "turn"));
        Assert.IsTrue(q.Handed(Chat, claimed.Claim.Attempt));
        Assert.IsFalse(q.StartedQueuedTurn(Chat, claimed.Claim.Attempt, "1", "turn"));
        Assert.IsFalse(q.ProviderConsumed(Chat, claimed.Claim.Attempt, claimed.Claim.ServiceMessageId, "event"));
        Assert.IsTrue(q.StartedQueuedTurn(Chat, claimed.Claim.Attempt, "2", "turn"));
        Assert.IsNotNull(q.TryClaim(Chat, next.Revision, InputKind.Queued));
    }

    [TestMethod]
    public void AbortedWriteLeavesNeitherAPartialReorderNorAClaim()
    {
        var path = Database();
        var queue = new SqliteInputQueue(path);
        var a = queue.Set(Chat, "a", "actor", InputKind.Queued, "first")!;
        var b = queue.Set(Chat, "b", "actor", InputKind.Queued, "second")!;
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                CREATE TRIGGER interrupt_write AFTER UPDATE ON hosted_inputs
                WHEN NEW.pending='a' BEGIN SELECT RAISE(ABORT,'write interrupted'); END;
                """);
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() =>
            queue.Reorder(Chat, [a.Revision, b.Revision], [b.Revision, a.Revision]));
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() =>
            queue.TryClaim(Chat, a.Revision, InputKind.Queued));
        var restarted = new SqliteInputQueue(path);
        CollectionAssert.AreEqual(new[] { a, b }, restarted.Read(Chat));
        using (var db = StorageDatabase.Open(path))
        {
            Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT ordinal FROM hosted_inputs WHERE pending='b'"));
            StorageDatabase.Execute(db, "DROP TRIGGER interrupt_write");
        }
        Assert.IsNotNull(restarted.TryClaim(Chat, a.Revision, InputKind.Queued));
    }

    [TestMethod]
    public void OnlyTheMatchingSteerCanConsumeAProviderReceipt()
    {
        var path = Database();
        var queue = new SqliteInputQueue(path);
        InputClaim Claim(string id)
        {
            var row = queue.Set(Chat, id, "actor", InputKind.Steering, "same")!;
            return queue.TryClaim(Chat, row.Revision, row.Kind)!.Claim!;
        }
        var a = Claim("a");
        var b = Claim("b");
        Assert.IsTrue(queue.Handed(Chat, a.Attempt, "native-a"));
        Assert.IsFalse(queue.StartedQueuedTurn(Chat, a.Attempt, "a", "turn"));
        Assert.IsFalse(queue.ProviderConsumed(Chat, a.Attempt, b.ServiceMessageId, "receipt"));
        Assert.IsFalse(queue.ProviderConsumed(Chat with { Session = "other" }, b.Attempt, b.ServiceMessageId, "receipt"));
        Assert.AreEqual(2, queue.Read(Chat).Length);
        // Roll back both the evidence and the payload release on a write failure.
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                CREATE TRIGGER fail_settlement AFTER UPDATE ON hosted_inputs
                WHEN NEW.state='Consumed' BEGIN SELECT RAISE(ABORT,'interrupted'); END;
                """);
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() =>
            queue.ProviderConsumed(Chat, b.Attempt, b.ServiceMessageId, "receipt"));
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, "DROP TRIGGER fail_settlement");
        var restarted = new SqliteInputQueue(path);
        Assert.IsTrue(restarted.Read(Chat).All(r => r.Proof == null && r.Envelope == "same"));
        Assert.IsTrue(restarted.ProviderConsumed(Chat, b.Attempt, b.ServiceMessageId, "receipt"));
        Assert.IsTrue(restarted.ProviderConsumed(Chat, b.Attempt, b.ServiceMessageId, "receipt"));
        Assert.IsFalse(restarted.ProviderConsumed(Chat, b.Attempt, b.ServiceMessageId, "different"));
        Assert.IsFalse(restarted.ProviderConsumed(Chat, a.Attempt, a.ServiceMessageId, "receipt"));
        Assert.AreEqual("a", restarted.Read(Chat).Single().Id);
        Assert.AreEqual(new InputProof(InputProofKind.ProviderConsumption, "receipt"),
            restarted.Read(Chat, receipts: true).Single(r => r.Id == "b").Proof);
    }

    [TestMethod]
    public void ReplayedProofDoesNotRenewRetentionOrSettleAReusedId()
    {
        var clock = new Clock();
        var path = Database();
        var queue = new SqliteInputQueue(path, clock: clock);
        var original = queue.Set(Chat, "same", "actor", InputKind.Steering, "payload")!;
        var claim = queue.TryClaim(Chat, original.Revision, original.Kind)!.Claim!;
        Assert.IsTrue(queue.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "event"));
        clock.Now += SessionJournal.PromptReceiptRetention - TimeSpan.FromSeconds(1);
        Assert.IsTrue(queue.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "event"));
        Assert.IsTrue(queue.Handed(Chat, claim.Attempt, "native"));
        clock.Now += TimeSpan.FromSeconds(1);
        var next = queue.Set(Chat, "same", "actor", InputKind.Steering, "payload")!;
        Assert.AreNotEqual(original.Revision, next.Revision);
        var fresh = queue.TryClaim(Chat, next.Revision, next.Kind)!;
        Assert.IsFalse(queue.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "event"));
        Assert.AreEqual(fresh, queue.Read(Chat).Single());
        using var db = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM hosted_input_proofs"));
    }

    sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public void CapacityRollsBackEditsAndOnlyTerminalReceiptsExpire()
    {
        var clock = new Clock();
        var q = new SqliteInputQueue(Database(), maxEntries: 2, maxBytes: 4, clock: clock);
        var other = Chat with { Incarnation = "next" };
        var first = q.Set(Chat, "id", "a", InputKind.Steering, "яя")!;
        Assert.ThrowsExactly<IOException>(() => q.Set(other, "id", "a", InputKind.Queued, "x"));
        Assert.IsEmpty(q.Read(other));
        var edit = q.Set(Chat, "id", "a", InputKind.Steering, "xx", first.Revision)!;
        var second = q.Set(other, "id", "a", InputKind.Queued, "x")!;
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat, "id", "a", InputKind.Queued, "яя", edit.Revision));
        Assert.AreEqual(edit, q.Read(Chat).Single());
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat, "3", "a", InputKind.Queued, "x"));
        var pending = q.TryClaim(other, second.Revision, InputKind.Queued)!;
        var attempt = q.TryClaim(Chat, edit.Revision, InputKind.Steering)!.Claim!.Attempt;
        Assert.IsFalse(q.Drop(other, attempt));
        Assert.IsTrue(q.Drop(Chat, attempt));
        clock.Now += SessionJournal.PromptReceiptRetention;
        Assert.IsEmpty(q.Read(Chat, receipts: true));
        Assert.AreEqual(pending, q.Read(other).Single());
        var fresh = q.Set(Chat, "id", "a", InputKind.Queued, "x")!;
        Assert.IsTrue(q.Remove(Chat, fresh.Revision));
        Assert.IsFalse(q.ProviderConsumed(Chat, attempt, "expired", "event"));
    }
}
