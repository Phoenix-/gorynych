using System.Globalization;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Upgrades the ordered v1 journal rows of one session to v2-shaped updates.</summary>
internal sealed class V1ToV2Updates
{
    const string LegacyPlanId = "gorynych-legacy-plan";
    readonly UpdateMetadata metadata = new();
    long ordinal;

    // Journal v2 rows written from v1 carry all current values in each metadata patch.
    internal void RememberJournalRow(JsonObject row) => metadata.RememberSnapshotKeys(row);

    public JsonObject Convert(JsonObject row)
    {
        ordinal++;
        var update = row.DeepClone().AsObject();
        switch (UpdateMetadata.Text(update["sessionUpdate"]))
        {
            case "tool_call":
                update["sessionUpdate"] = "tool_call_update";
                goto case "tool_call_update";
            case "tool_call_update":
                UpdateDiffs.Upgrade(update);
                break;
            case "plan" when update["entries"] is JsonArray entries:
                update.Remove("entries");
                update["sessionUpdate"] = "plan_update";
                update["plan"] = new JsonObject { ["type"] = "items", ["planId"] = LegacyPlanId, ["entries"] = entries };
                break;
            case "user_message_chunk":
            case "agent_message_chunk":
            case "agent_thought_chunk":
                if (UpdateMetadata.Text(update["messageId"]) is not { Length: > 0 })
                {
                    var position = UpdateMetadata.Text((update["_meta"] as JsonObject)?[GorynychProtocol.MetaPosition]);
                    update["messageId"] = position is { Length: > 0 }
                        ? $"gorynych-legacy-position-{position}"
                        : $"gorynych-legacy-row-{ordinal.ToString(CultureInfo.InvariantCulture)}";
                }
                break;
        }
        metadata.SnapshotToPatch(update);
        return update;
    }
}

/// <summary>Projects v2 updates to v1 in the order one connection sees them for one session.</summary>
internal sealed class V2ToV1Updates
{
    readonly HashSet<string> toolsSeen = new(StringComparer.Ordinal);
    readonly UpdateMetadata metadata = new();

    // A native permission subject patches the tool before the client's answer, but
    // it does not consume the announcement we send for the first notification.
    internal void ApplyToolMetadata(JsonObject update) => metadata.PatchToSnapshot(update);

    internal bool HasSeenTool(string toolCallId) => toolsSeen.Contains(toolCallId);

    public JsonObject Convert(JsonObject row, string? journalV1Kind = null)
    {
        var update = row.DeepClone().AsObject();
        metadata.PatchToSnapshot(update);
        switch (UpdateMetadata.Text(update["sessionUpdate"]))
        {
            case "tool_call_update":
                var first = UpdateMetadata.Text(update["toolCallId"]) is { } id && toolsSeen.Add(id);
                if (journalV1Kind is not null)
                    update["sessionUpdate"] = journalV1Kind;
                else
                {
                    if (first)
                    {
                        update["sessionUpdate"] = "tool_call";
                        // A replay can start after the announcement, or a v2 call may have no title.
                        update["title"] ??= "";
                    }
                    update.Remove("capabilities");
                }
                UpdateDiffs.Downgrade(update);
                break;
            case "plan_update" when journalV1Kind != "plan_update" && update["plan"] is JsonObject plan &&
                                    UpdateMetadata.Text(plan["type"]) == "items" &&
                                    plan["entries"] is JsonArray entries:
                plan.Remove("entries");
                update.Remove("plan");
                update["sessionUpdate"] = "plan";
                update["entries"] = entries;
                break;
        }
        return update;
    }
}

/// <summary>
/// Only v2 upserts have patch metadata. Keep it per entity. Chunk and plan metadata is scoped
/// to the update and passes through intact. The patch can reconstruct each legacy row's
/// metadata even when several rows describe the same entity.
/// </summary>
internal sealed class UpdateMetadata
{
    const string Meta = "_meta";
    readonly Dictionary<(string Kind, string Id), JsonObject> snapshots = [];

    static (string Kind, string Id)? Key(JsonObject update)
    {
        var kind = Text(update["sessionUpdate"]);
        var id = kind switch
        {
            "tool_call" or "tool_call_update" => Text(update["toolCallId"]),
            "terminal_update" => Text(update["terminalId"]),
            "session_info_update" or "usage_update" => "",
            "compaction_update" => Text(update["compactionId"]),
            "subagent_update" => Text(update["sessionId"]),
            "session_message" or "user_message" or "agent_message" or "agent_thought" => Text(update["messageId"]),
            _ => null
        };
        return id is null ? null : (kind == "tool_call" ? "tool_call_update" : kind!, id);
    }

    public void SnapshotToPatch(JsonObject update)
    {
        if (Key(update) is not { } key) return;
        var next = update[Meta] as JsonObject;
        var previous = snapshots.GetValueOrDefault(key);
        update.Remove(Meta);
        if (next is null || next.Count == 0)
        {
            if (snapshots.Remove(key)) update[Meta] = null;
            return;
        }

        // Include every current value so a retained suffix still carries each legacy row's
        // metadata after the journal drops its prefix. Delete keys missing from this row.
        var patch = next.DeepClone().AsObject();
        if (previous is not null)
            foreach (var (name, _) in previous)
                if (!next.ContainsKey(name)) patch[name] = null;
        RememberKeys(key, next);
        update[Meta] = patch;
    }

