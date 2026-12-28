using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service.Hosts;

internal static partial class NativeHostRead
{
    internal sealed record NewStart(HostLink Link, Guid Connection, long Position);

    // The host does not know the new ID yet. Take a source boundary before
    // session/new, then filter the retained suffix by the ID in its response.
    internal static async Task<NewStart> BeforeNewAsync(HostLink link, CancellationToken ct)
    {
        if (!link.NativeRead || link.Rpc.IsClosed) throw Unavailable();
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
            Envelope(new() { ["beforeNew"] = true }), ct);
        if (link.Rpc.IsClosed || result?["_meta"]?[Key] is not JsonObject value ||
            !Guid.TryParseExact(UpdateMetadata.Text(value["connection"]), "D", out var connection) ||
            connection == Guid.Empty || value["position"] is not JsonValue at ||
            !at.TryGetValue<long>(out var position) || position < 0)
            throw Unavailable();
        return new(link, connection, position);
    }

    internal static JsonObject NewBoundary(NativeIngress ingress)
    {
        var (connection, position) = ingress.Boundary();
        return Envelope(new() { ["connection"] = connection.ToString("D"), ["position"] = position });
    }

    internal static JsonObject Change(string root) => Envelope(new() { ["changed"] = root });

    static JsonRpcException Unavailable() => new(JsonRpcException.InternalError,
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

    internal static async Task<(NativeIngress.Batch Batch, long Through)> PageAsync(HostLink link,
        NativeIngress.Cursor after, long? through, CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["root"] = after.Root, ["connection"] = after.Connection.ToString("D"),
            ["position"] = after.Position, ["follow"] = true,
        };
        if (through is { } boundary) request["through"] = boundary;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, Envelope(request), ct);
        if (link.Rpc.IsClosed || Decode(result, after.Root, after) is not { Gap: false } batch ||
            result?["_meta"]?[Key]?["through"] is not JsonValue value || !value.TryGetValue<long>(out var end) ||
            through is { } expected && expected != end || end < batch.Next.Position ||
            end > batch.Next.Position && batch.Next.Position <= after.Position)
            throw Unavailable();
        return (batch, end);
    }
}
