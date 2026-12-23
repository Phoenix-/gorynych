using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>
/// The journal stores a flat ACP update so positions and content remain accessible to repair,
/// compaction and media eviction. The private marker and legacy shape hints never go on the wire.
/// </summary>
internal static class JournalUpdateFormat
{
    internal const string Marker = "_gorynychJournal";
    const string Version = "version";
    const string LegacyKind = "v1Kind";
    const string GeneratedId = "generatedMessageId";
    const string NullMetaKeys = "nullMetaKeys";
    const string CompanionState = "turnState";
    const string Insertion = "insertion";

    internal enum InsertionEvidence { Response, Recovered }
    internal readonly record struct InsertionDetails(InsertionEvidence Evidence, string? IdempotencyKey);

    static void AddInsertion(JsonObject update, JsonObject format, InsertionDetails? details)
    {
        if (format.ContainsKey(Insertion) ||
            UpdateMetadata.Text(update["sessionUpdate"]) != "user_message_chunk" ||
            UpdateMetadata.Text(update["messageId"]) is not { Length: > 0 } id ||
            update["_meta"] is not JsonObject meta ||
            meta[GorynychProtocol.MetaSteered] is not JsonValue flag ||
            !flag.TryGetValue<bool>(out var steered) || !steered) return;

        var insertion = new JsonObject { ["messageId"] = id };
        if (details is { } known)
        {
            insertion["evidence"] = known.Evidence == InsertionEvidence.Response ? "response" : "recovered";
            if (known.IdempotencyKey is { } key) insertion["idempotencyKey"] = key;
        }
        format[Insertion] = insertion;
    }

    static JsonObject? FormatOf(JsonObject row) =>
        row[Marker] is JsonObject format && format[Version] is JsonValue value &&
        value.TryGetValue<int>(out var version) && version == 2 ? format : null;

    // Only the absence of the private marker identifies a legacy record. External
    // updates are sanitized at ingress and must never select the on-disk format.
    internal static JsonObject? StoredFormatOf(JsonObject row)
    {
        if (!row.ContainsKey(Marker)) return null;
        return FormatOf(row) ?? throw new InvalidDataException(
            "Unsupported or malformed journal record version. Open the journal with a compatible reader.");
    }

    internal static bool HasGeneratedId(JsonObject row) => FormatOf(row)?.ContainsKey(GeneratedId) == true;

    internal static JsonObject? InsertionOf(JsonObject row) => FormatOf(row)?[Insertion] as JsonObject;

    public static string? V1Kind(JsonObject row) =>
        UpdateMetadata.Text(FormatOf(row)?[LegacyKind]) ?? UpdateMetadata.Text(row["sessionUpdate"]);

    // Old v2-marked rows from stage 2a still express the boundary with the v1 fields.
    internal static JsonObject? TurnState(JsonObject row) =>
        IsStateUpdate(row) ? row : FormatOf(row)?[CompanionState] as JsonObject ?? StateFromV1(row);

    static bool IsStateUpdate(JsonObject row) => UpdateMetadata.Text(row["sessionUpdate"]) == "state_update";

    static JsonObject? StateFromV1(JsonObject row)
    {
        if (row["_meta"] is not JsonObject meta) return null;
        var kind = V1Kind(row);
        var mark = UpdateMetadata.Text(meta[GorynychProtocol.MetaAgentTurn]);
        if (mark == "ended")
        {
            var idle = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle" };
            if (UpdateMetadata.Text(meta[GorynychProtocol.MetaStopReason]) is { Length: > 0 } reason)
                idle["stopReason"] = reason;
            else if (meta[GorynychProtocol.MetaError] is JsonObject)
                idle["stopReason"] = "error";
            if (UpdateMetadata.Text(idle["stopReason"]) == "error" && meta[GorynychProtocol.MetaError] is JsonObject error)
                idle["error"] = error.DeepClone();
            return idle;
        }

        if (mark == "started" ||
            (kind == "user_message_chunk" && UpdateMetadata.Text(meta[GorynychProtocol.MetaPromptId]) is { Length: > 0 } &&
             !(meta[GorynychProtocol.MetaSteered] is JsonValue steered && steered.TryGetValue<bool>(out var injected) && injected)))
            return new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" };
        return null;
    }

