using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReopeningASenderCannotTransferItsPermissionCard(bool returnWhileAsking)
    {
        await using var coordinator = NativeCoordinator.Start(Options);
        using var old = Open(coordinator);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fresh = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        using var target = Open(coordinator, true, async (input, token) =>
        {
            if (Interlocked.Increment(ref asked) == 1)
            {
                asking.SetResult(input);
                await released.Task.WaitAsync(token);
            }
            else
            {
                fresh.SetResult(input);
                await done.Task.WaitAsync(token);
            }
            return null;
        });
        var id = (string)(await Send(coordinator, Args(old, "queue")))["messageId"]!;
        var stale = await asking.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(stale.IsSender(old));
        Assert.IsFalse(stale.IsSender(target));
        old.Dispose();
        Assert.IsFalse(stale.IsSender(old));
        using (var other = Open(coordinator, workspace: b))
        {
            Assert.IsFalse(stale.IsSender(other));
            stale.Reject!();
            if (!returnWhileAsking)
            {
                released.SetResult();
                await Until(() => coordinator.Status() is { Pending: 1, InFlight: 0 });
            }
        }
        Assert.AreEqual(0, coordinator.Status().Rejected);
        Assert.AreEqual(1, asked);
        using var same = Open(coordinator);
        Assert.IsFalse(stale.IsSender(same));
        released.TrySetResult();
        var current = await fresh.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(current.IsSender(same));
        Assert.IsFalse(current.IsSender(old));
        Assert.IsFalse(stale.TryCommit());
        Assert.AreEqual(stale.Text, current.Text);
        current.Reject!();
        done.SetResult();
        await Settled(coordinator);
        Assert.IsFalse(current.IsSender(same));
        Assert.AreEqual(2, asked);
        Assert.AreEqual(1, coordinator.Status().Rejected);
        Assert.IsEmpty(writes);
        var stored = new MailboxStore(Path.Combine(directory, "coordinator.db")).Find(id)!;
        Assert.IsNotNull(stored["error"]);
        Assert.IsNull(stored["acpSubmission"]);
    }
}
