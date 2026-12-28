using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

// One native opening, read in increasing cursor order. A bad page ends
// the opening. Nothing from a partly validated pull is published.
internal sealed class NativeTranscript(string root, bool follow, bool created = false)
{
    internal sealed record Frame(string Kind, JsonObject Value);
    readonly HashSet<(string Kind, string Id)> initialized = [];
    readonly bool isNew = created;
    bool marked = created, hasState;
    long bytes;
    int count;

    internal void ValidateOpening()
    {
        if (!marked || !isNew && !hasState) throw Conductor.NativeHistoryUnavailable();
    }

    internal Frame? Project(NativeSessionUpdate item)
    {
        var row = item.Update;
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        if (item.SessionId != root || item.OwnerSessionId is not null ||
            item.ForegroundInterval is not null && (!follow || item.History) ||
            row["_meta"] is not (null or JsonObject) || SubagentRouting.IsPreview(row) || kind is null)
            throw Conductor.NativeHistoryUnavailable();

        if (item.History)
        {
            if (marked) throw Conductor.NativeHistoryUnavailable();
            // An asynchronous usage sample from an earlier opening cannot
            // describe history. This reader also offers no fork operations.
            if (kind is "usage_update" or "cursor_update") return null;
            ValidateText(kind, row, history: true);
        }
        else if (!marked)
        {
            if (kind != "replay_complete") throw Conductor.NativeHistoryUnavailable();
            marked = true;
        }
        else if (kind == "state_update")
        {
            var state = UpdateMetadata.Text(row["state"]);
            if (state != "idle" && !(follow && state == "running") ||
                row["background"] is not (null or JsonArray { Count: 0 }))
                throw Conductor.NativeHistoryUnavailable();
            hasState = true;
        }
        else if (kind is not ("session_info_update" or "usage_update" or "config_option_update" or "available_commands_update"))
        {
            if (!follow) throw Conductor.NativeHistoryUnavailable();
            if (kind == "cursor_update") return null;
            if (kind != "notice") ValidateText(kind, row, history: false);
        }

        var visible = V2ClientProjection.Update(item, history: false) ?? throw Conductor.NativeHistoryUnavailable();
        if (visible["_meta"] is JsonObject meta && meta.Remove(NativeHostRead.Key) && meta.Count == 0)
            visible.Remove("_meta");
        if (follow && (++count > NativeIngress.FollowMaxRows ||
            (bytes += Encoding.UTF8.GetByteCount(visible.ToJsonString())) > NativeIngress.FollowMaxBytes))
            throw Conductor.NativeHistoryUnavailable();
        return new(kind, visible);
    }

    void ValidateText(string kind, JsonObject row, bool history)
    {
        if (kind is not ("user_message" or "agent_message" or "agent_thought" or
            "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk") ||
            UpdateMetadata.Text(row["messageId"]) is not { } id || string.IsNullOrWhiteSpace(id))
            throw Conductor.NativeHistoryUnavailable();
        // ACP scopes message IDs by session and entity kind. A chunk may
        // continue a header that was on the other side of replay_complete.
        if (kind.EndsWith("_chunk", StringComparison.Ordinal))
        {
            // A new live message can begin with a chunk. A replay from
            // start must establish content for that ID before appending.
            if (history && !initialized.Contains((kind[..^"_chunk".Length], id)) || !TextBlock(row["content"]))
                throw Conductor.NativeHistoryUnavailable();
        }
        else if (row.TryGetPropertyValue("content", out var content))
        {
            // Omitted content preserves the entity. An explicit null
            // clears it, just as an empty replacement does.
            if (content is not null && (content is not JsonArray blocks || !blocks.All(TextBlock)))
                throw Conductor.NativeHistoryUnavailable();
            if (history) initialized.Add((kind, id));
        }

        static bool TextBlock(JsonNode? block) => block is JsonObject obj &&
            UpdateMetadata.Text(obj["type"]) == "text" && UpdateMetadata.Text(obj["text"]) is not null;
    }

    // Only the first reader consumes the adapter's literal replay. For a
    // later reader on this same opening build a fresh boundary, keeping all
    // message patches in order and current session data outside history.
    internal static IEnumerable<JsonObject> Snapshot(Frame[] frames)
    {
        var current = new Dictionary<string, (int Order, JsonObject Row)>();
        var clear = new HashSet<string>();
        var hasContent = new HashSet<(string Kind, string Id)>();
        JsonObject? marker = null;
        for (int i = 0; i < frames.Length; i++)
        {
            var (kind, row) = frames[i];
            switch (kind)
            {
                case "replay_complete":
                    marker = row;
                    break;
                case "notice":
                    break;
                case "state_update":
                case "config_option_update":
                case "available_commands_update":
                    current[kind] = (i, row);
                    break;
                case "session_info_update":
                case "usage_update":
                    if (!current.TryGetValue(kind, out var previous)) previous = (i, new());
                    // Both are upserts. Omitted fields survive (including
                    // usage.cost), _meta patches only its top-level keys.
                    foreach (var (key, value) in row)
                    {
                        if (key == "_meta" && value is JsonObject patch)
                        {
                            var meta = (previous.Row[key] ??= new JsonObject()).AsObject();
                            foreach (var (name, field) in patch) meta[name] = field?.DeepClone();
                        }
                        else
                        {
                            if (key == "_meta") clear.Add(kind);
                            previous.Row[key] = value?.DeepClone();
                        }
                    }
                    current[kind] = (i, previous.Row);
                    break;
                default:
                    // A joining reader gets replay semantics even for rows
                    // that originally arrived live. Clear only when no
                    // earlier content under this kind and ID started it.
                    var id = (string)row["messageId"]!;
                    if (kind.EndsWith("_chunk", StringComparison.Ordinal))
                    {
                        var message = kind[..^"_chunk".Length];
                        if (hasContent.Add((message, id)))
                            yield return new JsonObject
                            {
                                ["sessionUpdate"] = message, ["messageId"] = id, ["content"] = new JsonArray(),
                            };
                    }
                    else if (row.ContainsKey("content")) hasContent.Add((kind, id));
                    yield return row;
                    break;
            }
        }
        yield return marker ?? new JsonObject { ["sessionUpdate"] = "replay_complete" };
        foreach (var (kind, entry) in current.OrderBy(e => e.Value.Order))
        {
            // A whole-map clear followed by a patch cannot be expressed as
            // one upsert to a client that still has its earlier metadata.
            if (clear.Contains(kind) && entry.Row["_meta"] is JsonObject)
            {
                var reset = entry.Row.DeepClone().AsObject();
                reset["_meta"] = null;
                yield return reset;
            }
            yield return entry.Row;
        }
    }
}
