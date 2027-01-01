using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    public async Task CancelledRootKeepsTheQueueThroughRestartAndHistoryUntilFreshHumanInput()
    {
        string issued;
        await using (var c = NativeCoordinator.Start(Options))
        {
            using var sender = Open(c);
            using var target = Open(c, true);
            target.Observe(User("stopped", "question"), false);
            target.Observe(State("running"), false);
            target.Cancel();
            target.Observe(State(cancel: true), false);
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(sender, "steer")));
            var row = await Send(c, Args(sender));
            Assert.AreEqual("held", (string?)row["status"]);
            issued = (string)row["messageId"]!;
            Assert.AreEqual(1, c.Status().Held);
        }
        await using var reopened = NativeCoordinator.Start(Options);
        using var aPeer = Open(reopened);
        using var root = Open(reopened, true);
        root.Observe(User("stopped", "question"), true);
        root.Observe(User("stopped", "duplicate"), false);
        root.Observe(State(), false);
        Assert.IsTrue(reopened.Status() is { Held: 1, Pending: 1, InFlight: 0 });
        Assert.IsEmpty(writes);
        root.Observe(User("new", "resume"), false);
        root.Observe(State("running"), false);
        Assert.AreEqual(0, reopened.Status().Held);
        Assert.AreEqual(1, reopened.Status().Pending);
        root.Observe(State(), false);
        await Settled(reopened);
        Assert.AreEqual(1, writes.Count);
        StringAssert.Contains(writes.First().Text, issued);
    }

    [TestMethod]
    public async Task ASecondWorkspaceCannotAdoptAQueuedLetter()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        using (var target = Open(c, true))
        {
            target.Observe(State("requires_action"), false);
            await Send(c, Args(first));
            Assert.AreEqual(1, c.Status().Pending);
        }
        using (var substituted = Open(c, true, workspace: a))
        {
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first)));
            Assert.AreEqual(1, c.Status().Pending);
            Assert.IsEmpty(writes);
        }
        using var actual = Open(c, true);
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    [DataRow("idle", 1)]
    [DataRow("idle", null)]
    [DataRow("running", 0)]
    [DataRow("requires_action", 0)]
    [DataRow("unknown", 0)]
    public async Task OnlyCurrentRootInputCanBeSteered(string state, int? background)
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        using var second = Open(c, true, idle: false);
        second.Observe(User("seed", new string('x', 8192)), true);
        second.Observe(State(state, background), false);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first, "steer")));
        await Send(c, Args(first));
        Assert.AreEqual(1, c.Status().Pending);
        Assert.IsEmpty(writes);
        second.Observe(State(), false);
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
        Assert.IsFalse(writes.First().Steer);
    }

    [TestMethod]
    [DataRow("turn")]
    [DataRow("permission")]
    [DataRow("close")]
    [DataRow("stop")]
    [DataRow("background")]
    public async Task SteerRechecksTurnAndOpeningAtTheWriter(string race)
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        var ready = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var second = Open(c, true, async (input, _) =>
        {
            ready.SetResult(input);
            await resume.Task;
            if (input.TryCommit()) writes.Enqueue(input);
            return null;
        });
        second.Observe(User("live", "working"), false);
        second.Observe(State("running"), false);
        await Send(c, Args(first, "steer"));
        var captured = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        switch (race)
        {
            case "permission":
                second.Observe(State("requires_action"), false);
                second.Observe(State("running"), false);
                break;
            case "turn":
                second.Observe(State(), false);
                second.Observe(User("other", "working"), false);
                second.Observe(State("running"), false);
                break;
            case "stop": second.Cancel(); break;
            case "close": second.Dispose(); break;
            case "background": second.Observe(State("running", 1), false); break;
        }
        resume.SetResult();
        await Until(() => c.Status().InFlight == 0);
        Assert.IsFalse(captured.TryCommit());
        Assert.IsEmpty(writes);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("wrong-id")]
    [DataRow("wrong-body")]
    [DataRow("extra")]
    [DataRow("replay")]
    [DataRow("verified")]
    public async Task LostEchoNeedsAnExactIdAndBodyFromTheNextSuccessfulOpening(string proof)
    {
        string body;
        await using (var c = NativeCoordinator.Start(Options))
        {
            using var first = Open(c);
            using var target = Open(c, true, (item, _) =>
            {
                if (item.TryCommit()) writes.Enqueue(item);
                return Task.FromResult<string?>(proof == "missing" ? null : "confirmed-id");
            });
            await Send(c, Args(first));
            var db = Path.Combine(directory, "coordinator.db");
            if (proof != "missing")
                await Until(() =>
                {
                    var copy = new MailboxStore(db);
                    return copy.PendingRecipients().FirstOrDefault() is { } address &&
                        copy.Read(address, 0, 1, true)[0]["acpSubmission"]?["messageId"] is not null;
                });
            else await Until(() => c.Status().Uncertain == 1);
            body = writes.Single().Text;
            if (proof == "replay") target.Observe(User("confirmed-id", body), true);
            target.Dispose();
            await Until(() => c.Status().Uncertain == 1);
        }

        await using var reopened = NativeCoordinator.Start(Options);
        using var active = Open(reopened);
        using var reader = reopened.Offer(Claude, B)!;
        var id = proof == "wrong-id" ? "substitute" : "confirmed-id";
        if (proof != "replay")
        {
            reader.Observe(User(id, null), true);
            reader.Observe(User(id, body[..5], true), true);
            reader.Observe(User(id, proof == "wrong-body" ? "wrong" : body[5..], true), true);
            if (proof == "extra") reader.Observe(User(id, "tail", true), true);
        }
        reader.Observe(State(), false);
        Assert.IsTrue(reader.Publish(B, b, null, supportsSteer: true, (item, _) =>
        {
            writes.Enqueue(item);
            return Task.FromResult<string?>(null);
        }));
        await Until(() => reopened.Status().InFlight == 0);
        Assert.AreEqual(proof == "verified" ? 0 : 1, reopened.Status().Uncertain);
        Assert.AreEqual(1, writes.Count);
    }
}
