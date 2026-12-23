using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>
/// Gives claude-acp shell calls their description as the title, and the command and the session's
/// directory as terminal data. The adapter titles a shell call with its command and reports no directory.
/// </summary>
internal static class UpstreamClaudeTerminal
{
    /// <summary>The tool name in a frame: v2 has a field for it, v1 carries it in the adapter's metadata.</summary>
    internal static string? ToolName(JsonObject? tool) =>
        UpdateMetadata.Text(((tool?["_meta"] as JsonObject)?["claudeCode"] as JsonObject)?["toolName"]) ??
        UpdateMetadata.Text(tool?["name"]);

    /// <summary>
    /// Whether a sparse frame has shell data but does not name its tool. The adapter names the tool
    /// only in the first frame, and the input arrives later.
    /// </summary>
    internal static bool NeedsToolName(JsonObject tool) =>
        ToolName(tool) is null && (Command(tool) is not null || Description(tool) is not null);

    internal static void Normalize(JsonObject tool, string? cwd, string? knownToolName = null)
    {
        if ((ToolName(tool) ?? knownToolName) is not ("Bash" or "PowerShell")) return;
        if (Description(tool) is { } description) tool["title"] = description;
        var command = Command(tool);
        var meta = tool["_meta"] as JsonObject;
        var info = meta?["terminal_info"] as JsonObject;
        if (info is null)
        {
            if (command is null) return;
            if (meta is null) tool["_meta"] = meta = new JsonObject();
            meta["terminal_info"] = info = new JsonObject();
        }
        if (info["terminal_id"] is null && tool["toolCallId"] is { } id) info["terminal_id"] = id.DeepClone();
        if (command is not null) info["command"] = command;
        if (info["cwd"] is null && cwd is not null && Path.IsPathFullyQualified(cwd)) info["cwd"] = cwd;
    }

    static string? Command(JsonObject tool) => UpdateMetadata.Text((tool["rawInput"] as JsonObject)?["command"]);

    // AIR's commandTitle exists only on v1; the v2 core drops it and leaves the input's own field.
    static string? Description(JsonObject tool)
    {
        var air = ((tool["_meta"] as JsonObject)?["jetbrains"] as JsonObject)?["air"] as JsonObject;
        var text = UpdateMetadata.Text(air?["commandTitle"]) ??
            UpdateMetadata.Text((tool["rawInput"] as JsonObject)?["description"]);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
