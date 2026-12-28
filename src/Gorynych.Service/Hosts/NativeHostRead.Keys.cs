using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service.Hosts;

internal static partial class NativeHostRead
{
    // Private to the existing host link. A cursor only names a place in
    // history. A keyed write additionally requires a single-use permission.
    internal static Guid? Id(JsonNode? value) =>
        Guid.TryParseExact(UpdateMetadata.Text(value), "D", out var id) && id != Guid.Empty ? id : null;

    internal static JsonObject Creation(Guid opening, Guid connection, long position) => new()
    {
        ["keyOpening"] = opening.ToString("D"), ["connection"] = connection.ToString("D"), ["position"] = position,
    };

    internal static Guid BeginCreation(NativeIngress? ingress, JsonNode? value)
    {
        if (value is not JsonObject { Count: 3 } obj || Id(obj["keyOpening"]) is not { } opening ||
            Id(obj["connection"]) is not { } source || obj["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var start) || ingress?.BeginKeyCreation(opening, source, start) != true)
            throw Unavailable();
        return opening;
    }

    internal static async Task<JsonObject> RequestKeyWriteAsync(HostLink link, Guid opening,
        NativeIngress.Cursor after, CancellationToken ct)
    {
        var request = PromptCursor(after);
        request["authorizeKey"] = opening.ToString("D");
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (link.Rpc.IsClosed || result?["_meta"]?[Key] is not JsonObject { Count: 1 } grant ||
            Id(grant["keyPermit"]) is not { } permit) throw Unavailable();
        var cursor = PromptCursor(after);
        cursor["keyPermit"] = permit.ToString("D");
        return cursor;
    }

    internal static JsonObject KeyControl(NativeIngress ingress, CancellationToken lost, string root, JsonObject request)
    {
        if (request.Count == 2 && Id(request["activateKeys"]) is { } activation)
            return ingress.ActivateNewKeys(lost, activation, root)
                ? Envelope(new() { ["activeKeys"] = activation.ToString("D") }) : new();
        if (request.Count != 4 || Id(request["authorizeKey"]) is not { } opening ||
            Id(request["connection"]) is not { } connection || request["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var position) ||
            ingress.AllowKeyWrite(lost, opening, new(connection, root, position)) is not { } permit) return new();
        return Envelope(new() { ["keyPermit"] = permit.ToString("D") });
    }

    // Consume on the ordered host reader before another check can arrive.
    // The local projection rechecks the owner and range at the adapter write.
    internal static bool TakeKeyWrite(NativeIngress ingress, CancellationToken lost,
        string? root, JsonObject parameters)
    {
        if (root is null || parameters.Count != 4 ||
            UpdateMetadata.Text(parameters["idempotencyKey"]) is not { Length: > 0 } key ||
            key.EnumerateRunes().Count() > 255 || parameters["prompt"] is not JsonArray { Count: 1 } prompt ||
            prompt[0] is not JsonObject { Count: 2 } block || UpdateMetadata.Text(block["type"]) != "text" ||
            UpdateMetadata.Text(block["text"]) is not { } text || string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/') ||
            parameters["_meta"] is not JsonObject { Count: 1 } meta ||
            meta[Key] is not JsonObject { Count: 4 } obj || !obj.Remove("keyPermit", out var value) ||
            Id(value) is not { } permit || UpdateMetadata.Text(obj["root"]) != root ||
            Id(obj["connection"]) is not { } connection || obj["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var position)) return false;
        return ingress.TakeKeyWrite(lost, permit, new(connection, root, position));
    }

    // Never call the RPC synchronously under the membership lock. A lost
    // activation reply disables sends. Revocation is final in either order.
    internal static Task RevokeKeysAsync(HostLink link, Guid opening) =>
        ChangeKeysAsync(link, opening, activateRoot: null);

    internal static Task<bool> ActivateKeysAsync(HostLink link, string root, Guid opening) =>
        ChangeKeysAsync(link, opening, root);

    static async Task<bool> ChangeKeysAsync(HostLink link, Guid opening, string? activateRoot)
    {
        bool activate = activateRoot is not null;
        await Task.Yield();
        if (link.Rpc.IsClosed) return false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(activate ? 15 : 1));
        try
        {
            var request = new JsonObject();
            if (activate) request["root"] = activateRoot;
            request[activate ? "activateKeys" : "revokeKeys"] = opening.ToString("D");
            var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
                Envelope(request), limit.Token).WaitAsync(limit.Token);
            return activate && result?["_meta"]?[Key] is JsonObject { Count: 1 } grant &&
                Id(grant["activeKeys"]) == opening;
        }
        catch (Exception e) when (e is IOException or JsonRpcException or OperationCanceledException or
            ObjectDisposedException or InvalidOperationException) { return false; }
    }
}
