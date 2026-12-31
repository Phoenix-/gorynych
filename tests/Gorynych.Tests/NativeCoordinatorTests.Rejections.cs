using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    public async Task AUserWinningBeforeTryCommitLeavesTheOriginalLetterQueued()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var sender = Open(c);
        int tries = 0;
        using var target = c.Offer(Claude, B)!;
        target.Observe(State(), false);
        Assert.IsTrue(target.Publish(B, b, null, supportsSteer: true, (input, token) =>
        {
            if (++tries == 1)
            {
                target.Observe(User("real", "new human prompt"), false);
                target.Observe(State("running"), false);
            }
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            writes.Enqueue(input);
            target.Observe(User("echo", input.Text), false);
            return Task.FromResult<string?>("echo");
        }));
        await Send(c, Args(sender));
        await Until(() => c.Status().InFlight == 0);
        Assert.AreEqual(1, c.Status().Pending);
        Assert.AreEqual(0, c.Status().Uncertain);
        Assert.IsEmpty(writes);
        target.Observe(State(), false);
        await Settled(c);
        Assert.AreEqual(2, tries);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    public async Task AnExpiredSteerCannotBlockOrBecomeTheFollowingPrompt()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var sender = Open(c);
        using var target = c.Offer(Claude, B)!;
        Assert.IsTrue(target.Publish(B, b, null, supportsSteer: true, (input, _) =>
        {
            if (input.Steer) target.Observe(State(), false);
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            writes.Enqueue(input);
            target.Observe(User("echo", input.Text), false);
            return Task.FromResult<string?>("echo");
        }));
        target.Observe(User("human", "begin"), false);
        target.Observe(State("running"), false);
        var req = Args(sender, "steer");
        string expired = (string)(await Send(c, req))["messageId"]!;
        await Until(() => c.Status().InFlight == 0);
        Assert.AreEqual(0, c.Status().Uncertain);
        var copy = new MailboxStore(Path.Combine(directory, "coordinator.db"));
        Assert.IsNotNull(copy.Find(expired)!["error"]);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, req));
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(target, link: expired)));
        await Send(c, Args(sender, "queue", body: "next"));
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
        Assert.IsFalse(writes.Single().Steer);
        StringAssert.Contains(writes.Single().Text, "next");
    }

    [TestMethod]
    public async Task ParentHoldSurvivesArchiveRestoreAndHasNoImplicitParentOverride()
    {
        File.WriteAllText(Path.Combine(directory, "holds.json"),
            """{"version":1,"roots":[["claude-acp","root-b","parent"]]}""");
        var overlay = new NativeArchiveOverlay(Path.Combine(directory, "visibility"));
        overlay.SetArchived(Claude, B, true);
        await using var c = NativeCoordinator.Start(Options, overlay);
        using var sender = Open(c);
        using var target = Open(c, true);
        overlay.SetArchived(Claude, B, false);
        var request = Args(sender);
        Assert.AreEqual("parent", (string?)(await Send(c, request))["heldBy"]);
        Assert.AreEqual("parent", (string?)(await Send(c, request))["heldBy"]);
        target.Observe(State(), false);
        Assert.IsEmpty(writes);
        target.Cancel();
        Assert.AreEqual("user", (string?)(await Send(c, request))["heldBy"]);
        Assert.AreEqual(1, c.Status().Pending);
        target.Observe(User("human", "resume"), false);
        target.Observe(State(), false);
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
        Assert.AreEqual(0, c.Status().Held);
    }
}
