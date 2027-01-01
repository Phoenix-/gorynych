using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>What the service keeps about a session on top of the harness's own state.</summary>
public sealed class SessionRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AgentTurnNoticed { get; set; }
    public string SessionId { get; set; } = "";
    public string Agent { get; set; } = "";
    /// <summary>A durable stop requested by the person using this session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionHold? Hold { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingStopLine { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? HoldNoticeBacklog { get; set; }
    /// <summary>A changed driver must open successfully before journal-only fallback is allowed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SwitchedOpenPending { get; set; }

    /// <summary>Selected model values from the previous driver, grouped by ACP category.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? SwitchedModelChoices { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? UpstreamConfigChoices { get; set; }
    public string Cwd { get; set; } = "";
    public string? Title { get; set; }

    /// <summary><c>agent</c> when the harness gave the title, <c>prompt</c> when it is the first prompt.</summary>
    public string? TitleSource { get; set; }

    /// <summary>
    /// The service asked the adapter for a generated title once, for this session's provisional
    /// first-prompt title. Kept across a restart so a title that never arrives is not asked for
    /// again on every turn, or after the service comes back.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoTitleAttempted { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }


    /// <summary>
    /// Made by <c>session/new</c> and not prompted yet. Clients such
    /// as Zed create sessions eagerly, so the service deletes a draft when it is closed or its
    /// clients leave, and sweeps drafts left over from an earlier run at start.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Draft { get; set; }

    /// <summary>Positive lifecycle evidence only. A missing flag says nothing about older journals.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasObservedTurn { get; set; }

    /// <summary>A prepared spawn whose assignment has yet to commit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingSpawn { get; set; }

    /// <summary>
    /// Deleted by a client while its agent cannot delete sessions itself (Claude): a tombstone
    /// that keeps the session out of every list, since the harness still has it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deleted { get; set; }

    /// <summary>The session that started this one with <c>spawn_session</c>; null for one a client created.</summary>
    public string? ParentSessionId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SpawnAssignmentId { get; set; }

    // Service-owned initial-spawn obligation, committed with the session overlay.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? SpawnAssignment { get; set; }

    /// <summary>The AHP URI of a session created through the AHP face (<c>gorynych/ahpUri</c>); null for any other.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AhpUri { get; set; }

    /// <summary>
    /// The token of the session's peers server (<c>gorynych/peerToken</c>), kept so that the service
    /// that comes after a restart knows the agent that still holds it.
    /// </summary>
    public string? PeerToken { get; set; }

    /// <summary>
    /// The newest place in its adapter host's stream the service took for this session
    /// (<c>gorynych/hostSeq</c>), kept when the service exits: it took some without journaling them
    /// with their place (a catch-up of the agent's own history), and the host must not send those to
    /// the next service again.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostSeen { get; set; }

    /// <summary>Other hosts can still replay buffered updates after a session moves.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? OtherHostSeen { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal HostJournalCheckpoint? JournalCheckpoint { get; set; }

    /// <summary>
    /// The <c>gorynych/promptId</c>s of the turns that went on in the adapter's host when the service
    /// exited for a restart. The next service ends those its host no longer has (it died, or exited
    /// alone) as cancelled, and the host reports the end of the others.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? HostPrompts { get; set; }

    /// <summary>
    /// The host the session was open in when the service exited (its ID and slot): the next service
    /// waits for that host to come back before it opens the session anywhere else, so it is never open
    /// in two hosts at once.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostOf { get; set; }

    /// <inheritdoc cref="HostOf"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostSlot { get; set; }

    /// <summary>A spawned session reports the end of each of its turns to its parent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReportToParent { get; set; }

    /// <summary>
    /// Archived: out of sight, not locked. Left out of <c>session/list</c> and <c>list_agents</c>
    /// unless asked for, but asked, prompted and opened like any other. Only <c>_gorynych/archive</c>
    /// changes it. No harness offers an archive through ACP, so it lives here for every agent.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Archived { get; set; }

    /// <summary>Shown in client lists: neither a draft nor deleted.</summary>
    [JsonIgnore]
    public bool Listed => !Draft && !PendingSpawn && !Deleted;
}

public sealed class SessionHold
{
    public string Owner { get; set; } = "user";
    public string? Parent { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset Since { get; set; }
    public long Sequence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoticesCaptured { get; set; }
}

public sealed class ServiceState
{
    public string ServiceId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<SessionRecord>))]
[JsonSerializable(typeof(SessionRecord))]
[JsonSerializable(typeof(ServiceState))]
internal sealed partial class ServiceJsonContext : JsonSerializerContext;

