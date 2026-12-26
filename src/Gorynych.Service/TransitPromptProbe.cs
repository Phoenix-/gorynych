using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

// Diagnostic only. No configuration or public request can enable this probe.
// Both ends opt in for a dedicated Codex host with publication tracking.
internal sealed partial class NativeIngress
{
    internal bool TransitProbe { get; init; }
    internal Action<JsonObject>? TransitObserved { get; init; }
}

internal sealed partial class UpstreamV2Connection
{
    // Do not block the RPC read loop waiting for a later response on that loop.
    // Hold early root updates in arrival order until the private binding has
    // been written. On loss, never infer an insertion from the queued frames.
    ConcurrentDictionary<string, EarlyUpdates>? earlyTransit;

    sealed class EarlyUpdates
    {
        readonly Queue<JsonObject> queue = new();
        int remaining = 1 << 20;
        bool closed, failed;

        internal bool Stage(JsonObject frame)
        {
            lock (queue)
            {
                if (closed) return false;
                if (failed) return true;
                if (queue.Count >= 512 || (remaining -= Encoding.UTF8.GetByteCount(frame.ToJsonString())) < 0)
                    failed = true;
                else queue.Enqueue(frame);
                return true;
            }
        }

        internal void CheckBudget()
        {
            lock (queue)
                if (failed) throw new IOException("Transit probe exceeded the early update budget");
        }

        internal async Task DrainAsync(UpstreamV2Connection connection)
        {
            while (true)
            {
                JsonObject frame;
                lock (queue)
                {
                    if (failed) throw new IOException("Transit probe exceeded the early update budget");
                    if (queue.Count == 0) { closed = true; return; }
                    frame = queue.Dequeue();
                }
                await connection.ForwardNotificationAsync(Update, frame);
            }
        }
    }
}

internal sealed partial class SessionFeed
{
    internal volatile TransitInput? PendingTransit;

    internal sealed class TransitInput
    {
        internal readonly string Attempt = "transit-" + Guid.NewGuid().ToString("N");
        internal string? AcceptedId;
        internal JsonRpcConnection? Source;
        internal List<JsonObject>? Blocks;
        internal V2Insertion? Insertion;
        internal object? Route;

        internal async Task AcceptAsync(AgentHost host, SessionFeed feed, JsonRpcConnection source,
            object? route, JsonObject binding, Action remember)
        {
            if (source != Source || route == null || route != Route || AcceptedId != null ||
                UpdateMetadata.Text(binding["serviceId"]) != Attempt ||
                UpdateMetadata.Text(binding["nativeId"]) is not { Length: > 0 and <= 256 } id ||
                string.IsNullOrWhiteSpace(id) || Blocks == null || Insertion == null ||
                !Guid.TryParseExact(UpdateMetadata.Text(binding["connection"]), "D", out var guid)) return;

            foreach (var block in Blocks) block["messageId"] = id;
            AcceptedId = id;
            try
            {
                await feed.PublishV2PromptAsync(Blocks, remember, Insertion,
                    () => source.IsClosed || feed.PendingTransit != this ||
                        host.PublicationRoute(feed.SessionId, source, guid) != Route, CancellationToken.None);
            }
            catch (Exception e)
            {
                Insertion.Acknowledged.TrySetException(e);
                throw;
            }
        }
    }
}
