using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeFollowClosingAForegroundWaitsForFinalOutputAndIdle(bool slow)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        var wire = new Wire(lab.Service, "closing subscriber");
        await using var a = await ConnectAsync(lab.Service, 2, ct, wire: wire);
        await using var b = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(a, ct);
        await FollowLab.Open(b, ct);
        await lab.ActiveAsync(2, ct);
        var original = lab.Script.Source(1);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        var chunk = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"agent-2","content":{"type":"text","text":" waiting"}}""");
        var final = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"agent-2","content":{"type":"text","text":" stopping"}}""");
        var idle = FollowRow("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled","background":[]}""");
        lab.Source!.NotificationHandler = (method, _) =>
        {
            if (method == "session/cancel") cancelled.TrySetResult();
            return Task.CompletedTask;
        };
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains("waiting") && sent.TrySetResult() && slow) await release.Task.WaitAsync(ct);
        });
        await lab.EmitAsync(running);
        await lab.EmitAsync(chunk);
        await sent.Task.WaitAsync(ct);
        var closing = FollowLab.Close(a, ct);
        try
        {
            await cancelled.Task.WaitAsync(ct);
            await lab.EmitAsync(final);
            await lab.EmitAsync(idle);
            await LinkHarness.Until(() => b.Rows.Count >= original.Count + 4, "peer saw cancellation").WaitAsync(ct);
            if (slow) Assert.IsFalse(closing.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await closing.WaitAsync(ct);
        List<JsonObject> expected = [..original, running, chunk, final, idle];
        NativeHistoryCase.Exact(a, expected);
        NativeHistoryCase.Exact(b, expected);
        await lab.ActiveAsync(1, ct);
        Assert.IsFalse(a.Rpc.IsClosed);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    [DataRow("user_message", "same-rpc")]
    [DataRow("replay_complete", "same-rpc")]
    [DataRow("user_message", "gap")]
    [DataRow("replay_complete", "gap")]
    [DataRow("user_message", "disconnect")]
    [DataRow("replay_complete", "disconnect")]
    public async Task NativeFollowLosesAnOpeningWithoutBorrowingAnotherReadersRights(string pauseAt, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        var wire = new Wire(lab.Service, "paused opening");
        await using var slow = await ConnectAsync(lab.Service, 2, ct, wire: wire);
        await using var other = await ConnectAsync(lab.Service, 2, ct);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains(pauseAt) && sent.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        var open = FollowLab.Open(slow, ct);
        try
        {
            await sent.Task.WaitAsync(ct);
            await FollowLab.Open(other, ct);
            await lab.ActiveAsync(1, ct);
            var route = lab.Route;
            switch (mode)
            {
                case "disconnect":
                    wire.Break();
                    break;
                case "gap":
                    lab.Ingress.Forget(Session);
                    break;
                default:
                    lab.Host.MarkClosed(Session, route.Rpc);
                    lab.Host.MarkLive(Session, route.Rpc);
                    Assert.AreSame(route, lab.Route);
                    break;
            }
            if (mode != "disconnect")
                await LinkHarness.Until(() => other.Rpc.IsClosed, "active reader disconnected on gap").WaitAsync(ct);
        }
        finally { release.TrySetResult(); }
        var original = lab.Script.Source(1);
        if (mode == "disconnect")
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => open.WaitAsync(ct));
            var later = lab.Script.Source(2)[6];
            await lab.EmitAsync(later);
            await LinkHarness.Until(() => other.Rows.Count > original.Count, "healthy reader").WaitAsync(ct);
            NativeHistoryCase.Exact(other, [..original, later]);
            await lab.ActiveAsync(1, ct);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => open.WaitAsync(ct));
            var stop = original.FindIndex(r => (string?)r["sessionUpdate"] == pauseAt);
            NativeHistoryCase.Exact(slow, original.GetRange(0, stop + 1));
            NativeHistoryCase.Exact(other, original);
            await lab.ActiveAsync(0, ct);
        }
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    public async Task NativeFollowAfterASecondConductorUsesAFreshReplayFromTheSurvivingHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        await using var lab = new FollowLab(ring: 4);
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await using var second = await ConnectAsync(lab.Service, 2, ct);
        await Task.WhenAll(FollowLab.Open(first, ct), FollowLab.Open(second, ct));
        await lab.ActiveAsync(2, ct);
        var old = lab.Route;
        var before = lab.Script.Source(1);
        NativeHistoryCase.Exact(first, before);
        NativeHistoryCase.Exact(second, before);
        var added = lab.Script.Source(2).GetRange(6, 3);
        await lab.RestartAsync(added, ct);
        Assert.AreEqual(1, lab.Hosts.Launches);
        Assert.AreNotSame(old, lab.Route);
        Assert.AreEqual(old.HostId, lab.Route.HostId);
        Assert.AreEqual(1, lab.Resumes);
        await using var a = await ConnectAsync(lab.Service, 2, ct);
        await using var b = await ConnectAsync(lab.Service, 2, ct);
        await Task.WhenAll(FollowLab.Open(a, ct), FollowLab.Open(b, ct));
        await lab.ActiveAsync(2, ct);
        Assert.IsTrue(lab.Feed.Clients().All(c => !lab.Feed.HasNativeSubscription(c, old)));
        var after = lab.Script.Source(2);
        NativeHistoryCase.Exact(a, after);
        NativeHistoryCase.Exact(b, after);
        var later = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"agent-3","content":{"type":"text","text":" continued"}}""");
        await lab.EmitAsync(later);
        await LinkHarness.Until(() => a.Rows.Count > after.Count && b.Rows.Count > after.Count, "tail on new RPC").WaitAsync(ct);
        NativeHistoryCase.Exact(a, [..after, later]);
        NativeHistoryCase.Exact(b, [..after, later]);
        Assert.AreEqual(2, lab.Resumes);
        Assert.IsFalse(File.Exists(lab.Journal));
        Assert.IsNull(lab.Service.Store.Get(Session)!.JournalCheckpoint);
    }

    [TestMethod]
    public async Task NativeFollowLosingTheRouteDuringCloseDoesNotKeepAStaleSubscription()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        await using var closing = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(closing, ct);
        await lab.ActiveAsync(1, ct);
        var original = lab.Route;
        lab.FailClose = true;
        try
        {
            await FollowLab.Close(closing, ct);
            Assert.Fail("Lost native ownership must not acknowledge close.");
        }
        catch (Exception e) when (e is IOException or JsonRpcException) { }
        await LinkHarness.Until(() => lab.Host.RouteOf(Session) is null && closing.Rpc.IsClosed &&
            lab.Feed.Clients().Length == 0, "orphaned subscriber removed").WaitAsync(ct);
        lab.FailClose = false;
        await using var next = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(next, ct);
        await lab.ActiveAsync(1, ct);
        Assert.AreSame(original, lab.Route);
        Assert.AreEqual(2, lab.Resumes);
        NativeHistoryCase.Exact(next, lab.Script.Source(2));
    }

    [TestMethod]
    public async Task NativeFollowDuplicateReplayOnOneLinkPreservesTheExistingReader()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        await using var reader = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(reader, ct);
        await lab.ActiveAsync(1, ct);
        var before = lab.Script.Source(1);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(reader, ct));
        Assert.AreEqual(JsonRpcException.InvalidRequest, error.Code);
        NativeHistoryCase.Exact(reader, before);
        var next = lab.Script.Source(2)[6];
        await lab.EmitAsync(next);
        await LinkHarness.Until(() => reader.Rows.Count > before.Count, "still receiving").WaitAsync(ct);
        NativeHistoryCase.Exact(reader, [..before, next]);
        Assert.AreEqual(1, lab.Resumes);
        await lab.ActiveAsync(1, ct);
    }
}
