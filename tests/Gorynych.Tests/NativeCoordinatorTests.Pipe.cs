using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    static async Task<JsonRpcConnection> ToolPipe(INativePeerOpening opening, bool initialize, CancellationToken ct)
    {
        var port = await ServicePipe.ConnectAsync(opening.Server.Args[2], TimeSpan.FromSeconds(4), ct);
        Assert.IsNotNull(port);
        var rpc = new JsonRpcConnection(port, port, "isolated native tool");
        rpc.Start();
        try
        {
            if (initialize) await rpc.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }, ct);
            return rpc;
        }
        catch
        {
            await rpc.DisposeAsync();
            throw;
        }
    }

    [TestMethod]
    public async Task AQueuedUnixClientSurvivesRecyclingTheLastPeerListener()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Unix socket accept queue.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var name = "gyn-queue-" + Id();
        using var endpoint = PipeListener.KeepUnixEndpoint(name);
        using var first = PipeListener.Create(name);
        using var active = await ServicePipe.ConnectAsync(name, TimeSpan.FromSeconds(3), ct);
        Assert.IsNotNull(active);
        await first.WaitForConnectionAsync(ct);
        using var queued = await ServicePipe.ConnectAsync(name, TimeSpan.FromSeconds(3), ct);
        Assert.IsNotNull(queued);
        await queued.WriteAsync(new byte[] { 42 }, ct);
        first.Dispose();
        using var next = PipeListener.Create(name);
        await next.WaitForConnectionAsync(ct);
        var data = new byte[1];
        Assert.AreEqual(1, await next.ReadAsync(data, ct));
        Assert.AreEqual(42, (int)data[0]);
    }

    [TestMethod]
    public async Task SilentToolConnectionsCannotOccupyEveryListenerIndefinitely()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var coordinator = NativeCoordinator.Start(Options with { Time = clock });
        using var first = Open(coordinator);
        using var second = Open(coordinator, true);
        // A suspended client may not even have sent initialize. Another
        // process may stop just before its actual call.
        await using var a1 = await ToolPipe(first, false, ct);
        await using var a2 = await ToolPipe(first, true, ct);
        await using var b1 = await ToolPipe(second, false, ct);
        await using var b2 = await ToolPipe(second, true, ct);
        await Until(() => clock.Waiting == 4);
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.IsFalse(a1.IsClosed || a2.IsClosed || b1.IsClosed || b2.IsClosed);
        await a2.SendRequestAsync(GorynychProtocol.MethodPeers,
            new JsonObject { ["token"] = first.Server.Args[4], ["paged"] = true }, ct);
        await Until(() => clock.WaitingFor(TimeSpan.FromSeconds(15)) == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Task.WhenAll(a1.Completion, b1.Completion, b2.Completion).WaitAsync(ct);
        Assert.IsFalse(a2.IsClosed);
        clock.Advance(TimeSpan.FromSeconds(14));
        await a2.Completion.WaitAsync(ct);
        Assert.IsEmpty(writes);
        Assert.AreEqual(2, coordinator.Status().Openings);
        // A fresh tool call uses the original opening after hours of idle.
        clock.Advance(TimeSpan.FromHours(6));
        await using var next = await ToolPipe(first, true, ct);
        var receipt = await next.SendRequestAsync(GorynychProtocol.MethodSendMessage, Args(first, "queue"), ct);
        Assert.AreEqual("accepted", (string?)receipt!["status"]);
        await Settled(coordinator);
        Assert.HasCount(1, writes);
    }

    [TestMethod]
    public async Task AnInProgressReplyIsNotAnIdlePipe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var coordinator = NativeCoordinator.Start(Options with { Time = clock });
        using var first = Open(coordinator);
        var claimed = new TaskCompletionSource<NativePeerInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var second = Open(coordinator, true, (input, _) =>
        {
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            claimed.SetResult(input);
            return Task.FromResult<string?>("known");
        });
        var letter = await Send(coordinator, Args(first, "queue"));
        var held = await claimed.Task.WaitAsync(ct);
        await using var caller = await ToolPipe(second, true, ct);
        await Until(() => clock.WaitingFor(TimeSpan.FromSeconds(15)) == 1);
        var reply = caller.SendRequestAsync(GorynychProtocol.MethodReplyMessage,
            Args(second, "queue", (string)letter["messageId"]!), ct);
        await Until(() => clock.WaitingFor(TimeSpan.FromSeconds(15)) == 0);
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.IsFalse(caller.IsClosed || reply.IsCompleted);
        second.Observe(User("known", held.Text), false);
        Assert.AreEqual("accepted", (string?)(await reply)!["status"]);
        await Settled(coordinator);
        Assert.HasCount(1, writes);
        Assert.AreEqual(B, writes.Single().Sender.Root);
        await Until(() => clock.WaitingFor(TimeSpan.FromSeconds(15)) == 1);
        clock.Advance(TimeSpan.FromSeconds(15));
        await caller.Completion.WaitAsync(ct);
    }
}
