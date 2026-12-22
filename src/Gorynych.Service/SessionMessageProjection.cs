using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Client-only view of service-delivered input; the journal remains unchanged.</summary>
internal static class SessionMessageProjection
{
    internal static IReadOnlyList<JsonObject> Project(JsonObject update, string sessionId, bool capable)
    {
        if (!capable || UpdateMetadata.Text(update["sessionUpdate"]) != "user_message_chunk" ||
            UpdateMetadata.Text(update["messageId"]) is not { Length: > 0 } id ||
            update["content"] is not JsonObject content || update["_meta"] is not JsonObject meta)
            return [update];
        if (!JournalEventDecoder.IsIncoming(meta, out var sender)) return [update];
        var message = new JsonObject { ["sessionUpdate"] = "session_message", ["messageId"] = id,
            ["recipientSessionId"] = sessionId, ["_meta"] = meta.DeepClone() };
        if (!string.IsNullOrEmpty(sender)) message["senderSessionId"] = sender;
        return [message, new JsonObject { ["sessionUpdate"] = "session_message_chunk", ["messageId"] = id,
            ["content"] = content.DeepClone() }];
    }
}
