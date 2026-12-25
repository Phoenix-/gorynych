using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostedRetentionTests
{
    sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static readonly InputChat Chat = new("root", "root", "first");
    static readonly InputChat Other = new("other", "other", "first");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnresolvedSteeringReservesCapacityAcrossRestart(bool handed)
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var clock = new Clock();
        SqliteInputQueue Open() => new(path, maxBytes: 4, clock: clock);
        var q = Open();
        var entry = q.Set(Chat, "one", "actor", InputKind.Steering, "body")!;
        var claim = q.TryClaim(Chat, entry.Revision, entry.Kind, "digest")!.Claim!;
        var source = Guid.NewGuid();
        var native = Guid.NewGuid();
        Assert.IsTrue(q.BindSource(Chat, claim.Attempt, claim.ServiceMessageId, source));
        if (handed) Assert.IsTrue(q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));

        clock.Now += TimeSpan.FromDays(365);
        q = Open();
        var saved = q.Read(Chat).Single();
        Assert.AreEqual(handed ? InputState.Handed : InputState.Claimed, saved.State);
        Assert.AreEqual("body", saved.Envelope);
        Assert.IsNull(q.TryClaim(Chat, entry.Revision, entry.Kind));
        Assert.ThrowsExactly<IOException>(() => q.Set(Other, "new", "actor", InputKind.Queued, "x"));
        Assert.IsEmpty(q.Read(Other));

        Assert.IsTrue(q.ObserveProcessed(Chat, source, native, Guid.NewGuid(), claim.Attempt));
        if (!handed)
        {
            Assert.AreEqual(InputState.Claimed, q.Read(Chat).Single().State);
            Assert.IsTrue(q.HandedFrom(Chat, claim.Attempt, claim.ServiceMessageId, source, native));
        }
        var receipt = q.Read(Chat, receipts: true).Single();
        Assert.AreEqual(InputState.Consumed, receipt.State);
        Assert.AreEqual("", receipt.Envelope);
        Assert.IsNotNull(q.Set(Other, "new", "actor", InputKind.Queued, "x"));
        Assert.IsNull(q.Set(Chat, "one", "actor", entry.Kind, "x"));
        clock.Now += SessionJournal.PromptReceiptRetention;
        Assert.IsNotNull(q.Set(Chat, "one", "actor", entry.Kind, "x"));
    }

    // Characterize the disconnected experiment before wiring a deletion policy.
    [TestMethod]
    public void RemovingSessionAloneDoesNotRetireHostedIncarnation()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var sessions = new SessionStore(path);
        Assert.IsNotNull(sessions.Update(Chat.Session, "claude-acp", _ => { }, durable: true));
        var q = new SqliteInputQueue(path);
        var row = q.Set(Chat, "one", "actor", InputKind.Steering, "body")!;
        var claim = q.TryClaim(Chat, row.Revision, row.Kind)!.Claim!;
        Assert.IsTrue(q.Handed(Chat, claim.Attempt));
        sessions.Remove(Chat.Session);
        Assert.IsNull(new SessionStore(path).Get(Chat.Session));
        var cold = new SqliteInputQueue(path);
        Assert.AreEqual("body", cold.Read(Chat).Single().Envelope);
        Assert.IsEmpty(cold.Read(Chat with { Incarnation = "next" }));
    }

    [TestMethod]
    [DataRow(4096, 32)]
    [DataRow(32, 1048576)]
    public void DefaultBudgetUnderSustainedUnconfirmedSteering(int count, int bytes)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_RETENTION_PROBE") != "1")
            Assert.Inconclusive("Set GORYNYCH_RETENTION_PROBE=1 for the full SQLite budget probe.");
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var clock = new Clock();
        var q = new SqliteInputQueue(path, clock: clock);
        var body = new string('x', bytes);
        for (int i = 0; i < count; ++i)
        {
            var chat = Chat with { Incarnation = $"chat-{i % 32}" };
            var row = q.Set(chat, $"entry-{i}", "actor", InputKind.Steering, body)!;
            var claim = q.TryClaim(chat, row.Revision, row.Kind)!.Claim!;
            Assert.IsTrue(q.Handed(chat, claim.Attempt));
            clock.Now += TimeSpan.FromHours(1);
        }
        clock.Now += TimeSpan.FromDays(365);
        var cold = new SqliteInputQueue(path, clock: clock);
        Assert.ThrowsExactly<IOException>(() => cold.Set(Other, "new", "actor", InputKind.Queued, "x"));
        Assert.IsEmpty(cold.Read(Other));
        using var db = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual((long)count, StorageDatabase.Scalar(db, "SELECT count(*) FROM hosted_inputs WHERE state='Handed'"));
        Assert.AreEqual((long)count * bytes, StorageDatabase.Scalar(db,
            "SELECT sum(length(CAST(envelope AS BLOB))) FROM hosted_inputs"));
    }
}
