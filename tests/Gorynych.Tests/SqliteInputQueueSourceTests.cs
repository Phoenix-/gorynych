using Gorynych.Service;
using Microsoft.Data.Sqlite;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteInputQueueSourceTests
{
    static readonly InputChat Chat = new("root", "chat", "first");
    static string PathForTest() => Path.Combine(TestDirs.New(), "gorynych.db");

    static InputClaim Bind(SqliteInputQueue queue, string id, Guid source)
    {
        var item = queue.Set(Chat, id, "actor", InputKind.Steering, "same")!;
        var claim = queue.TryClaim(Chat, item.Revision, item.Kind)!.Claim!;
        Assert.IsTrue(queue.BindSource(Chat, claim.Attempt, claim.ServiceMessageId, source));
        return claim;
    }

    [TestMethod]
    public void ExplicitAttemptNarrowsEarlyEvidenceAndCannotMoveAcrossSources()
    {
        var path = PathForTest();
        var queue = new SqliteInputQueue(path);
        var source = Guid.NewGuid();
        var other = Guid.NewGuid();
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        var a = Bind(queue, "a", source);
        var b = Bind(queue, "b", source);
        var c = Bind(queue, "c", other);

        Assert.IsFalse(queue.ObserveProcessed(Chat, source, native, result, c.Attempt));
        Assert.IsTrue(queue.ObserveProcessed(Chat, source, native, result, a.Attempt));
        Assert.IsTrue(queue.ObserveProcessed(Chat, source, native, result, a.Attempt));
        Assert.IsFalse(queue.ObserveProcessed(Chat, source, native, result, b.Attempt));
        var cold = new SqliteInputQueue(path);
        Assert.IsFalse(cold.HandedFrom(Chat, b.Attempt, b.ServiceMessageId, source, native));
        Assert.IsTrue(cold.HandedFrom(Chat, a.Attempt, a.ServiceMessageId, source, native));
        Assert.IsFalse(cold.ObserveProcessed(Chat, source, native, result, b.Attempt));
        Assert.IsTrue(cold.HandedFrom(Chat, c.Attempt, c.ServiceMessageId, other, native));
        Assert.IsFalse(cold.ObserveProcessed(Chat, other, native, result, a.Attempt));
        Assert.AreEqual(InputState.Handed, cold.Read(Chat).Single(r => r.Id == "c").State);
        // A receipt already spent on a cannot also settle c, even after rotation.
        Assert.IsFalse(cold.ObserveProcessed(Chat, other, native, result, c.Attempt));
        Assert.IsTrue(cold.ObserveProcessed(Chat, other, native, Guid.NewGuid(), c.Attempt));
        Assert.AreEqual(b, cold.Read(Chat).Single().Claim);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EitherHalfSurvivesColdBackupWithoutCrossingSources(bool early)
    {
        var path = PathForTest();
        var q = new SqliteInputQueue(path);
        var source = Guid.NewGuid();
        var other = Guid.NewGuid();
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        Assert.IsFalse(q.ObserveProcessed(Chat, source, native, result));
        var one = Bind(q, "one", source);
        var two = Bind(q, "two", source);
        var next = Bind(q, "next", other);
        Assert.IsFalse(q.BindSource(Chat, one.Attempt, one.ServiceMessageId, other));
        Assert.IsTrue(q.BindSource(Chat, one.Attempt, one.ServiceMessageId, source));
        Assert.IsFalse(q.HandedFrom(Chat, one.Attempt, two.ServiceMessageId, source, native));
        Assert.IsFalse(q.HandedFrom(Chat, one.Attempt, one.ServiceMessageId, other, native));
        Assert.IsFalse(q.Handed(Chat, one.Attempt, native.ToString()));
        Assert.IsFalse(q.ProviderConsumed(Chat, one.Attempt, one.ServiceMessageId, "unfenced"));
        Assert.IsFalse(q.ObserveProcessed(Chat with { Incarnation = "next" }, source, native, result));
        Assert.IsFalse(q.ObserveProcessed(Chat, source, Guid.Empty, result));
        Assert.IsTrue(q.HandedFrom(Chat, next.Attempt, next.ServiceMessageId, other, native));
        if (early)
        {
            Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result));
            Assert.IsFalse(q.ObserveProcessed(Chat, source, native, Guid.NewGuid()));
        }
        else Assert.IsTrue(q.HandedFrom(Chat, one.Attempt, one.ServiceMessageId, source, native));
        Assert.AreEqual(early ? InputState.Claimed : InputState.Handed, q.Read(Chat)[0].State);

        var copy = PathForTest();
        using (var db = StorageDatabase.OpenReadOnly(path))
        using (var backup = StorageDatabase.Open(copy))
            db.BackupDatabase(backup);
        var cold = new SqliteInputQueue(copy);
        Assert.AreEqual(source, cold.Read(Chat)[0].Source);
        Assert.IsTrue(cold.HandedFrom(Chat, one.Attempt, one.ServiceMessageId, source, native));
        Assert.AreEqual(early ? 2 : 3, cold.Read(Chat).Length);
        Assert.IsTrue(cold.ObserveProcessed(Chat, source, native, result));
        Assert.IsFalse(cold.HandedFrom(Chat, two.Attempt, two.ServiceMessageId, source, native));
        Assert.IsFalse(cold.HandedFrom(Chat, one.Attempt, one.ServiceMessageId, source, Guid.NewGuid()));
        Assert.IsFalse(cold.ObserveProcessed(Chat, source, native, Guid.NewGuid()));
        var rows = cold.Read(Chat, receipts: true);
        Assert.AreEqual(InputState.Consumed, rows[0].State);
        Assert.AreEqual(new InputProof(InputProofKind.ProviderConsumption, $"{result:D}/{native:D}"), rows[0].Proof);
        Assert.AreEqual(InputState.Claimed, rows[1].State);
        Assert.AreEqual(InputState.Handed, rows[2].State);
        Assert.IsTrue(cold.ObserveProcessed(Chat, source, native, result));
        Assert.IsTrue(cold.HandedFrom(Chat, one.Attempt, one.ServiceMessageId, source, native));
        CollectionAssert.AreEqual(rows, cold.Read(Chat, receipts: true));
    }

    [TestMethod]
    public void OldEvidenceCannotAttachToANewerClaimOrItsRetry()
    {
        var q = new SqliteInputQueue(PathForTest());
        var source = Guid.NewGuid();
        var first = Bind(q, "first", source);
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result));
        var later = Bind(q, "later", source);
        Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result));
        Assert.IsFalse(q.HandedFrom(Chat, later.Attempt, later.ServiceMessageId, source, native));
        Assert.IsTrue(q.PromptRequired(Chat, first.Attempt));
        var available = q.Read(Chat)[0];
        Assert.IsNull(available.Source);
        var retry = q.TryClaim(Chat, available.Revision, available.Kind, retryAfter: first.Attempt)!.Claim!;
        Assert.IsTrue(q.BindSource(Chat, retry.Attempt, retry.ServiceMessageId, source));
        Assert.IsFalse(q.HandedFrom(Chat, first.Attempt, first.ServiceMessageId, source, native));
        Assert.IsTrue(q.HandedFrom(Chat, retry.Attempt, retry.ServiceMessageId, source, native));
        Assert.AreEqual(InputState.Handed, q.Read(Chat)[0].State);
    }

    [TestMethod]
    public void FullBufferPreservesAcceptedEvidenceAndFailureRollsBackJoin()
    {
        var path = PathForTest();
        var q = new SqliteInputQueue(path);
        var source = Guid.NewGuid();
        var claim = Bind(q, "one", source);
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result));
        for (int i = 1; i < SqliteInputQueue.MaxEarlyPerAttempt; i++)
            Assert.IsTrue(q.ObserveProcessed(Chat, source, Guid.NewGuid(), result));
        Assert.IsFalse(q.ObserveProcessed(Chat, source, Guid.NewGuid(), result));
        Assert.IsTrue(q.ObserveProcessed(Chat, source, native, result));
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                CREATE TRIGGER fault AFTER UPDATE ON hosted_inputs
                BEGIN SELECT RAISE(ABORT,'interrupt'); END;
                """);
        Assert.ThrowsExactly<SqliteException>(() =>
            q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));
        Assert.AreEqual(InputState.Claimed, q.Read(Chat).Single().State);
        using (var db = StorageDatabase.Open(path))
        {
            StorageDatabase.Execute(db, "DROP TRIGGER fault");
            Assert.AreEqual((long)SqliteInputQueue.MaxEarlyPerAttempt,
                StorageDatabase.Scalar(db, "SELECT COUNT(*) FROM hosted_input_early"));
        }
        Assert.IsTrue(new SqliteInputQueue(path).HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));
        Assert.IsEmpty(q.Read(Chat));
        using var check = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual(0L, StorageDatabase.Scalar(check, "SELECT COUNT(*) FROM hosted_input_early"));
    }

    [TestMethod]
    public async Task SimultaneousHandoffAndProcessingCommitOneReceipt()
    {
        var path = PathForTest();
        var q = new SqliteInputQueue(path);
        var other = new SqliteInputQueue(path);
        var source = Guid.NewGuid();
        var claim = Bind(q, "one", source);
        var native = Guid.NewGuid();
        var result = Guid.NewGuid();
        using var start = new ManualResetEventSlim();
        var handoff = Task.Run(() => { start.Wait(); return q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native); });
        var processing = Task.Run(() => { start.Wait(); return other.ObserveProcessed(Chat, source, native, result); });
        start.Set();
        Assert.IsTrue(await handoff);
        Assert.IsTrue(await processing);
        Assert.AreEqual(InputState.Consumed, q.Read(Chat, receipts: true).Single().State);
    }
}
