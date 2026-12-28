using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal sealed partial class UpstreamV2Connection
{
    // The reader registers these before running handlers concurrently.
    // Order the writes, including plain prompts, without waiting for any
    // response. A session/cancel must follow every preceding write.
    sealed class NativeWrites
    {
        readonly Dictionary<long, (Task Before, TaskCompletionSource Written)> waiting = [];
        Task last = Task.CompletedTask;

        internal void Arrived(long sequence)
        {
            lock (waiting)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add(sequence, (last, done));
                last = done.Task;
            }
        }

        internal Task Before(long sequence)
        {
            lock (waiting) return waiting[sequence].Before;
        }

        internal Task ThroughLatest()
        {
            lock (waiting) return last;
        }

        internal void Complete(long sequence)
        {
            lock (waiting)
                if (waiting.Remove(sequence, out var item)) item.Written.TrySetResult();
        }
    }

    NativeWrites? nativeWrites;

    async Task<JsonNode?> CreateWithKeysAsync(JsonRpcRequest request, JsonObject parameters,
        JsonObject meta, JsonNode? value, CancellationToken ct)
    {
        if (!IsV2 || Ingress is not { } ingress || parameters.ContainsKey("sessionId") || !openSessions.IsEmpty)
            throw Conductor.NativeHistoryUnavailable();
        var opening = NativeHostRead.BeginCreation(ingress, value);
        if (meta.Count == 0) parameters.Remove("_meta");
        UpstreamV2Projection.UpgradeMcpServers(parameters);
        var result = await upstream.SendRequestAsync(AcpMethods.Agent.SessionNew, parameters, ct);
        if (result is not JsonObject obj || UpdateMetadata.Text(obj["sessionId"]) is not { Length: > 0 } id ||
            !openSessions.TryAdd(id, 0) || !ingress.BindNewKeys(opening, id))
            throw Conductor.NativeHistoryUnavailable();
        // Only this projection can bind the host reservation to a real
        // session/new. Never trust a field supplied by the adapter.
        (obj["_meta"] ??= new JsonObject())[NativeHostRead.Key] = opening.ToString("D");
        return OpenResult(obj, id, request);
    }

    async Task<JsonNode?> SubmitNativeKeyAsync(string sessionId, JsonRpcRequest request, CancellationToken ct)
    {
        if (!IsV2 || Ingress is not { } ingress || request.Params is not JsonObject { Count: 4 } parameters ||
            parameters["_meta"] is not JsonObject { Count: 1 } meta ||
            NativeHostRead.TakePromptCursor(meta, sessionId) is not { } after ||
            parameters["prompt"] is not JsonArray { Count: 1 } ||
            UpdateMetadata.Text(parameters["idempotencyKey"]) is not { Length: > 0 })
            throw Conductor.NativeHistoryUnavailable();
        parameters.Remove("_meta");
        // A hit can return only the previous ID. Do not start a local
        // foreground exchange or publish the caller's proposed content.
        var response = await upstream.StartForwardRequestAsync(AcpMethods.Agent.SessionPrompt, parameters,
            () => openSessions.ContainsKey(sessionId) && ingress.CanWriteKey(after),
            ct, canWithdraw: () => !local.IsClosed);
        PromptWritten(sessionId, request.Sequence);
        return await response;
    }
}
