using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    static JsonRpcException NativeHistoryUnavailable() => new(JsonRpcException.InternalError,
        "A current, complete replay from the adapter is unavailable for this reader.");

    // A one-shot diagnostic on an isolated catalog root. Each explicit reader
    // asks again, including on an already open host. No writer or subscription.
    async Task<JsonObject> OpenNativeHistoryAsync(ClientConnection client, SessionUse use,
        SessionOpenTiming timing, CancellationToken ct)
    {
        var feed = use.Feed;
        var record = use.Record;
        var root = record.SessionId;
        var host = HostOf(record);
        bool Ready() => !feed.Retired && !feed.AgentTurnRunning && !feed.HasBackgroundWork &&
            feed.Asking == 0 && feed.PendingRequests == 0 && feed.Clients().Length == 0 &&
            store.Get(root) is { Listed: true, ParentSessionId: null, SwitchedOpenPending: false,
                HostPrompts: null or { Count: 0 } } current && current.Agent == record.Agent;

        await host.AwaitHostOfAsync(record, ct);
        List<JsonObject> rows;
        HostLink link;
        long epoch;
        JsonObject opened;
        // A close and reopen can reuse the very same link. Its in-memory
        // revocation counter also protects against that intervening close.
        bool Current() => host.OnCurrentRoute(root, link.Rpc,
            current => current == link && feed.RouteEvidenceEpoch == epoch, false);
        using (timing.Measure(SessionOpenTiming.Phase.Queue)) await feed.OpenGate.WaitAsync(ct);
        try
        {
            if (!Ready() || !feed.TurnGate.Wait(0)) throw NativeHistoryUnavailable();
            try
            {
                epoch = feed.RouteEvidenceEpoch;
                var on = host.RouteOf(root);
                var rpc = on?.Rpc ?? await host.OpenTargetAsync(root, ct, timing);
                try
                {
                    if (host.Links.FirstOrDefault(l => l.Rpc == rpc) is not { NativeRead: true } selected ||
                        !host.CanLoad || !host.ApplyOpenState(root, rpc, () => feed.RouteEvidenceEpoch == epoch))
                        throw NativeHistoryUnavailable();
                    link = selected;
                    var load = new LoadSessionRequest
                    {
                        SessionId = root, Cwd = record.Cwd, McpServers = [],
                        Meta = new() { [NativeHostRead.Key] = true },
                    };
                    // The compatibility bridge translates load into a native
                    // resume from start. The private position never leaves the host link.
                    opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionLoad,
                        AcpJson.ToNode(load), ct, null, timing) as JsonObject ?? throw NativeHistoryUnavailable();
                    var start = TakeNativeHistoryStart(root, opened);
                    if (!host.ApplyOpenState(root, rpc, () =>
                        feed.RouteEvidenceEpoch == epoch && host.MarkLiveFromOpen(root, rpc)))
                        throw NativeHistoryUnavailable();
                    var batch = await NativeHostRead.ReadAsync(host, root, start, ct);
                    if (batch is not { Gap: false } || !Current() || !Ready())
                        throw NativeHistoryUnavailable();
                    rows = NativeHistoryRows(root, batch.Updates);
                }
                finally { if (on is null) host.DoneOpening(rpc); }
            }
            finally { feed.TurnGate.Release(); }
        }
        finally { feed.OpenGate.Release(); }

        // Do not hold an open, turn or routing lock across downstream I/O.
        timing.FirstHistory = "native replay from start";
        await feed.SendNativeHistoryAsync(client, rows, Current, ct);
        return opened;
    }

    static NativeIngress.Cursor TakeNativeHistoryStart(string root, JsonObject result)
    {
        if (result["_meta"] is not JsonObject meta ||
            !meta.Remove(NativeHostRead.Key, out var value) || value is not JsonObject start ||
            !Guid.TryParseExact(UpdateMetadata.Text(start["connection"]), "D", out var connection) ||
            connection == Guid.Empty || start["position"] is not JsonValue position ||
            !position.TryGetValue<long>(out var after) || after <= 0)
            throw NativeHistoryUnavailable();
        if (meta.Count == 0) result.Remove("_meta");
        return new(connection, root, after);
    }

    // Verify the whole bounded response before sending even the first frame.
    // Keep resets and appends in wire order. Neither a local text match nor a
    // service receipt licenses changing a native ID or filling in missing text.
    internal static List<JsonObject> NativeHistoryRows(string root, IReadOnlyList<NativeSessionUpdate> updates)
    {
        var result = new List<JsonObject>(updates.Count);
        // In ACP v2 the same messageId can independently name a thought,
        // a user message and an answer in the same session.
        var initialized = new HashSet<(string Kind, string Id)>();
        bool marked = false, idle = false;
        foreach (var item in updates)
        {
            var row = item.Update;
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (item.SessionId != root || item.OwnerSessionId is not null || item.ForegroundInterval is not null ||
                row["_meta"] is not (null or JsonObject) || SubagentRouting.IsPreview(row))
                throw NativeHistoryUnavailable();
            if (item.History)
            {
                if (marked) throw NativeHistoryUnavailable();
                // An asynchronous usage sample from an earlier opening may
                // arrive here. It cannot describe the replayed transcript.
                // This reader also exposes no operations on fork cursors.
                if (kind is "usage_update" or "cursor_update") continue;
                if (kind is not ("user_message" or "agent_message" or "agent_thought" or
                    "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk") ||
                    UpdateMetadata.Text(row["messageId"]) is not { } id || string.IsNullOrWhiteSpace(id))
                    throw NativeHistoryUnavailable();
                if (kind.EndsWith("_chunk", StringComparison.Ordinal))
                {
                    if (!initialized.Contains((kind[..^"_chunk".Length], id)) || !TextBlock(row["content"]))
                        throw NativeHistoryUnavailable();
                }
                else if (row.TryGetPropertyValue("content", out var content))
                {
                    // Omitted content preserves the entity. An explicit null
                    // clears it, just as an empty replacement does.
                    if (content is not null && (content is not JsonArray blocks || !blocks.All(TextBlock)))
                        throw NativeHistoryUnavailable();
                    initialized.Add((kind, id));
                }
            }
            else if (!marked)
            {
                if (kind != "replay_complete") throw NativeHistoryUnavailable();
                marked = true;
            }
            else if (kind == "state_update")
            {
                if (UpdateMetadata.Text(row["state"]) != "idle" || row["background"] is not (null or JsonArray { Count: 0 }))
                    throw NativeHistoryUnavailable();
                idle = true;
            }
            else if (kind is not ("session_info_update" or "usage_update" or "config_option_update" or "available_commands_update"))
                throw NativeHistoryUnavailable();
            var visible = V2ClientProjection.Update(item, history: false) ?? throw NativeHistoryUnavailable();
            if (visible["_meta"] is JsonObject meta && meta.Remove(NativeHostRead.Key) && meta.Count == 0)
                visible.Remove("_meta");
            result.Add(visible);
        }
        if (!marked || !idle) throw NativeHistoryUnavailable();
        return result;

        static bool TextBlock(JsonNode? block) => block is JsonObject obj &&
            UpdateMetadata.Text(obj["type"]) == "text" && UpdateMetadata.Text(obj["text"]) is not null;
    }
}

internal sealed partial class SessionFeed
{
    internal async Task SendNativeHistoryAsync(ClientConnection client, List<JsonObject> rows,
        Func<bool> current, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (Retired || !current() || !await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(row)))
                throw new IOException("The native history route closed during replay.");
        }
        if (Retired || !current()) throw new IOException("The native history route closed during replay.");
    }
}
