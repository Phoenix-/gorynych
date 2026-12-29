using System.Text.Json.Nodes;

namespace Gorynych.Tests;

// Compare one snapshot of a known submission. This narrow predicate is
// deliberately stricter than a general ACP message renderer. An ambiguous
// edit leaves the claim pending, even if a later replacement looks right.
internal static class NativeMailboxEvidence
{
    internal static bool Matches(IEnumerable<(string Address, JsonObject Update)> rows, string root,
        string id, string expected, bool replay)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(id) || expected.Length == 0) return false;
        int offset = 0;
        bool started = false, complete = false;
        foreach (var (address, update) in rows)
        {
            if (address != root) continue;
            var kind = Text(update["sessionUpdate"]);
            if (kind == "replay_complete")
            {
                if (!replay || complete) return false;
                complete = true;
                continue;
            }
            if (complete || kind is not ("user_message" or "user_message_chunk") ||
                Text(update["messageId"]) != id) continue;

            if (kind == "user_message")
            {
                if (started) return false;
                started = true;
                if (update["content"] is null or JsonArray { Count: 0 }) continue;
                if (update["content"] is not JsonArray { Count: 1 } body || Block(body[0]) != expected)
                    return false;
                offset = expected.Length;
            }
            else
            {
                // A first chunk also creates the message. Compare in place
                // without buffering an arbitrary amount of incoming data.
                started = true;
                if (Block(update["content"]) is not { Length: > 0 } part ||
                    !expected.AsSpan(offset).StartsWith(part, StringComparison.Ordinal)) return false;
                offset += part.Length;
            }
        }
        // Keep checking after equality. A later chunk or replacement in
        // this snapshot can still invalidate the apparent match.
        return offset == expected.Length && (!replay || complete);
    }

    static string? Block(JsonNode? value) =>
        value is JsonObject block && Text(block["type"]) == "text" ? Text(block["text"]) : null;

    static string? Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
}
