using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace Gorynych.Service;

/// <summary>
/// Durable mailbox state. Pending entries are never evicted to make room for new ones.
/// Callers must authenticate addresses before using them here.
/// </summary>
internal sealed partial class MailboxStore
{
    internal const int MaxTextLength = 32000;
    readonly SqliteMailboxBackend sqlite;
    internal SqliteMailboxBackend SqliteForTests => sqlite;
    readonly Dictionary<string, int> sqlitePositions = new(StringComparer.Ordinal);
    readonly Dictionary<long, string> sqliteSequences = new();
    readonly Dictionary<string, SortedDictionary<long, string>> sqlitePending = new(StringComparer.Ordinal);
    readonly Dictionary<(string Recipient, string Batch), SortedDictionary<long, string>> sqliteBatches = new();
    readonly Dictionary<(string Recipient, string Batch), SortedDictionary<long, string>> sqliteUnreadBatches = new();
    readonly SortedDictionary<long, string> sqliteReadChecks = new();
    readonly Dictionary<string, SortedDictionary<long, JsonObject>> sqliteCoordinatorPending = new(StringComparer.Ordinal);
    static readonly IComparer<(long Ticks, string Key)> ExpiryOrder = Comparer<(long Ticks, string Key)>.Create((a, b) =>
        a.Ticks != b.Ticks ? a.Ticks.CompareTo(b.Ticks) : StringComparer.Ordinal.Compare(a.Key, b.Key));
    readonly SortedSet<(long Ticks, string Key)> sqliteReceiptExpiry = new(ExpiryOrder), sqliteOutboundExpiry = new(ExpiryOrder);
    readonly SortedSet<(long Ticks, string Key)> sqliteAssignmentEligible = new(ExpiryOrder);
    readonly Dictionary<string, int> sqliteReceiptPeers = new(StringComparer.OrdinalIgnoreCase), sqliteReceiptMessageIds = new(StringComparer.Ordinal);
    readonly SortedDictionary<long, string> sqliteEvictable = new();
    readonly SortedSet<(long Ticks, long Sequence, string Id)> sqliteTerminalAge = new();
    Dictionary<string, (long Bytes, DateTimeOffset? Terminal)> sqliteAccounting = new(StringComparer.Ordinal);
    long sqliteLogicalBytes;
    long sqliteByteCapacity = 32L * 1024 * 1024;
    internal long SqliteByteCapacityForTests { set { if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); sqliteByteCapacity = value; } }
    int sqliteTombstoneSlack = 1024;
    internal int SqliteTombstoneSlackForTests { set { if (value < 0) throw new ArgumentOutOfRangeException(nameof(value)); sqliteTombstoneSlack = value; } }
    int capacity;
    internal int CapacityForTests { set { if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); lock (gate) capacity = value; } }
    readonly TimeProvider clock;
    readonly Lock gate = new();
    JsonArray entryState = [];
    JsonObject receiptState = new(), outboundState = new(), holdState = new();
    long nextState, trimmedState;
    string? incarnationState;
    JsonArray entries { get { sqlite.EnsureCertain(); return entryState; } set => entryState = value; }
    JsonObject machineReceipts { get { sqlite.EnsureCertain(); return receiptState; } set => receiptState = value; }
    JsonObject machineOutbounds { get { sqlite.EnsureCertain(); return outboundState; } set => outboundState = value; }
    JsonObject holdNoticeLedger { get { sqlite.EnsureCertain(); return holdState; } set => holdState = value; }
    long next { get { sqlite.EnsureCertain(); return nextState; } set => nextState = value; }
    long trimmedThrough { get { sqlite.EnsureCertain(); return trimmedState; } set => trimmedState = value; }
    string? peerMailboxIncarnation { get { sqlite.EnsureCertain(); return incarnationState; } set => incarnationState = value; }

    internal MailboxStore(string database, int capacity = 5000, TimeProvider? clock = null, int assignmentCapacity = 1000)
        : this(database, capacity, clock, assignmentCapacity, importSnapshot: null) { }

    MailboxStore(string database, int capacity, TimeProvider? clock, int assignmentCapacity, JsonObject? importSnapshot)
    {
        this.clock = clock ?? TimeProvider.System;
        this.capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
        this.assignmentCapacity = assignmentCapacity > 0 ? assignmentCapacity : throw new ArgumentOutOfRangeException(nameof(assignmentCapacity));
        sqlite = new SqliteMailboxBackend(database, this.clock);
        var root = importSnapshot ?? sqlite.Load();
        entries = root["entries"]?.AsArray() ?? throw new InvalidDataException("Missing mailbox entries");
        next = (long?)root["next"] ?? throw new InvalidDataException("Missing mailbox sequence");
        trimmedThrough = (long?)root["trimmedThrough"] ?? 0;
        peerMailboxIncarnation = (string?)root["peerMailboxIncarnation"];
        machineReceipts = root["machineReceipts"]?.AsObject() ?? new JsonObject();
        machineOutbounds = root["machineOutbounds"]?.AsObject() ?? new JsonObject();
        holdNoticeLedger = root["holdNoticeLedger"]?.AsObject() ?? new JsonObject();
        if (peerMailboxIncarnation is not null && (!Guid.TryParseExact(peerMailboxIncarnation, "N", out _) || peerMailboxIncarnation != peerMailboxIncarnation.ToLowerInvariant()))
            throw new InvalidDataException("Invalid peer mailbox incarnation");
        if (root["assignments"] is { } existingAssignments) assignments = existingAssignments.AsObject();
        // Legacy experiment records cannot trigger new work after an upgrade.
        for (var i = entries.Count - 1; i >= 0; i--)
            if (entries[i] is JsonObject entry)
            {
                if (entry.ContainsKey("reminderFor")) entries.RemoveAt(i);
                else { entry.Remove("expectReply"); entry.Remove("coordinatorReply"); }
            }
        foreach (var assignment in assignments.Select(p => p.Value).OfType<JsonObject>())
        {
            assignment.Remove("completionReminder");
            assignment.Remove("continuation");
            assignment.Remove("coordinatorReplyClaim");
            foreach (var field in new[] { "coordinatorNotice", "coordinatorPreviousNotice" })
                if (assignment[field] is JsonObject notice && notice["kind"] is JsonValue kind &&
                    kind.TryGetValue<string>(out var name) && name is "reminder_ended" or "reminder_unavailable")
                    assignment.Remove(field);
        }
        if (importSnapshot is null) sqliteAccounting = sqlite.ReadAccounting();
        sqliteLogicalBytes = sqliteAccounting.Values.Sum(item => item.Bytes);
        foreach (var (key, value) in machineReceipts) AddReceiptIndex(key, value);
        foreach (var (key, value) in machineOutbounds) AddOutboundIndex(key, value);
        foreach (var (key, value) in assignments) { AddCoordinatorIndex(value); AddAssignmentIndex(key, value); }
        for (var i = 0; i < entries.Count; i++)
            if (entries[i] is JsonObject entry)
            {
                var id = (string)entry["id"]!; sqlitePositions.Add(id, i);
                sqliteSequences.Add((long)entry["sequence"]!, id);
                AddSqlitePending(entry);
                AddSqliteBatch(entry);
                if (PeerTurnEvictable(entry))
                {
                    var rowSequence = (long)entry["sequence"]!; sqliteEvictable.Add(rowSequence, id);
                    if (sqliteAccounting.TryGetValue(id, out var accounting) && accounting.Terminal is { } terminal) sqliteTerminalAge.Add((terminal.UtcTicks, rowSequence, id));
                }
            }
    }

    // requestId is generated by the trusted transport and reused on retry. An existing ID
    // cannot be reused with different contents, including a different sender or recipient.
    internal JsonObject Accept(string requestId, string sender, string recipient, string text, string? replyTo = null,
        bool approvedFullAccess = false, bool delegation = false,
        bool coordinatorLifecycle = false, JsonObject? spawnAssignment = null, bool parentMessage = false, string delivery = "queue", bool forcedQueue = false,
        JsonObject? assignmentOutcomeNotice = null, string? queueReason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sender);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (requestId.Length > 256 || sender.Length > 512 || recipient.Length > 512 || replyTo?.Length > 256)
            throw new ArgumentException("Mailbox address or message ID is too long");
        if (text.Length > MaxTextLength) throw new ArgumentException($"Message exceeds {MaxTextLength} characters", nameof(text));
        if (queueReason is not null && ((delivery != "queue" && !(delivery == "steer" && queueReason == "hold")) ||
            queueReason is not ("reopensAssignment" or "notSupported" or "hold" or "forced")))
            throw new ArgumentException("Invalid queue reason");
        lock (gate)
        {
            return AcceptSqlite(requestId, sender, recipient, text, replyTo, approvedFullAccess, delegation,
                    coordinatorLifecycle, spawnAssignment, parentMessage, delivery, forcedQueue, assignmentOutcomeNotice, queueReason);
        }
    }

    // Only inspects retained identities under the mailbox lock; never admits a message.
    // A missing result requires the caller to perform the full admission path.
    internal string? TryRetry(string requestId, string sender, string targetOrMessage, string text,
        bool reply, bool delegation = false)
    {
        lock (gate)
        {
            if (!reply && delegation && assignments[requestId] is not null)
            {
                if (FindRetry(requestId, sender, targetOrMessage, text, null, delegation) is null)
                    throw new InvalidOperationException("The retained assignment identity is no longer available for retry");
                return targetOrMessage;
            }
            if (AddressOf(requestId) is not { } existing) return null;
            var target = reply ? existing.Recipient : targetOrMessage;
            if (FindRetry(requestId, sender, target, text, reply ? targetOrMessage : null, delegation) is null)
                throw new InvalidOperationException("The retained message identity is no longer available for retry");
            return target;
        }
    }

    // Caller holds gate. Validation is shared by retry-only and ordinary admission paths.
    JsonObject? FindRetry(string requestId, string sender, string recipient, string text, string? replyTo,
        bool delegation)
    {
        sqlite.EnsureCertain();
        var existing = sqlitePositions.TryGetValue(requestId, out var position) ? entries[position] as JsonObject : null;
        if (existing is not null)
        {
            if ((string?)existing["sender"] != sender || (string?)existing["recipient"] != recipient ||
                (string?)existing["text"] != text || (string?)existing["replyTo"] != replyTo ||
                ((bool?)existing["delegation"] == true) != delegation)
                throw new InvalidOperationException("Message ID is already used for another message");
            return existing.DeepClone().AsObject();
        }
        if (assignments[requestId] is JsonObject assignment)
        {
            if (!delegation || replyTo is not null || (string?)assignment["parent"] != sender ||
                (string?)assignment["child"] != recipient || (string?)assignment["fingerprint"] != TextFingerprint(text))
                throw new InvalidOperationException("Message ID is already used for another message");
            return new JsonObject { ["id"] = requestId, ["assignmentId"] = requestId, ["sender"] = sender, ["recipient"] = recipient };
        }
        return null;
    }

    static readonly UTF8Encoding FingerprintUtf8 = new(false, true);
    static string TextFingerprint(string text) => Convert.ToHexString(SHA256.HashData(FingerprintUtf8.GetBytes(text)));

    (string Sender, string Recipient)? AddressOf(string id)
    {
        sqlite.EnsureCertain();
        var entry = sqlitePositions.TryGetValue(id, out var position) ? entries[position] as JsonObject : null;
        return entry is null ? null : ((string)entry["sender"]!, (string)entry["recipient"]!);
    }

    internal (string Sender, string Recipient)? FindAddress(string id)
    { lock (gate) return AddressOf(id); }

    internal IReadOnlyList<JsonObject> Read(string recipient, long after, int limit, bool pendingOnly = false)
    {
        if (after < 0 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (gate)
            return sqlite.ReadRecipient(recipient, after, limit, pendingOnly);
    }

    internal JsonObject? Find(string id)
    {
        lock (gate)
        {
            sqlite.EnsureCertain();
            return (sqlitePositions.TryGetValue(id, out var position) ? entries[position] as JsonObject : null)?.DeepClone().AsObject();
        }
    }

    internal long LastSequence { get { lock (gate) return next; } }

    internal JsonArray HoldNoticeTargets(string recipient, long sequence)
    {
        lock (gate)
        {
            var rows = PendingSqliteRows(recipient).Where(e => (string?)e["recipient"] == recipient &&
                (long?)e["sequence"] <= sequence && ((bool?)e["started"] != true || e["steerBatch"] is not null && (bool?)e["steerHandoff"] != true) &&
                (bool?)e["delivered"] != true && (string?)e["sender"] is { } sender && sender != "service");
            return new JsonArray(rows.GroupBy(e => (string)e["sender"]!, StringComparer.Ordinal).Select(group =>
            {
                var first = group.First();
                return (JsonNode)new JsonObject { ["sender"] = group.Key, ["original"] = first["id"]?.DeepClone(),
                    ["machineOrigin"] = first["machineOrigin"]?.DeepClone() };
            }).ToArray());
        }
    }

    static string HoldNoticeKey(string recipient, SessionHold hold) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{recipient}\0{hold.Since:O}\0{hold.Sequence}")));

    internal string[] EnqueueHoldNotices(string recipient, SessionHold hold) => EnqueueHoldNotices(recipient, hold, HoldNoticeTargets(recipient, hold.Sequence));

    // The durable ledger makes a retry safe even if a notice was delivered and evicted.
    internal string[] EnqueueHoldNotices(string recipient, SessionHold hold, JsonArray targets)
    {
        var holdId = HoldNoticeKey(recipient, hold);
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var ledger = PrepareMap(holdNoticeLedger);
            if (ledger[holdId] is JsonValue)
            {
                // Older versions recorded the entire captured obligation as one bit.
                // Its retained backlog identifies which senders it already covered.
                var previous = new JsonObject();
                foreach (var target in targets.OfType<JsonObject>())
                    if ((string?)target["sender"] is { } sender) previous[sender] = true;
                ledger[holdId] = previous;
                Save(copy, next, newHoldNoticeLedger: ledger);
                return [];
            }
            var sequence = next; var trimmed = trimmedThrough;
            var senders = AddHoldNotices(copy, ledger, recipient, hold, targets, ref sequence, ref trimmed);
            if (senders.Length == 0) return [];
            Save(copy, sequence, trimmed, newHoldNoticeLedger: ledger);
            return senders;
        }
    }

    string[] AddHoldNotices(MailboxEntryChanges copy, MailboxMapChanges ledger, string recipient, SessionHold hold, JsonArray targets, ref long sequence, ref long trimmed)
    {
        var holdId = HoldNoticeKey(recipient, hold);
        if (ledger[holdId] is JsonValue) return []; // pre-upgrade completed obligation
        var seen = ledger[holdId] as JsonObject ?? new JsonObject();
        var pending = targets.OfType<JsonObject>().Where(e => (string?)e["sender"] is { } sender && sender != "service" && !seen.ContainsKey(sender))
            .GroupBy(e => (string)e["sender"]!, StringComparer.Ordinal).Select(g => g.First()).ToArray();
        var senders = pending.Select(e => (string)e["sender"]!).ToArray();
        if (senders.Length == 0) return [];
        while (copy.Count + senders.Length > capacity)
        {
            var evict = FindEvictable(copy);
            if (evict is null) throw new InvalidOperationException("Mailbox storage is full of pending messages");
            trimmed = Math.Max(trimmed, (long)evict["sequence"]!); copy.Remove(evict);
        }
        foreach (var sender in senders)
        {
            var original = pending.First(e => (string?)e["sender"] == sender);
            var notice = new JsonObject { ["id"] = Guid.NewGuid().ToString("N"), ["sequence"] = ++sequence,
                ["sender"] = "service", ["recipient"] = sender, ["text"] = hold.Owner == "parent"
                    ? $"Your waiting messages to session_id {recipient} are held because its parent stopped that session. They will be delivered when the parent or the user resumes it; do not resend."
                    : $"Your waiting messages to session_id {recipient} are held because the user stopped that session. They will be delivered when the user prompts it again; do not resend.",
                ["delivered"] = false, ["delivery"] = "queue" };
            if (original["machineOrigin"] is JsonObject origin)
            {
                notice["holdMachine"] = origin.DeepClone();
                notice["holdOriginal"] = original["original"]!.DeepClone();
                notice["holdSession"] = recipient;
            }
            copy.Add((JsonNode)notice);
            seen[sender] = true;
        }
        if (seen.Parent is null) ledger[holdId] = seen;
        return senders;
    }

    internal void ForgetHoldNoticeLedger(string recipient, SessionHold hold)
    {
        lock (gate)
        {
            var id = HoldNoticeKey(recipient, hold);
            if (!holdNoticeLedger.ContainsKey(id)) return;
            var ledger = PrepareMap(holdNoticeLedger); ledger.Remove(id);
            Save(PrepareEntryChanges(), next, newHoldNoticeLedger: ledger);
        }
    }

    internal void PruneHoldNoticeLedger(IEnumerable<(string Recipient, SessionHold Hold)> pending)
    {
        var keep = pending.Select(x => HoldNoticeKey(x.Recipient, x.Hold)).ToHashSet(StringComparer.Ordinal);
        lock (gate)
        {
            var ledger = PrepareMap(holdNoticeLedger);
            foreach (var key in ledger.Select(p => p.Key).Where(key => !keep.Contains(key)).ToArray()) ledger.Remove(key);
            if (ledger.Count != holdNoticeLedger.Count) Save(PrepareEntryChanges(), next, newHoldNoticeLedger: ledger);
        }
    }

    // Snapshot candidates in FIFO order. Only ordinary, unstarted mail can join a steer.
    internal IReadOnlyList<JsonObject> SteerCandidates(string recipient)
    {
        lock (gate)
        {
            var rows = PendingSqliteRows(recipient)
                .Where(e => (string?)e["recipient"] == recipient && (bool?)e["delivered"] != true);
            return rows.Select(e => e.DeepClone().AsObject()).ToArray();
        }
    }

    internal bool ClaimSteerBatch(IReadOnlyList<JsonObject> batch)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var batchId = (string)batch[^1]["id"]!;
            foreach (var expected in batch)
            {
                var row = copy.Find((string)expected["id"]!);
                if (row is null || !JsonNode.DeepEquals(row, expected) || (bool?)row["started"] == true || (bool?)row["delivered"] == true) return false;
                row = copy.Edit(row);
                row["started"] = true;
                row["steerBatch"] = batchId;
            }
            Save(copy, next);
            return true;
        }
    }

    internal void ReleaseSteerBatch(IReadOnlyList<JsonObject> batch)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            foreach (var expected in batch)
            {
                var row = copy.Find((string)expected["id"]!);
                if ((long?)row?["sequence"] != (long?)expected["sequence"]) row = null;
                if (row is not null && (bool?)row["delivered"] != true) { row = copy.Edit(row); row.Remove("started"); row.Remove("steerBatch"); row.Remove("steerHandoff"); }
            }
            Save(copy, next);
        }
    }

    internal void MarkSteerHandoff(string recipient, string batchId)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var batch = SqliteBatchRows(recipient, batchId).Where(e => (string?)e["recipient"] == recipient &&
                (string?)e["steerBatch"] == batchId && (bool?)e["started"] == true && (bool?)e["delivered"] != true).ToArray();
            if (batch.Length == 0) return;
            foreach (var row in batch) copy.Edit(row)["steerHandoff"] = true;
            Save(copy, next);
        }
    }

    internal IReadOnlyList<JsonObject> StartedSteerBatch(string recipient, string batchId)
    {
        lock (gate) return SqliteBatchRows(recipient, batchId)
            .Where(e => (string?)e["recipient"] == recipient && (string?)e["steerBatch"] == batchId &&
                (bool?)e["started"] == true && (bool?)e["delivered"] != true)
            .OrderBy(e => (long)e["sequence"]!).Select(e => e.DeepClone().AsObject()).ToArray();
    }

    internal sealed record SteerReadCheck(string PromptId, string HostId, string Position, bool AwaitingResponse = false, string? HostSeq = null);
    internal void MarkSteerBatchDelivered(IReadOnlyList<JsonObject> batch, string recipient, SteerReadCheck? readCheck = null) => FinishSteerBatch(batch, recipient, null, null, readCheck);

    internal void FailSteerBatch(IReadOnlyList<JsonObject> batch, string recipient, string reason, string? notify) =>
        FinishSteerBatch(batch, recipient, reason, notify);

    void FinishSteerBatch(IReadOnlyList<JsonObject> batch, string recipient, string? reason, string? notify, SteerReadCheck? readCheck = null)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var assigned = PrepareMap(assignments);
            foreach (var expected in batch)
            {
                var row = copy.Find((string)expected["id"]!);
                if ((long?)row?["sequence"] != (long?)expected["sequence"] || (string?)row?["recipient"] != recipient) row = null;
                if (row is null || (bool?)row["started"] != true ||
                    ((bool?)row["delivered"] == true && !(reason is not null && row["readCheck"] is JsonObject)))
                    throw new InvalidOperationException("Steered batch changed during handoff");
                row = copy.Edit(row);
                row["delivered"] = true;
                if (reason is not null) row.Remove("readCheck");
                if (readCheck is not null)
                    row["readCheck"] = new JsonObject { ["promptId"] = readCheck.PromptId, ["hostId"] = readCheck.HostId, ["position"] = readCheck.Position,
                        ["awaitingResponse"] = readCheck.AwaitingResponse, ["hostSeq"] = readCheck.HostSeq };
                if (reason is not null) row["error"] = reason.Length > MaxTextLength - 1500 ? reason[..(MaxTextLength - 1500)] + "..." : reason;
                if (assigned[(string)row["id"]!] is JsonObject assignment) assignment["delivery"] = reason is null ? "delivered" : "uncertain";
            }
            var sequence = next;
            var trimmed = trimmedThrough;
            if (reason is not null && notify is not null)
            {
                var id = (string)batch[^1]["id"]!;
                var notice = "failure-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
                if (copy.Find(notice) is null)
                {
                    while (copy.Count >= capacity)
                    {
                        var evict = FindEvictable(copy) ??
                            throw new InvalidOperationException("Mailbox storage is full of pending messages and unresolved turns");
                        trimmed = Math.Max(trimmed, (long)evict["sequence"]!);
                        copy.Remove(evict);
                    }
                    copy.Add((JsonNode)new JsonObject { ["id"] = notice, ["sequence"] = ++sequence, ["sender"] = "service", ["recipient"] = notify,
                        ["text"] = $"Delivery notice for a batch ending in message_id {id} to {recipient}: {reason}\nThis is a service notice; no reply is required.", ["delivered"] = false });
                }
            }
            Save(copy, sequence, trimmed, assigned: assigned);
        }
    }

    internal IReadOnlyList<JsonObject> PendingSteerReadChecks()
    {
        lock (gate)
        {
            sqlite.EnsureCertain();
            return sqliteReadChecks.Values.Select(id => entries[sqlitePositions[id]]!.AsObject())
                .Select(e => e.DeepClone().AsObject()).ToArray();
        }
    }

    // A replayed terminal can reach disk before the host reports eviction.
    // Suspend the stamp durably so even a restart on an older reader cannot
    // infer noStep. Keep the original stamp only for this handshake.
    internal sealed record SteerReplayItem(string Id, string Recipient, string Batch, string Prompt, bool Legacy, string? Stamp);
    internal sealed record SteerReplay(string Token, SteerReplayItem[] Items);

    internal SteerReplay? BeginSteerReplay(string host)
    {
        lock (gate)
        {
            sqlite.EnsureCertain();
            var rows = sqliteReadChecks.Values.Select(id => entries[sqlitePositions[id]]!.AsObject())
                .Where(e => (string?)e["readCheck"]?["hostId"] == host &&
                    (bool?)e["readCheck"]?["awaitingResponse"] != true).ToArray();
            if (rows.Length == 0) return null;
            if (rows.Any(e => e["readCheck"]?["replayPending"] != null))
                throw new InvalidOperationException("Overlapping steer replay for host " + host);
            var replay = new SteerReplay(Guid.NewGuid().ToString("N"),
                rows.Select(e =>
                {
                    var check = e["readCheck"]!.AsObject();
                    return new SteerReplayItem((string)e["id"]!, (string)e["recipient"]!, (string)e["steerBatch"]!,
                        (string)check["promptId"]!, !check.ContainsKey("hostSeq"), (string?)check["hostSeq"]);
                }).ToArray());
            var copy = PrepareEntryChanges();
            foreach (var row in rows)
            {
                var check = copy.Edit(row)["readCheck"]!;
                check["replayPending"] = replay.Token;
                check["hostSeq"] = null;
            }
            Save(copy, next);
            return replay;
        }
    }

    internal List<SteerReplayItem> FinishSteerReplay(SteerReplay replay, HashSet<string>? trimmed)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var released = new List<SteerReplayItem>();
            foreach (var item in replay.Items)
            {
                var row = copy.Find(item.Id);
                if ((string?)row?["readCheck"]?["replayPending"] != replay.Token) continue;
                released.Add(item);
                var check = copy.Edit(row!)["readCheck"]!.AsObject();
                check.Remove("replayPending");
                if (trimmed == null || trimmed.Contains(item.Recipient)) continue;
                if (item.Legacy) check.Remove("hostSeq");
                else check["hostSeq"] = item.Stamp;
            }
            if (released.Count != 0) Save(copy, next);
            return released;
        }
    }

    internal void ConfirmSteerReadCheck(string recipient, string batchId)
    {
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            var rows = SqliteBatchRows(recipient, batchId).Where(e => (string?)e["recipient"] == recipient &&
                (string?)e["steerBatch"] == batchId && (bool?)e["readCheck"]?["awaitingResponse"] == true).ToArray();
            if (rows.Length == 0) throw new InvalidOperationException("Steered batch has no pending response to confirm");
            foreach (var row in rows) copy.Edit(row)["readCheck"]!["awaitingResponse"] = false;
            Save(copy, next);
        }
    }

    internal IReadOnlyList<JsonObject> UnreadSteerBatch(string recipient, string batchId)
    {
        lock (gate) return SqliteUnreadBatchRows(recipient, batchId).Where(e => (string?)e["recipient"] == recipient &&
            (string?)e["unreadBatch"] == batchId && (bool?)e["delivered"] != true)
            .OrderBy(e => (long)e["sequence"]!).Select(e => e.DeepClone().AsObject()).ToArray();
    }

    // Settle all members of one insertion together. Unknown must not cause replay.
    internal void SettleSteerReadCheck(string recipient, string batchId, bool? agentStepAfter)
    {
        JsonObject[] rows;
        lock (gate)
        {
            var copy = PrepareEntryChanges();
            rows = SqliteBatchRows(recipient, batchId).Where(e => (string?)e["recipient"] == recipient &&
                (string?)e["steerBatch"] == batchId && e["readCheck"] is JsonObject).ToArray();
            if (rows.Length == 0 || rows.Any(r => (bool?)r["readCheck"]?["awaitingResponse"] == true)) return;
            if (agentStepAfter != null && rows.Any(r => r["readCheck"]?["replayPending"] != null)) return;
            foreach (var original in rows)
            {
                var row = copy.Edit(original);
                row.Remove("readCheck");
                // This describes the original insertion even after an unread replay.
                row["steerReadResult"] = agentStepAfter switch { true => "step", false => "noStep", null => "unknown" };
                if (agentStepAfter != false) continue;
                row["delivered"] = false;
                row.Remove("started");
                row["delivery"] = "queue";
                row["unreadBatch"] = batchId;
                row.Remove("steerBatch");
            }
            Save(copy, next);
        }
        if (agentStepAfter is null)
            foreach (var row in rows)
                ServiceLog.Warn($"{recipient}: steer read status unknown for mailbox entry {row["id"]}; no automatic redelivery");
    }

    internal long TrimmedThrough { get { lock (gate) return trimmedThrough; } }

    // Advancing a cursor acknowledges the caller's previous page. Merely generating or
    // losing a receive response never acknowledges its messages.
    internal void Acknowledge(string recipient, long through)
    {
        lock (gate)
        {
            var pending = PendingSqliteRows(recipient)
                .Where(e => (string?)e["recipient"] == recipient && (long)e["sequence"]! <= through && (bool?)e["delivered"] != true).ToArray();
            if (pending.Length == 0) return;
            var replacement = PrepareEntryChanges();
            foreach (var item in pending)
                replacement.Edit(replacement.Find((string)item["id"]!)!)["delivered"] = true;
            Save(replacement, next);
        }
    }

    internal string[] PendingRecipients()
    {
        lock (gate)
        {
            sqlite.EnsureCertain();
            return sqlitePending.Keys.Concat(sqliteCoordinatorPending.Keys)
                    .Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    // A persisted claim precedes handing a prompt to a host. Recovery must treat a claim as
    // uncertain, since a crash can occur on either side of the host accepting that prompt.
    internal void MarkStarted(string id, string recipient)
    {
        if (!TryMarkStarted(id, recipient)) throw new InvalidOperationException("Assignment was cancelled before dispatch");
    }

    internal bool TryMarkStarted(string id, string recipient, long? expectedSequence = null, PeerTurnIdentity? peerTurn = null, bool onlyUnstarted = false,
        string? promptId = null, string? hostId = null, long hostCursor = 0, string? reportId = null)
    {
        lock (gate)
        {
            return TryMarkStartedSqlite(id, recipient, expectedSequence, peerTurn, onlyUnstarted, promptId, hostId, hostCursor, reportId);
        }
    }

    internal void MarkDelivered(string id, string recipient)
        => SetFlag(id, recipient, "delivered");

    // A recovered claim can be matched only against the exact host and prompt that
    // were bound before handoff. Keep the binding even after an uncertain outcome.
    internal void PrepareMailboxRecovery(string id, string recipient, long sequence)
    {
        lock (gate)
        {
            var row = SqliteEntry(id, recipient);
            if (row is null || (long?)row["sequence"] != sequence || (bool?)row["started"] != true ||
                (bool?)row["delivered"] == true || row["steerBatch"] is not null) return;
            var changes = PrepareEntryChanges();
            var copy = changes.Edit(row);
            copy["recoverHandoff"] = true;
            SaveSqliteChanges(changes, next, trimmedThrough);
        }
    }

    internal bool SettleRecoveredMailboxFromReport(string reportId, ReportIdentity identity, bool failed, string? notify = null)
    {
        if (identity.HostId is null || identity.PromptId is null || identity.MessageId is null || identity.LegacyCapture) return false;
        lock (gate)
        {
            var row = SqliteEntry(identity.MessageId, identity.Child);
            if (row is null || (row["handoffIdentity"]?["reportId"] is JsonValue reportValue &&
                    (!reportValue.TryGetValue<string>(out var boundReport) || boundReport != reportId)) ||
                (string?)row["handoffIdentity"]?["promptId"] != identity.PromptId ||
                (string?)row["handoffIdentity"]?["hostId"] != identity.HostId ||
                (string?)row["assignmentGeneration"] != identity.AssignmentGeneration ||
                (identity.AssignmentGeneration is { } generation
                    ? identity.Cause != ReportCause.Delegation || identity.AssignmentId != (string?)row["assignmentId"] ||
                      identity.PromptId != $"service-delegation-{generation}-{identity.MessageId}"
                    : identity.Cause is not (ReportCause.Peer or ReportCause.Reply) ||
                      identity.PeerRoute is null && identity.PromptId != $"service-mailbox-{(long)row["sequence"]!}-{identity.MessageId}") ||
                (identity.PeerRoute is { } peer && ((long?)row["sequence"] != peer.Sequence ||
                    peer.MessageId != identity.MessageId || peer.Recipient != identity.Child ||
                    peer.Sender != (string?)row["sender"] || peer.PromptId != identity.PromptId))) return false;
            return SettleRecoveredMailbox(identity.Child, identity.PromptId, identity.HostId, long.MaxValue, failed, notify);
        }
    }

    internal string? RecoveredMailboxSender(string recipient, string promptId, string hostId)
    {
        lock (gate)
        {
            var matches = entries.OfType<JsonObject>().Where(row => (string?)row["recipient"] == recipient &&
                (bool?)row["recoverHandoff"] == true && (string?)row["handoffIdentity"]?["promptId"] == promptId &&
                (string?)row["handoffIdentity"]?["hostId"] == hostId).ToArray();
            return matches.Length == 1 ? (string?)matches[0]["sender"] : null;
        }
    }

    internal bool SettleRecoveredMailbox(string recipient, string promptId, string hostId, long hostSequence, bool failed, string? notify = null)
    {
        lock (gate)
        {
            var matches = entries.OfType<JsonObject>().Where(row => (string?)row["recipient"] == recipient &&
                (bool?)row["recoverHandoff"] == true && (string?)row["handoffIdentity"]?["promptId"] == promptId &&
                (string?)row["handoffIdentity"]?["hostId"] == hostId && (bool?)row["started"] == true &&
                (long?)row["handoffIdentity"]?["after"] is { } after && hostSequence > after &&
                ((bool?)row["delivered"] != true || (bool?)row["handoffUncertain"] == true)).ToArray();
            if (matches.Length != 1) return false;
            var row = matches[0]; var changes = PrepareEntryChanges(); var copy = changes.Edit(row);
            var wasPending = (bool?)row["delivered"] != true;
            copy["delivered"] = true; copy.Remove("handoffUncertain"); copy.Remove("recoverHandoff");
            copy.Remove("error");
            if (failed) copy["error"] = "The correlated native turn failed.";
            var sequence = next; var trimmed = trimmedThrough; var id = (string)row["id"]!;
            if (failed && wasPending && notify is not null && notify == (string?)row["sender"])
            {
                var notice = "failure-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
                if (!sqlitePositions.ContainsKey(notice))
                {
                    while (changes.Count >= capacity)
                    {
                        var evict = FirstSqliteEvictable(changes, id) ?? throw new InvalidOperationException("Mailbox storage is full of pending messages and unresolved turns");
                        trimmed = Math.Max(trimmed, (long)evict["sequence"]!); changes.Remove(evict);
                    }
                    changes.Add(new JsonObject { ["id"] = notice, ["sequence"] = ++sequence, ["sender"] = "service", ["recipient"] = notify,
                        ["text"] = $"Delivery notice for message_id {id} to {recipient}: The correlated native turn failed.\nThis is a service notice; no reply is required.", ["delivered"] = false });
                }
            }
            SaveSqliteChanges(changes, sequence, trimmed, WithAssignmentDelivery(id, failed ? "failed" : "delivered"));
            return true;
        }
    }

    internal bool MarkFailed(string id, string recipient, string reason, string? notify = null, bool uncertain = false, long? expectedSequence = null, bool cancelled = false)
    {
        if (reason.Length > MaxTextLength - 1500) reason = reason[..(MaxTextLength - 1500)] + "...";
        lock (gate)
        {
            return MarkFailedSqlite(id, recipient, reason, notify, uncertain, expectedSequence, cancelled);
        }
    }

    void SetFlag(string id, string recipient, string flag)
    {
        lock (gate)
        {
            SetFlagSqlite(id, recipient, flag);
        }
    }

    static JsonObject SqliteSnapshot(JsonArray rows, long sequence, long trimmed, JsonObject assigned,
        JsonObject receipts, JsonObject outbounds, JsonObject ledger, string? incarnation) => new()
    {
        ["next"] = sequence, ["trimmedThrough"] = trimmed, ["peerMailboxIncarnation"] = incarnation,
        ["entries"] = rows.DeepClone(), ["assignments"] = assigned.DeepClone(),
        ["machineReceipts"] = receipts.DeepClone(), ["machineOutbounds"] = outbounds.DeepClone(),
        ["holdNoticeLedger"] = ledger.DeepClone()
    };

    // Migration captures the same normalized state the JSON store would use on startup.
    internal JsonObject SnapshotForImport()
    {
        lock (gate) return SqliteSnapshot(entries, next, trimmedThrough, assignments,
            machineReceipts, machineOutbounds, holdNoticeLedger, peerMailboxIncarnation);
    }

    internal static JsonObject PrepareImport(string database, JsonObject root, TimeProvider? clock) =>
        new MailboxStore(database, 5000, clock, 1000, root).SnapshotForImport();

    MailboxEntryChanges PrepareEntryChanges() => new(entries, sqlitePositions.Count, sqlitePositions);

    static MailboxMapChanges PrepareMap(JsonObject map) => new(map);

    void Save(MailboxEntryChanges changes, long sequence, long? trimmed = null, MailboxMapChanges? assigned = null,
        string? newPeerMailboxIncarnation = null, MailboxMapChanges? newMachineReceipts = null,
        MailboxMapChanges? newMachineOutbounds = null, MailboxMapChanges? newHoldNoticeLedger = null) =>
        SaveSqliteChanges(changes, sequence, trimmed ?? trimmedThrough, assigned, newPeerMailboxIncarnation,
            newMachineReceipts, newMachineOutbounds, newHoldNoticeLedger);
}
