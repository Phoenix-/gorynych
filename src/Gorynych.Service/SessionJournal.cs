using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>
/// The bounded history of one session: every <c>session/update</c> payload but the list of
/// commands (<see cref="IsCommands"/>), one JSON object per line, replayed to a client on
/// <c>session/load</c>. When it grows past the limit,
/// consecutive text chunks of one message (one <c>messageId</c>) are merged and the oldest
/// entries dropped. Every entry has its position, <c>_meta["gorynych/position"]</c>, which grows
/// with each one appended and is never given twice: a client that resumes the session after one
/// gets what follows it (<see cref="ReadAfter"/>).
/// </summary>
public sealed partial class SessionJournal
{
    static readonly JsonSerializerOptions LineOptions = Gorynych.Acp.AcpJson.TextOptions;
    static readonly HashSet<string> ChunkKinds = ["agent_message_chunk", "agent_thought_chunk", "user_message_chunk"];

    /// <summary>Updates that only a turn produces; the rest (commands, modes, config) also come with an empty session.</summary>
    static readonly HashSet<string> TurnKinds = ["user_message_chunk", "agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call_update", "plan"];

    const string PositionKey = Gorynych.Acp.Hosting.GorynychProtocol.MetaPosition;
    const string LocalCommandKey = Gorynych.Acp.Hosting.GorynychProtocol.MetaLocalCommand;

    /// <summary>
    /// How many of the newest entries compaction never merges: a client on the resumable link
    /// resumes after one of them, which must still stand alone under its position.
    /// </summary>
    internal const int TailKept = 256;

    readonly string path;
    readonly string lockPath;
    readonly string revisionPath;
    bool revisionDirectoryReady;
    readonly int maxEntries;
    public const long DefaultMaxBytes = 32L * 1024 * 1024;
    public const long DefaultMaxJournalBytes = 128L * 1024 * 1024;
    // Rollback restores binaries. Enable the new writer only after the rollback target can read v2.
    internal const bool WriteV2RecordsByDefault = true;
    // Rollback requires a build that can read terminal deltas (PR #209 or later).
    internal const bool WriteTerminalDeltasByDefault = true;
    internal bool WriteTerminalDeltas { get; set; } = WriteTerminalDeltasByDefault;
    readonly bool writeV2Records;
    readonly long maxBytes;
    readonly long maxJournalBytes;
    readonly Lock gate = new();
    internal Action<IReadOnlyList<JsonNode>>? BeforeWrite { get; set; }
    internal Action? AfterReadForTests { get; set; }
    internal Action? AfterReplaceBackupForTests { get; set; }
    internal Action? BeforeReplacePublishForTests { get; set; }
    internal Action? MediaScanForTests { get; set; }
    internal Action? CompactionForTests { get; set; }
    internal Action? SharingContentionForTests { get; set; }
    internal Action? TurnPresenceChanged { get; set; }
    List<string>? lines;
    JournalUpdateFormat.Writer? encoder; // under gate and the file lease, for the current snapshot
    (Guid Incarnation, long Version)? loadedRevision;
    long loadedLength = -1;
    DateTime loadedWriteTime;
    bool activeTail;
    int mediaCount;
    long terminalCandidateBytes = -1; // bytes of candidate snapshots since the last rewrite
    bool turns;
    long last; // the newest entry's position; valid once loaded

    public SessionJournal(string path, int maxEntries, long maxBytes = DefaultMaxBytes, long maxJournalBytes = DefaultMaxJournalBytes)
        : this(path, maxEntries, WriteV2RecordsByDefault, maxBytes, maxJournalBytes) { }