/// <summary>
/// The service's overlay of sessions: which adapter owns each one, plus the fields the
/// harness cannot store (for Kimi, a title). Uses SQLite after migration, or JSON while deferred.
/// </summary>
public sealed partial class SessionStore
{
    /// <summary>How often a bare activity stamp (<see cref="Touch"/>) may try to write the file.</summary>
    static readonly TimeSpan TouchSaveInterval = TimeSpan.FromSeconds(1);

    readonly Lock gate = new();      // the records
    readonly Lock writeGate = new(); // the file; its retries never hold the records' lock
    readonly Dictionary<string, SessionRecord> records = new(StringComparer.Ordinal);
    readonly HashSet<string> removed = new(StringComparer.Ordinal);
    // The isolated native runtime can rediscover its catalog after exit.
    // Only the ordinary, best-effort catalog operations below may use it.
    // Assignments, origin records, durable mutations and flushes require SQLite.
    readonly SqliteSessionBackend? persistence;
    SqliteSessionBackend sqlite => persistence ?? throw new InvalidOperationException("This session catalog has no durable storage.");
    readonly Dictionary<string, long> sqliteDirty = new(StringComparer.Ordinal);
    bool sqliteTouchQueued;
    long changes;     // in-memory changes so far (under gate)
    long written;     // the change count the file holds (under writeGate)
    long lastAttempt; // when a write was last tried, and again when it ended (under gate)

    /// <summary>For tests: the clock of <see cref="TouchSaveInterval"/>, in milliseconds.</summary>
    internal Func<long> Ticks { get; init; } = static () => Environment.TickCount64;

    internal Action<IEnumerable<SessionRecord>>? BeforeWriteForTests { get; set; }

    public SessionStore(string database) : this(new SqliteSessionBackend(database)) { }

    private SessionStore() { }
    internal static SessionStore NativeCatalog() => new();

    internal SessionStore(SqliteSessionBackend backend)
    {
        persistence = backend ?? throw new ArgumentNullException(nameof(backend));
        foreach (var record in backend.ReadAll()) records.Add(record.SessionId, record);
    }

    /// <summary>
    /// Called with copies of a record before and after each change (null when it did not exist,
    /// or was removed), under the store's lock and in the order of the changes. It must not block.
    /// A bare activity stamp (<see cref="Touch"/>) calls <see cref="Active"/> instead.
    /// </summary>
    public Action<SessionRecord?, SessionRecord>? Changed { get; set; }

    /// <summary>Called with a copy of a record when it is removed, like <see cref="Changed"/>.</summary>
    public Action<SessionRecord>? Removed { get; set; }

    /// <summary>
    /// Called with the session and its agent when <see cref="Touch"/> stamps activity on a listed
    /// session (one that is neither a draft nor deleted), under the store's lock like
    /// <see cref="Changed"/>. Streaming touches a session many times a second, so it gets no copies.
    /// </summary>
    public Action<string, string>? Active { get; set; }

    public SessionRecord? Get(string sessionId)
    {
        lock (gate) { persistence?.EnsureCertain(); return records.TryGetValue(sessionId, out var r) ? Clone(r) : null; }
    }

    public List<SessionRecord> All()
    {
        lock (gate) { persistence?.EnsureCertain(); return records.Values.Select(Clone).ToList(); }
    }

