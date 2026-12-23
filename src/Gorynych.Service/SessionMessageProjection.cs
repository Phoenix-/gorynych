using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Client-only view of service-delivered input; the journal remains unchanged.</summary>
internal static class SessionMessageProjection
{
    internal static bool IsIncomingChunk(JsonObject update, out string? sender)
    {
        sender = null;
        return UpdateMetadata.Text(update["sessionUpdate"]) == "user_message_chunk" &&
            UpdateMetadata.Text(update["messageId"]) is { Length: > 0 } &&
            update["content"] is JsonObject && update["_meta"] is JsonObject meta &&
            JournalEventDecoder.IsIncoming(meta, out sender);
    }

    static JsonObject Header(JsonObject update, string sessionId, string? sender)
    {
        var message = new JsonObject { ["sessionUpdate"] = "session_message", ["messageId"] = update["messageId"]!.DeepClone(),
            ["recipientSessionId"] = sessionId, ["_meta"] = update["_meta"]!.DeepClone() };
        if (!string.IsNullOrEmpty(sender)) message["senderSessionId"] = sender;
        return message;
    }

    // Paging has already folded all chunks into one budgeted text block.
    internal static JsonObject Whole(JsonObject update, string sessionId)
    {
        if (SubagentRouting.SessionOf(update) is not null || !IsIncomingChunk(update, out var sender))
            return update.DeepClone().AsObject();
        var message = Header(update, sessionId, sender);
        message["content"] = new JsonArray(update["content"]!.DeepClone());
        return message;
    }

    internal static IReadOnlyList<JsonObject> Project(JsonObject update, string sessionId, bool capable)
    {
        if (!capable || !IsIncomingChunk(update, out var sender)) return [update];
        var message = Header(update, sessionId, sender);
        var chunk = new JsonObject { ["sessionUpdate"] = "session_message_chunk",
            ["messageId"] = update["messageId"]!.DeepClone(), ["content"] = update["content"]!.DeepClone() };
        // A disconnect after the idempotent header must replay this row. Only the
        // final part advances the v1 bridge's cursor. V2 strips positions upstream.
        var meta = message["_meta"]!.AsObject();
        if (meta.Remove(GorynychProtocol.MetaPosition, out var position) && position is not null)
            chunk["_meta"] = new JsonObject { [GorynychProtocol.MetaPosition] = position };
        return [message, chunk];
    }
}
