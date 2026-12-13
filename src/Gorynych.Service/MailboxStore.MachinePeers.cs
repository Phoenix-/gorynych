using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    static void AdjustCount(Dictionary<string, int> counts, string key, int by)
    {
        var count = counts.GetValueOrDefault(key) + by;
        if (count == 0) counts.Remove(key); else counts[key] = count;
    }

    void AddReceiptIndex(string key, JsonNode? value)
    {
        if (value is not JsonObject row) return;
        if ((string?)row["machine"] is { } machine) AdjustCount(sqliteReceiptPeers, machine, 1);
        if ((string?)row["messageId"] is { } id) AdjustCount(sqliteReceiptMessageIds, id, 1);
        if ((bool?)row["holdNotice"] != true && DateTimeOffset.TryParse((string?)row["acceptedAt"], out var at)) sqliteReceiptExpiry.Add((at.UtcTicks, key));
    }

    void RemoveReceiptIndex(string key, JsonNode? value)
    {
        if (value is not JsonObject row) return;
        if ((string?)row["machine"] is { } machine) AdjustCount(sqliteReceiptPeers, machine, -1);
        if ((string?)row["messageId"] is { } id) AdjustCount(sqliteReceiptMessageIds, id, -1);
        if ((bool?)row["holdNotice"] != true && DateTimeOffset.TryParse((string?)row["acceptedAt"], out var at)) sqliteReceiptExpiry.Remove((at.UtcTicks, key));
    }

    void AddOutboundIndex(string key, JsonNode? value)
    {
        if (value is JsonObject row && DateTimeOffset.TryParse((string?)row["createdAt"], out var at)) sqliteOutboundExpiry.Add((at.UtcTicks, key));
    }

    void RemoveOutboundIndex(string key, JsonNode? value)
    {
        if (value is JsonObject row && DateTimeOffset.TryParse((string?)row["createdAt"], out var at)) sqliteOutboundExpiry.Remove((at.UtcTicks, key));
    }

    int machineReceiptCapacity = 10000;
    internal int MachineReceiptCapacityForTests { set { if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); lock (gate) machineReceiptCapacity = value; } }
    static string MachineHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string ReceiptKey(string peer, string key) => MachineHash(peer.ToUpperInvariant() + "\0" + key);
    internal bool IsMachineReplyRoute(string peer, string? originalId, string recipient, string source)
    {
        lock (gate) return originalId is not null && machineOutbounds[originalId] is JsonObject route &&
            string.Equals((string?)route["machine"], peer, StringComparison.OrdinalIgnoreCase) &&
            (string?)route["sender"] == recipient && (string?)route["target"] == source;
    }
    static string MachineFingerprint(string recipient, string text, JsonObject origin, string? inReplyTo = null, bool automatic = false, string? proposedId = null, bool holdNotice = false)
    {
        var parts = new JsonArray(recipient, text, (string?)origin["sessionId"], (string?)origin["agent"],
            (string?)origin["title"], (string?)origin["machine"]);
        if (inReplyTo is not null || automatic || proposedId is not null)
        { parts.Add((JsonNode?)JsonValue.Create(inReplyTo)); parts.Add((JsonNode?)JsonValue.Create(automatic)); parts.Add((JsonNode?)JsonValue.Create(proposedId)); }
        if ((bool?)origin["fullAccess"] == true) parts.Add((JsonNode?)JsonValue.Create(true));
        if (holdNotice) parts.Add((JsonNode?)JsonValue.Create("holdNotice"));
        return MachineHash(parts.ToJsonString());
    }

    internal string? FindMachineReceipt(string peer, string key, string recipient, string text, JsonObject origin, string? inReplyTo = null, bool automatic = false, string? proposedId = null, bool holdNotice = false)
    {
        lock (gate) return FindMachineReceiptLocked(peer, key, recipient, text, origin, inReplyTo, automatic, proposedId, holdNotice);
    }

    string? FindMachineReceiptLocked(string peer, string key, string recipient, string text, JsonObject origin, string? inReplyTo = null, bool automatic = false, string? proposedId = null, bool holdNotice = false)
    {
        if (publicationUncertain && !ReconcilePublicationLocked()) throw new InvalidOperationException("Mailbox publication is uncertain");
        if (machineReceipts[ReceiptKey(peer, key)] is not JsonObject receipt) return null;
        if ((bool?)receipt["holdNotice"] != true && DateTimeOffset.TryParse((string?)receipt["acceptedAt"], out var accepted) && clock.GetUtcNow() - accepted >= TimeSpan.FromHours(24)) return null;
        if ((string?)receipt["fingerprint"] != MachineFingerprint(recipient, text, origin, inReplyTo, automatic, proposedId, holdNotice) &&
            !(inReplyTo is null && !automatic && proposedId == key && (string?)receipt["fingerprint"] == MachineFingerprint(recipient, text, origin)))
            throw new InvalidOperationException("Idempotency key is already used for another message");
        return (string?)receipt["messageId"] ?? throw new InvalidDataException("Invalid machine receipt");
    }

    internal string AcceptMachine(string peer, string key, string recipient, string text, JsonObject origin, string? inReplyTo = null, bool automatic = false, string? proposedId = null, bool holdNotice = false)
    {
        if (key.Length is 0 or > 256 || recipient.Length is 0 or > 512 || string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            throw new ArgumentException("Invalid message, target or idempotency key");
        lock (gate)
        {
            if (FindMachineReceiptLocked(peer, key, recipient, text, origin, inReplyTo, automatic, proposedId, holdNotice) is { } retry) return retry;
            if (holdNotice && inReplyTo is null) throw new InvalidOperationException("Hold notice requires an original message");
            if (inReplyTo is not null && (machineOutbounds[inReplyTo] is not JsonObject route ||
                !string.Equals((string?)route["machine"], peer, StringComparison.OrdinalIgnoreCase) ||
                (string?)route["sender"] != recipient || (string?)route["target"] != (string?)origin["sessionId"]))
                throw new InvalidOperationException("No matching outbound message for this reply");
            var now = clock.GetUtcNow();
            var receipts = PrepareMap(machineReceipts);
            var expired = sqlite is null
                ? receipts.Where(pair => pair.Value is JsonObject row && (bool?)row["holdNotice"] != true && DateTimeOffset.TryParse((string?)row["acceptedAt"], out var at) && now - at >= TimeSpan.FromHours(24)).Select(pair => pair.Key).ToArray()
                : sqliteReceiptExpiry.TakeWhile(item => item.Ticks <= (now - TimeSpan.FromHours(24)).UtcTicks).Select(item => item.Key).ToArray();
            var peerCount = sqlite is null ? 0 : sqliteReceiptPeers.GetValueOrDefault(peer);
            foreach (var expiredKey in expired)
            {
                if (sqlite is not null && string.Equals((string?)machineReceipts[expiredKey]?["machine"], peer, StringComparison.OrdinalIgnoreCase)) peerCount--;
                receipts.Remove(expiredKey);
            }
            if ((sqlite is null ? receipts.Count(p => string.Equals((string?)p.Value?["machine"], peer, StringComparison.OrdinalIgnoreCase)) : peerCount) >= machineReceiptCapacity)
                throw new InvalidOperationException("Machine peer deduplication store is full");
            var replacement = PrepareEntryChanges();
            var trimmed = trimmedThrough;
            while (replacement.Count >= capacity)
            {
                var evict = FindEvictable(replacement);
                if (evict is null) throw new InvalidOperationException("Mailbox storage is full of pending messages");
                trimmed = Math.Max(trimmed, (long)evict["sequence"]!); replacement.Remove(evict);
            }
            var messageId = proposedId ?? Guid.NewGuid().ToString("N");
            var retainedReceiptCount = sqlite is null ? 0 : sqliteReceiptMessageIds.GetValueOrDefault(messageId) -
                expired.Count(expiredKey => (string?)machineReceipts[expiredKey]?["messageId"] == messageId);
            if (messageId.Length > 256 || (sqlite is null ? entries.OfType<JsonObject>().Any(e => (string?)e["id"] == messageId) : sqlitePositions.ContainsKey(messageId)) ||
                (sqlite is null ? receipts.Any(p => (string?)p.Value?["messageId"] == messageId) : retainedReceiptCount > 0))
                throw new InvalidOperationException("Message ID is already used for another message");
            var sender = holdNotice ? "service" : "machine:" + MachineHash(peer.ToUpperInvariant() + "\0" + (string?)origin["sessionId"]);
            replacement.Add((JsonNode)new JsonObject { ["id"] = messageId, ["sequence"] = next + 1, ["sender"] = sender,
                ["recipient"] = recipient, ["text"] = text, ["replyTo"] = inReplyTo, ["peerAutoReply"] = automatic, ["delivered"] = false,
                ["approvedFullAccess"] = false, ["machineOrigin"] = holdNotice ? null : origin.DeepClone(), ["delivery"] = "queue" });
            receipts[ReceiptKey(peer, key)] = new JsonObject { ["machine"] = peer, ["fingerprint"] = MachineFingerprint(recipient, text, origin, inReplyTo, automatic, proposedId, holdNotice),
                ["messageId"] = messageId, ["acceptedAt"] = now.ToString("O"), ["holdNotice"] = holdNotice ? true : null };
            Save(replacement, next + 1, trimmed, recoveryWriteId: "machine-accept:" + messageId, newMachineReceipts: receipts);
            return messageId;
        }
    }

    internal JsonObject ReserveMachineOutbound(string id, string machine, string sender, string target, string text, JsonObject origin, string? replyTo = null)
    {
        lock (gate)
        {
            var fingerprint = MachineFingerprint(target, text, origin, replyTo);
            if (machineOutbounds[id] is JsonObject existing)
            {
                if ((string?)existing["fingerprint"] != fingerprint || (string?)existing["sender"] != sender ||
                    !string.Equals((string?)existing["machine"], machine, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Message ID is already used for another message");
                return existing.DeepClone().AsObject();
            }
            var routes = PrepareMap(machineOutbounds);
            var now = clock.GetUtcNow();
            var expired = sqlite is null
                ? routes.Where(pair => pair.Value is JsonObject row && DateTimeOffset.TryParse((string?)row["createdAt"], out var at) && now - at >= TimeSpan.FromHours(24)).Select(pair => pair.Key).ToArray()
                : sqliteOutboundExpiry.TakeWhile(item => item.Ticks <= (now - TimeSpan.FromHours(24)).UtcTicks).Select(item => item.Key).ToArray();
            foreach (var key in expired) routes.Remove(key);
            if (routes.Count >= 10000) throw new InvalidOperationException("Machine return-route storage is full");
            var route = new JsonObject { ["machine"] = machine, ["sender"] = sender, ["target"] = target,
                ["origin"] = origin.DeepClone(), ["fingerprint"] = fingerprint, ["createdAt"] = now.ToString("O") };
            routes[id] = route;
            Save(PrepareEntryChanges(), next, recoveryWriteId: "machine-route:" + id, newMachineOutbounds: routes);
            return route.DeepClone().AsObject();
        }
    }

    internal void RecordMachineReplyAcceptance(string originalId, string sender, string acceptedId)
    {
        lock (gate)
        {
            var original = sqlite is null ? entries.OfType<JsonObject>().FirstOrDefault(e => (string?)e["id"] == originalId && (string?)e["recipient"] == sender)
                : SqliteEntry(originalId, sender);
            if (original?["machineOrigin"] is null || original["peerTurn"] is not JsonObject peer || (string?)peer["state"] != "started") return;
            var copy = PrepareEntryChanges();
            var target = copy.Edit(copy.Find(originalId) ?? throw new InvalidOperationException("Unknown original message"));
            var state = target["peerTurn"]!.AsObject();
            var receipts = state["acceptanceReceipts"] as JsonArray;
            if (receipts is null) state["acceptanceReceipts"] = receipts = new JsonArray();
            if (receipts.OfType<JsonObject>().Any(r => (string?)r["id"] == acceptedId)) return;
            if (receipts.Count >= 16) state["acceptanceOverflow"] = true;
            else receipts.Add((JsonNode)new JsonObject { ["id"] = acceptedId, ["sequence"] = next + 1 });
            Save(copy, next + 1, recoveryWriteId: "machine-reply:" + acceptedId);
        }
    }

    internal void AssociateMachineOutbound(string requestedId, string acceptedId)
    {
        if (requestedId == acceptedId) return;
        lock (gate)
        {
            if (machineOutbounds[requestedId] is not JsonObject route) throw new InvalidOperationException("Missing outbound route");
            if (machineOutbounds[acceptedId] is JsonObject existing)
            {
                if (!JsonNode.DeepEquals(existing, route)) throw new InvalidOperationException("Accepted message ID collides with an outbound route");
                return;
            }
            if (machineOutbounds.Count >= 10000) throw new InvalidOperationException("Machine return-route storage is full");
            var copy = PrepareMap(machineOutbounds); copy[acceptedId] = route.DeepClone();
            Save(PrepareEntryChanges(), next, recoveryWriteId: "machine-alias:" + acceptedId, newMachineOutbounds: copy);
        }
    }
}
