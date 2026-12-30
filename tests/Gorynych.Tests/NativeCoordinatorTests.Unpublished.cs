using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    public async Task UnpublishedUserEventsRespectSelectionAndOpeningOwnership()
    {
        NativePeerAddress key = new(Claude, B);
        await using var coordinator = NativeCoordinator.Start(Options with { Allowed = [key] });
        INativeUserObserver observer = coordinator;
        observer.UserCancelled(new(Codex, B));
        observer.UserCancelled(new(Claude, A));
        Assert.AreEqual(0, coordinator.Status().Held);
        observer.UserCancelled(key);
        observer.UserCancelled(key);
        Assert.IsTrue(coordinator.Status() is { Held: 1, Openings: 0 });
        observer.UserInputAccepted(new(Codex, B));
        Assert.AreEqual(1, coordinator.Status().Held);
        using var root = Open(coordinator, true);
        observer.UserInputAccepted(key);
        Assert.AreEqual(1, coordinator.Status().Held);
        root.Observe(User("new", "manual"), false);
        observer.UserCancelled(key);
        Assert.AreEqual(0, coordinator.Status().Held);
        Assert.IsEmpty(writes);
    }

    [TestMethod]
    public async Task UnpublishedInputCannotReleaseAStopWithAnUncertainLetter()
    {
        NativePeerAddress key = new(Claude, B);
        await using var coordinator = NativeCoordinator.Start(Options);
        using var sender = Open(coordinator);
        using (var target = Open(coordinator, true, (input, _) =>
        {
            if (input.TryCommit()) writes.Enqueue(input);
            return Task.FromResult<string?>(null);
        }))
        {
            await Send(coordinator, Args(sender));
            await Until(() => coordinator.Status().Uncertain == 1);
        }
        coordinator.UserCancelled(key);
        coordinator.UserInputAccepted(key);
        Assert.IsTrue(coordinator.Status() is { Held: 1, Uncertain: 1 });
        Assert.AreEqual(1, writes.Count);
    }
}
