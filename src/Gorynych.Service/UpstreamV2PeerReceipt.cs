using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Correlates native reply tool upserts inside one prompt's ordered foreground stream.</summary>
internal sealed class UpstreamV2PeerReceipt(string sourceMessageId)
{
    const string ReplyTool = "mcp__gorynych__reply_message";
    readonly Dictionary<(string? Child, string Tool), ReplyCall> calls = new();
    bool incomplete;
    string? accepted;

    sealed class ReplyCall
    {
        public string? Trigger;
        public bool EmptyText;
        public bool Settled;
    }

    public void Invalidate() => incomplete = true;

    public void ObserveTool(string? child, JsonObject update)
    {
        if (incomplete) return;
        var claude = (update["_meta"] as JsonObject)?["claudeCode"] as JsonObject;
        if (child is null && claude?["parentToolUseId"] is not null) return;
        var name = UpdateMetadata.Text(update["name"]) ?? UpdateMetadata.Text(claude?["toolName"]);
        var id = UpdateMetadata.Text(update["toolCallId"]);
        if (id is null || !calls.TryGetValue((child, id), out var call))
        {
            if (name != ReplyTool) return;
            if (id is not { Length: > 0 and <= 256 } || calls.Count >= 64)
            {
                Invalidate();
                return;
            }
            calls.Add((child, id), call = new ReplyCall());
        }
        else if (name is not null && name != ReplyTool)
        {
            Invalidate();
            return;
        }

        if (update.ContainsKey("rawInput"))
        {
            var input = update["rawInput"] as JsonObject;
            call.Trigger = UpdateMetadata.Text(input?["message_id"]);
            call.EmptyText = UpdateMetadata.Text(input?["text"]) is { } text && string.IsNullOrWhiteSpace(text);
        }
        var status = UpdateMetadata.Text(update["status"]);
        if (status is not ("completed" or "failed")) return;
        var raw = update["rawOutput"];
        var output = raw is null ? DisplayedText(update["content"]) : ResultText(raw);
        if (output is null) return; // A status-only upsert is not a tool receipt.
        if (call.Settled || call.Trigger is not { Length: > 0 and <= 256 } trigger ||
            ReadReceipt(output) is not { } receipt)
        {
            Invalidate();
            return;
        }

        if (status == "failed" && call.EmptyText && IsRefusal(receipt, trigger))
        {
            call.Settled = true;
            return;
        }
        if (status != "completed" ||
            UpdateMetadata.Text(receipt["messageId"]) is not { } message ||
            !IsMessageId(message) ||
            !(UpdateMetadata.Text(receipt["status"]) == "accepted" && (receipt.Count == 2 || receipt.Count == 3 && UpdateMetadata.Text(receipt["delivery"]) is "steer" or "queue" ||
                receipt.Count == 4 && UpdateMetadata.Text(receipt["delivery"]) == "queue" && UpdateMetadata.Text(receipt["queueReason"]) is "reopensAssignment" or "notSupported" or "hold" or "forced") ||
              UpdateMetadata.Text(receipt["status"]) == "held" && UpdateMetadata.Text(receipt["heldBy"]) is "user" or "parent" &&
              receipt.All(p => p.Key is "messageId" or "status" or "heldBy" or "delivery" or "session_id" or "queueReason") &&
              (receipt["delivery"] is null || UpdateMetadata.Text(receipt["delivery"]) is "steer" or "queue") &&
              (receipt["queueReason"] is null || UpdateMetadata.Text(receipt["delivery"]) == "queue" && UpdateMetadata.Text(receipt["queueReason"]) is "reopensAssignment" or "notSupported" or "hold" or "forced") &&
              (receipt["session_id"] is null || UpdateMetadata.Text(receipt["session_id"]) is { Length: > 0 and <= 512 })))
        {
            Invalidate();
            return;
        }
        call.Settled = true;
        if (trigger != sourceMessageId) return;
        if (accepted is not null && accepted != message) Invalidate();
        else accepted = message;
    }

    public bool TryGetAcceptedMessage(out string? message)
    {
        message = accepted;
        return !incomplete && calls.Values.All(call => call.Settled ||
            call.Trigger is { Length: > 0 and <= 256 } trigger && trigger != sourceMessageId);
    }

    static bool IsMessageId(string value) =>
        Guid.TryParseExact(value, "N", out var id) && value == id.ToString("N");

    static JsonObject? ReadReceipt(string output)
    {
        if (output.Length is 0 or > 4096) return null;
        try
        {
            return JsonNode.Parse(output) is JsonObject receipt && receipt.Count is 2 or 3 or 4 or 5 or 6 ? receipt : null;
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    static string? ResultText(JsonNode output) =>
        output is JsonArray { Count: 1 } parts ? TextBlock(parts[0]) : UpdateMetadata.Text(output);

    static string? DisplayedText(JsonNode? output) =>
        output is JsonArray { Count: 1 } parts && parts[0] is JsonObject item &&
        UpdateMetadata.Text(item["type"]) == "content" ? TextBlock(item["content"]) : null;

    static string? TextBlock(JsonNode? node) =>
        node is JsonObject block && UpdateMetadata.Text(block["type"]) == "text" ? UpdateMetadata.Text(block["text"]) : null;

    static bool IsRefusal(JsonObject receipt, string trigger) =>
        IsMessageId(trigger) && receipt.Count == 5 &&
        UpdateMetadata.Text(receipt["kind"]) == "gorynych.reply.pre_accept_refusal" &&
        receipt["version"] is JsonValue version && version.TryGetValue<int>(out var number) && number == 1 &&
        UpdateMetadata.Text(receipt["messageId"]) == trigger && UpdateMetadata.Text(receipt["reason"]) == "text_required" &&
        UpdateMetadata.Text(receipt["error"]) == "message_id and text are required";
}