    // Only a marker-only session_info_update can be replaced by state_update. Recover its
    // old discriminator before applying the v1 metadata projection or seeding its state.
    static JsonObject LegacyShape(JsonObject row)
    {
        if (!IsStateUpdate(row) || V1Kind(row) != "session_info_update") return row;
        var legacy = new JsonObject { ["sessionUpdate"] = "session_info_update" };
        var meta = (row["_meta"] as JsonObject)?.DeepClone().AsObject() ?? [];
        meta[GorynychProtocol.MetaAgentTurn] = UpdateMetadata.Text(row["state"]) == "running" ? "started" : "ended";
        legacy["_meta"] = meta;
        return legacy;
    }

    public static void CopyFormat(JsonObject into, JsonObject next)
    {
        if (FormatOf(next) is { } format) into[Marker] = format.DeepClone();
        else into.Remove(Marker);
    }

    // One file can contain notifications addressed to different child sessions. Resolve IDs
    // within the routed session, the same scope they have when sent to an ACP client.
    internal static string Route(JsonObject update) =>
        update["_meta"] is JsonObject ? SubagentRouting.SessionOf(update) ?? "" : "";

    internal sealed class Writer
    {
        readonly Dictionary<string, V1ToV2Updates> converters = new(StringComparer.Ordinal);

        V1ToV2Updates For(JsonObject row)
        {
            var route = Route(row);
            if (!converters.TryGetValue(route, out var converter)) converters[route] = converter = new();
            return converter;
        }

        public void Observe(JsonObject row) => For(row).RememberJournalRow(LegacyShape(row));

        public JsonObject Encode(JsonObject row, InsertionDetails? insertion = null)
        {
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            var update = For(row).Convert(row);
            var format = new JsonObject { [Version] = 2 };
            if (kind is "tool_call" or "tool_call_update" or "plan" or "plan_update")
                format[LegacyKind] = kind;
            if (SessionJournal.IsChunkKind(kind) && !JsonNode.DeepEquals(row["messageId"], update["messageId"]))
            {
                format[GeneratedId] = true;
                if (row.TryGetPropertyValue("messageId", out var original))
                    format["messageId"] = original?.DeepClone();
            }
            if (row["_meta"] is JsonObject meta && meta.Any(pair => pair.Value is null))
                format[NullMetaKeys] = new JsonArray(meta.Where(pair => pair.Value is null)
                    .Select(pair => (JsonNode?)JsonValue.Create(pair.Key)).ToArray());
            if (StateFromV1(row) is { } state)
            {
                if (kind == "session_info_update" && row.All(field => field.Key is "sessionUpdate" or "_meta"))
                {
                    format[LegacyKind] = kind;
                    // Keep the journal's position and reversible v1 metadata on this record.
                    if (update["_meta"] is JsonObject metaPatch)
                    {
                        var stateMeta = metaPatch.DeepClone().AsObject();
                        stateMeta.Remove(GorynychProtocol.MetaAgentTurn);
                        state["_meta"] = stateMeta;
                    }
                    update = state;
                }
                else
                {
                    // A prompt's user chunk remains a chunk. Its running snapshot shares the
                    // same journal position rather than inserting a second row into v1 replay.
                    format[CompanionState] = state;
                }
            }
            AddInsertion(update, format, insertion);
            update[Marker] = format;
            return update;
        }
    }

    internal sealed class ModelReader
    {
        readonly Writer upgrade = new();

        public JsonObject Read(JsonObject row)
        {
            if (StoredFormatOf(row) is not { } format) return upgrade.Encode(row);
            upgrade.Observe(row);
            AddInsertion(row, format, details: null); // early v2 rows have no insertion evidence
            return row;
        }
    }

    /// <summary>A projection for one replay, with independent converter state for each routed session.</summary>
    internal sealed class V1Reader
    {
        readonly ModelReader model = new();
        readonly Dictionary<string, V2ToV1Updates> converters = new(StringComparer.Ordinal);

        public JsonNode Project(JsonNode row)
        {
            if (row is not JsonObject record) return row;
            record = model.Read(record);
            var format = FormatOf(record)!;
            var route = Route(record);
            if (!converters.TryGetValue(route, out var converter)) converters[route] = converter = new();
            var update = converter.Convert(LegacyShape(record), UpdateMetadata.Text(format[LegacyKind]));
            update.Remove(Marker);
            if (format.ContainsKey(GeneratedId))
            {
                if (format.TryGetPropertyValue("messageId", out var original)) update["messageId"] = original?.DeepClone();
                else update.Remove("messageId");
            }
            if (format[NullMetaKeys] is JsonArray keys)
                foreach (var name in keys)
                    if (UpdateMetadata.Text(name) is { } key)
                    {
                        if (update["_meta"] is not JsonObject meta) update["_meta"] = meta = [];
                        meta[key] = null;
                    }
            return update;
        }
    }
}
