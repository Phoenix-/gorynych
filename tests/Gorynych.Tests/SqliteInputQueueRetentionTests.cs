using Gorynych.Service;
using Microsoft.Data.Sqlite;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteInputQueueRetentionTests
{
    static readonly InputChat Chat = new("root", "child", "one");
    static readonly InputChat Next = Chat with { Incarnation = "two" };
    static string Database() => Path.Combine(TestDirs.New(), "gorynych.db");

    sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static HostedInput Claim(SqliteInputQueue q, string id = "s", InputKind kind = InputKind.Steering)
    {
        var entry = q.Set(Chat, id, "actor", kind, "body")!;
        return q.TryClaim(Chat, entry.Revision, kind, id)!;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DismissalPreservesBoundAttemptAndEvidenceAcrossRestart(bool early)
    {
        var path = Database();
        var clock = new Clock();
        var q = new SqliteInputQueue(path, clock: clock);
        var row = Claim(q);
        var claim = row.Claim!;
        var source = Guid.NewGuid();
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        Assert.IsTrue(q.BindSource(Chat, claim.Attempt, claim.ServiceMessageId, source));
        if (early) Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result, claim.Attempt));
        else Assert.IsTrue(q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));
        Assert.IsFalse(q.Dismiss(Chat, "other", row.Revision, claim.Attempt));
        Assert.IsFalse(q.Dismiss(Chat, "actor", row.Revision, "wrong"));
        Assert.IsFalse(q.Dismiss(Next, "actor", row.Revision, claim.Attempt));
        Assert.IsFalse(q.Dismiss(Chat, "actor", row.Revision + 1, claim.Attempt));
        Assert.IsTrue(q.Dismiss(Chat, "actor", row.Revision, claim.Attempt));
        clock.Now += TimeSpan.FromDays(365);
        q = new(path, clock: clock);
        Assert.IsEmpty(q.Read(Chat));
        var hidden = q.Read(Chat, true).Single();
        Assert.IsTrue(hidden.Dismissed);
        Assert.AreEqual("", hidden.Envelope);
        Assert.AreEqual(early ? InputState.Claimed : InputState.Handed, hidden.State);
        Assert.AreEqual(claim, hidden.Claim);
        Assert.IsNull(q.Set(Chat, row.Id, "actor", row.Kind, "body"));
        Assert.IsNull(q.TryClaim(Chat, row.Revision, row.Kind));
        var duplicate = q.Set(Chat, "duplicate", "actor", row.Kind, "body")!;
        Assert.IsNull(q.TryClaim(Chat, duplicate.Revision, row.Kind, row.Id));
        Assert.IsTrue(q.Remove(Chat, duplicate.Revision));
        Assert.IsFalse(q.ObserveProcessed(Chat, Guid.NewGuid(), native, result, claim.Attempt));
        if (early) Assert.IsTrue(q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));
        else Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result, claim.Attempt));
        Assert.IsTrue(q.Dismiss(Chat, "actor", row.Revision, claim.Attempt));
        Assert.IsEmpty(q.Read(Chat));
        Assert.AreEqual(InputState.Consumed, q.Read(Chat, true).Single().State);
        clock.Now += SessionJournal.PromptReceiptRetention;
        Assert.IsEmpty(q.Read(Chat, true));
    }

    [TestMethod]
    public void DefinitiveRefusalCannotRestoreAnEmptyBodyOrAnOlderMirror()
    {
        var path = Database();
        var clock = new Clock();
        var q = new SqliteInputQueue(path, clock: clock);
        var older = q.Set(Chat, "old", "actor", InputKind.Steering, "old")!;
        var row = Claim(q);
        Assert.IsTrue(q.Dismiss(Chat, "actor", row.Revision, row.Claim!.Attempt));
        Assert.IsTrue(q.Reorder(Chat, [older.Revision], [older.Revision]));
        Assert.IsTrue(q.PromptRequired(Chat, row.Claim.Attempt));
        Assert.AreEqual(InputState.Dropped, q.Read(Chat, true).Single(r => r.Dismissed).State);
        clock.Now += SessionJournal.PromptReceiptRetention;
        var queued = Claim(q, "q", InputKind.Queued);
        Assert.IsFalse(q.Dismiss(Chat, "actor", queued.Revision, queued.Claim!.Attempt));
        q = new(path, clock: clock);
        Assert.HasCount(2, q.Read(Chat, out var latest));
        Assert.AreEqual(row.Revision, latest);
        var fresh = q.Set(Chat, "new", "actor", InputKind.Steering, "new")!;
        Assert.IsTrue(q.Remove(Chat, fresh.Revision));
        Assert.HasCount(2, q.Read(Chat, out latest));
        Assert.AreEqual(fresh.Revision, latest);
    }

    [TestMethod]
    public void AdmissionReservesSettlementEvenWhenBothReceiptBudgetsFill()
    {
        var q = new SqliteInputQueue(Database(), maxReceipts: 3, chatEntries: 1, chatBytes: 4, chatReceipts: 2);
        var a = Claim(q);
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat, "x", "actor", a.Kind, "x"));
        Assert.IsTrue(q.Dismiss(Chat, "actor", a.Revision, a.Claim!.Attempt));
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat, "x", "actor", a.Kind, "12345"));
        var b = Claim(q, "b");
        Assert.IsTrue(q.Handed(Chat, b.Claim!.Attempt));
        Assert.IsTrue(q.Dismiss(Chat, "actor", b.Revision, b.Claim.Attempt));
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat, "x", "actor", a.Kind, "x"));
        Assert.IsEmpty(q.Read(Chat, out var latest));
        Assert.AreEqual(b.Revision, latest);
        Assert.IsNotNull(q.Set(Next, "x", "actor", a.Kind, "x"));
        Assert.ThrowsExactly<IOException>(() => q.Set(Chat with { Session = "other" }, "y", "actor", a.Kind, "x"));
        Assert.IsTrue(q.ProviderConsumed(Chat, b.Claim.Attempt, b.Claim.ServiceMessageId, "result"));
        Assert.IsTrue(q.Drop(Chat, a.Claim.Attempt));
        Assert.IsTrue(q.Read(Chat, true).All(r => r.Terminal));
    }

    [TestMethod]
    public async Task RetirementFencesOldWritersAndCascadesOnlyThisIncarnation()
    {
        var path = Database();
        var old = new SqliteInputQueue(path);
        var row = Claim(old);
        var claim = row.Claim!;
        var source = Guid.NewGuid();
        Assert.IsTrue(old.BindSource(Chat, claim.Attempt, claim.ServiceMessageId, source));
        Assert.IsTrue(old.ObserveProcessed(Chat, source, Guid.NewGuid(), Guid.NewGuid(), claim.Attempt));
        Assert.IsTrue(old.Dismiss(Chat, "actor", row.Revision, claim.Attempt));
        var other = Claim(old, "second").Claim!;
        Assert.IsTrue(old.ProviderConsumed(Chat, other.Attempt, other.ServiceMessageId, "receipt"));
        var keep = old.Set(Next, "s", "actor", row.Kind, "body")!;
        await old.DrainAsync(Chat, CancellationToken.None);
        Assert.IsTrue(new SqliteInputQueue(path).Retire(Chat));
        Assert.IsFalse(old.Retire(Chat));
        Assert.IsNull(old.Set(Chat, "s", "actor", row.Kind, "body"));
        Assert.IsFalse(old.Handed(Chat, claim.Attempt));
        Assert.IsEmpty(old.Read(Chat, out var latest));
        Assert.IsNull(latest);
        Assert.AreEqual(keep, old.Read(Next, out latest).Single());
        Assert.AreEqual(keep.Revision, latest);
        using var db = StorageDatabase.OpenReadOnly(path);
        foreach (var table in new[] { "dismissals", "sources", "early", "proofs" })
            Assert.AreEqual(0L, StorageDatabase.Scalar(db, $"SELECT count(*) FROM hosted_input_{table}"));
    }

    [TestMethod]
    public async Task FailedDismissalAndRetirementRollBackDispositionAndFence()
    {
        var path = Database();
        var q = new SqliteInputQueue(path);
        var row = Claim(q);
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                CREATE TRIGGER fail_body BEFORE UPDATE OF envelope ON hosted_inputs
                BEGIN SELECT RAISE(ABORT,'body'); END;
                CREATE TRIGGER fail_purge BEFORE DELETE ON hosted_inputs
                BEGIN SELECT RAISE(ABORT,'purge'); END;
                """);
        Assert.ThrowsExactly<SqliteException>(() => q.Dismiss(Chat, "actor", row.Revision, row.Claim!.Attempt));
        await q.DrainAsync(Chat, CancellationToken.None);
        Assert.ThrowsExactly<SqliteException>(() => q.Retire(Chat));
        Assert.AreEqual(row, q.Read(Chat, out var latest).Single());
        Assert.AreEqual(row.Revision, latest);
        Assert.IsNull(q.Set(Chat, "new", "actor", row.Kind, "body"));
        Assert.AreEqual(Chat, q.ClosingChats().Single());
    }

    [TestMethod]
    public async Task ConcurrentProofAndDismissalCannotLoseEvidence()
    {
        var path = Database();
        var q = new SqliteInputQueue(path);
        var second = new SqliteInputQueue(path);
        var row = Claim(q);
        var claim = row.Claim!;
        Assert.IsTrue(q.Handed(Chat, claim.Attempt));
        using var start = new ManualResetEventSlim();
        var dismiss = Task.Run(() => { start.Wait(); return q.Dismiss(Chat, "actor", row.Revision, claim.Attempt); });
        var proof = Task.Run(() => { start.Wait(); return second.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "proof"); });
        start.Set();
        await Task.WhenAll(dismiss, proof);
        Assert.IsTrue(await proof);
        var receipt = q.Read(Chat, true).Single();
        Assert.AreEqual(await dismiss, receipt.Dismissed);
        Assert.AreEqual(InputState.Consumed, receipt.State);
        Assert.IsNotNull(receipt.Proof);
        Assert.IsEmpty(q.Read(Chat));
    }

    [TestMethod]
    public void SettledFirstCannotBeDismissedAndReusedIdRejectsStaleActions()
    {
        var clock = new Clock();
        var q = new SqliteInputQueue(Database(), clock: clock);
        var row = Claim(q);
        var claim = row.Claim!;
        Assert.IsTrue(q.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "proof"));
        Assert.IsFalse(q.Dismiss(Chat, "actor", row.Revision, claim.Attempt));
        clock.Now += SessionJournal.PromptReceiptRetention;
        var fresh = Claim(q);
        Assert.IsFalse(q.Dismiss(Chat, "actor", row.Revision, claim.Attempt));
        Assert.IsFalse(q.Dismiss(Chat, "actor", fresh.Revision, claim.Attempt));
        Assert.AreEqual(fresh, q.Read(Chat).Single());
    }

    [TestMethod]
    public async Task RetirementWinsAgainstConcurrentCreationInAnEmptyChat()
    {
        var path = Database();
        var q = new SqliteInputQueue(path);
        var writer = new SqliteInputQueue(path);
        using var start = new ManualResetEventSlim();
        var retire = Task.Run(async () =>
        {
            start.Wait();
            await q.DrainAsync(Chat, CancellationToken.None);
            return q.Retire(Chat);
        });
        var create = Task.Run(() => { start.Wait(); return writer.Set(Chat, "s", "actor", InputKind.Steering, "body"); });
        start.Set();
        await Task.WhenAll(retire, create);
        Assert.IsTrue(await retire);
        Assert.IsNull(writer.Set(Chat, "s", "actor", InputKind.Steering, "body"));
        Assert.IsEmpty(new SqliteInputQueue(path).Read(Chat, out var latest));
        Assert.IsNull(latest);
    }
}
