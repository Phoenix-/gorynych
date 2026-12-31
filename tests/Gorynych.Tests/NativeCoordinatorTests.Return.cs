using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task ReaderReturnWakesUnclaimedHeadWithoutAnotherState(bool sender, bool overlap)
    {
        await using var c = NativeCoordinator.Start(Options);
        using var aPeer = Open(c);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var bPeer = Open(c, true, async (input, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                waiting.SetResult();
                await release.Task.WaitAsync(token);
                return null;
            }
            if (input.TryCommit()) writes.Enqueue(input);
            return null;
        });
        await Send(c, Args(aPeer, "queue"));
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!overlap)
        {
            release.SetResult();
            await Until(() => c.Status() is { Pending: 1, InFlight: 0 });
        }
        var returning = sender ? aPeer : bPeer;
        returning.ReaderAvailable();
        release.TrySetResult();
        await Until(() => c.Status().InFlight == 0);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(1, c.Status().Uncertain);
        returning.ReaderAvailable();
        Assert.AreEqual(0, c.Status().InFlight);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    [DataRow("requires_action")]
    [DataRow("unknown")]
    [DataRow("idle")]
    public async Task SteerAfterPermissionRequiresTheSameLiveTurn(string pause)
    {
        await using var c = NativeCoordinator.Start(Options);
        using var sender = Open(c);
        using var target = Open(c, true);
        target.Observe(User("original", "work"), false);
        target.Observe(State("running"), false);
        target.Observe(State(pause), false);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(sender, "steer")));
        target.Observe(State("running"), false);
        if (pause == "requires_action")
        {
            await Send(c, Args(sender, "steer"));
            await Settled(c);
            Assert.IsTrue(writes.Single().Steer);
        }
        else
        {
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(sender, "steer")));
            Assert.IsEmpty(writes);
        }
    }
}
