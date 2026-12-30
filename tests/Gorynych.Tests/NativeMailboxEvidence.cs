using Gorynych.Service;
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
        var candidate = new NativeInputMatch(expected);
        bool complete = false;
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

            candidate.Append(update);
            if (candidate.Invalid) return false;
        }
        return candidate.Complete && (!replay || complete);
    }

    static string? Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
}
