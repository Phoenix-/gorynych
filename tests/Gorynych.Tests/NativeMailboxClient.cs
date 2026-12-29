using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

// One isolated, authorized route. The writer is supplied only for a
// writable opening. Readers can reconcile but cannot take a fresh claim.
internal sealed class NativeMailboxClient(MailboxStore store, string agent, string recipient,
    Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? send = null)
{
    internal async Task<MailboxStore.AcpClaim?> SubmitHeadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (send is null || store.Read(recipient, 0, 1, pendingOnly: true).FirstOrDefault() is not { } entry)
            return null;
        var claim = store.ClaimAcpHeadForTests(recipient, agent, (long)entry["sequence"]!);
        if (claim is null) return null;
        var request = new JsonObject
        {
            ["sessionId"] = recipient, ["idempotencyKey"] = claim.Key,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = MailboxLetter.Format(entry) }),
        };

        // One explicit attempt. On interruption the persisted claim stays
        // visible, including when a reply or its local commit was lost.
        var answer = await send("session/prompt", request, ct);
        if (answer is not JsonObject reply || reply["messageId"] is not JsonValue id ||
            !id.TryGetValue<string>(out var value) || !store.RecordAcpReplyForTests(claim, value))
            throw new InvalidDataException("No confirmed ACP user message ID for this attempt.");
        return claim;
    }

    // Only the simple complete user_message supported by this fixture.
    // The response can arrive on either side of the update. A cold check
    // uses only the requested replay, never a later live suffix.
    internal bool Confirm(string letter, IEnumerable<(string Address, JsonObject Update)> rows, bool replay)
    {
        if (store.Find(letter) is not { } entry || MailboxStore.AcpClaimOf(entry) is not { } claim ||
            claim.Recipient != recipient || claim.Agent != agent ||
            (string?)entry["acpSubmission"]!["messageId"] is not { Length: > 0 } id)
            return false;
        static string? Text(JsonNode? value) =>
            value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

        var seen = false;
        var complete = false;
        foreach (var (address, update) in rows)
        {
            if (address != recipient) continue;
            var kind = Text(update["sessionUpdate"]);
            if (kind == "replay_complete")
            {
                if (!replay || complete) return false;
                complete = true;
                continue;
            }
            if (replay && complete || kind is not ("user_message" or "user_message_chunk") ||
                Text(update["messageId"]) != id) continue;
            if (seen || kind != "user_message" || update["content"] is not JsonArray { Count: 1 } content ||
                content[0] is not JsonObject block || Text(block["type"]) != "text" ||
                Text(block["text"]) != MailboxLetter.Format(entry))
                return false;
            seen = true;
        }
        return seen && (!replay || complete) && store.ConfirmAcpInsertionForTests(claim, id);
    }
}
