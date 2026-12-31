using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service.Hosts;

internal static partial class NativeHostRead
{
    internal sealed record NewStart(HostLink Link, Guid Connection, long Position, Guid? KeyOpening = null)
    {
        internal long? PilotThrough { get; init; }
    }

    // The host does not know the new ID yet. Take a source boundary before
    // session/new, then filter the retained suffix by the ID in its response.
    internal static async Task<NewStart> BeforeNewAsync(HostLink link, CancellationToken ct, bool keys = false)
    {
        if (!link.NativeRead || link.Rpc.IsClosed) throw Unavailable();
        var request = new JsonObject { ["beforeNew"] = true };
        if (keys) request["promptKeys"] = true;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (link.Rpc.IsClosed || result?["_meta"]?[Key] is not JsonObject value ||
            !Guid.TryParseExact(UpdateMetadata.Text(value["connection"]), "D", out var connection) ||
            connection == Guid.Empty || value["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var position) || position < 0)
            throw Unavailable();
        if (!keys) return new(link, connection, position);
        if (Id(value["keyOpening"]) is not { } opening) throw Unavailable();
        return new(link, connection, position, opening);
    }

    internal static JsonObject NewBoundary(NativeIngress ingress, CancellationToken? owner = null)
    {
        var (connection, position) = ingress.Boundary();
        if (owner is { } lost)
            return ingress.ReserveNewKeys(lost, position) is { } opening
                ? Envelope(Creation(opening, connection, position)) : new();
        return Envelope(new() { ["connection"] = connection.ToString("D"), ["position"] = position });
    }

    internal static JsonObject Change(string root) => Envelope(new() { ["changed"] = root });

    internal static JsonRpcException Unavailable() => new(JsonRpcException.InternalError,
        "The native session stream is incomplete. Reopen from the start.");

    // Only after a failed open, with no route, turn or feed lock held.
    // The host may already be gone. The next open or forget also drops
    // the bounded page queue, so cleanup cannot decide the RPC outcome.
    internal static async Task DiscardOpeningAsync(HostLink link, NativeIngress.Cursor start)
    {
        if (link.Rpc.IsClosed) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            var request = new JsonObject
            {
                ["root"] = start.Root, ["connection"] = start.Connection.ToString("D"),
                ["position"] = start.Position, ["discardOpening"] = true,
            };
            await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
                Envelope(request), limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception e) when (e is IOException or JsonRpcException or OperationCanceledException or ObjectDisposedException) { }
    }

    internal static JsonObject PromptCursor(NativeIngress.Cursor after) => new()
    {
        ["root"] = after.Root, ["connection"] = after.Connection.ToString("D"), ["position"] = after.Position,
    };

    // The cursor is private to the projection in this host. Never expose
    // it to the upstream ACP agent, or treat a malformed guard as absent.
    internal static NativeIngress.Cursor? TakePromptCursor(JsonObject meta, string root)
    {
        if (!meta.Remove(Key, out var raw)) return null;
        return InputCursor(raw, root) ?? throw Unavailable();
    }

    internal static NativeIngress.Cursor? InputCursor(JsonNode? raw, string root)
    {
        if (raw is not JsonObject { Count: 3 } obj || UpdateMetadata.Text(obj["root"]) != root ||
            !Guid.TryParseExact(UpdateMetadata.Text(obj["connection"]), "D", out var connection) ||
            connection == Guid.Empty || obj["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var position) || position < 0)
            return null;
        return new(connection, root, position);
    }

    internal static bool HasBackground(JsonNode? snapshot) =>
        snapshot is JsonObject activity && (Held(activity["backgroundHeld"]) || Held(activity["backgroundKnownHeld"]));

    static bool Held(JsonNode? value) => value is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;

    internal static async Task<(JsonObject Opened, long Through, bool Creation)> RetakeAsync(HostLink link,
        string root, (long Turn, string Prompt)? attempt, CancellationToken ct, string? neighbor = null)
    {
        var request = attempt is { } held
            ? new JsonObject { ["root"] = root, ["turn"] = held.Turn, ["retake"] = held.Prompt }
            : new JsonObject { ["root"] = root, ["retakeBackground"] = true };
        if (neighbor is not null) request["neighbor"] = neighbor;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (link.Rpc.IsClosed || result?["_meta"]?[Key] is not JsonObject value ||
            value["opened"] is not JsonObject opened || UpdateMetadata.Text(opened["sessionId"]) != root ||
            value["through"] is not JsonValue end || !end.TryGetValue<long>(out var through))
            throw Unavailable();
        return (opened, through, value["creation"] is JsonValue created && created.TryGetValue<bool>(out var yes) && yes);
    }

    internal static JsonObject RetakeReply(NativeIngress ingress, NativeIngress.Cursor input) =>
        ingress.RetainedOpening(input) is { } saved
            ? Envelope(new() { ["opened"] = JsonNode.Parse(saved.Answer), ["through"] = saved.Through, ["creation"] = saved.Creation })
            : new();

    // Only the in-host projection can report a refusal before the close
    // went upstream. A real error or lost answer remains ambiguous.
    internal static JsonObject ViewerCloseRefused() => Envelope(new() { ["closeRefused"] = true });

    internal static bool CloseRefused(JsonNode? response) =>
        response is JsonObject obj && obj["_meta"] is JsonObject meta && meta[Key] is JsonObject outcome &&
        outcome["closeRefused"] is JsonValue flag && flag.TryGetValue<bool>(out var refused) && refused;

    internal static async Task<(NativeIngress.Batch Batch, long Through, bool GuardsInput, bool GuardsClose, bool Paced)>
        PageAsync(HostLink link, NativeIngress.Cursor after, long? through, bool paceLive, CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["root"] = after.Root, ["connection"] = after.Connection.ToString("D"),
            ["position"] = after.Position, ["follow"] = true,
        };
        if (through is { } boundary) request["through"] = boundary;
        if (paceLive) request["paceLive"] = true;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (link.Rpc.IsClosed || Decode(result, after.Root, after) is not { Gap: false } batch ||
            result?["_meta"]?[Key]?["through"] is not JsonValue value || !value.TryGetValue<long>(out var end) ||
            through is { } expected && expected != end || end < batch.Next.Position ||
            end > batch.Next.Position && batch.Next.Position <= after.Position)
            throw Unavailable();
        // Older read-only hosts may still answer pages on this link.
        var guard = result["_meta"]![Key]!["guardPrompt"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;
        var close = result["_meta"]![Key]!["guardViewerClose"] is JsonValue cv && cv.TryGetValue<bool>(out var enabled) && enabled;
        var paced = paceLive && result["_meta"]![Key]!["paceLive"] is JsonValue flow &&
            flow.TryGetValue<bool>(out var supported) && supported;
        return (batch, end, guard, close, paced);
    }
}
