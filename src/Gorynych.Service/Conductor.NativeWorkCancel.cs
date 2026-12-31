using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Service;

internal sealed partial class NativeTranscript
{
    // Omission preserves a patch. An explicit clear, final status or confirmed
    // quiet owner retires the capability. Never infer it from a background ID.
    readonly HashSet<(string Address, string Field, string Id)> cancellable = [];

    internal void ProjectCancellation(Frame frame, JsonObject update, bool writable)
    {
        if (frame.Kind == "state_update" && UpdateMetadata.Text(update["state"]) == "idle" &&
            update["background"] is JsonArray { Count: 0 })
        {
            lock (cancellable) cancellable.RemoveWhere(x => x.Address == frame.Session);
            return;
        }
        if (frame.Kind is not ("terminal_update" or "tool_call_update")) return;
        bool terminal = frame.Kind == "terminal_update";
        string field = terminal ? "terminalId" : "toolCallId";
        var key = (frame.Session, field, RequiredId(update, field));
        bool final = terminal ? update["exitStatus"] is not null :
            UpdateMetadata.Text(update["status"]) is "completed" or "failed" or "cancelled";
        if (!update.ContainsKey("capabilities") && !final) return;
        bool allowed = writable && !final && update["capabilities"] is JsonObject caps && caps["cancel"] is JsonObject;
        lock (cancellable)
        {
            if (allowed) cancellable.Add(key);
            else cancellable.Remove(key);
        }
        if (writable && update.ContainsKey("capabilities"))
            frame.Value["capabilities"] = allowed ? new JsonObject { ["cancel"] = new JsonObject() } : null;
    }

    internal bool CanCancel(string address, string field, string id)
    {
        lock (cancellable) return cancellable.Contains((address, field, id));
    }
}

internal sealed partial class SessionFeed
{
    internal sealed partial class NativeReader
    {
        internal NativeIngress.Cursor? CancelPosition(string address, string field, string id)
        {
            lock (feed.clientsGate)
            {
                if (!feed.PublishedReader(this) || feed.NativeViewerUnderGate || feed.Relaying ||
                    feed.NativeSelection?.CanWrite(feed.SessionId) != true || stream.AwaitingCreator ||
                    stream.InputRetired || stream.Restriction is not null || !stream.GuardsInput ||
                    Next != stream.End || !stream.CanCancel(address, field, id)) return null;
                return stream.LastReadUnderGate;
            }
        }
    }

    internal sealed partial class NativeStream
    {
        internal bool CanCancel(string address, string field, string id) => transcript.CanCancel(address, field, id);
    }
}

public sealed partial class Conductor
{
    internal async Task<JsonNode?> CancelNativeWorkAsync(ClientConnection client, JsonRpcRequest request, CancellationToken ct)
    {
        static JsonRpcException Invalid() => new(JsonRpcException.InvalidParams, "No current cancellable item on this reader.");
        var field = request.Method == V2.AcpMethods.Agent.TerminalCancel ? "terminalId" : "toolCallId";
        if (Draining || request.Params is not JsonObject args ||
            UpdateMetadata.Text(args["sessionId"]) is not { Length: > 0 } address ||
            UpdateMetadata.Text(args[field]) is not { Length: > 0 } id) throw Invalid();
        SessionFeed.NativeReader? reader = null;
        NativeIngress.Cursor position = default;
        foreach (var root in client.Held)
        {
            if (!feeds.TryGetValue(root, out var feed) || feed.ActiveNativeReader(client) is not { } candidate ||
                candidate.CancelPosition(address, field, id) is not { } after) continue;
            if (reader is not null) throw Invalid();
            reader = candidate;
            position = after;
        }
        if (reader?.Link is not { NativeOwner: { } host } link || !UpstreamV2Connection.HasWorkCancel(link)) throw Invalid();
        var parameters = new JsonObject
        {
            ["sessionId"] = address, [field] = id,
            ["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(position) },
        };
        return await link.Rpc.ForwardRequestAsync(request.Method, parameters,
            () => !Draining && !IsStopping(host.Name) && host.OnCurrentRoute(position.Root, link.Rpc,
                current => current == link && !current.Stopping && reader.CancelPosition(address, field, id) == position, false), ct);
    }
}

internal sealed partial class UpstreamV2Connection
{
    internal const string WorkCancel = "gorynych/nativeWorkCancel";
    internal static bool HasWorkCancel(HostLink link) =>
        link.Info.Meta?[WorkCancel] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;

    Task<JsonNode?> ForwardNativeCancelAsync(string method, JsonObject? parameters, string? address, CancellationToken ct)
    {
        var field = method == V2.AcpMethods.Agent.TerminalCancel ? "terminalId" : "toolCallId";
        if (!IsV2 || Ingress is not { FullCatalog: true } ingress || address is null ||
            UpdateMetadata.Text(parameters?[field]) is not { Length: > 0 } id ||
            parameters?["_meta"] is not JsonObject meta || meta[NativeHostRead.Key] is not JsonObject guard ||
            UpdateMetadata.Text(guard["root"]) is not { Length: > 0 } root ||
            NativeHostRead.InputCursor(guard, root) is not { } cursor)
            throw Conductor.NativeHistoryUnavailable();
        return upstream.ForwardRequestAsync(method, new JsonObject { ["sessionId"] = address, [field] = id },
            () => openSessions.ContainsKey(root) && sessions.TryGetValue(root, out var session) && session.NativeFollow &&
                (address == root || subagents.RootOf(address) == root) &&
                ingress.Unchanged(cursor), ct);
    }
}
