using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

// Only an earlier list can disprove a creation. A concurrent page can
// already contain the new ID. Keep one bounded set per upstream connection,
// without titles, directories or grants. No reader callback walks a page.
internal sealed class NativePilotListings(int maxIds = NativeIngress.FollowMaxRows,
    int maxBytes = NativeIngress.FollowMaxBytes)
{
    readonly Lock gate = new();
    volatile ImmutableHashSet<string>? ids = ImmutableHashSet.Create<string>(StringComparer.Ordinal);
    int remaining = maxBytes;

    internal ImmutableHashSet<string> BeforeNew() => ids ?? throw Conductor.NativeHistoryUnavailable();

    internal void Remember(JsonArray rows)
    {
        lock (gate)
        {
            if (ids is null) return;
            var known = ids.ToBuilder();
            foreach (var row in rows)
            {
                if (row is not JsonObject info || UpdateMetadata.Text(info["sessionId"]) is not { Length: > 0 } id ||
                    !known.Add(id)) continue;
                if (known.Count > maxIds || id.Length > remaining / sizeof(char))
                {
                    // Evicting a previous ID could promote it to a writer.
                    // Keep browsing but refuse new creations on this host.
                    ids = null;
                    return;
                }
                remaining -= id.Length * sizeof(char);
            }
            ids = known.ToImmutable();
        }
    }
}

internal sealed partial class UpstreamV2Connection
{
    NativePilotListings? pilotListings;
    NativePilotListings PilotListings => LazyInitializer.EnsureInitialized(ref pilotListings, static () => new());

    async Task<JsonNode?> ListPilotAsync(JsonObject parameters, JsonObject meta, JsonNode? purpose, CancellationToken ct)
    {
        if (!IsV2 || !NativePermissions || UpdateMetadata.Text(purpose) != "pilot")
            throw Conductor.NativeHistoryUnavailable();
        if (meta.Count == 0) parameters.Remove("_meta");
        var result = await upstream.SendRequestAsync(AcpMethods.Agent.SessionList, parameters, ct);
        if (result is JsonObject page && page["sessions"] is JsonArray rows)
            PilotListings.Remember(rows);
        return result;
    }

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
        var listed = PilotListings.BeforeNew();
        string? created = null;
        (Guid Connection, long Position) end = default;
        var pending = await upstream.StartRequestWithResultObserverAsync(AcpMethods.Agent.SessionNew, parameters, reply =>
        {
            if (reply is not JsonObject obj || obj["_meta"] is not (null or JsonObject) ||
                UpdateMetadata.Text(obj["sessionId"]) is not { } id || string.IsNullOrWhiteSpace(id) ||
                listed.Contains(id)) return;
            lock (nativeRoutes)
            {
                if (subagents.RootOf(id) is not null || !openSessions.TryAdd(id, 0)) return;
                Session(id).FollowCreation();
                PublishNativeCommands(id, obj);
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
