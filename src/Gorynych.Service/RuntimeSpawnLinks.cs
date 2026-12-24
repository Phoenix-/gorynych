using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal readonly record struct SpawnLink(string ParentId, string ToolCallId, string ChildId, string AssignmentId);

internal readonly record struct SpawnToolEvidence(SpawnLink Link, string ParentRoute, string ToolEvidenceSource,
    string? OriginalGeneration = null);

/// <summary>Resolve presentation links over one retained native stream. Never use a
/// tool response to authorize a spawn, create a relationship or mark a delivery.</summary>
internal static class RuntimeSpawnLinks
{
    // The caller must bind a complete producer result to the original creation.
    // Neither replay nor the lossy diagnostic observer can supply that binding.
    internal static SpawnOriginResult Record(SessionStore store, SpawnToolEvidence evidence, string? parentExecutionId = null)
    {
        var link = evidence.Link;
        var originalGeneration = evidence.OriginalGeneration;
        if (string.IsNullOrWhiteSpace(originalGeneration) || string.IsNullOrWhiteSpace(evidence.ParentRoute) ||
            string.IsNullOrWhiteSpace(link.ToolCallId) || string.IsNullOrWhiteSpace(evidence.ToolEvidenceSource))
            return SpawnOriginResult.Unknown;
        return store.TryRecordSpawnOrigin(new SpawnOrigin(link.ChildId, link.ParentId, link.AssignmentId,
            originalGeneration, evidence.ParentRoute, parentExecutionId, link.ToolCallId, evidence.ToolEvidenceSource));
    }

    // Historical presentation only. Never fall back to the current incarnation.
    internal static SpawnToolEvidence? Restore(SessionStore store, string childId, string originalGeneration,
        string parentRoute, string parentId)
    {
        if (string.IsNullOrWhiteSpace(originalGeneration) ||
            store.ReadSpawnOrigin(childId, originalGeneration) is not
                { NativeToolCallId: { } tool, ToolEvidenceSource: { } source } origin ||
            origin.ParentRoute != parentRoute || origin.ParentId != parentId) return null;
        return new(new(parentId, tool, childId, origin.AssignmentId), parentRoute, source, origin.Generation);
    }

    sealed class Call
    {
        internal string? Name, Status;
        internal (string Child, string Assignment, string? Generation)? Result, ContentResult;
        internal bool HasRawOutput;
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
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (kind is not ("tool_call_update" or "tool_call_content_chunk") ||
                UpdateMetadata.Text(row["toolCallId"]) is not { Length: > 0 } id) continue;
            var root = e.OwnerSessionId ?? e.SessionId;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(e.SessionId)) continue;
            var key = (root, e.SessionId, id);
            if (!calls.TryGetValue(key, out var call)) calls[key] = call = new();
            // A chunk can extend prior content. Never parse a partial stream as a spawn result.
            if (kind == "tool_call_content_chunk")
            {
                call.ContentResult = null;
                continue;
            }
            if (row.TryGetPropertyValue("content", out var content))
            {
                var next = content is JsonArray { Count: 1 } blocks && blocks[0] is JsonObject block &&
                    UpdateMetadata.Text(block["type"]) == "content" && block["content"] is JsonObject text &&
                    UpdateMetadata.Text(text["type"]) == "text" ? ParseText(text) : null;
                if (call.ContentResult is not null && next != call.ContentResult) call.Conflict = true;
                call.ContentResult = next;
            }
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
                call.HasRawOutput = true;
                var next = Result(output);
                if (call.Result is not null && call.Result != next) call.Conflict = true;
                call.Result = next;
            }
        }

        var links = new List<SpawnToolEvidence>();
        foreach (var ((root, parent, tool), call) in calls)
        {
            if (call.Conflict || call.Name != GorynychProtocol.SpawnTool || call.Status != "completed" ||
                (call.HasRawOutput ? call.Result : call.ContentResult) is not { } pair || pair.Child == parent ||
                call.ContentResult is { } content && content != pair) continue;
            var record = lookup(pair.Child);
            if (record is { Deleted: false, PendingSpawn: false } && record.SessionId == pair.Child &&
                record.ParentSessionId == parent && record.SpawnAssignmentId == pair.Assignment)
                links.Add(new(new(parent, tool, pair.Child, pair.Assignment), root,
                    call.HasRawOutput ? "tool_call_update.rawOutput" : "tool_call_update.content", pair.Generation));
        }
        // Two calls claiming one child cannot establish which one created it.
        return links.GroupBy(e => e.Link.ChildId).Where(group => group.Count() == 1)
            .Select(group => group.Single()).ToArray();
    }

    static (string Child, string Assignment, string? Generation)? Result(JsonNode? output)
    {
        // PeersServer returns the JSON result in one MCP text block. Accept
        // only that exact envelope or an already decoded result object.
        if (output is JsonArray { Count: 1 } blocks && blocks[0] is JsonObject block &&
            UpdateMetadata.Text(block["type"]) == "text") return ParseText(block);
        return Pair(output);
    }

    static (string Child, string Assignment, string? Generation)? ParseText(JsonObject block)
    {
        if (UpdateMetadata.Text(block["text"]) is not { } text) return null;
        try { return Pair(JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false })); }
        catch (JsonException) { return null; }
    }

    static (string Child, string Assignment, string? Generation)? Pair(JsonNode? output) =>
        output is JsonObject result &&
            UpdateMetadata.Text(result["session_id"]) is { Length: > 0 } child &&
            UpdateMetadata.Text(result["assignment_id"]) is { Length: > 0 } assignment &&
            (!result.ContainsKey("generation") || !string.IsNullOrWhiteSpace(UpdateMetadata.Text(result["generation"])))
            ? (child, assignment, UpdateMetadata.Text(result["generation"])) : null;
}
