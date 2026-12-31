using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

// A failed opening cannot authorize a reader. A streamed prefix stays
// provisional until all child markers, current state and the reply arrive.
internal sealed partial class NativeTranscript(string root, bool follow, bool created = false, bool work = false,
    bool streaming = false)
{
    internal sealed record Frame(string Session, string Kind, JsonObject Value)
    {
        // A child first seen after the upstream resume has no upstream
        // replay. Only a client currently replaying needs a marker for it.
        internal string? LiveChild { get; init; }
        internal int Bytes { get; init; }
        internal long Position { get; init; }

        internal static Frame ReplayEnd(string id) =>
            new(id, "replay_complete", new() { ["sessionUpdate"] = "replay_complete" });
    }
    readonly bool includeWork = work && follow;
    readonly bool isNew = created;
    readonly HashSet<string> marked = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> parents = new(StringComparer.Ordinal);
    bool hasState, opened, requiresRootBackground;
    internal bool AwaitingQuiet { get; private set; }
    internal bool ExplicitIdle { get; private set; }
    internal bool ReplayedRootInput { get; private set; }
    long bytes;
    int count;

    internal void ValidateOpening()
    {
        // Every marker has a known, distinct session. Children can finish
        // earlier or later than their parent, including an empty replay.
        if (opened) return;
        if (AwaitingQuiet || !isNew && (marked.Count != parents.Count + 1 || !hasState))
            throw Conductor.NativeHistoryUnavailable();
        opened = true;
        initialized.Clear();
        initialized.TrimExcess();
        marked.Clear();
    }

    internal Frame? Project(NativeSessionUpdate item)
    {
        var row = item.Update;
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        var session = item.SessionId;
        if ((session == root ? item.OwnerSessionId is not null
                : item.OwnerSessionId != root || !parents.ContainsKey(session)) ||
            item.ForegroundInterval is not null && (!follow || item.History) ||
            row["_meta"] is not (null or JsonObject) || SubagentRouting.SessionOf(row) is not null || kind is null)
            throw Conductor.NativeHistoryUnavailable();

        // Codex ACP 2.18 emits a per-call token_usage sample without a
        // message ID. It is not a transcript patch or a context-window
        // snapshot. Keep the separately reported usage_update for Zed.
        // Prompt suggestions are also ephemeral and unsupported here.
        if (kind is "token_usage" or "prompt_suggestions_update") return null;

        bool complete = isNew || opened || marked.Contains(session);
        string? liveChild = null;
        if (item.History)
        {
            if (complete) throw Conductor.NativeHistoryUnavailable();
            // An asynchronous usage sample from an earlier opening cannot
            // describe history. This reader also offers no fork operations.
            if (kind is "usage_update" or "cursor_update") return null;
            ValidatePatch(session, kind, row, history: true);
            if (session == root && kind == "user_message" && UpdateMetadata.Text(row["messageId"]) is { Length: > 0 })
                ReplayedRootInput = true;
        }
        else if (!complete)
        {
            if (kind != "replay_complete") throw Conductor.NativeHistoryUnavailable();
            marked.Add(session);
        }
        else if (kind == "state_update")
        {
            // On a normal reopen Codex may report the previous unload
            // after the marker. Only a later state with a valid background
            // list before the reply can settle it. A dispatched peer reset
            // still requires explicit idle with an empty list.
            var initialUnknown = session == root && streaming && follow && !isNew &&
                !opened && !hasState && !requiresRootBackground && !item.PeerReset &&
                UpdateMetadata.Text(row["state"]) == "unknown" && item.ForegroundInterval is null &&
                row["stopReason"] is null && row["error"] is null &&
                row["background"] is null or JsonArray { Count: 0 };
            if (initialUnknown) requiresRootBackground = true;
            else CheckState(session, row, peerReset: item.PeerReset);
            if (session == root)
            {
                ExplicitIdle = UpdateMetadata.Text(row["state"]) == "idle" && row["background"] is JsonArray { Count: 0 };
                if (item.PeerReset) AwaitingQuiet = true;
                else if (ExplicitIdle) AwaitingQuiet = false;
                hasState = !initialUnknown && (!requiresRootBackground || row["background"] is JsonArray);
            }
        }
        else if (kind is not ("session_info_update" or "usage_update" or "config_option_update" or "available_commands_update"))
        {
            if (!follow) throw Conductor.NativeHistoryUnavailable();
            if (kind == "cursor_update") return null;
            // Before creation answers, the upstream connection may not yet
            // know the parent of an early child. Its rows could be missing.
            if (isNew && !opened && kind == "subagent_update") throw Conductor.NativeHistoryUnavailable();
            if (opened && SubagentRouting.Announcement(row) is { } child && !parents.ContainsKey(child))
                liveChild = child;
            if (kind != "notice") ValidatePatch(session, kind, row, history: false);
        }

        var visible = V2ClientProjection.Update(item, history: false) ?? throw Conductor.NativeHistoryUnavailable();
        if (visible["_meta"] is JsonObject meta && meta.Remove(NativeHostRead.Key) && meta.Count == 0)
            visible.Remove("_meta");
        int size = follow ? Encoding.UTF8.GetByteCount(visible.ToJsonString()) : 0;
        if (follow && !streaming && (++count > NativeIngress.FollowMaxRows || (bytes += size) > NativeIngress.FollowMaxBytes))
            throw Conductor.NativeHistoryUnavailable();
        return new(session, kind, visible) { LiveChild = liveChild, Bytes = size, Position = item.Position };
    }

    // Only the first reader consumes the adapter's literal replay. For a
    // later reader on this same opening build a fresh boundary, keeping all
    // message patches in order and current session data outside history.
    readonly record struct Control(string Session, string Kind, string? Child);

    internal static IEnumerable<Frame> Snapshot(string root, Frame[] frames, bool created)
    {
        var current = new Dictionary<Control, (int Order, JsonObject Row)>();
        var clear = new HashSet<Control>();
        var hasContent = new HashSet<(string, Entity)>();
        var markers = new Dictionary<string, Frame>(StringComparer.Ordinal);
        // A joining reader resumes even when the creator never replayed.
        // Live child declarations then follow the same rules as on resume.
        if (created) markers.Add(root, Frame.ReplayEnd(root));
        var announced = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < frames.Length; i++)
        {
            var (session, kind, row) = frames[i];
            var key = new Control(session, kind, kind == "subagent_update" ? (string?)row["sessionId"] : null);
            switch (kind)
            {
                case "replay_complete":
                    markers.Add(session, frames[i]);
                    break;
                case "plan_update":
                case "plan_removed":
                    // Preserve replacements and removals in source order.
                    yield return frames[i];
                    break;
                case "notice":
                    break;
                case "state_update":
                case "config_option_update":
                case "available_commands_update":
                    current[key] = (i, row);
                    break;
                case "subagent_update":
                    var child = key.Child!;
                    var first = announced.Add(child);
                    if (!markers.ContainsKey(session))
                    {
                        yield return frames[i];
                        break;
                    }
                    if (first)
                    {
                        // This association was current on its parent. The
                        // joining client needs it before any child traffic,
                        // but its mirrored state belongs after replay.
                        var association = row.DeepClone().AsObject();
                        association.Remove("state");
                        yield return new(session, kind, association);
                        if (frames[i].LiveChild is not null) markers.Add(child, Frame.ReplayEnd(child));
                        if (!row.ContainsKey("state")) break;
                        row = new JsonObject
                        {
                            ["sessionUpdate"] = kind, ["sessionId"] = child, ["state"] = row["state"]?.DeepClone(),
                        };
                    }
                    goto case "session_info_update";
                case "session_info_update":
                case "usage_update":
                    if (!current.TryGetValue(key, out var previous)) previous = (i, new());
                    // These are upserts. Omitted fields survive (including
                    // usage.cost), _meta patches only its top-level keys.
                    foreach (var (field, value) in row)
                    {
                        if (field == "_meta" && value is JsonObject patch)
                        {
                            var meta = (previous.Row[field] ??= new JsonObject()).AsObject();
                            foreach (var (name, patchValue) in patch) meta[name] = patchValue?.DeepClone();
                        }
                        else
                        {
                            if (field == "_meta") clear.Add(key);
                            previous.Row[field] = value?.DeepClone();
                        }
                    }
                    current[key] = (i, previous.Row);
                    break;
                default:
                    // A joining reader gets replay semantics even for rows
                    // that originally arrived live. Clear only when no
                    // earlier content under this kind and ID started it.
                    var entity = Entity.From(kind, row);
                    if (kind != entity.Kind)
                    {
                        if (hasContent.Add((session, entity))) yield return new(session, entity.Kind, entity.Reset());
                    }
                    else if (row.ContainsKey(entity.Field)) hasContent.Add((session, entity));
                    yield return frames[i];
                    break;
            }
        }
        foreach (var marker in markers.Values) yield return marker;
        // A live mirror can follow the snapshot that first lists its child.
        // On replay it must precede the parent's current state.
        foreach (var (key, entry) in current
            .OrderBy(e => e.Key.Kind == "state_update" && e.Value.Row["background"] is JsonArray { Count: > 0 })
            .ThenBy(e => e.Value.Order))
        {
            // A whole-map clear followed by a patch cannot be expressed as
            // one upsert to a client that still has its earlier metadata.
            if (clear.Contains(key) && entry.Row["_meta"] is JsonObject)
            {
                var reset = entry.Row.DeepClone().AsObject();
                reset["_meta"] = null;
                yield return new(key.Session, key.Kind, reset);
            }
            yield return new(key.Session, key.Kind, entry.Row);
        }
    }
}
