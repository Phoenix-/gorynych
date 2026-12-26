using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // Experimental projection base, never a delivery receipt or a source of
    // coordination facts. Preserve entity order and the latest state per route.
    internal sealed record HostCut(Cursor End, IReadOnlyList<NativeSessionUpdate> Rows)
    {
        internal NativeRangeProof? Proof { get; init; }
    }
    // Cap per-root bookkeeping as well as total retained payload.
    const int MaxRoots = 8;
    readonly Dictionary<string, Projection> projections = new(StringComparer.Ordinal);

    sealed class Projection(string root)
    {
        internal readonly List<Entry> Entities = [];
        internal readonly Dictionary<string, Entry> States = new(StringComparer.Ordinal);
        readonly Dictionary<string, string?> parents = new(StringComparer.Ordinal) { [root] = null };
        readonly Dictionary<(string Session, string Id), string> messages = [];
        readonly Dictionary<(string Session, string Id), bool> terminals = [];
        // A chunk creates a tool, but background requires an explicit update.
        readonly Dictionary<(string Session, string Id), bool> activeTools = [];
        internal long Bytes;

        internal bool HasTerminal(string session, string id) => terminals.ContainsKey((session, id));
        internal bool HasTool(string session, string id) => activeTools.ContainsKey((session, id));

        internal bool Complete => States.Count == parents.Count &&
            States.Values.All(e => BackgroundKnown(e.Session, e.Decode().Update));

        bool BackgroundKnown(string session, JsonObject patch) =>
            patch["background"] is JsonArray work && work.All(item =>
                item is JsonObject reference && (UpdateMetadata.Text(reference["type"]) switch
                {
                    "subagent" => UpdateMetadata.Text(reference["sessionId"]) is { Length: > 0 } child &&
                        parents.GetValueOrDefault(child) == session,
                    "terminal" => UpdateMetadata.Text(reference["terminalId"]) is { Length: > 0 } key &&
                        terminals.TryGetValue((session, key), out var exited) && !exited,
                    "tool_call" => UpdateMetadata.Text(reference["toolCallId"]) is { Length: > 0 } tool &&
                        activeTools.GetValueOrDefault((session, tool)),
                    _ => false
                }));

        bool ToolBlock(string session, JsonNode? node) => node is JsonObject block &&
            (UpdateMetadata.Text(block["type"]) switch
            {
                "content" => TextBlock(block["content"]),
                "session" => UpdateMetadata.Text(block["sessionId"]) is { Length: > 0 } child &&
                    parents.GetValueOrDefault(child) == session,
                "terminal" => UpdateMetadata.Text(block["terminalId"]) is { Length: > 0 } key &&
                    terminals.ContainsKey((session, key)),
                _ => false
            });

        bool ApplyTool(string session, JsonObject patch, bool chunk)
        {
            if (UpdateMetadata.Text(patch["toolCallId"]) is not { Length: > 0 } id) return false;
            if (chunk) return ToolBlock(session, patch["content"]);
            if (patch["content"] is { } content &&
                (content is not JsonArray blocks || !blocks.All(b => ToolBlock(session, b)))) return false;

            var key = (session, id);
            if (!patch.TryGetPropertyValue("status", out var value))
                activeTools.TryAdd(key, true); // Default pending on first update only.
            else if (value is null || UpdateMetadata.Text(value) is "pending" or "in_progress" or "paused")
                activeTools[key] = true;
            else if (UpdateMetadata.Text(value) is "completed" or "failed" or "cancelled")
                activeTools[key] = false;
            else return false;
            return true;
        }

        bool Message(string session, JsonObject patch, string kind)
        {
            if (UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } id) return false;
            return messages.TryAdd((session, id), kind) || messages[(session, id)] == kind;
        }

        static bool ValidBytes(JsonNode? value)
        {
            if (UpdateMetadata.Text(value) is not { } data) return false;
            return Convert.TryFromBase64String(data, new byte[data.Length], out _);
        }

        internal bool Restore(NativeSessionUpdate row) =>
            Apply(new(row.SessionId, row.OwnerSessionId, row.History, row.ForegroundInterval,
                row.Update.ToJsonString(), 0), row.Update, opening: false);

        internal bool Apply(Entry entry, JsonObject patch, bool opening)
        {
            var id = entry.Session;
            if (entry.History || !parents.ContainsKey(id) || (entry.Owner is null) != (id == root)) return false;
            var kind = UpdateMetadata.Text(patch["sessionUpdate"]);
            switch (kind)
            {
                case "state_update":
                    // Every reference must already resolve within this session.
                    if (UpdateMetadata.Text(patch["state"]) is not ("idle" or "running") ||
                        !BackgroundKnown(id, patch)) return false;
                    if (States.TryGetValue(id, out var previous)) Bytes -= previous.Bytes;
                    States[id] = entry;
                    Bytes += entry.Bytes;
                    return true;
                case "session_info_update" or "usage_update" or "available_commands_update":
                    break;
                case "tool_call_update" or "tool_call_content_chunk":
                    if (!ApplyTool(id, patch, kind == "tool_call_content_chunk")) return false;
                    break;
                case "terminal_update":
                    if (UpdateMetadata.Text(patch["terminalId"]) is not { Length: > 0 } terminal ||
                        patch["output"] is { } output && (output is not JsonObject bytes || !ValidBytes(bytes["data"])) ||
                        patch["exitStatus"] is not (null or JsonObject)) return false;
                    // A late capability clear must not discard the exit or reopen the terminal.
                    if (patch.TryGetPropertyValue("exitStatus", out var exit))
                        terminals[(id, terminal)] = exit is not null;
                    else terminals.TryAdd((id, terminal), false);
                    break;
                case "terminal_output_chunk":
                    // Bytes can precede the first update or follow exit. Only an explicit
                    // terminal_update establishes eligibility for the background list.
                    if (UpdateMetadata.Text(patch["terminalId"]) is not { Length: > 0 } ||
                        !ValidBytes(patch["data"]))
                        return false;
                    break;
                case "subagent_update":
                    // Before new returns, child notifications cannot yet be routed.
                    if (opening || UpdateMetadata.Text(patch["sessionId"]) is not { Length: > 0 } child ||
                        !parents.TryAdd(child, id) || patch.Any(p => p.Key is not ("sessionUpdate" or "sessionId" or "title" or "description" or "cwd")))
                        return false;
                    break;
                case "user_message" or "agent_message" or "agent_thought":
                    if (patch["content"] is not JsonArray blocks ||
                        !blocks.All(TextBlock) || !Message(id, patch, kind)) return false;
                    break;
                case "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk":
                    if (!TextBlock(patch["content"]) || !Message(id, patch, kind[..^"_chunk".Length])) return false;
                    break;
                default: return false;
            }
            Entities.Add(entry);
            Bytes += entry.Bytes;
            return true;
        }

        static bool TextBlock(JsonNode? block) => block is JsonObject text &&
            UpdateMetadata.Text(text["type"]) == "text" && UpdateMetadata.Text(text["text"]) is not null;
    }

    // Only the successor can describe current work. Rebuild its entity references
    // from the matched replay and validate every later state, including the last
    // state after any intervening terminal exits or tool completions.
    internal static JsonObject? ReplacementState(ReplaySlice replay, IReadOnlyList<NativeSessionUpdate> tail,
        HashSet<(string Target, string? Id)> reservedMessages)
    {
        var root = replay.End.Root;
        var projection = new Projection(root);
        JsonObject? state = null;

        bool Apply(NativeSessionUpdate row, bool history)
        {
            if (row.OwnerSessionId != (row.SessionId == root ? null : root) || row.History != history) return false;
            var patch = row.Update;
            switch (UpdateMetadata.Text(patch["sessionUpdate"]))
            {
                case "state_update" when !history:
                    if (row.SessionId == root) state = patch;
                    break;
                // Live session metadata is part of the ordered suffix. It
                // cannot establish a message, execution or root state.
                case "session_info_update" or "usage_update" or "available_commands_update" when !history:
                    break;
                case "agent_message_chunk" when !history:
                    if (reservedMessages.Contains((row.SessionId, UpdateMetadata.Text(patch["messageId"])))) return false;
                    break;
                case "subagent_update" when history:
                case "user_message" or "user_message_chunk" or "agent_message" or "agent_message_chunk" when history:
                    break;
                case "tool_call_update" or "terminal_update":
                    break;
                case "tool_call_content_chunk":
                    if (UpdateMetadata.Text(patch["toolCallId"]) is not { } call || !projection.HasTool(row.SessionId, call)) return false;
                    break;
                case "terminal_output_chunk":
                    if (UpdateMetadata.Text(patch["terminalId"]) is not { } id || !projection.HasTerminal(row.SessionId, id)) return false;
                    break;
                default: return false;
            }
            return projection.Restore(row with { History = false });
        }

        foreach (var row in replay.History)
            if (!Apply(row, true)) return null;
        foreach (var row in tail)
            if (!Apply(row, false)) return null;
        return projection.Complete ? state : null;
    }

    // Check the received projection independently of the transport cursor.
    internal static bool ValidBase(string root, IReadOnlyList<NativeSessionUpdate> rows)
    {
        return DecodeProjection(root, rows) is not null;
    }

    static Projection? DecodeProjection(string root, IReadOnlyList<NativeSessionUpdate> rows)
    {
        var projection = new Projection(root);
        foreach (var row in rows)
        {
            bool state = UpdateMetadata.Text(row.Update["sessionUpdate"]) == "state_update";
            if (state ? projection.States.ContainsKey(row.SessionId) : projection.States.Count != 0)
                return null;
            if (!projection.Restore(row)) return null;
        }
        return projection.Complete ? projection : null;
    }

    // Local read model only. A durable view cannot attest a new host cut.
    internal static IReadOnlyList<NativeSessionUpdate>? RestoreProjection(
        HostCut snapshot, IReadOnlyList<NativeSessionUpdate> tail)
    {
        var projection = DecodeProjection(snapshot.End.Root, snapshot.Rows);
        if (projection is null) return null;
        foreach (var row in tail)
            if (!projection.Restore(row)) return null;
        if (!projection.Complete) return null;
        return projection.Entities.Concat(projection.States.Values).Select(e => e.Decode()).ToArray();
    }

    internal long BeforeNew()
    {
        lock (gate) return position;
    }

    internal void Created(string root, long before)
    {
        lock (gate)
        {
            var floor = position - retained.Count;
            publicationPositions?.Remove(root);
            if (projections.Remove(root) || Missing(root, before) != null ||
                projections.Count >= MaxRoots || string.IsNullOrWhiteSpace(root) ||
                System.Text.Encoding.UTF8.GetByteCount(root) > maxBytes) return;
            var projection = new Projection(root);
            foreach (var e in retained.Skip((int)Math.Max(0, before - floor)))
            {
                if ((e.Owner ?? e.Session) != root) continue;
                if (e.Json is null || !projection.Apply(e, e.Decode().Update, opening: true)) return;
            }
            projections.Add(root, projection);
            if (OverBudget()) projections.Remove(root);
            else if (publicationPositions is { Count: < MaxRoots } positions &&
                projection.Entities.Count == 0 && projection.States.Count == 0)
                positions.Add(root, 0); // No untagged opening frames for this root.
        }
    }

    bool OverBudget()
    {
        long count = 0, size = 0;
        foreach (var projection in projections.Values)
        {
            count += projection.Entities.Count + projection.States.Count;
            size += projection.Bytes;
        }
        return count > maxEntries || size > maxBytes;
    }

    void Observe(Entry entry, JsonObject patch)
    {
        var root = entry.Owner ?? entry.Session;
        if (!projections.TryGetValue(root, out var projection)) return;
        if (entry.Json is null || !projection.Apply(entry, patch, opening: false) ||
            OverBudget())
            projections.Remove(root);
    }

    internal HostCut? Capture(string root)
    {
        Cursor end;
        Entry[] rows;
        lock (gate)
        {
            if (!projections.TryGetValue(root, out var projection) ||
                !projection.Complete) return null;
            end = new(connection, root, position);
            rows = [.. projection.Entities, .. projection.States.Values];
        }
        return new(end, rows.Select(row => row.Decode()).ToArray());
    }
}
