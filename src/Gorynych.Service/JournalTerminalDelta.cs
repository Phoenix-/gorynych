using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Private storage form. The reader is deployed before the writer is enabled so
// a rollback target never has to interpret this representation without support.
internal sealed class JournalTerminalDelta
{
    internal const string Marker = "gorynych/journalTerminalDelta";
    readonly Dictionary<(string Route, string Tool, string Terminal), string> snapshots = [];

    internal JsonNode Read(JsonNode node)
    {
        var result = Transform(node, false);
        // Even malformed or orphaned private markers are never client metadata.
        if (result is JsonObject row && row["_meta"] is JsonObject meta) meta.Remove(Marker);
        return result;
    }
    internal JsonNode Write(JsonNode node) => Transform(node, true);
    internal void Observe(JsonNode node) => Write(node.DeepClone());

    JsonNode Transform(JsonNode node, bool encode)
    {
        if (node is not JsonObject row || UpdateMetadata.Text(row["toolCallId"]) is not { } tool) return node;
        var route = JournalUpdateFormat.Route(row);
        if (JournalUpdateFormat.V1Kind(row) == "tool_call")
            foreach (var oldKey in snapshots.Keys.Where(k => k.Route == route && k.Tool == tool).ToArray()) snapshots.Remove(oldKey);
        if (row["_meta"] is not JsonObject meta) return node;
        if (!encode && meta[Marker] is JsonObject projection && meta["terminal_output_delta"] is JsonObject delta &&
            UpdateMetadata.Text(delta["terminal_id"]) is { } deltaId && UpdateMetadata.Text(delta["data"]) is { } part)
        {
            var deltaKey = (route, tool, deltaId);
            if (!snapshots.TryGetValue(deltaKey, out var previous)) return node;
            var output = delta.DeepClone().AsObject();
            output["data"] = previous + part;
            meta["terminal_output"] = output;
            meta[SessionFeed.TerminalProjection] = projection.DeepClone();
            meta.Remove("terminal_output_delta");
            meta.Remove(Marker);
        }
        else if (meta["terminal_output_delta"] is JsonObject external &&
            UpdateMetadata.Text(external["terminal_id"]) is { } externalId)
            snapshots.Remove((route, tool, externalId));
        if (meta["terminal_output"] is not JsonObject snapshot ||
            UpdateMetadata.Text(snapshot["terminal_id"]) is not { } id ||
            UpdateMetadata.Text(snapshot["data"]) is not { } data) return node;
        var key = (route, tool, id);
        if (encode && snapshots.TryGetValue(key, out var prior) &&
            meta[SessionFeed.TerminalProjection] is JsonObject increment &&
            IsTrue(increment["delta"]) && !IsTrue(increment["replace"]) &&
            UpdateMetadata.Text(increment["data"]) is { } suffix &&
            data.Length == prior.Length + suffix.Length && data.StartsWith(prior, StringComparison.Ordinal) &&
            data.AsSpan(prior.Length).SequenceEqual(suffix) && !meta.ContainsKey("terminal_output_delta") && !meta.ContainsKey(Marker))
        {
            var encoded = snapshot.DeepClone().AsObject();
            encoded["data"] = suffix;
            meta["terminal_output_delta"] = encoded;
            meta[Marker] = increment.DeepClone();
            meta.Remove("terminal_output");
            meta.Remove(SessionFeed.TerminalProjection);
        }
        snapshots[key] = data;
        return node;
    }

    internal static bool IsTrue(JsonNode? value) => value is JsonValue json && json.TryGetValue<bool>(out var flag) && flag;
}