    internal SessionJournal(string path, int maxEntries, bool writeV2Records, long maxBytes = DefaultMaxBytes, long maxJournalBytes = DefaultMaxJournalBytes)
    {
        this.path = path;
        this.writeV2Records = writeV2Records;
        this.maxEntries = Math.Max(16, maxEntries);
        this.maxBytes = maxBytes > 0 ? maxBytes : throw new ArgumentOutOfRangeException(nameof(maxBytes));
        this.maxJournalBytes = maxJournalBytes > 0 ? maxJournalBytes : throw new ArgumentOutOfRangeException(nameof(maxJournalBytes));
        var absolute = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) absolute = absolute.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(absolute));
        var slot = hash[0] % 64;
        var directory = Path.GetDirectoryName(absolute)!;
        lockPath = Path.Combine(directory, ".journal-locks", $"slot-{slot:D2}");
        revisionPath = Path.Combine(directory, ".journal-revisions", Convert.ToHexString(hash));
    }

    public int Count
    {
        get { lock (gate) { using var held = JournalLock(); return Load(held).Count; } }
    }

    /// <summary>
    /// True once compaction has dropped the journal's oldest entries, or a catch-up could not keep
    /// all that the agent's own history gained (<see cref="MarkTrimmed"/>). Kept in a marker file
    /// next to the journal, so it survives a restart without an entry that clients would be replayed.
    /// </summary>
    public bool Trimmed
    {
        get { lock (gate) return File.Exists(TrimmedPath); }
    }

    /// <summary>Marks the journal <see cref="Trimmed"/>: it misses a part of the session's history.</summary>
    public void MarkTrimmed() => MarkTrimmed(gap: false);

    // Empty .trimmed files mean ordinary retention. A hole inside the
    // retained history cannot be presented as a complete replay. Older
    // builds still see a trimmed journal. No input or ID is stored here.
    const string GapMarker = "missing-update";
    bool unmarkedGap;

    internal bool ReplayGap
    {
        get
        {
            lock (gate)
            {
                if (unmarkedGap) return true;
                var file = new FileInfo(TrimmedPath);
                return file.Exists && file.Length == GapMarker.Length && File.ReadAllText(TrimmedPath) == GapMarker;
            }
        }
    }

    internal void MarkReplayGap() => MarkTrimmed(gap: true);

    void MarkTrimmed(bool gap)
    {
        lock (gate)
        {
            if (shadow is null || shadowStopped)
            {
                WriteTrimmedMarker(gap);
                return;
            }
            JournalLease held;
            try { held = JournalLock(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                StopShadow(e);
                WriteTrimmedMarker(gap);
                return;
            }
            using (held)
            {
                var mirror = BeginShadow();
                try { WriteTrimmedMarker(gap); }
                catch { AbortShadow(mirror); throw; }
                FinishShadow(mirror, journal =>
                {
                    if (!Trimmed) throw new IOException("Primary trim marker was not written");
                    journal.EnsureShadowTrimmed(gap);
                });
            }
        }
    }

    internal static string TrimmedPathFor(string journal) => journal + ".trimmed";
    string TrimmedPath => TrimmedPathFor(path);

    /// <summary>True when the journal holds any part of a native turn: a message, a thought, a tool call or a plan, except local-command updates.</summary>
    public bool HasTurns
    {
        get
        {
            lock (gate)
            {
                using var held = JournalLock();
                Load(held);
                return turns;
            }
        }
    }

    static bool IsTurn(JsonNode? node) => node is JsonObject o && TurnKinds.Contains(JournalUpdateFormat.V1Kind(o) ?? "")
        && !(o["_meta"]?[LocalCommandKey] is JsonValue local && local.TryGetValue<bool>(out var isLocal) && isLocal);

    /// <summary>A message, thought or user message chunk: the updates that carry a <c>messageId</c>.</summary>
    public static bool IsChunkKind(string? kind) => kind is not null && ChunkKinds.Contains(kind);

    /// <summary>An update that only a turn produces: a message, a thought, a tool call or a plan.</summary>
    public static bool IsTurnKind(string? kind) => kind is not null && TurnKinds.Contains(kind);

    /// <summary>
    /// An <c>available_commands_update</c>: the session's state, which the service keeps apart
    /// (<see cref="SessionFeed.PublishCommandsAsync"/>) and no longer journals.
    /// </summary>
    public static bool IsCommands(JsonNode? update) => update is JsonObject o && (string?)o["sessionUpdate"] == "available_commands_update";

    /// <summary>How many entries the journal keeps at most; past it, it compacts.</summary>
    public int MaxEntries => maxEntries;

    public void Append(JsonNode update) => AppendMany([update]);

    /// <summary>
    /// Appends several updates with one write (and at most one compaction). Each gets its position
    /// in its <c>_meta</c> here, on the object passed, so what is sent after it carries it too.
    /// </summary>
    public void AppendMany(IReadOnlyList<JsonNode> updates) => AppendModel(updates);

    internal void AppendMany(IReadOnlyList<JsonNode> updates, JournalUpdateFormat.InsertionDetails? insertion) =>
        AppendModel(updates, insertion);

    // Return the committed in-memory rows for live v2 delivery even when the disk writer is v1.
    internal IReadOnlyList<JsonNode> AppendModel(IReadOnlyList<JsonNode> updates, JournalUpdateFormat.InsertionDetails? insertion = null) =>
        AppendCore(updates, insertion);

    IReadOnlyList<JsonNode> AppendCore(IReadOnlyList<JsonNode> updates, JournalUpdateFormat.InsertionDetails? insertion, long? committedPosition = null)
    {
        if (updates.Count == 0) return [];
        List<JsonNode> normalized;
        bool changed;
        lock (gate)
        {
            using var held = JournalLock();
            var all = Load(held);
            if (activeTail) throw new IOException("Journal has an incomplete append in progress");
            var hadTurns = turns;
            var mirror = BeginShadow();
            try
            {
                var priorCount = all.Count;
                PrepareBatch(updates, committedPosition);
                var writer = EncoderFor(all);
                normalized = updates.Select(u => ToV2(u, writer, insertion)).ToList();
                var added = SerializeRows(writeV2Records ? normalized : updates);
                all.AddRange(added);
                mediaCount += normalized.Sum(CountMedia);
                turns |= normalized.Any(IsTurn);
                BeforeWrite?.Invoke(updates);
                // Establish an incarnation once; ordinary appends do not change it.
                if (held.Revision is null) held.AdvanceRevision();
                var countExceeded = all.Count > maxEntries;
                var projectedBytes = Math.Max(0, loadedLength) + added.Sum(line => (long)Encoding.UTF8.GetByteCount(line) + 1);
                if (loadedLength <= 0) projectedBytes += Encoding.UTF8.GetPreamble().Length;
                if (WriteTerminalDeltas)
                {
                    if (terminalCandidateBytes < 0)
                        terminalCandidateBytes = all.Take(priorCount).Sum(line => line.Contains("\"gorynych/terminalProjection\"", StringComparison.Ordinal) && IsTerminalCandidate(TryParse(line)) ? (long)Encoding.UTF8.GetByteCount(line) + 1 : 0);
                    for (var i = 0; i < normalized.Count; i++)
                        if (IsTerminalCandidate(normalized[i])) terminalCandidateBytes += Encoding.UTF8.GetByteCount(added[i]) + 1L;
                }
                var terminalCandidate = WriteTerminalDeltas && terminalCandidateBytes >= maxBytes;
                var needsCompaction = countExceeded || projectedBytes > maxJournalBytes || (projectedBytes > maxBytes && (mediaCount > 0 || terminalCandidate));
                List<string>? compacted = null;
                var compactTrimmed = false;
                if (needsCompaction)
                {
                    var candidate = new List<string>(all);
                    var compactChanged = Compact(candidate, countExceeded, writeMarker: false, out compactTrimmed);
                    terminalCandidateBytes = 0;
                    if (countExceeded || compactChanged) compacted = candidate;
                }
                if (compacted is not null)
                {
                    if (!File.Exists(path))
                    {
                        // A first batch may already exceed a bound. CreateNew must fail rather
                        // than replace a journal created meanwhile by an older writer.
                        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                            FileShare.Read | FileShare.Delete, bufferSize: 8192);
                        WriteJournalLines(output, compacted);
                    }
                    else
                    {
                        // An older service can append without our lock. Deny its writes until the
                        // snapshot has been checked and the replacement completed.
                        var share = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None;
                        using var guard = OpenJournal(FileAccess.Read, share);
                        using var check = new StreamReader(guard, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                        if (!MatchesRendered(check, all, priorCount))
                            throw new IOException("Journal changed before compaction");
                        held.AdvanceRevision(); // compaction replaces the file
                        AtomicFile.ReplaceExistingLines(path, compacted, Encoding.UTF8);
                    }
                    if (compactTrimmed) WriteTrimmedMarker();
                    lines = compacted;
                    mediaCount = lines.Sum(line => CountMedia(TryParse(line)));
                    encoder = null; // forget entities that may no longer be on disk
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes(string.Concat(added.Select(l => l + "\n")));
                    // Emit the batch in one write; managed writers serialize position assignment and append.
                    using var output = new FileStream(path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                    if (output.Length == 0)
                    {
                        var preamble = Encoding.UTF8.GetPreamble();
                        var complete = new byte[preamble.Length + bytes.Length];
                        preamble.CopyTo(complete, 0);
                        bytes.CopyTo(complete, preamble.Length);
                        bytes = complete;
                    }
                    output.Write(bytes);
                }
                RememberVersion(held);
                if (mirror is not null && compacted is null && loadedLength != projectedBytes)
                {
                    // A legacy writer can bypass the lease and append alongside us. The
                    // primary keeps its normal behavior, but the pair can no longer agree.
                    StopShadow(new IOException("Primary length changed outside the mirrored append"));
                    mirror = null;
                }
            }
            catch
            {
                // The write may have failed before or after touching disk. Do not advertise the
                // speculative in-memory rows; the next read reconciles the actual journal.
                lines = null; encoder = null; loadedRevision = null; mediaCount = 0; terminalCandidateBytes = -1; last = 0; turns = false;
                AbortShadow(mirror);
                throw;
            }
            changed = hadTurns != turns;
            if (mirror is not null)
                FinishShadow(mirror, journal =>
                {
                    journal.AppendCore(updates, insertion, last);
                    if (Trimmed) journal.EnsureShadowTrimmed();
                }, (loadedLength, loadedWriteTime));
        }
        if (changed) TurnPresenceChanged?.Invoke();
        return normalized;
    }

    // Recovery belongs to the owning session. Routed previews can reuse all its IDs.
    // Keep ReadModel's snapshot and lock behavior, without a second v1 conversion.
    internal IEnumerable<JournalEvent> RootEvents(string sessionId)
    {
        var decoder = new JournalEventDecoder(sessionId);
        foreach (var row in ReadModel())
            if (JournalUpdateFormat.Route(row).Length == 0)
                yield return decoder.Decode(row);
    }

    internal string? InputPosition(string sessionId, string messageId, bool steered) =>
        RootEvents(sessionId).Where(e => e.MessageId == messageId && e.IsInput && e.IsSteeredInput == steered)
            .Select(e => FormatPosition(e.Position)).FirstOrDefault();

    /// <summary>The <c>messageId</c>s of steered messages the journal already holds, for recovery's one entry.</summary>
    public HashSet<string> SteeredMessageIds() => SteeredMessageIds("");

    internal HashSet<string> SteeredMessageIds(string sessionId) => RootEvents(sessionId)
        .Where(e => e.IsSteeredInput).Select(e => e.MessageId).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>The prompts whose end the journal has the mark of, even after trimming their start.</summary>
    public HashSet<string> EndMarkedPromptIds() => RootEvents("")
        .Where(e => e.Boundary == JournalBoundary.End).Select(e => e.PromptId).OfType<string>().ToHashSet(StringComparer.Ordinal);

    // V1 view for current clients and readers such as HistoryCatchUp. Keep the disk shape
    // private so its marker, metadata tombstones and generated legacy IDs do not reach them.
    public List<JsonNode> ReadAll()
    {
        lock (gate) return ProjectV1(ReadRaw());
    }

    internal JsonObject[] ReadModel()
    {
        lock (gate)
        {
            var reader = new JournalUpdateFormat.ModelReader();
            return ReadRaw().OfType<JsonObject>().Select(reader.Read).ToArray();
        }
    }

    // Called with the feed gate held. Hold only immutable lines across the network write:
    // appends, compaction and history replacement may mutate the journal while replay drains.
    internal ReplaySnapshot CaptureReplay()
    {
        lock (gate)
        {
            using var held = JournalLock();
            var snapshot = Load(held).ToArray();
            return new(last, snapshot);
        }
    }

    internal sealed class ReplaySnapshot(long position, string[] lines)
    {
        public long Position { get; } = position;

        public IEnumerable<JsonNode> V1()
        {
            var reader = new JournalUpdateFormat.V1Reader();
            var terminal = new JournalTerminalDelta();
            foreach (var line in lines)
                if (TryParse(line) is { } row) yield return reader.Project(terminal.Read(row));
        }

        internal IEnumerable<JournalEvent> Events(string sessionId)
        {
            var decoder = new JournalEventDecoder(sessionId);
            foreach (var row in Model()) yield return decoder.Decode(row);
        }

        public IEnumerable<JsonObject> Model()
        {
            var reader = new JournalUpdateFormat.ModelReader();
            var terminal = new JournalTerminalDelta();
            foreach (var line in lines)
                if (TryParse(line) is JsonObject row) yield return reader.Read((JsonObject)terminal.Read(row));
        }
    }

    List<JsonNode> ReadRaw()
    {
        if (ReadSnapshot() is { } snapshot) return snapshot;
        using var held = JournalLock();
        var terminal = new JournalTerminalDelta();
        return Load(held).Select(TryParse).OfType<JsonNode>().Select(terminal.Read).ToList();
    }

    static List<JsonNode> ProjectV1(IEnumerable<JsonNode> rows, long? after = null)
    {
        var reader = new JournalUpdateFormat.V1Reader();
        var projected = new List<JsonNode>();
        foreach (var row in rows)
        {
            var update = reader.Project(row);
            if (after is null || (PositionOf(update) > after && !IsCommands(update)))
                projected.Add(update);
        }
        return projected;
    }

    JournalUpdateFormat.Writer EncoderFor(List<string> rows)
    {
        if (encoder is not null) return encoder;
        var writer = new JournalUpdateFormat.Writer();
        var terminal = new JournalTerminalDelta();
        foreach (var line in rows)
            if (TryParse(line) is JsonObject row) writer.Observe((JsonObject)terminal.Read(row));
        return encoder = writer;
    }

    static JsonNode ToV2(JsonNode node, JournalUpdateFormat.Writer writer, JournalUpdateFormat.InsertionDetails? insertion = null) =>
        node is JsonObject update ? writer.Encode(update, insertion) : node;

    static List<string> SerializeRows(IEnumerable<JsonNode> rows) =>
        rows.Select(row => row.ToJsonString(LineOptions)).ToList();

    // The usual replay is a fresh, read-only snapshot: no process lock, repair or revision I/O.
    // Legacy/corrupt complete rows fall back to the guarded recovery path; an unfinished tail
    // is not part of this snapshot. A subsequent read starts at the file again and sees its end.
    List<JsonNode>? ReadSnapshot()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = FileVersion();
            List<string> rawLines;
            bool endsWithNewline;
            try
            {
                using var input = OpenJournal(FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, snapshot: true);
                using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                rawLines = ReadLines(reader, out endsWithNewline);
            }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
            // A sharing violation has already had its retry budget. Taking the stripe now
            // would wait on the writers without addressing the sharing conflict.
            catch (IOException e) when (!IsWindowsSharingViolation(e)) { return null; }
            AfterReadForTests?.Invoke();
            if (rawLines.Count > 0 && !endsWithNewline)
            {
                if (before != FileVersion() && attempt < 2) continue;
                // A valid but unterminated legacy row needs the existing guarded recovery.
                if (TryParse(rawLines[^1]) is not null) return null;
                rawLines.RemoveAt(rawLines.Count - 1);
            }
            var rows = new List<JsonNode>();
            long previous = 0;
            var commands = 0;
            foreach (var line in rawLines)
            {
                if (line.Length == 0) continue;
                var node = TryParse(line);
                if (node is null) return null;
                var position = PositionOf(node);
                if (position <= previous) return null;
                previous = position;
                if (IsCommands(node) && ++commands > 1) return null;
                rows.Add(node);
            }
            var terminal = new JournalTerminalDelta();
            return rows.Select(terminal.Read).ToList();
        }
        return null;
    }

    /// <summary>The newest entry's position, 0 for an empty journal.</summary>
    public long LastPosition
    {
        get
        {
            lock (gate)
            {
                using var held = JournalLock();
                Load(held);
                return last;
            }
        }
    }

    /// <summary>
    /// The entries after <paramref name="position"/>, oldest first, but the list of commands (the
    /// session's state, which a client gets apart). After a position compaction has dropped, what
    /// is left after it; after one past the end, nothing.
    /// </summary>
    public List<JsonNode> ReadAfter(long position)
    {
        lock (gate) return ProjectV1(ReadRaw(), position);
    }

    /// <summary>An entry's position (<c>_meta["gorynych/position"]</c>), 0 when it has none.</summary>
    public static long PositionOf(JsonNode? entry) =>
        entry?["_meta"]?[PositionKey] is JsonValue v && v.TryGetValue<string>(out var text) && long.TryParse(text, out var p) && p > 0 ? p : 0;

    /// <summary>Reads a position a client sends back; false for anything the journal never gave.</summary>
    public static bool TryParsePosition(string? text, out long position) =>
        long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out position);

    /// <summary>A position as clients get it: an opaque string.</summary>
    public static string FormatPosition(long position) => position.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Only the journal writer may introduce format hints. Repair of existing rows
    // uses SetPosition directly and must retain the stored discriminator.
    static void PrepareIncoming(JsonObject entry, long position)
    {
        entry.Remove(JournalUpdateFormat.Marker);
        SetPosition(entry, position);
    }

    void PrepareBatch(IReadOnlyList<JsonNode> entries, long? committedPosition)
    {
        // A shadow receives the already-positioned input, even if its own retained
        // history has a different byte cut or the replacement was empty.
        if (committedPosition is { } position)
        {
            last = position;
            return;
        }
        foreach (var entry in entries)
            if (entry is JsonObject row) PrepareIncoming(row, ++last);
    }

    static void SetPosition(JsonObject entry, long position)
    {
        if (entry["_meta"] is not JsonObject meta) entry["_meta"] = meta = [];
        meta[PositionKey] = FormatPosition(position);
    }

    /// <summary>
    /// A <c>_meta</c> without the position and the place in a host's stream, for comparing two
    /// entries' own <c>_meta</c>; null when nothing else is in it.
    /// </summary>
    static JsonObject? OwnMeta(JsonNode? meta)
    {
        if (meta is not JsonObject o) return null;
        if (!o.ContainsKey(PositionKey) && !o.ContainsKey(HostSeqKey)) return o.Count == 0 ? null : o;
        var copy = o.DeepClone().AsObject();
        copy.Remove(PositionKey);
        copy.Remove(HostSeqKey);
        return copy.Count == 0 ? null : copy;
    }

    const string HostSeqKey = Gorynych.Acp.Hosting.GorynychProtocol.MetaHostSeq;

    /// <summary>Reads a host's <c>"&lt;hostId&gt;/&lt;seq&gt;"</c>.</summary>
    public static bool TryParseHostSeq(string? text, out string hostId, out long number)
    {
        hostId = "";
        number = 0;
        var slash = text?.LastIndexOf('/') ?? -1;
        if (slash <= 0 || !long.TryParse(text!.AsSpan(slash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number))
            return false;
        hostId = text![..slash];
        return true;
    }

    // At idle unload use the rows the conductor actually had. Re-reading
    // a damaged file here could acknowledge a different transcript.
    internal string? UnloadDigest()
    {
        lock (gate)
        {
            if (lines is not { Count: > 0 } || activeTail || unmarkedGap ||
                loadedLength <= 0 || loadedLength > maxJournalBytes) return null;
            try { return ReplayGap ? null : UnloadHash(output => WriteJournalLines(output, lines)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    // Do not load, repair or compact an evicted session just to decide
    // whether the saved host cursor still describes this primary file.
    internal bool MatchesUnload(string digest)
    {
        lock (gate)
        {
            using var held = JournalLock();
            if (ReplayGap || !File.Exists(path)) return false;
            using var input = OpenJournal(FileAccess.Read, FileShare.Read, snapshot: true);
            return input.Length > 0 && input.Length <= maxJournalBytes && UnloadHash(input.CopyTo) == digest;
        }
    }

    // Ordinary prefix retention is allowed. Losing or gaining its marker
    // invalidates the comparison just like a change to the primary bytes.
    string UnloadHash(Action<Stream> write)
    {
        using var hash = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        output.WriteByte(Trimmed ? (byte)1 : (byte)0);
        write(output);
        output.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    /// <summary>The place in a host's stream of the newest entry from that host, 0 when it has none.</summary>
    public long LastHostSeq(string hostId)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var lines = Load(held);
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                if (!lines[i].Contains(hostId, StringComparison.Ordinal)) continue;
                if (TryParse(lines[i]) is { } entry && entry["_meta"]?[HostSeqKey] is JsonValue v && v.TryGetValue<string>(out var mark)
                    && TryParseHostSeq(mark, out var id, out var number) && id == hostId)
                    return number;
            }
            return 0;
        }
    }

    static JsonNode? TryParse(string line)
    {
        try { return JsonNode.Parse(line); }
        catch (JsonException) { return null; }
    }

    public void Delete() => Delete(shadowPath: null);

    internal void Delete(string? shadowPath)
    {
        lock (gate)
        {
            using var held = JournalLock();
            held.AdvanceRevision();
            lines = null;
            encoder = null;
            loadedRevision = null;
            terminalCandidateBytes = -1;
            turns = false;
            last = 0;
            mark = null;
            markRead = true;
            File.Delete(path);
            File.Delete(TrimmedPath);
            unmarkedGap = false;
            File.Delete(MarkPath);
            File.Delete(PromptReceiptPath);
            foreach (var kept in KeptHistories()) File.Delete(kept);
            held.RemoveRevisionAfterDelete();
            DeleteShadow(shadowPath);
        }
    }

    string MarkPath => path + ".native";
    string? mark;
    bool markRead;

    /// <summary>
    /// How far into the agent's own history the journal goes: the adapter's opaque mark
    /// (<c>gorynych/historyMark</c>), or null when none is known. Kept in a file next to the journal.
    /// </summary>
    public string? NativeMark
    {
        get
        {
            lock (gate)
            {
                if (!markRead)
                {
                    try { mark = File.Exists(MarkPath) ? File.ReadAllText(MarkPath, Encoding.UTF8) : null; }
                    catch (IOException) { mark = null; }
                    markRead = true;
                }
                return mark is { Length: > 0 } ? mark : null;
            }
        }
        set
        {
            lock (gate)
            {
                if (markRead && mark == value) return;
                if (value is null) File.Delete(MarkPath);
                else Gorynych.Acp.Hosting.AtomicFile.WriteAllText(MarkPath, value, Encoding.UTF8);
                mark = value;
                markRead = true;
            }
        }
    }

    /// <summary>How many earlier journals <see cref="Replace"/> keeps.</summary>
    public const int KeptHistoryCount = 3;

    /// <summary>The earlier journals <see cref="Replace"/> kept, oldest first.</summary>
    public IReadOnlyList<string> KeptHistories()
    {
        var dir = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, Path.GetFileName(path) + ".*.before").Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Replaces the journal with <paramref name="entries"/> (the agent's history imported again),
    /// keeping the one it replaces next to it as <c>&lt;journal&gt;.&lt;UTC time&gt;-&lt;n&gt;.before</c>, the
    /// last <see cref="KeptHistoryCount"/> of them. The new <paramref name="mark"/> and trimmed
    /// marker are written after publication, so a failed publication leaves them unchanged.
    /// <paramref name="trimmed"/>
    /// says that the entries are only the end of the history. Every entry gets a new position past
    /// the old ones, on the object passed: the clients get them all again as new.
    /// </summary>
    public void Replace(IEnumerable<JsonNode> entries, DateTimeOffset now, string? mark, bool trimmed) =>
        ReplaceCore(entries, now, mark, trimmed);

    void ReplaceCore(IEnumerable<JsonNode> entries, DateTimeOffset now, string? mark, bool trimmed,
        long? committedPosition = null, long floor = 0, string? expectedFile = null)
    {
        bool changed;
        lock (gate)
        {
            using var held = JournalLock();
            if (expectedFile is not null && FileDigestUnderLease() != expectedFile)
                throw new IOException("Journal changed while loading native history");
            var prior = Load(held);
            if (activeTail) throw new IOException("Journal has an incomplete append in progress");
            var hadTurns = turns;
            var mirror = BeginShadow();
            List<JsonNode> list;
            try
            {
                var exists = File.Exists(path);
                var share = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None;
                using var guard = exists ? OpenJournal(FileAccess.Read, share) : null;
                if (guard is not null)
                {
                    using var check = new StreamReader(guard, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    if (!MatchesReplacement(check, prior))
                        throw new IOException("Journal changed before replacement");
                }
                list = entries.ToList();
                if (expectedFile is not null)
                {
                    last = Math.Max(last, floor);
                    if (list.Count == 0 || last > long.MaxValue - list.Count)
                        throw new IOException("No safe journal position after replacement");
                }
                PrepareBatch(list, committedPosition);
                held.AdvanceRevision();
                if (guard is not null)
                {
                    // Copy the verified bytes from the guarded handle; do not reopen the file.
                    var stamp = $"{path}.{now.UtcDateTime:yyyyMMdd'T'HHmmssfff'Z'}";
                    var n = KeptHistories().Where(k => k.StartsWith(stamp + "-", StringComparison.Ordinal))
                        .Select(k => int.TryParse(k.AsSpan(stamp.Length + 1, k.Length - stamp.Length - 1 - ".before".Length), out var i) ? i + 1 : 0)
                        .DefaultIfEmpty(0).Max();
                    guard.Position = 0;
                    using (var backup = new FileStream($"{stamp}-{n:D3}.before", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        guard.CopyTo(backup);
                    AfterReplaceBackupForTests?.Invoke();
                    var kept = KeptHistories();
                    for (var i = 0; i < kept.Count - KeptHistoryCount; i++) File.Delete(kept[i]);
                }
                var writer = new JournalUpdateFormat.Writer();
                var normalized = list.Select(e => ToV2(e, writer)).ToList();
                var all = SerializeRows(writeV2Records ? normalized : list);
                turns = normalized.Any(IsTurn);
                Compact(all, all.Count > maxEntries, writeMarker: false, out var compactTrimmed);
                if (expectedFile is not null && compactTrimmed)
                    throw new IOException("Native history exceeds the journal limit");
                if (guard is not null) AtomicFile.ReplaceExistingLines(path, all, Encoding.UTF8);
                else
                {
                    // Publish the complete file at once, without overwriting a legacy writer
                    // that creates the journal after our check.
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192))
                            WriteJournalLines(output, all);
                        BeforeReplacePublishForTests?.Invoke();
                        if (OperatingSystem.IsWindows()) File.Move(temporary, path, overwrite: false);
                        else if (Link(temporary, path) != 0)
                            throw new IOException("Could not publish journal", new Win32Exception(Marshal.GetLastPInvokeError()));
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                if (mark is not null)
                {
                    AtomicFile.WriteAllText(MarkPath, mark, Encoding.UTF8);
                    this.mark = mark; markRead = true;
                }
                else if (expectedFile is not null)
                {
                    File.Delete(MarkPath);
                    this.mark = null;
                    markRead = true;
                }
                File.Delete(TrimmedPath);
                unmarkedGap = false;
                if (trimmed || compactTrimmed) WriteTrimmedMarker();
                lines = all;
                encoder = null;
                terminalCandidateBytes = 0;
                mediaCount = all.Sum(line => CountMedia(TryParse(line)));
                RememberVersion(held);
                changed = hadTurns != turns;
            }
            catch
            {
                lines = null; encoder = null; loadedRevision = null; mediaCount = 0; terminalCandidateBytes = -1; last = 0; turns = false;
                AbortShadow(mirror);
                throw;
            }
            if (mirror is not null)
                FinishShadow(mirror, journal =>
                {
                    journal.ReplaceCore(list, now, mark: null, trimmed, last);
                    if (Trimmed || trimmed) journal.EnsureShadowTrimmed();
                }, (loadedLength, loadedWriteTime));
        }
        if (changed) TurnPresenceChanged?.Invoke();
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string source, string destination);

    // Stripe serializes colliding journals. Their own revision files isolate cache invalidation.
    sealed class JournalLease(SharedFileLock stripe, FileStream journal, string revisionPath) : IDisposable
    {
        bool removeRevision;
        bool revisionRead;
        (Guid Incarnation, long Version)? revision;
        public (Guid Incarnation, long Version)? Revision
        {
            get
            {
                if (revisionRead) return revision;
                revisionRead = true;
                if (journal.Length != 24) return null;
                Span<byte> data = stackalloc byte[24];
                journal.Position = 0;
                journal.ReadExactly(data);
                var incarnation = new Guid(data[..16]);
                var version = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(data[16..]);
                return revision = incarnation == Guid.Empty || version <= 0 ? null : (incarnation, version);
            }
        }
        public void AdvanceRevision()
        {
            stripe.AdvanceRevision(); // invalidate older builds that cache the stripe revision
            var prior = Revision;
            var incarnation = prior?.Incarnation ?? Guid.NewGuid();
            var version = checked((prior?.Version ?? 0) + 1);
            Span<byte> data = stackalloc byte[24];
            incarnation.TryWriteBytes(data[..16]);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data[16..], version);
            journal.Position = 0;
            journal.Write(data);
            if (journal.Length != data.Length) journal.SetLength(data.Length);
            journal.Flush();
            revision = (incarnation, version);
            revisionRead = true;
        }
        public void RemoveRevisionAfterDelete() => removeRevision = true;
        public void Dispose()
        {
            try
            {
                journal.Dispose();
                // The stripe is still held, so no peer can open this revision until deletion ends.
                if (removeRevision)
                    try { File.Delete(revisionPath + ".lock"); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* keeping a revision is safe */ }
            }
            finally { stripe.Dispose(); }
        }
    }

    FileStream OpenRevision()
    {
        var directory = Path.GetDirectoryName(revisionPath)!;
        if (!revisionDirectoryReady)
        {
            Directory.CreateDirectory(directory);
            revisionDirectoryReady = true;
        }
        try { return new FileStream(revisionPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete); }
        catch (DirectoryNotFoundException)
        {
            Directory.CreateDirectory(directory);
            return new FileStream(revisionPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
    }

    JournalLease JournalLock()
    {
        var stripe = SharedFileLock.Acquire(lockPath);
        try { return new JournalLease(stripe, OpenRevision(), revisionPath); }
        catch { stripe.Dispose(); throw; }
    }

    static bool IsWindowsSharingViolation(IOException e) =>
        OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070020); // ERROR_SHARING_VIOLATION

    // On Unix .NET's advisory flock can collide with compaction's exclusive guard.
    // On Windows a snapshot can briefly collide with ReplaceFile's handle on the incoming file.
    // Retry that read directly so ordinary replay never queues behind a burst of compactions.
    FileStream OpenJournal(FileAccess access, FileShare share, bool snapshot = false)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            try { return new FileStream(path, FileMode.Open, access, share); }
            catch (IOException e) when ((OperatingSystem.IsWindows()
                ? snapshot && IsWindowsSharingViolation(e)
                : e.HResult == (OperatingSystem.IsMacOS() ? 35 : 11)) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            {
                SharingContentionForTests?.Invoke();
                Thread.Sleep(5);
            }
        }
    }

    (long Length, DateTime WriteTime) FileVersion()
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, default);
    }

    void RememberVersion(JournalLease held)
    {
        (loadedLength, loadedWriteTime) = FileVersion();
        loadedRevision = held.Revision;
    }

    static List<string> ReadLines(TextReader reader, out bool endsWithNewline)
    {
        var lines = new List<string>();
        var sb = new StringBuilder();
        var buffer = new char[8192];
        var ended = false;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c == '\n')
                {
                    lines.Add(sb.ToString());
                    sb.Clear();
                    ended = true;
                }
                else
                {
                    sb.Append(c);
                    ended = false;
                }
            }
        }
        if (sb.Length > 0) { lines.Add(sb.ToString()); ended = false; }
        endsWithNewline = ended;
        return lines;
    }

    static bool EqualsLine(StringBuilder sb, string expected)
    {
        if (sb.Length != expected.Length) return false;
        for (var i = 0; i < sb.Length; i++)
            if (sb[i] != expected[i]) return false;
        return true;
    }

    // Streams a file and compares it with the expected raw lines and terminator, without
    // materializing either side as one string.
    static bool MatchesLines(TextReader reader, int expectedCount, Func<int, string?> expected, bool expectedEndsWithNewline)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        var index = 0;
        var sawAny = false;
        var lastWasNewline = false;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                sawAny = true;
                if (c == '\n')
                {
                    if (index >= expectedCount || !EqualsLine(sb, expected(index) ?? "")) return false;
                    index++;
                    sb.Clear();
                    lastWasNewline = true;
                }
                else
                {
                    sb.Append(c);
                    lastWasNewline = false;
                }
            }
        }
        if (sb.Length > 0)
        {
            if (index >= expectedCount || !EqualsLine(sb, expected(index) ?? "")) return false;
            index++;
        }
        var expectedSawAny = expectedCount > 0 || expectedEndsWithNewline;
        return index == expectedCount && lastWasNewline == expectedEndsWithNewline && sawAny == expectedSawAny;
    }

    static bool MatchesRaw(TextReader reader, IReadOnlyList<string> lines, bool endsWithNewline) =>
        MatchesLines(reader, lines.Count, i => lines[i], endsWithNewline);

    // Matches string.Join("\n", lines.Take(count)) + "\n": an empty list renders as one newline.
    static bool MatchesRendered(TextReader reader, IReadOnlyList<string> lines, int count) =>
        count == 0
            ? MatchesLines(reader, 1, _ => "", expectedEndsWithNewline: true)
            : MatchesLines(reader, count, i => lines[i], expectedEndsWithNewline: true);

    static bool MatchesReplacement(TextReader reader, IReadOnlyList<string> prior)
    {
        if (prior.Count > 0) return MatchesRendered(reader, prior, prior.Count);
        // An empty prior file may also be written as a single newline.
        var buffer = new char[8];
        var count = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++)
                if (++count > 1 || buffer[i] != '\n') return false;
        return true;
    }

    static void WriteJournalLines(Stream output, IEnumerable<string> lines, bool includePreamble = true)
    {
        using var writer = new StreamWriter(output, includePreamble ? Encoding.UTF8 : new UTF8Encoding(false), 8192, leaveOpen: true);
        var any = false;
        foreach (var line in lines)
        {
            if (any) writer.Write('\n');
            writer.Write(line);
            any = true;
        }
        writer.Write('\n');
    }

    List<string> Load(JournalLease held, int retries = 0)
    {
        var revision = held.Revision;
        var version = FileVersion();
        if (lines is not null && revision is not null && loadedRevision == revision && (loadedLength, loadedWriteTime) == version) return lines;
        List<string> rawLines;
        bool endsWithNewline;
        try
        {
            using var stream = OpenJournal(FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            rawLines = ReadLines(reader, out endsWithNewline);
        }
        catch (FileNotFoundException) { rawLines = []; endsWithNewline = false; }
        catch (DirectoryNotFoundException) { rawLines = []; endsWithNewline = false; }
        AfterReadForTests?.Invoke();
        lines = [];
        encoder = null;
        last = 0;
        turns = false;
        activeTail = false;
        mediaCount = 0;
        terminalCandidateBytes = -1;
        loadedRevision = null;
        if (rawLines.Count == 0 && !endsWithNewline)
        {
            (loadedLength, loadedWriteTime) = version;
            loadedRevision = revision;
            return lines;
        }
        if (!endsWithNewline)
        {
            // A writer outside our lock may still own the file. Do not repair or cache its
            // partial tail: the newline commits the row, and a later read must see it.
            try { using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                activeTail = true;
                if (rawLines.Count > 0) rawLines.RemoveAt(rawLines.Count - 1);
                endsWithNewline = rawLines.Count > 0;
            }
        }
        var dropped = false;
        var lists = new List<int>();
        foreach (var l in rawLines)
        {
            if (l.Length == 0) continue;
            if (TryParse(l) is not { } node) { dropped = true; continue; } // a line torn by a crash
            // Validate the entire snapshot before any repair can rewrite the file.
            if (node is JsonObject record) JournalUpdateFormat.StoredFormatOf(record);
            turns |= IsTurn(node);
            if (IsCommands(node)) lists.Add(lines.Count);
            lines.Add(l);
            mediaCount += CountMedia(node);
        }
        // A journal written before the commands were kept as state has a list for every time the
        // session was opened; each replaced the one before, so only the last one is kept.
        if (lists.Count > 1)
        {
            var stale = lists.Take(lists.Count - 1).ToHashSet();
            lines = lines.Where((_, i) => !stale.Contains(i)).ToList();
            mediaCount = lines.Sum(line => CountMedia(TryParse(line)));
            dropped = true;
        }
        // Every entry has a position, growing in file order. A journal written before there were
        // positions, or by an older build after them, gets the missing ones here, once.
        var numbered = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (TryParse(lines[i]) is not { } node) continue;
            var position = PositionOf(node);
            if (position > last)
            {
                last = position;
                continue;
            }
            if (node is not JsonObject entry) continue;
            SetPosition(entry, ++last);
            lines[i] = entry.ToJsonString(LineOptions);
            numbered = true;
        }
        var repaired = false;
        if (!activeTail && (dropped || numbered || (rawLines.Count > 0 && !endsWithNewline)))
        {
            // An older writer does not take our lock. Hold a handle that denies writers through
            // both verification and replacement; Windows needs delete sharing for the rename.
            FileStream? guard = null;
            try
            {
                var share = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None;
                guard = new FileStream(path, FileMode.Open, FileAccess.Read, share);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { activeTail = true; }
            var changedSinceRead = false;
            if (guard is not null)
            {
                using (guard)
                {
                    using var check = new StreamReader(guard, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    changedSinceRead = !MatchesRaw(check, rawLines, endsWithNewline);
                    if (!changedSinceRead)
                    {
                        held.AdvanceRevision(); // invalidate other instances before replacing the file
                        AtomicFile.ReplaceExistingLines(path, lines, Encoding.UTF8);
                        repaired = true;
                    }
                }
            }
            if (changedSinceRead)
            {
                loadedRevision = null;
                if (retries >= 2)
                {
                    activeTail = true; // return the complete prefix without caching or rewriting it
                    return lines;
                }
                lines = null;
                return Load(held, retries + 1); // the old writer changed the snapshot; never rewrite it
            }
        }
        if (!activeTail)
        {
            // Remember the version observed before the read, not a later append by a writer
            // outside our lock. A later call will then reload instead of caching an old prefix.
            if (repaired) RememberVersion(held);
            else { (loadedLength, loadedWriteTime) = version; loadedRevision = revision; }
        }
        return lines;
    }

    static string? StringValue(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    // Only the ACP locations that actually contain ContentBlocks. Unknown update kinds and
    // malformed extension objects are opaque, including their content and metadata.
    static IEnumerable<JsonObject> ContentBlocks(JsonNode? node)
    {
        if (node is not JsonObject update) yield break;
        var updateKind = StringValue(update["sessionUpdate"]);
        if (updateKind is "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk" or
            "session_message_chunk" or "compaction_summary_chunk")
        {
            if (update["content"] is JsonObject block) yield return block;
        }
        else if (updateKind is "session_message" or "compaction_update")
        {
            var field = updateKind == "session_message" ? "content" : "summary";
            if (update[field] is JsonArray blocks)
                foreach (var item in blocks)
                    if (item is JsonObject block) yield return block;
        }
        else if (updateKind is "tool_call" or "tool_call_update" && update["content"] is JsonArray items)
            foreach (var item in items)
                if (item is JsonObject wrapper && StringValue(wrapper["type"]) == "content" &&
                    wrapper["content"] is JsonObject block) yield return block;
    }

    static IEnumerable<JsonObject> MediaBlocks(JsonNode? node) => ContentBlocks(node).Where(IsMedia);

    static bool IsEvictedMedia(JsonObject block) =>
        block["_meta"] is JsonObject meta && meta["gorynych/mediaEvicted"] is JsonValue flag &&
        flag.TryGetValue<bool>(out var evicted) && evicted;

    internal static bool HasEvictedMedia(JsonObject update) => ContentBlocks(update).Any(IsEvictedMedia);

    // Normalize the replay only at positions where the stored block was evicted. The other
    // blocks must still compare in full, even when they have the same size as a replacement.
    internal static void NormalizeMediaForDedup(JsonObject stored, JsonObject replay)
    {
        var saved = ContentBlocks(stored).ToArray();
        var incoming = ContentBlocks(replay).ToArray();
        if (saved.Length != incoming.Length) return;
        for (var i = 0; i < saved.Length; i++)
            if (IsEvictedMedia(saved[i]) && IsMedia(incoming[i])) EvictMediaBlock(incoming[i]);
        incoming = ContentBlocks(replay).ToArray();
        for (var i = 0; i < saved.Length; i++)
            if (IsEvictedMedia(saved[i]) && saved[i]["_meta"]?["gorynych/mediaBytes"] is null &&
                IsEvictedMedia(incoming[i]) && incoming[i]["_meta"] is JsonObject meta)
                meta.Remove("gorynych/mediaBytes");
    }

    static bool IsMedia(JsonObject block) => StringValue(block["type"]) is "image" or "audio" &&
        block["data"] is JsonValue value && value.TryGetValue<string>(out _);

    static int CountMedia(JsonNode? node)
    {
        try { return MediaBlocks(node).Count(); }
        catch (Exception) { return 0; } // malformed extension content is never media
    }

    bool EvictMedia(List<string> all)
    {
        try { return EvictMediaCore(all); }
        catch (Exception) { return false; } // Unexpected journal content must not break appends.
    }

    bool EvictMediaCore(List<string> all)
    {
        MediaScanForTests?.Invoke();
        var size = Encoding.UTF8.GetPreamble().Length + all.Sum(line => (long)Encoding.UTF8.GetByteCount(line) + 1);
        var changed = false;
        for (var i = 0; i < all.Count && size > maxBytes; i++)
        {
            try
            {
                if (TryParse(all[i]) is not JsonObject update) continue;
                while (size > maxBytes && MediaBlocks(update).FirstOrDefault() is { } media)
                {
                    EvictMediaBlock(media);
                    var next = update.ToJsonString(LineOptions);
                    size += Encoding.UTF8.GetByteCount(next) - Encoding.UTF8.GetByteCount(all[i]);
                    all[i] = next;
                    changed = true;
                }
            }
            catch (Exception) { /* An unexpected block remains untouched in the journal. */ }
        }
        return changed;
    }

    static void EvictMediaBlock(JsonObject obj)
    {
        var kind = StringValue(obj["type"])!;
        var data = StringValue(obj["data"])!;
        var bytes = System.Buffers.Text.Base64.IsValid(data, out var decoded) ? decoded : (long)data.Length * 3 / 4;
        var mime = StringValue(obj["mimeType"]) ?? "unknown";
        var length = bytes switch
        {
            < 1000 => $"{bytes} B",
            < 1_000_000 => $"{(bytes / 1000d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} KB",
            _ => $"{(bytes / 1_000_000d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} MB",
        };
        var placeholder = new JsonObject { ["type"] = "text", ["text"] = $"[{kind} {mime}, {length}, removed from history to save space]" };
        if (obj["annotations"] is { } annotations) placeholder["annotations"] = annotations.DeepClone();
        var meta = obj["_meta"] is JsonObject oldMeta ? oldMeta.DeepClone().AsObject() : new JsonObject();
        meta["gorynych/mediaEvicted"] = true;
        meta["gorynych/mediaBytes"] = bytes;
        if (obj["uri"] is { } uri) meta["gorynych/originalUri"] = uri.DeepClone();
        placeholder["_meta"] = meta;
        if (obj.Parent is JsonObject parent) parent[obj.GetPropertyName()] = placeholder;
        else if (obj.Parent is JsonArray parentArray) parentArray[parentArray.IndexOf(obj)] = placeholder;
        else throw new InvalidOperationException("Media block has no content parent");
    }

    /// <summary>
    /// Rewrites the in-memory rows in order: merge text chunks and collapse superseded tool-call
    /// snapshots, evict old media, trim by entry count, then trim by total bytes.
    /// </summary>
    bool Compact(List<string> all, bool countTriggered, bool writeMarker, out bool trimmed)
    {
        CompactionForTests?.Invoke();
        var changed = MergeTextAndCollapseTools(all);
        changed |= EvictMedia(all);
        trimmed = false;
        var keep = maxEntries * 3 / 4;
        if ((countTriggered && all.Count > keep) || all.Count > maxEntries)
        {
            var drop = Math.Min(all.Count - keep, all.Count - 1);
            if (drop > 0)
            {
                RewriteTerminalLines(all, drop, WriteTerminalDeltas);
                trimmed = true;
                changed = true;
            }
        }
        // Encode after count trimming so the first retained snapshot is always a base.
        if (WriteTerminalDeltas || HasTerminalDeltas(all)) changed |= RewriteTerminalLines(all, 0, WriteTerminalDeltas);
        while (true)
        {
            var beforeTrim = new List<string>(all);
            if (!TrimByBytes(all)) break;
            var drop = beforeTrim.Count - all.Count;
            RewriteTerminalLines(beforeTrim, drop, WriteTerminalDeltas);
            all.Clear();
            all.AddRange(beforeTrim);
            trimmed = true;
            changed = true;
        }
        if (trimmed && writeMarker) WriteTrimmedMarker();
        return changed;
    }

    static bool IsTerminalCandidate(JsonNode? row)
    {
        if (row is not JsonObject obj || obj["_meta"] is not JsonObject meta ||
            meta[SessionFeed.TerminalProjection] is not JsonObject projection ||
            !JournalTerminalDelta.IsTrue(projection["delta"]) || JournalTerminalDelta.IsTrue(projection["replace"]) ||
            meta["terminal_output"]?["data"] is not JsonValue data || !data.TryGetValue<string>(out _)) return false;
        return true;
    }

    static bool HasTerminalDeltas(List<string> lines) =>
        lines.Any(line => line.Contains("\"gorynych/journalTerminalDelta\"", StringComparison.Ordinal));

    // Decode and re-encode one row at a time; discarded rows still feed the decoder so
    // the first retained row becomes a base without retaining expanded snapshots in RAM.
    static bool RewriteTerminalLines(List<string> lines, int drop, bool encode)
    {
        if (!encode && !HasTerminalDeltas(lines))
        {
            if (drop > 0) lines.RemoveRange(0, drop);
            return drop > 0;
        }
        var decoder = new JournalTerminalDelta();
        var encoder = new JournalTerminalDelta();
        var changed = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (TryParse(lines[i]) is not { } row) continue;
            var wasEncoded = row is JsonObject obj && obj["_meta"] is JsonObject meta && meta.ContainsKey(JournalTerminalDelta.Marker);
            row = decoder.Read(row);
            if (i < drop) continue;
            if (!encode && !wasEncoded) encoder.Observe(row);
            var transformed = (encode || wasEncoded ? encoder.Write(row) : row).ToJsonString(LineOptions);
            if (transformed != lines[i]) { lines[i] = transformed; changed = true; }
        }
        if (drop > 0) { lines.RemoveRange(0, drop); changed = true; }
        return changed;
    }

    bool MergeTextAndCollapseTools(List<string> all)
    {
        // Merge streamed text chunks; that alone usually shrinks a journal a lot. The newest
        // entries stay as they are, so a client resuming after one finds it under its position.
        var mergeable = all.Count - Math.Min(TailKept, maxEntries / 4);
        var merged = new List<string>(all.Count);
        JsonObject? pending = null;
        var mergedAny = false;
        for (var i = 0; i < all.Count; i++)
        {
            var line = all[i];
            var node = i < mergeable ? TryParse(line) as JsonObject : null;
            if (pending is not null && node is not null && TryMerge(pending, node)) { mergedAny = true; continue; }
            if (pending is not null) merged.Add(pending.ToJsonString(LineOptions));
            pending = node is not null && IsTextChunk(node) ? node : null;
            if (pending is null) merged.Add(line);
        }
        if (pending is not null) merged.Add(pending.ToJsonString(LineOptions));
        // ACP replaces content and rawOutput whole: an older update of the same tool call that
        // sets a field a newer update sets again carries nothing a client can see. Keep the row
        // and its position, and keep the newest occurrence of each field. IDs are scoped per
        // routed session, and a tool_call starts a new call even if it reuses an earlier ID.
        var seen = new Dictionary<(string Route, string Id), int>();
        var collapsedAny = false;
        for (var i = merged.Count - 1; i >= 0; i--)
        {
            if (TryParse(merged[i]) is not JsonObject row) continue;
            var kind = JournalUpdateFormat.V1Kind(row);
            if (kind is not ("tool_call" or "tool_call_update")) continue;
            if (StringValue(row["toolCallId"]) is not { Length: > 0 } id) continue;
            var key = (JournalUpdateFormat.Route(row), id);
            var flags = seen.GetValueOrDefault(key);
            var changed = false;
            if (row.ContainsKey("content"))
            {
                if ((flags & 1) != 0) { row.Remove("content"); changed = true; }
                else flags |= 1;
            }
            if (row.ContainsKey("rawOutput"))
            {
                if ((flags & 2) != 0) { row.Remove("rawOutput"); changed = true; }
                else flags |= 2;
            }
            if (changed)
            {
                merged[i] = row.ToJsonString(LineOptions);
                collapsedAny = true;
            }
            if (kind == "tool_call") seen.Remove(key);
            else if (flags != 0) seen[key] = flags;
        }
        if (!mergedAny && !collapsedAny) return false;
        all.Clear();
        all.AddRange(merged);
        return true;
    }

    bool TrimByBytes(List<string> all)
    {
        var size = Encoding.UTF8.GetPreamble().Length + all.Sum(line => (long)Encoding.UTF8.GetByteCount(line) + 1);
        if (size <= maxJournalBytes) return false;
        var drop = 0;
        while (drop < all.Count - 1 && size > maxJournalBytes)
        {
            size -= Encoding.UTF8.GetByteCount(all[drop]) + 1;
            drop++;
        }
        if (drop == 0) return false;
        all.RemoveRange(0, drop);
        return true;
    }

    void WriteTrimmedMarker(bool gap = false)
    {
        if (gap)
        {
            unmarkedGap = true;
            AtomicFile.WriteAllText(TrimmedPath, GapMarker);
            unmarkedGap = false;
            return;
        }
        // Another journal instance may have recorded a gap since the
        // existence check. Never truncate its marker for ordinary retention.
        try
        {
            if (!File.Exists(TrimmedPath))
                File.Open(TrimmedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read).Dispose();
        }
        catch (IOException) { }
    }

    static bool IsTextChunk(JsonObject o) =>
        ChunkKinds.Contains(StringValue(o["sessionUpdate"]) ?? "") && o["content"] is JsonObject content &&
        StringValue(content["type"]) == "text" &&
        (content["_meta"] is not JsonObject meta || meta["gorynych/mediaEvicted"] is null);

    /// <summary>
    /// Merges <paramref name="next"/> into <paramref name="into"/> when both are text chunks of one
    /// message: the same kind, the same <c>messageId</c> and the same <c>_meta</c> but the position (a
    /// message from the agent's own history has <c>gorynych/origin: native</c> on every chunk). Chunks
    /// without an ID are never merged, since nothing says that two of them belong to one message (the
    /// service gives every chunk it publishes an ID; only journals written before it did lack them).
    /// The merged entry stands at the position of its last part.
    /// </summary>
    static bool TryMerge(JsonObject into, JsonObject next)
    {
        if (!IsTextChunk(next)) return false;
        if ((string?)into["sessionUpdate"] != (string?)next["sessionUpdate"]) return false;
        if ((string?)into["messageId"] is not { } id || (string?)next["messageId"] != id) return false;
        // The journal may be the only cursor source after a crash. A merged row
        // has room for one host stamp, so never discard another host's watermark.
        var priorStamp = into["_meta"]?[HostSeqKey];
        var nextStamp = next["_meta"]?[HostSeqKey];
        if (priorStamp is not null || nextStamp is not null)
        {
            if (!TryParseHostSeq(StringValue(priorStamp), out var priorHost, out var priorNumber) ||
                !TryParseHostSeq(StringValue(nextStamp), out var nextHost, out var nextNumber) ||
                priorHost != nextHost || nextNumber < priorNumber) return false;
        }
        if (!JsonNode.DeepEquals(OwnMeta(into["_meta"]), OwnMeta(next["_meta"]))) return false;
        into["content"]!["text"] = (string?)into["content"]!["text"] + (string?)next["content"]!["text"];
        if (PositionOf(next) is > 0 and var position) SetPosition(into, position);
        JournalUpdateFormat.CopyFormat(into, next);
        // And at its last part's place in a host's stream, which a host that comes back sends what follows.
        if (next["_meta"]?[HostSeqKey]?.DeepClone() is { } hostSeq && into["_meta"] is JsonObject meta) meta[HostSeqKey] = hostSeq;
        return true;
    }

    /// <summary>A file name for a session ID that may contain characters a file system rejects.</summary>
    public static string FileNameFor(string sessionId)
    {
        var safe = new string(sessionId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (safe.Length > 80) safe = safe[..80];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..8].ToLowerInvariant();
        return $"{safe}.{hash}.jsonl";
    }
}
