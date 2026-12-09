using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    internal const int MailboxBatchMaxMessages = 10;
    internal const int MailboxBatchMaxTextCharacters = 32000;

    // Returns a contiguous FIFO prefix. Special paths and already claimed entries are
    // boundaries, not candidates to skip over.
    // consentCheck identifies the exact consent needed for an entry, or null when
    // none is needed. A secondary entry may need no check or the head's same check.
    internal static IReadOnlyList<JsonObject> SelectMailboxBatch(IReadOnlyList<JsonObject> queue, Func<JsonObject, string?> consentCheck,
        Func<JsonObject, bool>? hasPeerRoute = null)
    {
        if (queue.Count == 0) return [];
        static bool Ordinary(JsonObject row) => !IsCoordinatorItem(row) &&
            (bool?)row["started"] != true && (bool?)row["delivered"] != true &&
            (bool?)row["expectReply"] != true && (bool?)row["delegation"] != true &&
            (bool?)row["spawnAssignment"] != true && row["previousAssignmentGeneration"] is null &&
            row["unreadBatch"] is null && row["machineOrigin"] is null && row["reminderFor"] is null;
        if (!Ordinary(queue[0])) return [queue[0]];
        var result = new List<JsonObject> { queue[0] };
        if (hasPeerRoute?.Invoke(queue[0]) == true) return result;
        var headConsent = consentCheck(queue[0]);
        var length = ((string?)queue[0]["text"])?.Length ?? 0;
        foreach (var row in queue.Skip(1))
        {
            if (!Ordinary(row) || result.Count == MailboxBatchMaxMessages) break;
            if (hasPeerRoute?.Invoke(row) == true) break;
            var consent = consentCheck(row);
            if (consent is not null && consent != headConsent) break;
            var nextLength = ((string?)row["text"])?.Length ?? 0;
            if (length + nextLength > MailboxBatchMaxTextCharacters) break;
            result.Add(row); length += nextLength;
        }
        return result;
    }

    // The head owns the optional peer turn. All members cross the handoff boundary together.
    internal bool TryStartMailboxBatch(IReadOnlyList<JsonObject> batch, PeerTurnIdentity? peerTurn = null)
    {
        if (batch.Count == 0) throw new ArgumentException("A mailbox batch needs a head", nameof(batch));
        lock (gate)
        {
            var copy = entries.DeepClone().AsArray();
            var rows = new List<JsonObject>();
            foreach (var expected in batch)
            {
                var row = copy.OfType<JsonObject>().FirstOrDefault(e => (string?)e["id"] == (string?)expected["id"] &&
                    (long?)e["sequence"] == (long?)expected["sequence"] && (string?)e["recipient"] == (string?)expected["recipient"]);
                if (row is null || !JsonNode.DeepEquals(row, expected) || (bool?)row["started"] == true || (bool?)row["delivered"] == true) return false;
                rows.Add(row);
            }
            if (peerTurn is not null && !InitializePeerTurn(rows[0], peerTurn)) return false;
            var id = (string)rows[0]["id"]!;
            foreach (var row in rows) { row["started"] = true; row["mailboxBatch"] = id; }
            Save(copy, next, completionClaimId: peerTurn is null ? null : "peer-turn:" + id);
            return true;
        }
    }

    internal IReadOnlyList<JsonObject> StartedMailboxBatch(string recipient, string id)
    {
        lock (gate) return entries.OfType<JsonObject>().Where(e => (string?)e["recipient"] == recipient &&
            (string?)e["mailboxBatch"] == id && (bool?)e["started"] == true && (bool?)e["delivered"] != true)
            .OrderBy(e => (long)e["sequence"]!).Select(e => e.DeepClone().AsObject()).ToArray();
    }

    internal void FinishMailboxBatch(IReadOnlyList<JsonObject> batch, string recipient, string? reason,
        IReadOnlySet<string>? notify = null, bool uncertain = true)
    {
        if (batch.Count == 0) return;
        lock (gate)
        {
            var copy = entries.DeepClone().AsArray();
            var waits = replyWaits.DeepClone().AsObject();
            var assigned = assignments.DeepClone().AsObject();
            foreach (var expected in batch)
            {
                var row = copy.OfType<JsonObject>().FirstOrDefault(e => (string?)e["id"] == (string?)expected["id"] &&
                    (long?)e["sequence"] == (long?)expected["sequence"] && (string?)e["recipient"] == recipient);
                if (row is null || (bool?)row["started"] != true || (bool?)row["delivered"] == true)
                    throw new InvalidOperationException("Mailbox batch changed during handoff");
                row["delivered"] = true;
                if (reason is not null) row["error"] = reason.Length > MaxTextLength - 1500 ? reason[..(MaxTextLength - 1500)] : reason;
                var disposition = reason is null ? "delivered" : uncertain ? "uncertain" : "failed";
                ApplyWaitDelivery(waits, row, disposition);
                if (assigned[(string)row["id"]!] is JsonObject assignment) assignment["delivery"] = disposition;
            }
            var sequence = next; var trimmed = trimmedThrough;
            if (reason is not null && notify is not null)
                foreach (var sender in notify)
                {
                    var key = (string)batch[0]["id"]! + "\n" + sender;
                    var notice = "failure-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                    if (copy.OfType<JsonObject>().Any(e => (string?)e["id"] == notice)) continue;
                    while (copy.Count >= capacity)
                    {
                        var evict = copy.OfType<JsonObject>().FirstOrDefault(PeerTurnEvictable) ?? throw new InvalidOperationException("Mailbox storage is full of pending messages and unresolved turns");
                        trimmed = Math.Max(trimmed, (long)evict["sequence"]!); copy.Remove(evict);
                    }
                    copy.Add((JsonNode)new JsonObject { ["id"] = notice, ["sequence"] = ++sequence, ["sender"] = "service", ["recipient"] = sender,
                        ["text"] = $"Delivery notice for a batch to {recipient}: {reason}\nThis is a service notice; no reply is required.", ["delivered"] = false });
                }
            Save(copy, sequence, trimmed, waits, assigned);
        }
    }
}
