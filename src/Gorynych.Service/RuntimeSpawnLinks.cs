using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal readonly record struct SpawnLink(string ParentId, string ToolCallId, string ChildId, string AssignmentId);

internal readonly record struct SpawnToolEvidence(SpawnLink Link, string ParentRoute, string ToolEvidenceSource);

/// <summary>Resolve presentation links over one retained native stream. Never use a
/// tool response to authorize a spawn, create a relationship or mark a delivery.</summary>
internal static class RuntimeSpawnLinks
{
    sealed class Call
    {
        internal string? Name, Status;
        internal (string Child, string Assignment)? Result;
        internal bool Conflict;
    }

    internal static IReadOnlyList<SpawnLink> Resolve(IEnumerable<NativeSessionUpdate> events,
        Func<string, SessionRecord?> lookup) => ResolveEvidence(events, lookup).Select(e => e.Link).ToArray();

    internal static IReadOnlyList<SpawnToolEvidence> ResolveEvidence(IEnumerable<NativeSessionUpdate> events,
        Func<string, SessionRecord?> lookup)
    {
        var calls = new Dictionary<(string Root, string Parent, string Id), Call>();
        foreach (var e in events)
        {
            var row = e.Update;
            if (UpdateMetadata.Text(row["sessionUpdate"]) != "tool_call_update" ||
                UpdateMetadata.Text(row["toolCallId"]) is not { Length: > 0 } id) continue;
            var root = e.OwnerSessionId ?? e.SessionId;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(e.SessionId)) continue;
            var key = (root, e.SessionId, id);
            if (!calls.TryGetValue(key, out var call)) calls[key] = call = new();
            if (row.TryGetPropertyValue("name", out var name))
            {
                var next = UpdateMetadata.Text(name);
                if (call.Name is not null && next != call.Name) call.Conflict = true;
                call.Name = next;
            }
            if (row.TryGetPropertyValue("status", out var status))
            {
                var next = UpdateMetadata.Text(status);
                if (call.Status is "failed" or "cancelled" or "completed" && call.Status != next)
                    call.Conflict = true;
                call.Status = next;
            }
            if (row.TryGetPropertyValue("rawOutput", out var output))
            {
                var next = Result(output);
                if (call.Result is not null && call.Result != next) call.Conflict = true;
                call.Result = next;
            }
        }

        var links = new List<SpawnToolEvidence>();
        foreach (var ((root, parent, tool), call) in calls)
        {
            if (call.Conflict || call.Name != GorynychProtocol.SpawnTool || call.Status != "completed" ||
                call.Result is not { } pair || pair.Child == parent) continue;
            var record = lookup(pair.Child);
            if (record is { Deleted: false, PendingSpawn: false } && record.SessionId == pair.Child &&
                record.ParentSessionId == parent && record.SpawnAssignmentId == pair.Assignment)
                links.Add(new(new(parent, tool, pair.Child, pair.Assignment), root, "tool_call_update.rawOutput"));
        }
        // Two calls claiming one child cannot establish which one created it.
        return links.GroupBy(e => e.Link.ChildId).Where(group => group.Count() == 1)
            .Select(group => group.Single()).ToArray();
    }

    static (string Child, string Assignment)? Result(JsonNode? output)
    {
        // PeersServer returns the JSON result in one MCP text block. Accept
        // only that exact envelope or an already decoded result object.
        if (output is JsonArray { Count: 1 } blocks && blocks[0] is JsonObject block &&
            UpdateMetadata.Text(block["type"]) == "text" && UpdateMetadata.Text(block["text"]) is { } text)
        {
            try { output = JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }); }
            catch (JsonException) { return null; }
        }
        return output is JsonObject result &&
            UpdateMetadata.Text(result["session_id"]) is { Length: > 0 } child &&
            UpdateMetadata.Text(result["assignment_id"]) is { Length: > 0 } assignment
            ? (child, assignment) : null;
    }
}
