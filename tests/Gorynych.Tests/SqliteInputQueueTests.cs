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
        Assert.IsTrue(cold.Record(Chat, reserved.Claim!.Attempt, InputState.Handed, "native-1"));
        Assert.IsFalse(cold.Record(Chat, reserved.Claim.Attempt, InputState.Consumed, "wrong"));
        var latest = cold.TryClaim(Chat, s2.Revision, InputKind.Steering)!;
        Assert.IsTrue(cold.Record(Chat, latest.Claim!.Attempt, InputState.Consumed));
        Assert.IsTrue(cold.Record(Chat, latest.Claim.Attempt, InputState.Handed, "native-2"));
        Assert.IsFalse(cold.Record(Chat, latest.Claim.Attempt, InputState.Dropped));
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
        Assert.IsFalse(two.Record(Chat, first, InputState.Consumed));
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
        Assert.IsTrue(q.Record(Chat, claimed.Claim!.Attempt, InputState.Consumed));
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
        Assert.IsFalse(q.Record(other, attempt, InputState.Dropped));
        Assert.IsTrue(q.Record(Chat, attempt, InputState.Dropped));
        clock.Now += SessionJournal.PromptReceiptRetention;
        Assert.IsEmpty(q.Read(Chat, receipts: true));
        Assert.AreEqual(pending, q.Read(other).Single());
        var fresh = q.Set(Chat, "id", "a", InputKind.Queued, "x")!;
        Assert.IsTrue(q.Remove(Chat, fresh.Revision));
        Assert.IsFalse(q.Record(Chat, attempt, InputState.Consumed));
    }
}
