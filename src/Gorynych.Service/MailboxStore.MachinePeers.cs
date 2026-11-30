using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    int machineReceiptCapacity = 10000;
    internal int MachineReceiptCapacityForTests { set { if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); lock (gate) machineReceiptCapacity = value; } }
    static string MachineHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string ReceiptKey(string peer, string key) => MachineHash(peer.ToUpperInvariant() + "\0" + key);
    static string MachineFingerprint(string recipient, string text, JsonObject origin) =>
        MachineHash(new JsonArray(recipient, text, (string?)origin["sessionId"], (string?)origin["agent"],
            (string?)origin["title"], (string?)origin["machine"]).ToJsonString());

    internal string? FindMachineReceipt(string peer, string key, string recipient, string text, JsonObject origin)
    {
        lock (gate) return FindMachineReceiptLocked(peer, key, recipient, text, origin);
    }

    string? FindMachineReceiptLocked(string peer, string key, string recipient, string text, JsonObject origin)
    {
        if (publicationUncertain && !ReconcileCompletionPublicationLocked()) throw new InvalidOperationException("Mailbox publication is uncertain");
        if (machineReceipts[ReceiptKey(peer, key)] is not JsonObject receipt) return null;
        if (DateTimeOffset.TryParse((string?)receipt["acceptedAt"], out var accepted) && clock.GetUtcNow() - accepted >= TimeSpan.FromHours(24)) return null;
        if ((string?)receipt["fingerprint"] != MachineFingerprint(recipient, text, origin))
            throw new InvalidOperationException("Idempotency key is already used for another message");
        return (string?)receipt["messageId"] ?? throw new InvalidDataException("Invalid machine receipt");
    }

    internal string AcceptMachine(string peer, string key, string recipient, string text, JsonObject origin)
    {
        if (key.Length is 0 or > 256 || recipient.Length is 0 or > 512 || string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            throw new ArgumentException("Invalid message, target or idempotency key");
        lock (gate)
        {
            if (FindMachineReceiptLocked(peer, key, recipient, text, origin) is { } retry) return retry;
            var now = clock.GetUtcNow();
            var receipts = machineReceipts.DeepClone().AsObject();
            foreach (var pair in receipts.ToArray())
                if (pair.Value is JsonObject row && DateTimeOffset.TryParse((string?)row["acceptedAt"], out var at) && now - at >= TimeSpan.FromHours(24))
                    receipts.Remove(pair.Key);
            if (receipts.Count(p => string.Equals((string?)p.Value?["machine"], peer, StringComparison.OrdinalIgnoreCase)) >= machineReceiptCapacity)
                throw new InvalidOperationException("Machine peer deduplication store is full");
            var replacement = entries.DeepClone().AsArray();
            var trimmed = trimmedThrough;
            while (replacement.Count >= capacity)
            {
                var evict = replacement.OfType<JsonObject>().FirstOrDefault(PeerTurnEvictable);
                if (evict is null) throw new InvalidOperationException("Mailbox storage is full of pending messages");
                trimmed = Math.Max(trimmed, (long)evict["sequence"]!); replacement.Remove(evict);
            }
            var messageId = Guid.NewGuid().ToString("N");
            var sender = "machine:" + MachineHash(peer.ToUpperInvariant() + "\0" + (string?)origin["sessionId"]);
            replacement.Add((JsonNode)new JsonObject { ["id"] = messageId, ["sequence"] = next + 1, ["sender"] = sender,
                ["recipient"] = recipient, ["text"] = text, ["replyTo"] = null, ["delivered"] = false,
                ["approvedFullAccess"] = false, ["machineOrigin"] = origin.DeepClone() });
            receipts[ReceiptKey(peer, key)] = new JsonObject { ["machine"] = peer, ["fingerprint"] = MachineFingerprint(recipient, text, origin),
                ["messageId"] = messageId, ["acceptedAt"] = now.ToString("O") };
            Save(replacement, next + 1, trimmed, completionClaimId: "machine-accept:" + messageId, newMachineReceipts: receipts);
            return messageId;
        }
    }
}
