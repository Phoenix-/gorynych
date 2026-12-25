using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // Experimental projection base, never a delivery receipt or a source of
    // coordination facts. Preserve entity order and the latest state per route.
    internal sealed record HostCut(Cursor End, IReadOnlyList<NativeSessionUpdate> Rows);
    // Cap per-root bookkeeping as well as total retained payload.
    const int MaxRoots = 8;
    readonly Dictionary<string, Projection> projections = new(StringComparer.Ordinal);

    sealed class Projection(string root)
    {
        internal readonly List<Entry> Entities = [];
        internal readonly Dictionary<string, Entry> States = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Routes = new(StringComparer.Ordinal) { root };
        readonly Dictionary<(string Session, string Id), string> messages = [];
        readonly Dictionary<(string Session, string Id), bool> terminals = [];
        internal long Bytes;

        internal bool Complete => States.Count == Routes.Count &&
            States.Values.All(e => BackgroundKnown(e.Session, e.Decode().Update));

        bool BackgroundKnown(string session, JsonObject patch) =>
            patch["background"] is JsonArray work && work.All(item =>
                item is JsonObject reference && UpdateMetadata.Text(reference["type"]) == "terminal" &&
                UpdateMetadata.Text(reference["terminalId"]) is { Length: > 0 } key &&
                terminals.TryGetValue((session, key), out var exited) && !exited);

        static bool ValidBytes(JsonNode? value)
        {
            if (UpdateMetadata.Text(value) is not { } data) return false;
            return Convert.TryFromBase64String(data, new byte[data.Length], out _);
        }

        internal bool Apply(Entry entry, JsonObject patch, bool opening)
        {
            var id = entry.Session;
            if (entry.History || !Routes.Contains(id) || (entry.Owner is null) != (id == root)) return false;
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
                case "terminal_update":
                    if (UpdateMetadata.Text(patch["terminalId"]) is not { Length: > 0 } terminal ||
                        terminals.GetValueOrDefault((id, terminal)) ||
                        patch["output"] is { } output && (output is not JsonObject bytes || !ValidBytes(bytes["data"])) ||
                        patch["exitStatus"] is not (null or JsonObject)) return false;
                    terminals[(id, terminal)] = patch["exitStatus"] is not null;
                    break;
                case "terminal_output_chunk":
                    if (UpdateMetadata.Text(patch["terminalId"]) is not { Length: > 0 } stream ||
                        !terminals.TryGetValue((id, stream), out var closed) || closed || !ValidBytes(patch["data"]))
                        return false;
                    break;
                case "subagent_update":
                    // Before new returns, child notifications cannot yet be routed.
                    if (opening || UpdateMetadata.Text(patch["sessionId"]) is not { Length: > 0 } child ||
                        !Routes.Add(child) || patch.Any(p => p.Key is not ("sessionUpdate" or "sessionId" or "title")))
                        return false;
                    break;
                case "user_message" or "agent_message" or "agent_thought":
                    if (UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } key ||
                        patch["content"] is not JsonArray blocks ||
                        !blocks.All(TextBlock) || !messages.TryAdd((id, key), kind)) return false;
                    break;
                case "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk":
                    if (UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } target ||
                        !messages.TryGetValue((id, target), out var parent) || kind != parent + "_chunk" ||
                        !TextBlock(patch["content"])) return false;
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

    internal long BeforeNew()
    {
        lock (gate) return position;
    }

    internal void Created(string root, long before)
    {
        lock (gate)
        {
            var floor = position - retained.Count;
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
