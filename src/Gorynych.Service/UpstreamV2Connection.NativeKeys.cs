using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // Both sides of the test host must share this one claimed ingress.
    // The stream's creation cursor comes from the actual host RPC.
    string? newKeyRoot;

    internal bool CanBindNewKeys(Guid opening) =>
        connection == opening && Volatile.Read(ref claimed) == 1 && Volatile.Read(ref newKeyRoot) is null;

    internal bool BindNewKeys(Guid opening, string root) =>
        CanBindNewKeys(opening) && Interlocked.CompareExchange(ref newKeyRoot, root, null) is null;

    internal bool OwnsNewKeys(string root) => root == Volatile.Read(ref newKeyRoot);

    // A successful pull can be stale by the time the RPC writer is free.
    // Recheck the live ring at admission, even if the wakeup is delayed.
    // Do not advance the cursor, consume a page or disarm another reader.
    internal bool CoversNewKey(Cursor cursor)
    {
        lock (gate)
        {
            long floor = position - retained.Count;
            if (cursor.Connection != connection || !OwnsNewKeys(cursor.Root) ||
                cursor.Position < floor || cursor.Position > position) return false;
            if (cursor.Position == position) return true;
            foreach (var row in retained)
                if (++floor > cursor.Position && row.Json is null && (row.Owner ?? row.Session) == cursor.Root)
                    return false;
            return true;
        }
    }

    internal bool IsKeyedSubmission(string method, JsonNode? parameters) =>
        method == AcpMethods.Agent.SessionPrompt && parameters is JsonObject { Count: 3 } &&
        UpdateMetadata.Text(parameters["sessionId"]) is { } root && OwnsNewKeys(root) &&
        parameters["prompt"] is JsonArray { Count: 1 } && UpdateMetadata.Text(parameters["idempotencyKey"]) is { Length: > 0 };
}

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

    async Task<JsonNode?> SubmitNativeKeyAsync(string sessionId, JsonRpcRequest request, CancellationToken ct)
    {
        if (!IsV2) throw SessionFeed.UncertainKeyedPrompt();
        // A hit can return only the previous ID. Do not start a local
        // foreground exchange or publish the caller's proposed content.
        var response = await upstream.StartForwardRequestAsync(AcpMethods.Agent.SessionPrompt, request.Params,
            () => openSessions.ContainsKey(sessionId), ct, canWithdraw: () => !local.IsClosed);
        PromptWritten(sessionId, request.Sequence);
        return await response;
    }
}
