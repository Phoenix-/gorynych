using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service.Hosts;

internal static partial class NativeHostRead
{
    internal static Guid? RelayId(JsonNode? value) =>
        value is JsonObject { Count: 1 } obj ? Id(obj["relay"]) : null;

    internal static JsonObject RelayOption(Guid id) => new() { ["relay"] = id.ToString("D") };

    internal static async Task ReserveRelayAsync(HostLink link, string root, Guid id, bool repeat, CancellationToken ct,
        NativeIngress.Cursor? idle = null)
    {
        var request = RelayOption(id);
        request["root"] = root;
        request["beginRelay"] = repeat;
        if (idle is { } cursor) request["idle"] = PromptCursor(cursor);
        var reply = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (RelayId(reply?["_meta"]?[Key]) != id) throw Conductor.NativeHistoryUnavailable();
    }

    internal static async Task ReleaseRelayAsync(HostLink link, string root, Guid id)
    {
        if (link.Rpc.IsClosed) return;
        var request = RelayOption(id);
        request["root"] = root;
        request["release"] = true;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), limit.Token); }
        catch (Exception) { } // Connection loss also releases the lease.
    }

    // A null page means the upstream load was rejected. Its own response
    // carries the cause. All other invalid replies fail immediately.
    internal static async Task<NativeIngress.RelayPage?> RelayPageAsync(HostLink link, string root, Guid id,
        long index, CancellationToken ct)
    {
        var request = RelayOption(id);
        request["root"] = root;
        request["page"] = index;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (result?["_meta"]?[Key] is not JsonObject payload ||
            UpdateMetadata.Text(payload["root"]) != root || Id(payload["relay"]) != id ||
            payload["page"] is not JsonValue at || !at.TryGetValue<long>(out var page) || page != index)
            throw Conductor.NativeHistoryUnavailable();
        if (payload.Count == 4 && payload["loadFailed"] is JsonValue failure &&
            failure.TryGetValue<bool>(out var rejected) && rejected) return null;
        if (payload["rows"] is not JsonArray rows || DecodeRows(rows, root) is not { } batch)
            throw Conductor.NativeHistoryUnavailable();
        if (payload.Count == 4 && batch.Count != 0) return new(batch);
        if (payload.Count != 6 || Id(payload["connection"]) is not { } connection ||
            payload["position"] is not JsonValue pos || !pos.TryGetValue<long>(out var end) || end < 0)
            throw Conductor.NativeHistoryUnavailable();
        return new(batch, new(connection, root, end));
    }

    internal static async Task<JsonObject> RelayControlAsync(NativeIngress ingress, CancellationToken lost,
        string root, JsonObject request, bool live)
    {
        NativeIngress.Cursor? idle = null;
        if (request.Remove("idle", out var value))
        {
            if (InputCursor(value, root) is not { } cursor ||
                request["beginRelay"] is not JsonValue begin || !begin.TryGetValue<bool>(out var again) || !again)
                return new();
            idle = cursor;
        }
        if (request.Count != 3 || Id(request["relay"]) is not { } id) return new();
        if (request["beginRelay"] is JsonValue start && start.TryGetValue<bool>(out var repeat))
            return (!repeat || live) && ingress.ReserveRelay(root, id, lost, repeat, idle) == id
                ? Envelope(RelayOption(id)) : new();
        if (request["release"] is JsonValue done && done.TryGetValue<bool>(out var release) && release)
        {
            ingress.ReleaseRelay(root, lost, id);
            return new();
        }
        if (request["page"] is not JsonValue at || !at.TryGetValue<long>(out var index) || index < 0) return new();
        var reply = RelayOption(id);
        reply["root"] = root;
        reply["page"] = index;
        if (await ingress.NextRelayPageAsync(root, lost, id, index) is not { } page)
        {
            if (!ingress.RelayLoadFailed(root, lost, id, index)) return new();
            reply["loadFailed"] = true;
            return Envelope(reply);
        }
        reply["rows"] = EncodeRows(page.Rows);
        if (page.End is { } end)
        {
            reply["connection"] = end.Connection.ToString("D");
            reply["position"] = end.Position;
        }
        return Envelope(reply);
    }
}

public sealed partial class AdapterHost
{
    // Do not block the ordered request reader on a page. A different root
    // or the cancellation of this very read can arrive on the same link.
    async Task AnswerRelayAsync(Connection connection, JsonNode id, NativeIngress ingress, string root, JsonObject request)
    {
        JsonObject reply;
        try
        {
            bool alreadyOpen;
            lock (state)
            {
                if (current != connection || connection.IsLost) return;
                if (subagents.RootOf(root) is not null && !request.ContainsKey("release"))
                    throw Conductor.NativeHistoryUnavailable();
                alreadyOpen = live.Contains(root);
            }
            reply = await NativeHostRead.RelayControlAsync(ingress, connection.Lost.Token, root, request, alreadyOpen);
        }
        catch (Exception) { reply = new(); }
        await TryWriteAsync(connection, Response(id, reply));
    }
}
