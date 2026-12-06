using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Service.Hosts;

// Host-observed ACP evidence for one admitted turn. Called under the host's ordered state lock.
internal sealed class ClaudeAcpPeerTurn(string sourceMessageId)
{
    sealed class Call { public string? Trigger; public string? Status; public string? Accepted; }
    readonly Dictionary<string, Call> calls = new(StringComparer.Ordinal);
    readonly HashSet<string> children = new(StringComparer.Ordinal);
    bool incomplete;
    internal string TurnId { get; } = Guid.NewGuid().ToString("D");

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal void Observe(JsonObject update)
    {
        var kind = Text(update["sessionUpdate"]);
        if (kind is not ("tool_call" or "tool_call_update")) return;
        var id = Text(update["toolCallId"]);
        var meta = update["_meta"]?["claudeCode"];
        if (id is null || id.Length > 256)
        {
            if (Text(meta?["parentToolUseId"]) is not { Length: > 0 } &&
                (Text(meta?["toolName"]) == "mcp__gorynych__reply_message" || Text(update["title"]) == "gorynych: reply_message"))
                incomplete = true;
            return;
        }
        if (Text(meta?["parentToolUseId"]) is { Length: > 0 })
        {
            if (children.Count >= 64 && !children.Contains(id)) incomplete = true;
            else children.Add(id);
            calls.Remove(id); return;
        }
        if (children.Contains(id)) return;
        if (kind == "tool_call" && Text(update["title"]) == "gorynych: reply_message" &&
            Text(meta?["toolName"]) != "mcp__gorynych__reply_message") { incomplete = true; return; }
        if (kind == "tool_call" && Text(meta?["toolName"]) == "mcp__gorynych__reply_message")
        {
            if (!Conductor.IsPreAllowedPeer("claude-acp", Text(update["title"]), update) || calls.Count >= 64 || !calls.TryAdd(id, new Call()))
            { incomplete = true; return; }
        }
        if (!calls.TryGetValue(id, out var call))
        {
            if (kind == "tool_call_update" && Text(meta?["toolName"]) == "mcp__gorynych__reply_message") incomplete = true;
            return;
        }
        if (update["rawInput"] is JsonObject input && Text(input["message_id"]) is { } trigger)
        {
            if (trigger.Length is 0 or > 256) incomplete = true;
            else if (call.Status is not null && call.Trigger != trigger) incomplete = true;
            else call.Trigger = trigger;
        }
        var status = Text(update["status"]);
        if (call.Status is not null)
        {
            if (status is not null && status != call.Status) incomplete = true;
            var laterReceipt = Receipt(update["rawOutput"]) ?? Receipt(update["content"]);
            if (laterReceipt is not null && (call.Accepted is null || laterReceipt.Count != 2 ||
                Text(laterReceipt["status"]) != "accepted" || Text(laterReceipt["messageId"]) != call.Accepted)) incomplete = true;
            return;
        }
        if (status is not ("completed" or "failed")) return;
        call.Status = status;
        if (status == "failed") return;
        if (call.Trigger is null) { incomplete = true; return; }
        if (call.Trigger != sourceMessageId) return;
        var receipt = Receipt(update["rawOutput"]) ?? Receipt(update["content"]);
        if (receipt is null || receipt.Count != 2 || Text(receipt["status"]) != "accepted" || Text(receipt["messageId"]) is not { } messageId ||
            !Guid.TryParseExact(messageId, "N", out _) || messageId != messageId.ToLowerInvariant())
        { incomplete = true; return; }
        call.Accepted = messageId;
    }

    static JsonObject? Receipt(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array)
                if (Receipt(item) is { } found) return found;
        if (node is JsonObject obj)
        {
            if (Text(obj["status"]) == "accepted" || obj.ContainsKey("status") && obj.ContainsKey("messageId")) return obj;
            if (obj["content"] is { } content && Receipt(content) is { } found) return found;
            if (Text(obj["text"]) is { Length: > 0 and <= 4096 } text)
                try { return JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        }
        return null;
    }

    internal bool Complete(out string? acceptedMessageId)
    {
        var accepted = calls.Values.Where(c => c.Accepted is not null).Select(c => c.Accepted!).Distinct(StringComparer.Ordinal).ToArray();
        acceptedMessageId = accepted.Length == 1 ? accepted[0] : null;
        return !incomplete && calls.Values.All(c => c.Status is not null) && accepted.Length <= 1;
    }

    internal void Invalidate() => incomplete = true;
}
