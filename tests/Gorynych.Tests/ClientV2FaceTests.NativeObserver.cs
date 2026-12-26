using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    sealed class ObserverWire : IAsyncDisposable
    {
        readonly JsonRpcConnection rpc;
        internal readonly SessionFeed.NativeObserver Output;
        internal readonly ConcurrentQueue<(string Target, JsonObject Patch)> Rows = new();

        internal ObserverWire(AgentHost.NativeWriter writer)
        {
            var pipe = new DuplexLink();
            Output = writer.ObserveOn(pipe);
            var (input, output) = pipe.ClientEnd;
            rpc = new JsonRpcConnection(input, output, "continuation reader");
            rpc.NotificationHandler = (method, args) =>
            {
                if (method == AcpMethods.Client.SessionUpdate)
                    Rows.Enqueue(((string)args!["sessionId"]!, args["update"]!.AsObject()));
                return Task.CompletedTask;
            };
            rpc.Start();
        }

        internal Task InitializeAsync(CancellationToken ct) => rpc.SendRequestAsync(AcpMethods.Agent.Initialize,
            JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"observer","version":"1"}}"""), ct);

        // A rejected request is also a wire barrier for all preceding notifications.
        internal async Task FlushAsync(CancellationToken ct)
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                rpc.SendRequestAsync("session/prompt", Prompt("forbidden"), ct));
            Assert.AreEqual(JsonRpcException.MethodNotFound, error.Code);
        }

        public async ValueTask DisposeAsync()
        {
            await rpc.DisposeAsync();
            await Output.DisposeAsync();
        }
    }

    static async Task CheckInterruptedObserverAsync(AgentHost.NativeWriter writer, SessionFeed feed,
        Observation sample, string scenario, CancellationToken ct)
    {
        await using var wire = new ObserverWire(writer);
        await wire.InitializeAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int writes = 0;
        wire.Output.Trace = (direction, frame) =>
        {
            if (direction != ">" || !frame.Contains(AcpMethods.Client.SessionUpdate) || ++writes != 1) return;
            if (scenario == "cancel") stop.Cancel();
            else feed.NativeReceiptChanged();
        };
        if (scenario == "cancel")
            await Assert.ThrowsAsync<OperationCanceledException>(() => wire.Output.PublishAsync(sample, stop.Token));
        else
            Assert.IsNull(await wire.Output.PublishAsync(sample, ct));
        await wire.FlushAsync(ct);
        int count = wire.Rows.Count;
        Assert.IsTrue(count > 0);
        if (scenario == "cancel") Assert.AreEqual(1, count);
        Assert.IsNull(await wire.Output.PublishAsync(sample, ct));
        await wire.FlushAsync(ct);
        Assert.HasCount(count, wire.Rows);

        await using var fresh = new ObserverWire(writer);
        await fresh.InitializeAsync(ct);
        Assert.AreEqual(scenario == "cancel", await fresh.Output.PublishAsync(sample, ct) != null);
        await fresh.FlushAsync(ct);
        Assert.AreEqual(scenario == "receipt", fresh.Rows.IsEmpty);
    }

    static async Task CheckObserverAsync(AgentHost.NativeWriter writer, SessionFeed feed,
        Observation sample, CancellationToken ct)
    {
        await using var wire = new ObserverWire(writer);
        Assert.IsNull(await wire.Output.PublishAsync(sample, ct));
        await wire.InitializeAsync(ct);
        var attempts = await Task.WhenAll(wire.Output.PublishAsync(sample, ct),
            wire.Output.PublishAsync(sample, ct));
        Assert.IsNotNull(attempts[0]);
        Assert.AreEqual(sample.Next, attempts[0]!.End);
        Assert.AreEqual(sample.Prefix, attempts[0]!.Prefix);
        Assert.AreEqual(attempts[0], attempts[1]);
        await wire.FlushAsync(ct);
        var rows = wire.Rows.ToArray();
        var routes = sample.Previous.History.Select(x => SubagentRouting.Announcement(x.Patch))
            .OfType<string>().Prepend(Session).ToArray();
        var head = sample.Previous.History.Count;
        Assert.AreEqual(head + routes.Length + sample.Delta.Count, rows.Length);
        for (int i = 0; i < head; i++)
        {
            Assert.AreEqual(sample.Previous.History[i].Target, rows[i].Target);
            Assert.IsTrue(JsonNode.DeepEquals(sample.Previous.History[i].Patch, rows[i].Patch));
        }
        foreach (var route in routes)
        {
            Assert.AreEqual(route, rows[head].Target);
            Assert.AreEqual("replay_complete", (string?)rows[head++].Patch["sessionUpdate"]);
        }
        foreach (var row in sample.Delta)
        {
            Assert.AreEqual(row.SessionId, rows[head].Target);
            Assert.IsTrue(JsonNode.DeepEquals(V2ClientProjection.Update(row, false), rows[head++].Patch));
        }
        // Sending an isolated transcript must never bless the shared face.
        Assert.AreEqual(SessionFeed.ContinuationBoundary.Untracked, await writer.ProbeContinuationAsync(feed, sample, ct));
    }
}
