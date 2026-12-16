using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Adapters.Omp;

/// <summary>Collects terminal omp tool snapshots for one peer prompt; uncertainty prevents proof.</summary>
internal sealed class OmpPeerReceipt(string source)
{
    readonly Dictionary<string, string> settled = new(StringComparer.Ordinal);
    readonly HashSet<string> pending = new(StringComparer.Ordinal);
    bool incomplete;
    string? accepted;

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool Id(string? s) => s is not null && Guid.TryParseExact(s, "N", out var id) && s == id.ToString("N");

    public void Observe(JsonObject update)
    {
        var kind = Text(update["sessionUpdate"]);
        if (kind is not ("tool_call" or "tool_call_update")) return;
        var id = Text(update["toolCallId"]);
        if (id is not { Length: > 0 and <= 256 }) { incomplete = true; return; }
        var status = Text(update["status"]);
        if (status is not ("completed" or "failed"))
        {
            if (settled.ContainsKey(id)) incomplete = true;
            else if (!pending.Contains(id) && pending.Count >= 128) incomplete = true;
            else pending.Add(id);
            return;
        }
        var commands = update["rawOutput"]?["details"]?["toolCommands"] as JsonArray;
        if (commands is null || commands.Count > 128) { incomplete = true; return; }
        var snapshot = status + ":" + commands.ToJsonString();
        if (settled.TryGetValue(id, out var previous))
        {
            if (previous != snapshot) incomplete = true;
            return;
        }
        if (settled.Count >= 128) { incomplete = true; return; }
        settled[id] = snapshot;
        pending.Remove(id);
        // omp reports a standalone --help as this non-executing command, with no MCP call.
        if (status == "completed" && commands is [JsonObject { Count: 3 } help] &&
            Text(help["tool"]) == "mcp__gorynych_reply_message" && Text(help["mode"]) == "help" &&
            help["exitCode"] is JsonValue helpCode && helpCode.TryGetValue<int>(out var helpExit) && helpExit == 0)
            return;
        foreach (var item in commands)
        {
            if (item is not JsonObject command) { incomplete = true; continue; }
            var inner = command["inner"] as JsonObject;
            var tool = Text(command["tool"]);
            var looksLikeReply = tool == "mcp__gorynych_reply_message" ||
                Text(inner?["serverName"]) == "gorynych" && Text(inner?["mcpToolName"]) == "reply_message";
            if (!looksLikeReply) continue;
            var trigger = Text(command["args"]?["message_id"]);
            if (!Id(trigger) || tool != "mcp__gorynych_reply_message" || Text(command["mode"]) != "execute" ||
                Text(inner?["serverName"]) != "gorynych" || Text(inner?["mcpToolName"]) != "reply_message") { incomplete = true; continue; }
            if (status != "completed" || command["exitCode"] is not JsonValue code || !code.TryGetValue<int>(out var exit) || exit != 0 || (bool?)inner?["isError"] == true)
            { incomplete = true; continue; }
            if (inner?["rawContent"] is not JsonArray { Count: 1 } content || Text(content[0]?["type"]) != "text" || Text(content[0]?["text"]) is not { Length: > 0 and <= 4096 } raw)
            { incomplete = true; continue; }
            try
            {
                if (JsonNode.Parse(raw) is not JsonObject receipt || Text(receipt["status"]) != "accepted" || !Id(Text(receipt["messageId"])) ||
                    !(receipt.Count == 2 || receipt.Count == 3 && Text(receipt["delivery"]) is "steer" or "queue" ||
                      receipt.Count == 4 && Text(receipt["delivery"]) == "queue" &&
                        Text(receipt["queueReason"]) is "reopensAssignment" or "notSupported" or "hold" or "forced") ||
                    receipt.Any(kv => kv.Key is not ("status" or "messageId" or "delivery" or "queueReason")))
                { incomplete = true; continue; }
                var message = Text(receipt["messageId"])!;
                if (trigger != source) continue;
                if (accepted is not null && accepted != message) incomplete = true;
                else accepted = message;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { incomplete = true; }
        }
    }

    public bool TryGetAcceptedMessage(out string? message)
    {
        message = accepted;
        return !incomplete && pending.Count == 0;
    }
}
