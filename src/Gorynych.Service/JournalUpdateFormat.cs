using System.Text.Json.Nodes;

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

    static JsonObject? FormatOf(JsonObject row) =>
        row[Marker] is JsonObject format && format[Version] is JsonValue value &&
        value.TryGetValue<int>(out var version) && version == 2 ? format : null;

    public static string? V1Kind(JsonObject row) =>
        UpdateMetadata.Text(FormatOf(row)?[LegacyKind]) ?? UpdateMetadata.Text(row["sessionUpdate"]);

    public static void CopyFormat(JsonObject into, JsonObject next)
    {
        if (FormatOf(next) is { } format) into[Marker] = format.DeepClone();
        else into.Remove(Marker);
    }

    // One file can contain notifications addressed to different child sessions. Resolve IDs
    // within the routed session, the same scope they have when sent to an ACP client.
    static string Route(JsonObject update) =>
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

        public void Observe(JsonObject row) => For(row).RememberJournalRow(row);

        public JsonObject Encode(JsonObject row)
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
            update[Marker] = format;
            return update;
        }
    }

    /// <summary>A projection for one replay, with independent converter state for each routed session.</summary>
    internal sealed class V1Reader
    {
        readonly Writer upgrade = new();
        readonly Dictionary<string, V2ToV1Updates> converters = new(StringComparer.Ordinal);

        public JsonNode Project(JsonNode row)
        {
            if (row is not JsonObject record) return row;
            if (FormatOf(record) is not { } format)
            {
                record = upgrade.Encode(record);
                format = record[Marker]!.AsObject();
            }
            else upgrade.Observe(record);

            var route = Route(record);
            if (!converters.TryGetValue(route, out var converter)) converters[route] = converter = new();
            var update = converter.Convert(record, UpdateMetadata.Text(format[LegacyKind]));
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
