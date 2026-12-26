using Gorynych.Acp;
using Gorynych.Service;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task CheckObserverFenceAsync(AgentHost host, SqliteNativeIngressStore store,
        NativeScope scope, AgentHost.NativeWriter writer, Observation sample, string scenario, CancellationToken ct)
    {
        bool header = scenario == "header-swap";
        bool local = scenario != "sqlite-swap";
        await using var old = new ObserverWire(writer);
        await old.InitializeAsync(ct);
        using var release = new ManualResetEventSlim();
        int writes = 0;
        var paused = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Output.Trace = (direction, frame) =>
        {
            // Trace runs after the complete frame has been written.
            if (direction != ">" || !frame.Contains(AcpMethods.Client.SessionUpdate)) return;
            writes++;
            if (header)
            {
                var patch = System.Text.Json.Nodes.JsonNode.Parse(frame)?["params"]?["update"];
                if ((string?)patch?["sessionUpdate"] != "terminal_update" ||
                    (string?)patch["terminalId"] != "term" || patch["output"] != null) return;
            }
            if (paused.TrySetResult(writes)) release.Wait(ct);
        };
        var sending = Task.Run(() => old.Output.PublishAsync(sample, ct), ct);
        try
        {
            Assert.AreSame(paused.Task, await Task.WhenAny(paused.Task, sending).WaitAsync(ct));
            var delivered = await paused.Task;
            await LinkHarness.Until(() => old.Rows.Count == delivered, "observer frame").WaitAsync(ct);
            if (header) Assert.AreEqual("terminal_update", (string?)old.Rows.Last().Patch["sessionUpdate"]);
            if (local)
                await writer.DisposeAsync().AsTask().WaitAsync(ct);
            else
                Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(
                    new NativeRouteChange(scope, sample.Attachment, sample.Next.Connection)));
        }
        finally { release.Set(); }
        Assert.IsNull(await sending.WaitAsync(ct));
        await old.FlushAsync(ct);
        var count = old.Rows.Count;
        Assert.IsNull(await old.Output.PublishAsync(sample, ct));
        await old.FlushAsync(ct);
        Assert.HasCount(count, old.Rows);
        Assert.IsNull(store.ReadContinuation(scope, sample));
        Assert.AreEqual(sample.Next, store.ReadContinuation(scope)!.End);

        // A new owner on the same connection needs a full observation and
        // a separate output. Revoking the obsolete writer cannot clear it.
        await writer.DisposeAsync();
        var current = store.ReadRoute(scope)!.Value;
        await using var replacement = await AgentHost.NativeWriter.OpenAsync(host, scope.Root, store, current.Token, ct);
        Assert.IsNotNull(replacement);
        var full = await replacement.ObserveReplacementAsync(null, ct);
        Assert.IsNotNull(full);
        Assert.AreNotEqual(sample.Attachment, full.Attachment);
        Assert.AreEqual(sample.Next, full.Next);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, full));
        await using var fresh = new ObserverWire(replacement);
        await fresh.InitializeAsync(ct);
        Assert.IsNull(await fresh.Output.PublishAsync(sample, ct));
        Assert.AreEqual(full.Next, (await fresh.Output.PublishAsync(full, ct))?.End);
        await fresh.FlushAsync(ct);
        Assert.HasCount(full.Previous.History.Count + 1 + full.Delta.Count + (header ? 1 : 0), fresh.Rows);
        if (local) Assert.AreEqual(await paused.Task, count);
    }
}
