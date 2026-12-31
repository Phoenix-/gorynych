using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    [DataRow("queue")]
    [DataRow("steer")]
    public async Task DeniedBeforeDispatchIsDurableBeforeTheSubmitCallbackReturns(string delivery)
    {
        var denied = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int tries = 0;
        await using (var c = NativeCoordinator.Start(Options))
        {
            using var sender = Open(c);
            using var target = c.Offer(Claude, B)!;
            Assert.IsTrue(target.Publish(B, b, null, supportsSteer: true, async (input, token) =>
            {
                if (Interlocked.Increment(ref tries) == 1)
                {
                    input.Reject?.Invoke();
                    input.Reject?.Invoke();
                    denied.SetResult(input);
                    await release.Task.WaitAsync(token);
                    throw new IOException("After explicit permission denial");
                }
                if (!input.TryCommit()) return null;
                writes.Enqueue(input);
                target.Observe(User("real", input.Text), false);
                return "real";
            }));
            if (delivery == "steer")
            {
                target.Observe(User("human", "begin"), false);
                target.Observe(State("running"), false);
            }
            else target.Observe(State(), false);
            var request = Args(sender, delivery);
            string id = (string)(await Send(c, request))["messageId"]!;
            try
            {
                var old = await denied.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.IsFalse(old.TryCommit());
                var row = new MailboxStore(Path.Combine(directory, "coordinator.db")).Find(id)!;
                Assert.IsNotNull(row["error"]);
                Assert.IsFalse((bool?)row["started"] == true);
                Assert.IsTrue((bool?)row["delivered"] == true);
                await Send(c, Args(sender, "queue", body: "next"));
                target.Observe(State(), false);
            }
            finally { release.TrySetResult(); }
            await Settled(c);
            Assert.AreEqual(1, c.Status().Rejected);
            Assert.AreEqual(2, tries);
            Assert.AreEqual(1, writes.Count);
            StringAssert.Contains(writes.Single().Text, "next");
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, request));
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(target, link: id)));
        }
        await using var after = NativeCoordinator.Start(Options);
        using var recipient = Open(after, true);
        await Settled(after);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    [DataRow("queue")]
    [DataRow("steer")]
    public async Task DenialAfterCommitDoesNotEraseAnUncertainAttempt(string delivery)
    {
        await using (var c = NativeCoordinator.Start(Options))
        {
            using var sender = Open(c);
            using var recipient = Open(c, true, (input, _) =>
            {
                if (input.TryCommit()) writes.Enqueue(input);
                input.Reject?.Invoke();
                return Task.FromResult<string?>(null);
            });
            if (delivery == "steer")
            {
                recipient.Observe(User("human", "begin"), false);
                recipient.Observe(State("running"), false);
            }
            var id = (string)(await Send(c, Args(sender, delivery)))["messageId"]!;
            await Until(() => c.Status().Uncertain == 1);
            Assert.AreEqual(1, writes.Count);
            Assert.AreEqual(0, c.Status().Rejected);
            var row = new MailboxStore(Path.Combine(directory, "coordinator.db")).Find(id)!;
            Assert.IsNull(row["error"]);
            Assert.IsTrue((bool?)row["started"] == true);
        }
        await using var after = NativeCoordinator.Start(Options);
        using var reader = Open(after, true);
        Assert.AreEqual(1, after.Status().Uncertain);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    public async Task LateDenialCannotRetireAnotherOpeningsPendingInput()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var sender = Open(c);
        var pause = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var old = Open(c, true, async (input, token) =>
        {
            pause.SetResult(input);
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });
        await Send(c, Args(sender));
        var stale = await pause.Task.WaitAsync(TimeSpan.FromSeconds(10));
        old.Dispose();
        stale.Reject!();
        await Until(() => c.Status().Pending == 1);
        using var live = Open(c, true);
        await Settled(c);
        Assert.IsFalse(stale.TryCommit());
        stale.Reject!();
        Assert.AreEqual(0, c.Status().Rejected);
        Assert.AreEqual(1, writes.Count);
    }
}
