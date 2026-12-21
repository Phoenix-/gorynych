using System.Text.Json.Nodes;

namespace Gorynych.Service;

// A replay may start after the announcement and initial output were trimmed.
// The first surviving snapshot is the base for a fresh terminal display.
internal sealed class ReplayTerminalBase
{
    readonly HashSet<(string Route, string Tool, string Terminal)> seen = [];

    internal JsonNode Apply(JsonNode update, bool v2)
    {
        if (update is not JsonObject row) return update;
        var route = JournalUpdateFormat.Route(row);
        var tool = UpdateMetadata.Text(row["toolCallId"]);
        if (tool is null) return update;
        if (JournalUpdateFormat.V1Kind(row) == "tool_call")
            seen.RemoveWhere(key => key.Route == route && key.Tool == tool);
        if (row["_meta"] is not JsonObject meta || meta["terminal_output"] is not JsonObject output ||
            UpdateMetadata.Text(output["terminal_id"]) is not { } terminal ||
            UpdateMetadata.Text(output["data"]) is not { } data || !seen.Add((route, tool, terminal)) ||
            !meta.ContainsKey(SessionFeed.TerminalProjection)) return update;
        if (meta[SessionFeed.TerminalProjection] is JsonObject projection &&
            UpdateMetadata.Text(projection["data"]) == data) return update;
        var copy = row.DeepClone().AsObject();
        var copyMeta = copy["_meta"]!.AsObject();
        if (v2)
            copyMeta[SessionFeed.TerminalProjection] = new JsonObject { ["data"] = data, ["delta"] = false, ["replace"] = true };
        else
            copyMeta.Remove(SessionFeed.TerminalProjection);
        return copy;
    }
}
