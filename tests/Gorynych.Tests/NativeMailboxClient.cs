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

    // The response can arrive on either side of the update. A cold check
    // uses only the requested replay, never a later live suffix.
    internal bool Confirm(string letter, IEnumerable<(string Address, JsonObject Update)> rows, bool replay)
    {
        if (store.Find(letter) is not { } entry || MailboxStore.AcpClaimOf(entry) is not { } claim ||
            claim.Recipient != recipient || claim.Agent != agent ||
            (string?)entry["acpSubmission"]!["messageId"] is not { Length: > 0 } id)
            return false;
        return NativeMailboxEvidence.Matches(rows, recipient, id, MailboxLetter.Format(entry), replay) &&
            store.ConfirmAcpInsertionForTests(claim, id);
    }
}
