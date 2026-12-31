using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    public async Task DiscoveryExposesOnlySupportedToolsEvenBeforePublish()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var candidate = c.Offer(Codex, null)!;
        var tools = await PeersServer.ListToolsAsync(candidate.Server.Args[2], candidate.Server.Args[4], null, default);
        var names = tools["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToArray();
        CollectionAssert.AreEquivalent(new[] { "list_agents", "send_message", "reply_message" }, names);
        await Assert.ThrowsAsync<JsonRpcException>(() => c.RequestAsync("session/prompt", new JsonObject(), default));
        Assert.IsFalse(NativeCoordinator.IsPeerPipe("gyn-native-peers-test"));
        Assert.IsFalse(NativeCoordinator.IsPeerPipe("gyn207-tools-" + Id()));
        Assert.AreEqual(0, c.Status().Openings);
    }

    [TestMethod]
    public async Task HumanInputAtTheWriterAndRacingDisposalBothWin()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var second = Open(c, true, async (input, token) =>
        {
            arrived.SetResult();
            await proceed.Task.WaitAsync(token);
            if (input.TryCommit()) writes.Enqueue(input);
            return null;
        });
        await Send(c, Args(first));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        second.Observe(User("new", "user wins"), false);
        second.Observe(State("running"), false);
        proceed.SetResult();
        await Until(() => c.Status().InFlight == 0);
        Assert.IsEmpty(writes);
        second.Dispose();
        using var replacement = Open(c, true, idle: false);
        Assert.IsEmpty(writes);
    }

    [TestMethod]
    public async Task BlocksHistoryAndOldInputIdsButAcceptsALiveIdAfterLongReplay()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        using var second = c.Offer(Claude, B)!;
        var update = User("history", new string('z', 2048));
        for (int i = 0; i < 80_000; i++)
        {
            update["messageId"] = "old-" + i;
            second.Observe(update, replay: true);
        }
        second.Observe(State("running"), false);
        Assert.IsTrue(second.Publish(B, b, null, supportsSteer: true, (input, _) =>
        {
            if (input.TryCommit())
            {
                writes.Enqueue(input);
                second.Observe(User("echo", input.Text, true), false);
            }
            return Task.FromResult<string?>("echo");
        }));
        second.Observe(User("old-0", "duplicate"), false);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first, "steer")));
        second.Observe(User("new", "fresh"), false);
        await Send(c, Args(first, "steer"));
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
    }

    [TestMethod]
    public async Task ConcurrentDuplicateRequestsAndEarlyReplyAreBoundToOneEcho()
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c);
        var committed = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var second = Open(c, true, (item, _) =>
        {
            if (!item.TryCommit()) return Task.FromResult<string?>(null);
            writes.Enqueue(item);
            committed.TrySetResult(item);
            return Task.FromResult<string?>("echo");
        });
        string request = Id();
        var receipts = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => Send(c, Args(first, id: request)))));
        Assert.IsTrue(receipts.All(r => (string)r["messageId"]! == request));
        var input = await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        second.Observe(User("human", input.Text), false);
        second.Observe(State("running"), false);
        var reply = Send(c, Args(second, "queue", request));
        Assert.IsFalse(reply.IsCompleted);
        second.Observe(User("echo", null), false);
        second.Observe(User("echo", input.Text[..3], true), false);
        Assert.IsFalse(reply.IsCompleted);
        second.Observe(User("echo", input.Text[3..], true), false);
        await reply;
        await Settled(c);
        Assert.AreEqual(2, writes.Count);
        Assert.AreEqual(1, writes.Count(item => item.Sender.Root == A));
    }
}
