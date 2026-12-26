using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Service;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task CheckFollowAsync(Writer writer, SessionFeed feed, SqliteNativeIngressStore store,
        NativeScope scope, NativeIngress ingress, Writer.Observation sample, Func<Task> emit,
        string scenario, CancellationToken ct)
    {
        await using var wire = new ObserverWire(writer);
        await wire.InitializeAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var release = new ManualResetEventSlim();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Output.Trace = (direction, frame) =>
        {
            if (direction == ">" && frame.Contains(AcpMethods.Client.SessionUpdate) && paused.TrySetResult())
                release.Wait(ct);
        };
        var loop = wire.Output.FollowAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(10),
            stop.Token, TimeSpan.FromMilliseconds(100));
        try
        {
            Assert.AreSame(paused.Task, await Task.WhenAny(loop, paused.Task).WaitAsync(ct));
            // An identical chunk arrives over the real adapter RPC during history.
            await emit();
            await LinkHarness.Until(() => ingress.Read(Session, sample.Next).Next.Position > sample.Next.Position,
                "live chunk").WaitAsync(ct);
            Assert.AreEqual(sample.Next, store.ReadContinuation(scope)!.End);
            release.Set();
            int initial = sample.Previous.History.Count + 1 + sample.Delta.Count;
            async Task WaitForRows(int count)
            {
                var ready = LinkHarness.Until(() => wire.Rows.Count >= count || loop.IsCompleted, "observer rows");
                await ready.WaitAsync(ct);
                if (loop.IsCompleted) Assert.Fail($"Stopped early: {await loop}");
                Assert.HasCount(count, wire.Rows);
            }
            await WaitForRows(initial + 1);
            ingress.Created("other", ingress.BeforeNew());
            ingress.Append(new("other", null, JsonNode.Parse("""{"sessionUpdate":"state_update","state":"idle"}""")!.AsObject()));
            var empty = ingress.Read(Session, sample.Next).Next;
            await LinkHarness.Until(() => store.ReadContinuation(scope)?.End == empty, "empty advance").WaitAsync(ct);
            await emit();
            await WaitForRows(initial + 2);
            await LinkHarness.Until(() => wire.Output.LastPublished?.End.Position == empty.Position + 1,
                "confirmed suffix").WaitAsync(ct);
            if (scenario == "follow-route")
            {
                var metadata = wire.Rows.Single(x => (string?)x.Patch["sessionUpdate"] == "session_info_update");
                Assert.IsTrue(metadata.Patch.ContainsKey("_meta"));
                Assert.IsNull(metadata.Patch["_meta"]);
            }
            var expected = Writer.Stop.InvalidResponse;
            switch (scenario)
            {
                case "follow-cancel": expected = Writer.Stop.Cancelled; stop.Cancel(); break;
                case "follow-replay": ingress.BeginReplay(Session); break;
                case "follow-receipt": feed.NativeReceiptChanged(); break;
                case "follow-route": expected = Writer.Stop.Detached; await writer.DisposeAsync(); break;
            }
            Assert.AreEqual(expected, await loop.WaitAsync(ct));
            Assert.AreEqual(1, wire.Rows.Count(x => (string?)x.Patch["sessionUpdate"] == "replay_complete"));
            Assert.AreEqual(3, wire.Rows.Count(x => (string?)x.Patch["messageId"] == "late"));
            Assert.HasCount(initial + 2, wire.Rows);
            Assert.AreEqual(empty.Position + 1, store.ReadContinuation(scope)!.End.Position);
            Assert.IsNull(store.ReadRoute(scope)!.Value.Connection);
        }
        finally
        {
            release.Set();
            stop.Cancel();
            await loop.WaitAsync(ct);
        }
    }
}
