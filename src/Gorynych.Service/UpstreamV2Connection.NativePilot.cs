using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal sealed partial class UpstreamV2Connection
{
    // Register the address on the ordered upstream reader. The next
    // notification can already announce a child on this newly created tab.
    // In particular, never put a known child in openSessions, even if the
    // conductor would eventually veto the response.
    async Task<JsonNode?> CreatePilotAsync(JsonRpcRequest request, JsonObject parameters,
        JsonObject meta, CancellationToken ct)
    {
        if (!IsV2 || !NativePermissions || Ingress is not { } ingress || parameters.ContainsKey("sessionId"))
            throw Conductor.NativeHistoryUnavailable();
        if (meta.Count == 0) parameters.Remove("_meta");
        UpstreamV2Projection.UpgradeMcpServers(parameters);
        string? created = null;
        (Guid Connection, long Position) end = default;
        var pending = await upstream.StartRequestWithResultObserverAsync(AcpMethods.Agent.SessionNew, parameters, reply =>
        {
            if (reply is not JsonObject obj || obj["_meta"] is not (null or JsonObject) ||
                UpdateMetadata.Text(obj["sessionId"]) is not { } id || string.IsNullOrWhiteSpace(id)) return;
            lock (nativeRoutes)
            {
                if (subagents.RootOf(id) is not null || !openSessions.TryAdd(id, 0)) return;
                Session(id).FollowCreation();
                end = ingress.Boundary();
                created = id;
            }
        }, ct);
        if (await pending is not JsonObject result || created is null)
            throw Conductor.NativeHistoryUnavailable();
        // Never accept the adapter's own private-looking metadata.
        (result["_meta"] ??= new JsonObject())[NativeHostRead.Key] = new JsonObject
        {
            ["connection"] = end.Connection.ToString("D"), ["through"] = end.Position,
        };
        return OpenResult(result, created, request);
    }
}
