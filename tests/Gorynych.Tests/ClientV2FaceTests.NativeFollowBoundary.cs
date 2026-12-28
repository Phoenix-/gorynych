using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeFollowReceivesChangesBeforeTheFirstPageReply(bool gap)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab(ring: 4);
        var page = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Hosts.HoldBack = line =>
        {
            if (!line.Contains(NativeHostRead.Key)) return false;
            if (line.Contains("\"changed\"")) wake.TrySetResult();
            return line.Contains("\"rows\"") && page.TrySetResult();
        };
        await using var a = await ConnectAsync(lab.Service, 2, ct);
        var open = FollowLab.Open(a, ct);
        var extra = lab.Script.Source(2)[6];
        try
        {
            await page.Task.WaitAsync(ct);
            await lab.EmitAsync(extra);
            await wake.Task.WaitAsync(ct);
            if (gap) lab.Ingress.Forget(Session);
            Assert.IsFalse(open.IsCompleted);
            Assert.IsEmpty(a.Rows);
            Assert.IsEmpty(lab.Feed.Clients());
        }
        finally { await lab.Hosts.LetGoAsync(); }
        if (gap)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => open.WaitAsync(ct));
            Assert.IsEmpty(lab.Feed.Clients());
            Assert.IsFalse(a.Rows.Any(row => (string?)row["messageId"] == "native-3"));
        }
        else
        {
            await open.WaitAsync(ct);
            await lab.ActiveAsync(1, ct);
            NativeHistoryCase.Exact(a, [..lab.Script.Source(1), extra]);
        }
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    public async Task NativeFollowCancellingAJoinDoesNotCancelTheSharedPullOrHoldOpenGate()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        await using var a = await ConnectAsync(lab.Service, 2, ct);
        await using var b = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(a, ct);
        await lab.ActiveAsync(1, ct);
        var extra = lab.Script.Source(2)[6];
        var page = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = lab.Hosts.WireOf(lab.Hosts["codex-acp"]);
        wire.HoldBackFromService(line => line.Contains(NativeHostRead.Key) && line.Contains("\"rows\"") && page.TrySetResult());
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var joining = FollowLab.Open(b, request.Token);
        try
        {
            await page.Task.WaitAsync(ct);
            Assert.AreEqual(0, lab.Feed.OpenGate.CurrentCount);
            request.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => joining.WaitAsync(ct));
            await LinkHarness.Until(() => lab.Feed.OpenGate.CurrentCount == 1, "caller released").WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.IsEmpty(b.Rows);
            await lab.EmitAsync(extra);
        }
        finally { await wire.LetGoToServiceAsync(); }
        var before = lab.Script.Source(1);
        await LinkHarness.Until(() => a.Rows.Count > before.Count, "surviving reader caught up").WaitAsync(ct);
        NativeHistoryCase.Exact(a, [..lab.Script.Source(1), extra]);
        await lab.ActiveAsync(1, ct);
        Assert.IsEmpty(b.Rows);
        await FollowLab.Open(b, ct);
        NativeHistoryCase.Exact(b, [..before.Take(6), extra, ..before.Skip(6)]);
        await lab.ActiveAsync(2, ct);
        Assert.AreEqual(1, lab.Resumes);
    }

    [TestMethod]
    public async Task NativeFollowALateStateCannotCompleteAnUnfinishedResume()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        var rows = lab.Script.Source(1);
        lab.History = _ => [..rows.SkipLast(1)];
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Hosts.HoldBack = line => line.Contains(NativeHostRead.Key) && line.Contains("\"position\"") &&
            !line.Contains("\"rows\"") && response.TrySetResult();
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        var open = FollowLab.Open(first, ct);
        try
        {
            await response.Task.WaitAsync(ct);
            // A well-formed state after the adapter reply is already live.
            // It must not satisfy the missing initial snapshot retroactively.
            await lab.EmitAsync(rows[^1]);
            await LinkHarness.Until(() => lab.Observed.Count >= rows.Count, "late idle retained").WaitAsync(ct);
            Assert.IsFalse(open.IsCompleted);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => open.WaitAsync(ct));
        Assert.IsEmpty(first.Rows);
        Assert.IsEmpty(lab.Feed.Clients());
        lab.History = lab.Script.Source;
        await FollowLab.Open(first, ct);
        await lab.ActiveAsync(1, ct);
        NativeHistoryCase.Exact(first, lab.Script.Source(2));
        Assert.AreEqual(0, lab.Sends);
    }

    [TestMethod]
    public async Task NativeFollowRejectingTheFirstPageReleasesUnreadHistory()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab(ring: 4);
        var rows = lab.Script.Source(1);
        // An unsupported first frame, then over two more pages. The live
        // ring is far too short to supply a page from this position.
        rows.InsertRange(0, Enumerable.Range(0, 800).Select(index => new JsonObject
        {
            ["sessionUpdate"] = index == 0 ? "tool_call_update" : "agent_message",
            ["toolCallId"] = "tool", ["messageId"] = $"a{index}",
        }));
        lab.History = _ => rows;
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(first, ct));
        Assert.IsEmpty(first.RoutedRows);
        Assert.IsEmpty(lab.Feed.Clients());
        var (connection, end) = lab.Ingress.Boundary();
        var cursor = new NativeIngress.Cursor(connection, Session, end - rows.Count + 256);
        Assert.IsTrue(lab.Ingress.Follow(cursor, end).Batch.Gap, "Rejected history was still pinned after page one.");
        lab.History = lab.Script.Source;
        await FollowLab.Open(first, ct);
        NativeHistoryCase.Exact(first, lab.Script.Source(2));
    }
}
