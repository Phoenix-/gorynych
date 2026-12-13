using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal static class UpstreamClaudeTerminal
{
    internal static void Normalize(JsonObject tool, string? cwd, string? knownToolName = null)
    {
        var meta = tool["_meta"] as JsonObject;
        var name = (string?)meta?["claudeCode"]?["toolName"] ?? knownToolName;
        var input = tool["rawInput"] as JsonObject;
        var command = (string?)input?["command"];
        if (name is not ("Bash" or "PowerShell") || command is null) return;
        var description = (string?)meta?["jetbrains"]?["air"]?["commandTitle"];
        if (description is not null) tool["title"] = description;
        if (meta is null) tool["_meta"] = meta = new JsonObject();
        var info = meta["terminal_info"] as JsonObject;
        if (info is null)
        {
            info = new JsonObject();
            meta["terminal_info"] = info;
        }
        if (info["terminal_id"] is null && tool["toolCallId"] is { } id) info["terminal_id"] = id.DeepClone();
        info["command"] = command;
        if (info["cwd"] is null && cwd is not null && Path.IsPathFullyQualified(cwd)) info["cwd"] = cwd;
    }
}