    public void RememberSnapshotKeys(JsonObject update)
    {
        if (Key(update) is { } key) RememberKeys(key, update[Meta] as JsonObject);
    }

    void RememberKeys((string Kind, string Id) key, JsonObject? meta)
    {
        // The upgrader only needs to know which keys to delete on the next row.
        var keys = new JsonObject();
        if (meta is not null)
            foreach (var (name, value) in meta)
                if (value is not null) keys[name] = true;
        if (keys.Count == 0) snapshots.Remove(key);
        else snapshots[key] = keys;
    }

    public void PatchToSnapshot(JsonObject update)
    {
        if (Key(update) is not { } key) return;
        var snapshot = snapshots.GetValueOrDefault(key);
        if (update.TryGetPropertyValue(Meta, out var value))
        {
            if (value is null)
            {
                snapshots.Remove(key);
                snapshot = null;
            }
            else if (value is JsonObject patch)
            {
                foreach (var (name, entry) in patch)
                {
                    if (entry is null) snapshot?.Remove(name);
                    else (snapshot ??= [])[name] = entry.DeepClone();
                }
                if (snapshot is { Count: > 0 }) snapshots[key] = snapshot;
                else snapshots.Remove(key);
            }
        }
        if (snapshot is null || snapshot.Count == 0) update.Remove(Meta);
        else update[Meta] = snapshot.DeepClone();
    }

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

internal static class UpdateDiffs
{
    const string LegacyDiff = "gorynych/v1Diff";

    public static void Upgrade(JsonObject update)
    {
        if (update["content"] is not JsonArray content) return;
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is not JsonObject diff || UpdateMetadata.Text(diff["type"]) != "diff" ||
                UpdateMetadata.Text(diff["path"]) is not { Length: > 0 } path) continue;
            var meta = (diff["_meta"] as JsonObject)?.DeepClone().AsObject() ?? [];
            meta[LegacyDiff] = diff.DeepClone();
            content[i] = new JsonObject
            {
                ["type"] = "diff",
                ["changes"] = new JsonArray(new JsonObject
                {
                    ["operation"] = diff["oldText"] is null ? "add" : "modify", ["path"] = path
                }),
                ["_meta"] = meta
            };
        }
    }

    /// <summary>Renders a complete v1 before/after diff as a Git patch for the v2 wire view.</summary>
    internal static void AddLegacyPatch(JsonObject diff)
    {
        if (diff["patch"] is not null || diff["_meta"]?[LegacyDiff] is not JsonObject legacy ||
            UpdateMetadata.Text(legacy["path"]) is not { Length: > 0 } path ||
            UpdateMetadata.Text(legacy["newText"]) is not { } after) return;

        var before = UpdateMetadata.Text(legacy["oldText"]);
        if (before == after) return;
        path = path.Replace('\\', '/').TrimStart('/');
        var from = Quote("a/" + path);
        var to = Quote("b/" + path);
        var patch = new System.Text.StringBuilder($"diff --git {from} {to}\n");
        if (before is null) patch.Append("new file mode 100644\n");
        var oldLines = Lines(before);
        var newLines = Lines(after);
        if (oldLines.Length != 0 || newLines.Length != 0)
        {
            patch.Append($"--- {(before is null ? "/dev/null" : from)}\n+++ {to}\n");
            patch.Append($"@@ -{Range(oldLines.Length)} +{Range(newLines.Length)} @@\n");
            AppendLines(oldLines, before, '-');
            AppendLines(newLines, after, '+');
        }
        diff["patch"] = new JsonObject { ["format"] = "git_patch", ["text"] = patch.ToString() };

        void AppendLines(string[] lines, string? text, char prefix)
        {
            foreach (var line in lines) patch.Append(prefix).Append(line).Append('\n');
            if (lines.Length != 0 && text is not null && !text.EndsWith('\n'))
                patch.Append("\\ No newline at end of file\n");
        }

        static string[] Lines(string? text) => string.IsNullOrEmpty(text) ? [] : text.EndsWith('\n')
            ? text[..^1].Split('\n') : text.Split('\n');

        static string Range(int count) => count == 0 ? "0,0" : FormattableString.Invariant($"1,{count}");

        static string Quote(string value) => "\"" + value.Replace("\"", "\\\"").Replace("\r", "\\r")
            .Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
    }

    public static void Downgrade(JsonObject update)
    {
        if (update["content"] is not JsonArray content) return;
        for (var i = content.Count - 1; i >= 0; i--)
        {
            if (content[i] is not JsonObject diff || UpdateMetadata.Text(diff["type"]) != "diff" ||
                diff["changes"] is not JsonArray) continue;
            if ((diff["_meta"] as JsonObject)?[LegacyDiff] is JsonObject legacy &&
                UpdateMetadata.Text(legacy["type"]) == "diff" &&
                UpdateMetadata.Text(legacy["path"]) is { Length: > 0 } &&
                UpdateMetadata.Text(legacy["newText"]) is not null)
                content[i] = legacy.DeepClone();
            // A Git patch can contain selected hunks only. Preserve the patch as visible v1
            // tool text instead of presenting those hunks as complete before/after files.
            else if (diff["patch"] is JsonObject patch && UpdateMetadata.Text(patch["format"]) == "git_patch" &&
                     UpdateMetadata.Text(patch["text"]) is { Length: > 0 } text)
                content[i] = new JsonObject
                {
                    ["type"] = "content",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                };
            else content.RemoveAt(i);
        }
    }
}
