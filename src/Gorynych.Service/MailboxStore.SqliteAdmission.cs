using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    internal void PruneSqliteHistory()
    {
        lock (gate)
        {
            if (sqlite is null) return;
            sqlite.EnsureCertain();
            var changes = new MailboxEntryChanges(entries, sqlitePositions.Count); var trimmed = trimmedThrough;
            ApplySqliteRetention(changes, ref trimmed);
            if (changes.Removed.Count != 0) SaveSqliteChanges(changes, next, trimmed);
        }
    }

    JsonObject? SqliteEntry(string id, string recipient)
    {
        sqlite?.EnsureCertain();
        return sqlitePositions.TryGetValue(id, out var index) && entries[index] is JsonObject row && (string?)row["recipient"] == recipient ? row : null;
    }

    bool TryMarkStartedSqlite(string id, string recipient, long? expectedSequence, PeerTurnIdentity? peerTurn, bool onlyUnstarted)
    {
        if (assignments[id] is JsonObject assignment && (string?)assignment["status"] == "cancelled" &&
            (string?)assignment["delivery"] == "suppressed") return false;
        var existing = SqliteEntry(id, recipient);
        if (expectedSequence is not null && (long?)existing?["sequence"] != expectedSequence) return false;
        if (existing is null) throw new InvalidOperationException("Unknown message for recipient");
        if ((bool?)existing["delivered"] == true) return false;
        if ((bool?)existing["started"] == true) return !onlyUnstarted && (peerTurn is null || PeerTurnMatches(existing, peerTurn));
        var changes = new MailboxEntryChanges(entries, sqlitePositions.Count); var item = changes.Edit(existing);
        if (peerTurn is not null && !InitializePeerTurn(item, peerTurn)) return false;
        item["started"] = true;
        SaveSqliteChanges(changes, next, trimmedThrough, WithAssignmentDelivery(id, "started"));
        return true;
    }

    void SetFlagSqlite(string id, string recipient, string flag)
    {
        var existing = SqliteEntry(id, recipient) ?? throw new InvalidOperationException("Unknown message for recipient");
        if ((bool?)existing[flag] == true) return;
        var changes = new MailboxEntryChanges(entries, sqlitePositions.Count); changes.Edit(existing)[flag] = true;
        SaveSqliteChanges(changes, next, trimmedThrough, WithAssignmentDelivery(id, flag == "started" ? "started" : "delivered"));
    }

    bool MarkFailedSqlite(string id, string recipient, string reason, string? notify, bool uncertain, long? expectedSequence, bool cancelled)
    {
        var existing = SqliteEntry(id, recipient);
        if (expectedSequence is not null && (long?)existing?["sequence"] != expectedSequence) return false;
        if (existing is null) throw new InvalidOperationException("Unknown message for recipient");
        if ((string?)assignments[id]?["delivery"] == "suppressed") return false;
        var changes = new MailboxEntryChanges(entries, sqlitePositions.Count); var item = changes.Edit(existing);
        item["error"] = reason; if (cancelled) item["cancelled"] = true; item["delivered"] = true;
        var sequence = next; var trimmed = trimmedThrough;
        if (notify is not null)
        {
            var notice = "failure-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
            if (!sqlitePositions.ContainsKey(notice))
            {
                while (changes.Count >= capacity)
                {
                    var evict = FirstSqliteEvictable(changes) ?? throw new InvalidOperationException("Mailbox storage is full of pending messages and unresolved turns");
                    trimmed = Math.Max(trimmed, (long)evict["sequence"]!); changes.Remove(evict);
                }
                changes.Add(new JsonObject { ["id"] = notice, ["sequence"] = ++sequence, ["sender"] = "service", ["recipient"] = notify,
                    ["text"] = $"Delivery notice for message_id {id} to {recipient}: {reason}\nThis is a service notice; no reply is required.", ["delivered"] = false });
            }
        }
        var disposition = uncertain && (bool?)item["started"] == true ? "uncertain" : "failed";
        SaveSqliteChanges(changes, sequence, trimmed, WithAssignmentDelivery(id, disposition));
        return true;
    }

    // Called with gate held. The batch keeps the live rows unchanged until SQLite commits.
    JsonObject AcceptSqlite(string requestId, string sender, string recipient, string text, string? replyTo,
        bool approvedFullAccess, bool delegation, bool coordinatorLifecycle, JsonObject? spawnAssignment,
        bool parentMessage, string delivery, bool forcedQueue, JsonObject? assignmentOutcomeNotice, string? queueReason)
    {
        if (FindRetry(requestId, sender, recipient, text, replyTo, delegation) is { } retry) return retry;
        if (replyTo is not null)
        {
            var original = AddressOf(replyTo);
            if (original?.Recipient != sender || original?.Sender != recipient)
                throw new InvalidOperationException("Reply does not belong to this recipient");
        }
        var changes = new MailboxEntryChanges(entries, sqlitePositions.Count); var trimmed = trimmedThrough;
        while (changes.Count >= capacity)
        {
            var evict = FirstSqliteEvictable(changes) ?? throw new InvalidOperationException("Mailbox storage is full of pending messages");
            trimmed = Math.Max(trimmed, (long)evict["sequence"]!); changes.Remove(evict);
        }
        var item = new JsonObject { ["id"] = requestId, ["sequence"] = next + 1, ["sender"] = sender,
            ["recipient"] = recipient, ["text"] = text, ["replyTo"] = replyTo, ["delivered"] = false,
            ["approvedFullAccess"] = approvedFullAccess, ["delivery"] = delivery };
        if (delegation)
        {
            item["delegation"] = true;
            item["assignmentId"] = spawnAssignment?["assignmentId"]?.DeepClone() ?? JsonValue.Create(requestId);
            item["assignmentGeneration"] = spawnAssignment?["generation"]?.DeepClone() ?? JsonValue.Create(Guid.NewGuid().ToString("N"));
            if (spawnAssignment is not null)
            {
                item["spawnAssignment"] = true;
                if (spawnAssignment["previousGeneration"] is not null) item["previousAssignmentGeneration"] = spawnAssignment["previousGeneration"]!.DeepClone();
            }
        }
        if (parentMessage) item["parentMessage"] = true;
        if (queueReason is not null) item["queueReason"] = queueReason;
        if (assignmentOutcomeNotice is not null) item["assignmentOutcomeNotice"] = assignmentOutcomeNotice.DeepClone();
        if (forcedQueue) item["forcedQueue"] = true;
        changes.Add(item);
        if (replyTo is not null && !changes.Removed.Contains(replyTo) && sqlitePositions.TryGetValue(replyTo, out var index) && entries[index] is JsonObject source &&
            (string?)source["sender"] == recipient && (string?)source["recipient"] == sender && (long?)source["sequence"] < next + 1 &&
            (string?)source["peerTurn"]?["state"] == "started")
        {
            var peer = changes.Edit(source)["peerTurn"]!.AsObject();
            var receipts = peer["acceptanceReceipts"] as JsonArray;
            if (receipts is null) peer["acceptanceReceipts"] = receipts = new JsonArray();
            if (receipts.Count >= PeerAcceptanceReceiptLimit) peer["acceptanceOverflow"] = true;
            else receipts.Add((JsonNode)new JsonObject { ["id"] = requestId, ["sequence"] = next + 1 });
        }
        var assigned = delegation && spawnAssignment is null ? AdmitAssignment(requestId, sender, recipient, text, (string)item["assignmentGeneration"]!, coordinatorLifecycle) : null;
        SaveSqliteChanges(changes, next + 1, trimmed, assigned);
        return item.DeepClone().AsObject();
    }

    void SaveSqliteChanges(MailboxEntryChanges changes, long sequence, long trimmed, JsonObject? assigned = null,
        string? newPeerMailboxIncarnation = null, JsonObject? newMachineReceipts = null,
        JsonObject? newMachineOutbounds = null, JsonObject? newHoldNoticeLedger = null)
    {
        ApplySqliteRetention(changes, ref trimmed);
        var beforeRows = new JsonArray(); var afterRows = new JsonArray();
        foreach (var id in changes.Removed.Concat(changes.Changed.Keys))
            beforeRows.Add(entries[sqlitePositions[id]]!.DeepClone());
        foreach (var row in changes.Changed.Values.Concat(changes.Added)) afterRows.Add(row.DeepClone());
        // Unchanged maps are omitted from this delta; the backend leaves their rows untouched.
        var empty = new JsonObject();
        var before = SqliteSnapshot(beforeRows, next, trimmedThrough, assigned is null ? empty : assignments,
            newMachineReceipts is null ? empty : machineReceipts, newMachineOutbounds is null ? empty : machineOutbounds,
            newHoldNoticeLedger is null ? empty : holdNoticeLedger, peerMailboxIncarnation);
        var peer = newPeerMailboxIncarnation ?? peerMailboxIncarnation;
        var after = SqliteSnapshot(afterRows, sequence, trimmed, assigned ?? empty, newMachineReceipts ?? empty,
            newMachineOutbounds ?? empty, newHoldNoticeLedger ?? empty, peer);
        sqlite!.Save(before, after);
        foreach (var id in changes.Removed.Concat(changes.Changed.Keys))
            if (entries[sqlitePositions[id]] is JsonObject old && PeerTurnEvictable(old) && sqliteAccounting[id].Terminal is { } terminal)
                sqliteTerminalAge.Remove((terminal.UtcTicks, (long)old["sequence"]!, id));
        foreach (var id in changes.Removed.Concat(changes.Changed.Keys))
            sqliteLogicalBytes -= sqliteAccounting[id].Bytes;
        foreach (var id in changes.Removed) sqliteAccounting.Remove(id);
        foreach (var row in changes.Changed.Values.Concat(changes.Added))
        {
            var id = (string)row["id"]!;
            var size = System.Text.Encoding.UTF8.GetByteCount(row.ToJsonString());
            var oldTerminal = sqliteAccounting.TryGetValue(id, out var previous) ? previous.Terminal : null;
            var terminal = (bool?)row["delivered"] == true ? oldTerminal ?? clock.GetUtcNow() : (DateTimeOffset?)null;
            sqliteAccounting[id] = (size, terminal); sqliteLogicalBytes += size;
        }
        foreach (var id in changes.Removed.Concat(changes.Changed.Keys))
            if (entries[sqlitePositions[id]] is JsonObject old && PeerTurnEvictable(old)) sqliteEvictable.Remove((long)old["sequence"]!);
        foreach (var id in changes.Removed) { entries[sqlitePositions[id]] = null; sqlitePositions.Remove(id); }
        foreach (var (id, row) in changes.Changed) entries[sqlitePositions[id]] = row;
        foreach (var row in changes.Added) { sqlitePositions.Add((string)row["id"]!, entries.Count); entries.Add((JsonNode)row); }
        foreach (var row in changes.Changed.Values.Concat(changes.Added))
            if (PeerTurnEvictable(row))
            {
                var id = (string)row["id"]!; var rowSequence = (long)row["sequence"]!;
                sqliteEvictable.Add(rowSequence, id);
                if (sqliteAccounting[id].Terminal is { } terminal) sqliteTerminalAge.Add((terminal.UtcTicks, rowSequence, id));
            }
        if (assigned is not null) assignments = assigned;
        if (newMachineReceipts is not null) machineReceipts = newMachineReceipts;
        if (newMachineOutbounds is not null) machineOutbounds = newMachineOutbounds;
        if (newHoldNoticeLedger is not null) holdNoticeLedger = newHoldNoticeLedger;
        peerMailboxIncarnation = peer;
        next = sequence; trimmedThrough = trimmed;
        // Bound tombstones without cloning entries; the occasional scan is amortized over evictions.
        if (entries.Count > sqlitePositions.Count * 2 + 1024)
        {
            var compact = new JsonArray(); sqlitePositions.Clear();
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is not JsonObject row) continue;
                entries[i] = null;
                sqlitePositions.Add((string)row["id"]!, compact.Count); compact.Add((JsonNode)row);
            }
            entries = compact;
        }
    }

    void ApplySqliteRetention(MailboxEntryChanges changes, ref long trimmed)
    {
        var cutoff = (clock.GetUtcNow() - TimeSpan.FromDays(90)).UtcTicks;
        foreach (var (ticks, _, id) in sqliteTerminalAge)
        {
            if (ticks > cutoff) break;
            if (changes.Removed.Contains(id)) continue;
            var row = changes.Changed.TryGetValue(id, out var updated) ? updated : entries[sqlitePositions[id]]!.AsObject();
            if (!PeerTurnEvictable(row)) continue;
            trimmed = Math.Max(trimmed, (long)row["sequence"]!); changes.Remove(row);
        }
        if (changes.Added.Count == 0) return;
        long bytes = sqliteLogicalBytes;
        foreach (var id in changes.Removed.Concat(changes.Changed.Keys)) bytes -= sqliteAccounting[id].Bytes;
        foreach (var row in changes.Changed.Values.Concat(changes.Added)) bytes += System.Text.Encoding.UTF8.GetByteCount(row.ToJsonString());
        while (changes.Count > capacity || bytes > sqliteByteCapacity)
        {
            var evict = FirstSqliteEvictable(changes) ?? throw new InvalidOperationException("Mailbox storage is full of pending messages and unresolved turns");
            var id = (string)evict["id"]!;
            bytes -= changes.Changed.ContainsKey(id) || changes.Added.Contains(evict)
                ? System.Text.Encoding.UTF8.GetByteCount(evict.ToJsonString()) : sqliteAccounting[id].Bytes;
            trimmed = Math.Max(trimmed, (long)evict["sequence"]!); changes.Remove(evict);
        }
    }

    JsonObject? FirstSqliteEvictable(MailboxEntryChanges changes)
    {
        JsonObject? earliest = null;
        foreach (var (sequence, id) in sqliteEvictable)
        {
            if (changes.Removed.Contains(id)) continue;
            var row = changes.Changed.TryGetValue(id, out var updated) ? updated : entries[sqlitePositions[id]]!.AsObject();
            if (PeerTurnEvictable(row)) { earliest = row; break; }
        }
        foreach (var row in changes.Changed.Values.Concat(changes.Added))
            if (PeerTurnEvictable(row) && (earliest is null || (long)row["sequence"]! < (long)earliest["sequence"]!)) earliest = row;
        return earliest;
    }
}
