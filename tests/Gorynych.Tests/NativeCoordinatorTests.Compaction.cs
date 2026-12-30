using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    // Codex can accept steer before compaction and report its message ID
    // and echo several minutes later. Neither observation substitutes for
    // the other, and a missed preflight deadline must not cut off this pair.
    [TestMethod]
    [DataRow("steer", true)]
    [DataRow("steer", false)]
    [DataRow("queue", true)]
    [DataRow("queue", false)]
    public async Task CompactionMayOutlastTheAdmissionDeadline(string delivery, bool receiptFirst)
    {
        var clock = new ManualTime();
        await using var coordinator = NativeCoordinator.Start(Options with { Time = clock });
        using var aPeer = Open(coordinator);
        var committed = new TaskCompletionSource<(NativePeerInput Item, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var bPeer = Open(coordinator, second: true, send: (input, token) =>
        {
            Interlocked.Increment(ref attempts);
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            committed.TrySetResult((input, token));
            return receipt.Task;
        });
        if (delivery == "steer")
        {
            bPeer.Observe(User("owner", "still working"), false);
            bPeer.Observe(State("running"), false);
        }

        var original = await Send(coordinator, Args(aPeer, delivery));
        var submit = await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var id = Id();
        if (receiptFirst) receipt.SetResult(id);
        else bPeer.Observe(User(id, submit.Item.Text), false);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.IsFalse(submit.Token.IsCancellationRequested);
        Assert.AreEqual(1, coordinator.Status().InFlight);
        Assert.AreEqual(0, coordinator.Status().Uncertain);
        if (receiptFirst) bPeer.Observe(User(id, submit.Item.Text), false);
        else receipt.SetResult(id);
        await Settled(coordinator);
        await Send(coordinator, Args(bPeer, "queue", link: (string)original["messageId"]!));
        await Settled(coordinator);
        Assert.AreEqual(1, attempts);
        Assert.HasCount(1, writes);
    }

    [TestMethod]
    public async Task MissingReceiptIsIsolatedToItsRecipientAndNeverRedelivered()
    {
        var clock = new ManualTime();
        await using var coordinator = NativeCoordinator.Start(Options with { Time = clock });
        using var aPeer = Open(coordinator);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var bPeer = Open(coordinator, second: true, send: (input, token) =>
        {
            Interlocked.Increment(ref attempts);
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            dispatched.TrySetResult();
            return Task.FromResult<string?>(null);
        });
        await Send(coordinator, Args(aPeer, "queue"));
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => coordinator.Status().Uncertain == 1);
        await Send(coordinator, Args(bPeer, "queue", target: A));
        await Until(() => coordinator.Status() is { InFlight: 0, Uncertain: 1 } && writes.Count == 1);
        bPeer.Dispose();
        using var reopened = Open(coordinator, second: true);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.AreEqual(1, coordinator.Status().Uncertain);
        Assert.AreEqual(1, attempts);
        Assert.HasCount(1, writes);
    }
}
