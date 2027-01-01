using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Compare one candidate ID, in order, without retaining ACP frames. A
// replacement, unsupported edit or surplus text permanently rejects it.
internal sealed class NativeInputMatch(string expected)
{
    bool started;
    int offset;
    internal bool Complete => offset == expected.Length && offset > 0;
    internal bool Invalid => offset < 0;

    internal void Append(JsonObject update)
    {
        if (Invalid) return;
        var kind = UpdateMetadata.Text(update["sessionUpdate"]);
        if (kind == "user_message" && !started)
        {
            started = true;
            if (update["content"] is null or JsonArray { Count: 0 }) return;
            if (update["content"] is JsonArray { Count: 1 } body && Block(body[0]) == expected)
            {
                offset = expected.Length;
                return;
            }
        }
        else if (kind == "user_message_chunk" && Block(update["content"]) is { Length: > 0 } part &&
            expected.AsSpan(offset).StartsWith(part, StringComparison.Ordinal))
        {
            // Some live senders start with a chunk and omit the header.
            started = true;
            offset += part.Length;
            return;
        }
        offset = -1;
    }

    static string? Block(JsonNode? value) =>
        value is JsonObject block && UpdateMetadata.Text(block["type"]) == "text"
            ? UpdateMetadata.Text(block["text"]) : null;
}
