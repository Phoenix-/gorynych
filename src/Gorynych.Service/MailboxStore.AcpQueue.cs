using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Private coordination experiment. Only the separate ACP client in the
// tests creates these claims. The normal worker and Session Runtime never do.
internal sealed partial class MailboxStore
{
    internal sealed record AcpClaim(string Id, long Sequence, string Recipient, string Agent, string Key);

    internal static AcpClaim? AcpClaimOf(JsonObject row) =>
        row["acpSubmission"] is JsonObject submission && (bool?)row["started"] == true &&
        (string?)submission["agent"] is { Length: > 0 } agent && (string?)submission["key"] is { Length: > 0 } key
            ? new((string)row["id"]!, (long)row["sequence"]!, (string)row["recipient"]!, agent, key) : null;

    // One authorized local recipient, one queue head. Leave every other
    // policy (holds, delegation, notices, steering and remote mail) alone.
    internal AcpClaim? ClaimAcpHeadForTests(string recipient, string agent, long sequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        lock (gate)
        {
            var head = PendingSqliteRows(recipient).FirstOrDefault();
            if (head is null || (long?)head["sequence"] != sequence || (string?)head["delivery"] != "queue" ||
                (bool?)head["started"] == true || head["queueReason"] is not null ||
                head["acpSubmission"] is not null || head["machineOrigin"] is not null ||
                head["assignmentOutcomeNotice"] is not null || head["assignmentId"] is not null ||
                (bool?)head["parentMessage"] == true || (bool?)head["approvedFullAccess"] == true ||
                (bool?)head["forcedQueue"] == true || IsCoordinatorNotice(head) ||
                (string?)head["sender"] is not { Length: > 0 } sender || sender == "service" ||
                sender.StartsWith("outside:", StringComparison.Ordinal))
                return null;

            var claim = new AcpClaim((string)head["id"]!, sequence, recipient, agent, Guid.NewGuid().ToString());
            return TryMarkStartedSqlite(claim.Id, recipient, sequence, null, true, null, null, 0, null,
                new JsonObject { ["agent"] = agent, ["key"] = claim.Key }) ? claim : null;
        }
    }

    // Called only after the previous writer has stopped. A missing reply
    // cannot justify a resend, even when the question appears in replay.
    internal bool InterruptAcpClaimForTests(AcpClaim claim)
    {
        lock (gate)
        {
            var row = SqliteEntry(claim.Id, claim.Recipient);
            if (row is null || AcpClaimOf(row) != claim || row["acpSubmission"]!["messageId"] is not null)
                return false;
            return MarkFailedSqlite(claim.Id, claim.Recipient, "ACP insertion is uncertain after interruption.",
                (string)row["sender"]!, true, claim.Sequence, false);
        }
    }

    // A reply binds one user ID. Complete only after observing that ID in
    // the addressed transcript. A lost write acknowledgement may be retried
    // against exactly the same claim without calling the agent again.
    internal bool RecordAcpReplyForTests(AcpClaim claim, string messageId) =>
        UpdateAcpClaim(claim, messageId, observed: false);

    internal bool ConfirmAcpInsertionForTests(AcpClaim claim, string messageId) =>
        UpdateAcpClaim(claim, messageId, observed: true);

    bool UpdateAcpClaim(AcpClaim claim, string messageId, bool observed)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return false;
        lock (gate)
        {
            var row = SqliteEntry(claim.Id, claim.Recipient);
            if (row is null || AcpClaimOf(row) != claim || row["error"] is not null) return false;
            var recorded = (string?)row["acpSubmission"]!["messageId"];
            if (observed && recorded is null || recorded is not null && recorded != messageId) return false;
            if (!IsPending(row)) return recorded == messageId;
            if (!observed && recorded is not null) return true;
            // Each plain letter gets its own submission. Refuse an ID
            // already bound to another retained letter on this address.
            if (!observed && entries.OfType<JsonObject>().Any(other =>
                    (string?)other["recipient"] == claim.Recipient &&
                    (string?)other["acpSubmission"]?["agent"] == claim.Agent &&
                    (string?)other["acpSubmission"]?["messageId"] == messageId)) return false;
            var changes = PrepareEntryChanges();
            var copy = changes.Edit(row);
            if (observed) copy["delivered"] = true;
            else copy["acpSubmission"]!["messageId"] = messageId;
            SaveSqliteChanges(changes, next, trimmedThrough);
            return true;
        }
    }
}
