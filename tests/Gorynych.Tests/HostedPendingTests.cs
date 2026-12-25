using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostedPendingTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static readonly InputChat Chat = new("root", "root", "one");
    static readonly InputChat Next = Chat with { Incarnation = "next" };

    [TestMethod]
    public void RecoveredConfirmationCannotDismissAnotherActorIncarnationOrAttempt()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var queue = new SqliteInputQueue(path);
        var row = queue.Set(Chat, "s", "actor", InputKind.Steering, "original")!;
        HostedPending.Item Item(string actor) => HostedPending.Restore(queue, Chat, actor).Ordered.Single();
        Assert.IsNull(Item("actor").Confirmation);
        var a = queue.TryClaim(Chat, row.Revision, row.Kind)!.Claim!;
        var stale = Item("actor").Confirmation!;
        Assert.IsNull(Item("peer").Confirmation);
        Assert.IsFalse(stale.Confirm(queue, Chat, "peer"));
        Assert.IsFalse(stale.Confirm(queue, Next, "actor"));
        Assert.IsTrue(queue.PromptRequired(Chat, a.Attempt));
        var b = queue.TryClaim(Chat, row.Revision, row.Kind, retryAfter: a.Attempt)!.Claim!;
        queue = new(path);
        Assert.IsFalse(stale.Confirm(queue, Chat, "actor"));
        Assert.AreEqual("original", Item("actor").Envelope);
        var current = Item("actor").Confirmation!;
        Assert.IsTrue(current.Confirm(queue, Chat, "actor"));
        Assert.IsTrue(queue.PromptRequired(Chat, b.Attempt));
        Assert.IsEmpty(HostedPending.Restore(queue, Chat, "actor").Ordered);
        Assert.AreEqual(InputState.Dropped, queue.Read(Chat, true).Single().State);
        Assert.IsNull(queue.TryClaim(Chat, row.Revision, row.Kind, retryAfter: b.Attempt));
    }

    [TestMethod]
    public async Task ColdResumeNeverPromotesAnOlderSteerAfterDismissalExpiryOrDeletion()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var clock = new Clock();
        SqliteInputQueue Open() => new(path, clock: clock);
        var queue = Open();
        var first = queue.Set(Chat, "s1", "actor", InputKind.Steering, "same")!;
        var queued = queue.Set(Chat, "q", "actor", InputKind.Queued, "draft")!;
        var last = queue.Set(Chat, "s2", "actor", InputKind.Steering, "same")!;
        queue.Set(Chat, "q", "actor", InputKind.Queued, "edited", queued.Revision);
        var claim = queue.TryClaim(Chat, last.Revision, last.Kind)!.Claim!;
        Assert.IsTrue(queue.Handed(Chat, claim.Attempt));
        HostedPending Resume() => HostedPending.Restore(Open(), Chat, "actor");
        var before = Resume();
        CollectionAssert.AreEqual(new[] { "s1", "q", "s2" }, before.Ordered.Select(i => i.Id).ToArray());
        Assert.AreEqual(last.Revision, before.SteeringSlot);
        Assert.AreEqual("edited", before.Ordered[1].Envelope);
        Assert.IsTrue(before.Ordered[2].Confirmation!.Confirm(queue, Chat, "actor"));
        Assert.IsNull(Resume().SteeringSlot);
        Assert.IsTrue(queue.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "late"));
        clock.Now += TimeSpan.FromDays(2);
        Assert.AreEqual(2, Open().Read(Chat, true).Length);
        var after = Resume();
        Assert.IsNull(after.SteeringSlot);
        CollectionAssert.AreEqual(new[] { "s1", "q" }, after.Ordered.Select(i => i.Id).ToArray());
        var replacement = queue.Set(Chat, "s1", "actor", InputKind.Steering, "edit", first.Revision)!;
        Assert.AreEqual(replacement.Revision, Resume().SteeringSlot);
        var other = queue.Set(Next, "s1", "actor", InputKind.Steering, "new")!;
        await queue.DrainAsync(Chat, CancellationToken.None);
        Assert.IsTrue(queue.Retire(Chat));
        Assert.IsEmpty(Resume().Ordered);
        Assert.IsNull(queue.Set(Chat, "s1", "actor", InputKind.Steering, "stale"));
        Assert.AreEqual(other.Revision, HostedPending.Restore(Open(), Next, "actor").SteeringSlot);
    }
}
