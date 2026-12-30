using System.Text.Json.Nodes;

namespace Gorynych.Service.Hosts;

public sealed partial class AdapterHost
{
    // Private to a single live test host. The request names the original
    // ingress boundary. The adapter supplies the root in its actual answer.
    // Neither half can publish a session before the conductor confirms that
    // it has written the answer and activated the originating reader.
    sealed record PilotStart(Guid Connection, long Position, string Folder, string Scope);
    sealed record PilotAnswer(PilotStart Start, long Through, string Response);
    string? pilotScope;
    readonly HashSet<string> publishedPilot = new(StringComparer.Ordinal);

    PilotStart? TakePilotStart(JsonObject? parameters)
    {
        if (parameters?["_meta"] is not JsonObject meta ||
            meta[NativeHostRead.Key] is not JsonObject start || !start.ContainsKey("pilot")) return null;
        // The projection consumes this flag before the upstream write.
        meta[NativeHostRead.Key] = "pilot";
        // All of an old host's live roots might now be explicitly
        // selected with different rights. Refuse before session/new,
        // while the adapter still has no new dialog to account for.
        if (options.Ingress is not { } ingress || start.Count != 3 || NativeHostRead.Id(start["pilot"]) is not { } id ||
            Text(start["scope"]) is not { Length: > 0 } scope || pilotScope is not null && pilotScope != scope ||
            ingress.FullCatalog != (scope == NativeDiscovery.CatalogScope) ||
            start["position"] is not JsonValue at || !at.TryGetValue<long>(out var position) || position < 0 ||
            Text(parameters["cwd"]) is not { } folder || !Path.IsPathFullyQualified(folder) ||
            !Matches(ingress.Boundary(), id, position))
            throw new InvalidOperationException("Invalid pilot opening.");
        return new(id, position, folder, scope);

        static bool Matches((Guid Connection, long Position) source, Guid id, long at) =>
            source.Connection == id && source.Position >= at;
    }

    // Called with state held. Only a genuine creation on the current RPC
    // is eligible. A refused or lost response leaves no transferable grant.
    bool NotePilotResult(Forwarded request, string root, JsonObject result)
    {
        if (request.Pilot is not { } start || current != request.Connection || request.Connection.IsLost ||
            subagents.RootOf(root) is not null || publishedPilot.Contains(root) ||
            request.Connection.PilotCreations.Count >= (options.Ingress?.ConcurrentOpenings ?? NativeDiscovery.Limit) ||
            NativeHostRead.PilotReply(result["_meta"] as JsonObject, start.Connection, start.Position) is not { } through)
            return false;
        var response = (JsonObject)result.DeepClone();
        (response["_meta"] ??= new JsonObject())[NativeHostRead.Key] = new JsonObject
        {
            ["connection"] = start.Connection.ToString("D"), ["position"] = start.Position,
        };
        var encoded = response.ToJsonString();
        return NativeIngress.FitsOpening(encoded) &&
            request.Connection.PilotCreations.TryAdd(root, new(start, through, encoded));
    }

    bool PublishPilot(Connection connection, string root, string scope, NativeIngress ingress)
    {
        lock (state)
        {
            if (current != connection || connection.IsLost || !live.Contains(root) || subagents.RootOf(root) is not null ||
                pilotScope is not null && pilotScope != scope ||
                !ingress.FullCatalog && publishedPilot.Count >= NativeDiscovery.Limit ||
                !connection.PilotCreations.Remove(root, out var reply) || reply.Start.Scope != scope ||
                publishedPilot.Contains(root)) return false;
            var start = reply.Start;
            if (!ingress.RememberCreation(new(start.Connection, root, start.Position), reply.Through, reply.Response))
                return false;
            pilotScope = scope;
            if (!ingress.FullCatalog) publishedPilot.Add(root);
            nativeWorkspaces[root] = start.Folder;
            return true;
        }
    }

    // A job can keep the adapter from processing a new resume. Require
    // that very job's root to remain busy on its original opening. The
    // quiet tab must independently cover its own opening through the current tail.
    NativeIngress.Cursor? ReturnedPilotTab(Connection connection, NativeIngress ingress, string root, string busy)
    {
        lock (state)
        {
            if (root == busy || connection != current || connection.IsLost || !live.Contains(root) || !live.Contains(busy) ||
                !connection.ReturnedTabs.TryGetValue(root, out var tab) ||
                !connection.ReturnedBackgrounds.TryGetValue(busy, out var job) || job.Connection != tab.Connection ||
                !NativeHostRead.HasBackground(activities.GetValueOrDefault(busy)) || ingress.RetainedOpening(job) is null)
                return null;
            return tab;
        }
    }

    void ReportPilot(JsonObject host)
    {
        if (pilotScope is not null and not NativeDiscovery.CatalogScope)
            host["nativePilot"] = new JsonObject
            {
                ["scope"] = pilotScope,
                ["published"] = new JsonArray(publishedPilot.Select(id => (JsonNode)id).ToArray()),
            };
    }
}
