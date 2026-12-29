using System.Text.Json.Nodes;

namespace Gorynych.Service.Hosts;

public sealed partial class AdapterHost
{
    // Private to a single live test host. The request names the original
    // ingress boundary. The adapter supplies the root in its actual answer.
    // Neither half can publish a session before the conductor confirms that
    // it has written the answer and activated the originating reader.
    sealed record PilotStart(Guid Connection, long Position, string Folder);
    string? pilotScope;
    readonly HashSet<string> publishedPilot = new(StringComparer.Ordinal);

    PilotStart? TakePilotStart(JsonObject? parameters)
    {
        if (parameters?["_meta"] is not JsonObject meta ||
            meta[NativeHostRead.Key] is not JsonObject start || !start.ContainsKey("pilot")) return null;
        meta.Remove(NativeHostRead.Key);
        if (meta.Count == 0) parameters.Remove("_meta");
        if (options.Ingress is not { } ingress || start.Count != 2 || NativeHostRead.Id(start["pilot"]) is not { } id ||
            start["position"] is not JsonValue at || !at.TryGetValue<long>(out var position) || position < 0 ||
            Text(parameters["cwd"]) is not { } folder || !Path.IsPathFullyQualified(folder) ||
            !Matches(ingress.Boundary(), id, position))
            throw new InvalidOperationException("Invalid pilot opening.");
        return new(id, position, folder);

        static bool Matches((Guid Connection, long Position) source, Guid id, long at) =>
            source.Connection == id && source.Position >= at;
    }

    // Called with state held. Only a genuine creation on the current RPC
    // is eligible. A refused or lost response leaves no transferable grant.
    void NotePilotResult(Forwarded request, string root)
    {
        if (request.Pilot is not { } start || current != request.Connection || request.Connection.IsLost ||
            subagents.RootOf(root) is not null || publishedPilot.Contains(root) ||
            request.Connection.PilotCreations.Count >= NativeDiscovery.Limit) return;
        request.Connection.PilotCreations.TryAdd(root, start);
    }

    bool PublishPilot(Connection connection, string root, string scope, NativeIngress ingress)
    {
        lock (state)
        {
            if (current != connection || connection.IsLost || !live.Contains(root) || subagents.RootOf(root) is not null ||
                pilotScope is not null && pilotScope != scope || publishedPilot.Count >= NativeDiscovery.Limit ||
                !connection.PilotCreations.Remove(root, out var start) || ingress.Boundary().Connection != start.Connection ||
                !publishedPilot.Add(root)) return false;
            pilotScope = scope;
            nativeWorkspaces[root] = start.Folder;
            return true;
        }
    }

    void ReportPilot(JsonObject host)
    {
        if (pilotScope is not null)
            host["nativePilot"] = new JsonObject
            {
                ["scope"] = pilotScope,
                ["published"] = new JsonArray(publishedPilot.Select(id => (JsonNode)id).ToArray()),
            };
    }
}