    internal void CompleteHoldNotice(string sessionId, string noticeId)
    {
        lock (writeGate)
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (!records.TryGetValue(sessionId, out var current) || current.HoldNoticeBacklog is null) return;
            var candidate = Clone(current);
            var entry = candidate.HoldNoticeBacklog!.OfType<JsonObject>().FirstOrDefault(n => (string?)n["id"] == noticeId);
            if (entry is null) return;
            candidate.HoldNoticeBacklog!.Remove(entry);
            if (candidate.HoldNoticeBacklog.Count == 0) candidate.HoldNoticeBacklog = null;
            CommitRecordChange(current, candidate);
        }
    }

    /// <summary>
    /// Runs <paramref name="look"/> with a copy of the record (null when there is none) under the
    /// store's lock, so no change comes in between; like <see cref="Changed"/>, it must not block.
    /// </summary>
    public void Inspect(string sessionId, Action<SessionRecord?> look)
    {
        lock (gate) { persistence?.EnsureCertain(); look(records.TryGetValue(sessionId, out var r) ? Clone(r) : null); }
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the record (created if missing) and saves. Returns
    /// null for a session removed in this run, which a late update must not bring back.
    /// </summary>
    /// <param name="durable">Throw an <see cref="IOException"/> when the change could not be written,
    /// instead of logging it and leaving it for the next write. The change stays in memory either way.</param>
    public SessionRecord? Update(string sessionId, string agent, Action<SessionRecord> change, bool durable = false)
    {
        SessionRecord result;
        SessionSnapshot snapshot;
        lock (gate)
        {
            if (durable) sqlite.EnsureCertain();
            else persistence?.EnsureCertain();
            var before = records.TryGetValue(sessionId, out var existing) ? Clone(existing) : null;
            if (GetOrCreate(sessionId, agent) is not { } r) return null;
            change(r);
            result = Clone(r);
            // session/list refreshes every native session through here. Skip an unchanged
            // record only when it has already been saved.
            var pendingWrite = sqliteDirty.ContainsKey(sessionId);
            if (!durable && !pendingWrite && before is not null && SameRecord(before, r)) return result;
            if (persistence is null)
            {
                Changed?.Invoke(before, Clone(r));
                return result;
            }
            MarkSqliteDirty(sessionId);
            snapshot = Snapshot();
            Changed?.Invoke(before, Clone(r));
        }
        Write(snapshot, durable);
        return result;
    }

    // A late journal callback must never create a record or revive a deleted session.
    internal void RememberTurn(string sessionId)
    {
        SessionSnapshot snapshot;
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (!records.TryGetValue(sessionId, out var r) || r.Deleted || r.HasObservedTurn) return;
            var before = Clone(r);
            r.HasObservedTurn = true;
            MarkSqliteDirty(sessionId);
            snapshot = Snapshot();
            Changed?.Invoke(before, Clone(r));
        }
        Write(snapshot, durable: false);
    }

    internal void SaveUpstreamConfig(string sessionId, string agent, Dictionary<string, string> choices)
    {
        SessionSnapshot snapshot;
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (!records.TryGetValue(sessionId, out var r) || r.Deleted || r.Agent != agent) return;
            if (r.UpstreamConfigChoices is { } old && old.Count == choices.Count &&
                choices.All(p => old.TryGetValue(p.Key, out var value) && value == p.Value)) return;
            var before = Clone(r);
            r.UpstreamConfigChoices = new(choices, StringComparer.Ordinal);
            MarkSqliteDirty(sessionId);
            snapshot = Snapshot();
            Changed?.Invoke(before, Clone(r));
        }
        Write(snapshot, durable: false);
    }

    // Commit the spawn assignment before it is visible or dispatched. Unlike Update, failed
    // persistence must not expose the candidate in memory or through Changed.
    internal SessionRecord CommitSpawnAssignment(string sessionId, string assignmentId, string? initialPrompt = null, bool initialApproved = false,
        string? parentSessionId = null)
    {
        lock (writeGate)
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (!records.TryGetValue(sessionId, out var current) || current.Deleted)
                throw new InvalidOperationException("Spawn session no longer exists");
            if (current.SpawnAssignmentId is not null)
            {
                if (current.SpawnAssignment is not null && current.SpawnAssignmentId == assignmentId) return Clone(current);
                throw new InvalidOperationException("The session already has a spawn assignment identity");
            }
            if (records.Values.Any(r => r.SessionId != sessionId && (string?)r.SpawnAssignment?["assignmentId"] == assignmentId))
                throw new InvalidOperationException("The spawn assignment ID is already in use");
            SessionRecord? evicted = null;
            if (SpawnAssignmentCapacity <= 0) throw new InvalidOperationException("Invalid spawn assignment capacity");
            if (records.Values.Count(r => r.SpawnAssignment is not null) >= SpawnAssignmentCapacity)
            {
                var victim = records.Values.Where(r => (string?)r.SpawnAssignment?["status"] is "completed" or "cancelled" or "failed" &&
                        (string?)r.SpawnAssignment?["delivery"] is "delivered" or "failed" or "suppressed" or "not_started")
                    .OrderBy(r => r.CreatedAt).ThenBy(r => r.SessionId, StringComparer.Ordinal).FirstOrDefault();
                if (victim is null) throw new InvalidOperationException("Spawn assignment storage is full of active or unresolved assignments");
                evicted = Clone(victim); evicted.SpawnAssignment = null;
            }
            var candidate = Clone(current);
            candidate.ParentSessionId = parentSessionId ?? current.ParentSessionId;
            candidate.SpawnAssignmentId = assignmentId;
            candidate.SpawnAssignment = NewSpawnAssignment(candidate, assignmentId);
            if (initialPrompt is not null)
            {
                candidate.SpawnAssignment["initialPrompt"] = initialPrompt;
                candidate.SpawnAssignment["initialApproved"] = initialApproved;
            }
            candidate.Draft = false;
            candidate.PendingSpawn = false;
            var origin = new SpawnOrigin(sessionId, candidate.ParentSessionId!, assignmentId,
                (string)candidate.SpawnAssignment["generation"]!, null, null, null, null);
            WriteSqliteCandidates(evicted is null ? [candidate] : [candidate, evicted], origin);
            var before = Clone(current);
            if (evicted is not null) records[evicted.SessionId] = evicted;
            records[sessionId] = candidate;
            written = ++changes;
            Changed?.Invoke(before, Clone(candidate));
            return Clone(candidate);
        }
    }

    /// <summary>
    /// Stamps activity on a session. Streaming produces many updates a second, so writes are coalesced
    /// at most once per <see cref="TouchSaveInterval"/> after the last attempt ended. Writes run in the background.
    /// Ignores unknown, removed and deleted sessions: an update that arrives before its
    /// session is recorded must not record it.
    /// </summary>
    public void Touch(string sessionId)
    {
        SessionSnapshot snapshot;
        lock (gate)
        {
            persistence?.EnsureCertain();
            if (!records.TryGetValue(sessionId, out var r) || r.Deleted) return;
            r.UpdatedAt = DateTimeOffset.UtcNow;
            if (persistence is null)
            {
                if (r.Listed) Active?.Invoke(r.SessionId, r.Agent);
                return;
            }
            changes++;
            MarkSqliteDirty(sessionId, counted: true);
            if (r.Listed) Active?.Invoke(r.SessionId, r.Agent);
            if (Ticks() - lastAttempt < TouchSaveInterval.TotalMilliseconds) return;
            if (sqliteTouchQueued) return;
            snapshot = Snapshot(counted: true);
            sqliteTouchQueued = true;
        }
        _ = Task.Run(() =>
        {
            try { Write(snapshot, durable: false); }
            catch (IOException error) { ServiceLog.Warn($"sessions activity write failed: {error.Message}"); }
            finally { lock (gate) sqliteTouchQueued = false; }
        });
    }

    /// <summary>Removes the record; later updates of the same session in this run are ignored.</summary>
    public void Remove(string sessionId)
    {
        SessionSnapshot snapshot;
        lock (gate)
        {
            sqlite.EnsureCertain();
            removed.Add(sessionId);
            if (!records.TryGetValue(sessionId, out var gone)) return;
            var before = Clone(gone);
            // Keep a hidden tombstone for the separately retained spawn obligation.
            if (gone.SpawnAssignment is not null)
            {
                gone.Deleted = true; gone.Draft = false;
                if ((string?)gone.SpawnAssignment["delivery"] == "queued") gone.SpawnAssignment["delivery"] = "not_started";
            }
            else records.Remove(sessionId);
            MarkSqliteDirty(sessionId);
            snapshot = Snapshot();
            Removed?.Invoke(before);
        }
        Write(snapshot, durable: false);
    }

    /// <summary>Writes pending changes, such as a recent <see cref="Touch"/>.</summary>
    public void Flush() => FlushCore(durable: false);

    internal void FlushDurable() => FlushCore(durable: true);

    void FlushCore(bool durable)
    {
        SessionSnapshot snapshot;
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (changes <= Volatile.Read(ref written)) return;
            snapshot = Snapshot(counted: true);
        }
        Write(snapshot, durable);
    }

    SessionRecord? GetOrCreate(string sessionId, string agent)
    {
        if (records.TryGetValue(sessionId, out var r)) return r;
        if (removed.Contains(sessionId)) return null;
        var now = DateTimeOffset.UtcNow;
        return records[sessionId] = new SessionRecord { SessionId = sessionId, Agent = agent, CreatedAt = now, UpdatedAt = now };
    }

    /// <summary>The file's content as of now, numbered by the in-memory change count. Called under <c>gate</c>.</summary>
    sealed record SessionSnapshot(long Version, Dictionary<string, SessionRecord?> Rows);

    void MarkSqliteDirty(string id, bool counted = false)
    {
        sqliteDirty[id] = counted ? changes : changes + 1;
    }

    SessionSnapshot Snapshot(bool counted = false)
    {
        if (!counted) changes++;
        lastAttempt = Ticks();
        return new(changes, sqliteDirty.Keys.ToDictionary(id => id,
                id => records.TryGetValue(id, out var r) ? Clone(r) : null, StringComparer.Ordinal));
    }

    /// <summary>
    /// Writes a snapshot unless a later one is already on disk. Failed writes are left
    /// for the next attempt and are thrown when durable.
    /// </summary>
    void Write(SessionSnapshot snapshot, bool durable)
    {
        lock (writeGate)
        {
            if (written >= snapshot.Version) return;
            try
            {
                var rows = snapshot.Rows;
                var recordsToWrite = rows.Values.OfType<SessionRecord>();
                BeforeWriteForTests?.Invoke(recordsToWrite);
                sqlite.Write(recordsToWrite, rows.Where(p => p.Value is null).Select(p => p.Key));
                lock (gate)
                    foreach (var id in rows.Keys)
                        if (sqliteDirty.TryGetValue(id, out var revision) && revision <= snapshot.Version) sqliteDirty.Remove(id);
                Volatile.Write(ref written, snapshot.Version);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                sqlite.EnsureCertain();
                if (durable) throw new IOException($"The sessions file could not be saved: {e.Message}", e);
                ServiceLog.Warn($"sessions file not saved, will retry with the next change: {e.Message}");
            }
            finally
            {
                // A stamp's interval counts from here: a write that took long (its retries, a slow disk)
                // is not tried again by the very next stamp. The file's lock, then the records': never the other way.
                lock (gate) lastAttempt = Ticks();
            }
        }
    }

    // Both gates are held. Publish a single changed record only after the durable write.
    void CommitRecordChange(SessionRecord current, SessionRecord candidate)
    {
        WriteSqliteCandidates([candidate]);
        records[current.SessionId] = candidate;
        written = ++changes;
        Changed?.Invoke(Clone(current), Clone(candidate));
    }

    // Both gates are held. Preserve pending best-effort writes along with the durable candidates.
    void WriteSqliteCandidates(IEnumerable<SessionRecord> candidates, SpawnOrigin? origin = null)
    {
        var rows = sqliteDirty.Keys.ToDictionary(id => id,
            id => records.TryGetValue(id, out var r) ? Clone(r) : null, StringComparer.Ordinal);
        foreach (var candidate in candidates) rows[candidate.SessionId] = candidate;
        var recordsToWrite = rows.Values.OfType<SessionRecord>();
        BeforeWriteForTests?.Invoke(recordsToWrite);
        sqlite.Write(recordsToWrite, rows.Where(p => p.Value is null).Select(p => p.Key), origin);
        sqliteDirty.Clear();
    }

    static bool SameRecord(SessionRecord a, SessionRecord b) =>
        JsonSerializer.Serialize(a, ServiceJsonContext.Default.SessionRecord) == JsonSerializer.Serialize(b, ServiceJsonContext.Default.SessionRecord);

    static SessionRecord Clone(SessionRecord r) => new()
    {
        SessionId = r.SessionId, Agent = r.Agent, AgentTurnNoticed = r.AgentTurnNoticed, SwitchedOpenPending = r.SwitchedOpenPending, Cwd = r.Cwd, Title = r.Title, TitleSource = r.TitleSource,
        Hold = r.Hold is null ? null : new SessionHold { Owner = r.Hold.Owner, Parent = r.Hold.Parent, Reason = r.Hold.Reason, Since = r.Hold.Since, Sequence = r.Hold.Sequence, NoticesCaptured = r.Hold.NoticesCaptured },
        PendingStopLine = r.PendingStopLine,
        HoldNoticeBacklog = r.HoldNoticeBacklog?.DeepClone().AsArray(),
        UpstreamConfigChoices = r.UpstreamConfigChoices is null ? null : new(r.UpstreamConfigChoices, StringComparer.Ordinal),
        SwitchedModelChoices = r.SwitchedModelChoices?.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal),
        AutoTitleAttempted = r.AutoTitleAttempted,
        CreatedAt = r.CreatedAt, UpdatedAt = r.UpdatedAt, Draft = r.Draft, HasObservedTurn = r.HasObservedTurn, PendingSpawn = r.PendingSpawn, Deleted = r.Deleted,
        ParentSessionId = r.ParentSessionId, SpawnAssignmentId = r.SpawnAssignmentId, SpawnAssignment = r.SpawnAssignment?.DeepClone().AsObject(), ReportToParent = r.ReportToParent, Archived = r.Archived, PeerToken = r.PeerToken,
        HostSeen = r.HostSeen, OtherHostSeen = r.OtherHostSeen is null ? null : [.. r.OtherHostSeen],
        JournalCheckpoint = r.JournalCheckpoint,
        HostPrompts = r.HostPrompts is null ? null : [.. r.HostPrompts],
        HostOf = r.HostOf, HostSlot = r.HostSlot, AhpUri = r.AhpUri,
    };
}
