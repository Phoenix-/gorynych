using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal readonly record struct NativeScope(string Adapter, string Root);
internal enum NativeCommitResult { Committed, Unchanged, Conflict, Gap }

internal interface INativeIngressStore
{
    NativeIngress.Cursor? ReadCheckpoint(NativeScope scope);

    // Compare expected and commit the entire batch with Next atomically.
    // A conflict invalidates the batch. A gap requires an independent base.
    NativeCommitResult TryCommit(NativeScope scope, NativeIngress.Cursor? expected,
        NativeIngress.Batch batch, string hostId);
}

/// <summary>One adapter connection, before compatibility conversion. A cursor
/// only describes this retained window. It cannot acknowledge durable delivery.</summary>
internal sealed partial class NativeIngress
{
    internal readonly record struct Cursor(Guid Connection, string Root, long Position);
    internal sealed record Batch(Cursor Next, bool Gap, IReadOnlyList<NativeSessionUpdate> Updates)
    {
        internal NativeRangeProof? Proof { get; init; }
        // Optional observation boundary, never a recovery checkpoint.
        internal long? DiagnosticAfter { get; init; }
        internal bool ResumePending { get; init; }
        internal string? GapReason { get; init; }
    }
    // Only the transcript returned by a successful resume from start. This is
    // not an installable snapshot of live sessions or service-owned evidence.
    internal sealed record ReplaySlice(Cursor End, IReadOnlyList<NativeSessionUpdate> History);
    sealed record Entry(string Session, string? Owner, bool History, Guid? Interval, string? Json, int Bytes)
    {
        internal string? Boundary { get; init; }
        internal long? AcceptedAt;
        internal bool AcceptedReplay => AcceptedAt.HasValue;
        internal long? ReplayEnd;
        internal NativeSessionUpdate Decode() => new(Session, Owner, JsonNode.Parse(Json!)!.AsObject())
            { History = this.History, ForegroundInterval = Interval };
    }

    int claimed;
    internal NativeIngress Claim()
    {
        if (Interlocked.Exchange(ref claimed, 1) != 0)
            throw new InvalidOperationException("Native retention belongs to one upstream connection.");
        return this;
    }

    readonly object gate = new();
    readonly Guid connection = Guid.NewGuid();
    internal Guid ConnectionId => connection;
    internal bool TracksPublication => publicationPositions is not null;
    readonly Queue<Entry> retained = new();
    readonly int maxEntries, maxBytes;
    long position, bytes;

    // Inclusive high-water marks of discarded rows, charged to the same
    // owner used by Read. Dropping evidence must only make us stricter.
    internal const int MaxLossRoots = 256;
    readonly Dictionary<string, long> lostThrough = new(StringComparer.Ordinal);
    long unknownThrough;
    // Keep only the small start marker, even when replay exceeds the window.
    readonly Dictionary<string, Entry> resumes = new(StringComparer.Ordinal);

    void Evict()
    {
        var at = position - retained.Count + 1;
        var entry = retained.Dequeue();
        bytes -= entry.Bytes;
        var root = entry.Owner ?? entry.Session;
        if (root.Length > 512)
        {
            unknownThrough = at;
            return;
        }
        if (lostThrough.Count == MaxLossRoots && !lostThrough.ContainsKey(root))
        {
            var oldest = lostThrough.MinBy(pair => pair.Value);
            unknownThrough = Math.Max(unknownThrough, oldest.Value);
            lostThrough.Remove(oldest.Key);
        }
        lostThrough[root] = at;
    }

    // Only the discarded prefix needs proof. The retained suffix is
    // filtered below, including explicit boundaries. Called under gate.
    string? Missing(string root, long after)
    {
        if (after < 0 || after > position) return "invalid-position";
        if (after < lostThrough.GetValueOrDefault(root)) return "root-eviction";
        if (after < unknownThrough) return "unknown-eviction";
        return null;
    }

    // Test opt-in. Unlike the rolling cut reducer, this retains only one
    // predecessor per tracked root even after the cut exceeds its budget.
    internal sealed record PublicationStep(long After, Cursor Next);
    readonly Dictionary<string, long>? publicationPositions;

    internal NativeIngress(int maxEntries, int maxBytes, bool trackPublication = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (trackPublication) publicationPositions = new(StringComparer.Ordinal);
        this.maxEntries = maxEntries;
        this.maxBytes = maxBytes;
    }

    internal PublicationStep? Append(NativeSessionUpdate update)
    {
        // Freeze before the projection can mutate the patch. No external callbacks or I/O.
        string json;
        try { json = update.Update.ToJsonString(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            Retain(update, null, "serialization");
            return null;
        }
        Retain(update, json, out var step);
        return step;
    }

    // A close and reopen can reuse every entity ID on the same connection.
    internal void Forget(string root) => Retain(new(root, null, new()), null, "close");

    // The marker consumes a position and shares the window's eviction budget.
    // Success can arrive after live updates. Mark the original start, never
    // the position at which the RPC response happened to be processed.
    internal Action BeginReplay(string root)
    {
        var marker = Retain(new(root, null, new()), null, "resume");
        return () =>
        {
            if (marker is not null)
                lock (gate) marker.AcceptedAt ??= position;
        };
    }

    internal ReplaySlice? ReadReplay(string root)
    {
        Entry[] rows;
        long floor;
        int start;
        lock (gate)
        {
            rows = retained.ToArray();
            floor = position - rows.Length;
            start = Array.FindLastIndex(rows, e => e.Session == root && e.Json is null);
            if (start < 0 || !resumes.TryGetValue(root, out var marker) ||
                !ReferenceEquals(marker, rows[start]) || marker.ReplayEnd is not long end ||
                marker.AcceptedAt is not long accepted || end > accepted) return null;
        }
        var history = new List<NativeSessionUpdate>();
        for (var i = start + 1; i < rows.Length; i++)
        {
            var entry = rows[i];
            if ((entry.Owner ?? entry.Session) != root) continue;
            if (entry.Owner is not null || entry.Json is null) return null;
            var row = entry.Decode();
            var kind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
            if (kind == "replay_complete")
                return history.Count == 0 ? null : new(new(connection, root, floor + i + 1), history);
            if (!row.History || string.IsNullOrWhiteSpace(kind) || kind == "state_update" ||
                SubagentRouting.Announcement(row.Update) is not null) return null;
            history.Add(row);
        }
        return null;
    }

    // A local structural check, never a cursor or proof of producer retention.
    internal enum ResumeCoverage { Unconfirmed, Evicted, Empty, Child, MissingBase, Unsupported, MissingState, RootProjection }

    internal static (string? Initial, string? Key, string? Field) ReplayFields(string? kind) =>
        kind switch
        {
            "user_message" or "user_message_chunk" => ("user_message", "messageId", "content"),
            "agent_message" or "agent_message_chunk" => ("agent_message", "messageId", "content"),
            "agent_thought" or "agent_thought_chunk" => ("agent_thought", "messageId", "content"),
            "tool_call_update" or "tool_call_content_chunk" => ("tool_call_update", "toolCallId", "content"),
            "terminal_update" or "terminal_output_chunk" => ("terminal_update", "terminalId", "output"),
            _ => (null, null, null)
        };

    internal ResumeCoverage InspectResume(string root)
    {
        Entry[] rows;
        lock (gate)
        {
            if (!resumes.TryGetValue(root, out var marker) || marker.AcceptedAt is not long accepted ||
                marker.ReplayEnd is not long end || end > accepted) return ResumeCoverage.Unconfirmed;
            var window = retained.ToArray();
            int start = Array.FindIndex(window, e => ReferenceEquals(e, marker));
            if (start < 0) return ResumeCoverage.Evicted;
            rows = window[(start + 1)..(int)(accepted - (position - window.Length))];
        }

        var projection = new Projection(root);
        var bases = new HashSet<(string Kind, string Id)>();
        bool history = true, nonempty = false;
        foreach (var entry in rows)
        {
            if ((entry.Owner ?? entry.Session) != root) continue;
            if (entry.Json is null) return ResumeCoverage.Unsupported;
            var patch = entry.Decode().Update;
            var kind = UpdateMetadata.Text(patch["sessionUpdate"]);
            if (entry.Owner != null || kind == "subagent_update") return ResumeCoverage.Child;
            if (kind == "replay_complete") { history = false; continue; }
            if (entry.History != history) return ResumeCoverage.Unsupported;
            if (history)
            {
                if (kind == "state_update") return ResumeCoverage.Unsupported;
                // Replay chunks need a replacement for their own entity first.
                var (entity, id, field) = ReplayFields(kind);
                if (entity is null || UpdateMetadata.Text(patch[id!]) is not { Length: > 0 } key)
                    return ResumeCoverage.Unsupported;
                if (kind!.EndsWith("_chunk", StringComparison.Ordinal))
                {
                    if (!bases.Contains((entity, key))) return ResumeCoverage.MissingBase;
                }
                else if (patch[field!] is not null) bases.Add((entity, key));
                nonempty = true;
            }
            if (!projection.Apply(entry with { History = false }, patch, opening: false))
                return ResumeCoverage.Unsupported;
        }
        if (!nonempty) return ResumeCoverage.Empty;
        return projection.Complete ? ResumeCoverage.RootProjection : ResumeCoverage.MissingState;
    }

    Entry? Retain(NativeSessionUpdate update, string? json, string boundary) =>
        Retain(update, json, out _, boundary);

    Entry? Retain(NativeSessionUpdate update, string? json, out PublicationStep? step, string? boundary = null)
    {
        step = null;
        var size = (long)Encoding.UTF8.GetByteCount(json ?? "") + Encoding.UTF8.GetByteCount(update.SessionId)
            + Encoding.UTF8.GetByteCount(update.OwnerSessionId ?? "");
        lock (gate)
        {
            if (size > maxBytes)
            {
                json = null;
                boundary = "oversized";
            }
            if (json is null)
            {
                // A failed patch still consumes exactly one stream position.
                // Keep only the owner so unrelated readers retain their rows.
                var root = update.OwnerSessionId ?? update.SessionId;
                size = Encoding.UTF8.GetByteCount(root);
                if (size > maxBytes)
                {
                    Discontinue();
                    unknownThrough = position;
                    return null;
                }
                update = new(root, null, new());
            }
            while (retained.Count >= maxEntries || bytes + size > maxBytes) Evict();
            var entry = new Entry(update.SessionId, update.OwnerSessionId, update.History,
                update.ForegroundInterval, json, (int)size) { Boundary = boundary };
            var owner = entry.Owner ?? entry.Session;
            if (boundary == "resume")
            {
                if (owner.Length <= 512 && (resumes.Count < MaxLossRoots || resumes.ContainsKey(owner)))
                    resumes[owner] = entry;
            }
            else if (boundary == "close") resumes.Remove(owner);
            else if (entry.Owner is null && UpdateMetadata.Text(update.Update["sessionUpdate"]) == "replay_complete" &&
                resumes.TryGetValue(owner, out var marker))
            {
                if (marker.ReplayEnd != null || marker.AcceptedReplay) resumes.Remove(owner);
                else marker.ReplayEnd = position + 1;
            }
            if (publicationPositions is { } positions)
            {
                if (boundary != null || entry.History) positions.Remove(owner);
                else if (positions.TryGetValue(owner, out var after))
                {
                    positions[owner] = position + 1;
                    step = new(after, new(connection, owner, position + 1));
                }
            }
            Observe(entry, update.Update);
            retained.Enqueue(entry);
            bytes += size;
            position++;
            return entry;
        }
    }

    void Discontinue()
    {
        resumes.Clear();
        projections.Clear();
        publicationPositions?.Clear();
        retained.Clear();
        bytes = 0;
        position++;
    }

    internal Batch Read(string root, Cursor? after = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Entry[] rows;
        Cursor next;
        long? diagnosticAfter = null;
        bool pending = false;
        lock (gate)
        {
            next = new(connection, root, position);
            var start = after.GetValueOrDefault(new(connection, root, 0));
            var floor = position - retained.Count;
            var reason = start.Connection != connection ? "connection" :
                start.Root != root ? "root" : Missing(root, start.Position);
            if (resumes.TryGetValue(root, out var resume))
            {
                pending = !resume.AcceptedReplay;
                if (!pending) diagnosticAfter = resume.ReplayEnd;
            }
            if (reason != null) return new(next, true, [])
                { GapReason = reason, DiagnosticAfter = diagnosticAfter, ResumePending = pending };
            rows = retained.Skip((int)Math.Max(0, start.Position - floor))
                .Where(e => (e.Owner ?? e.Session) == root).ToArray();
        }
        if (rows.FirstOrDefault(e => e.Json is null) is { } marker)
            return new(next, true, [])
                { GapReason = marker.Boundary, DiagnosticAfter = diagnosticAfter, ResumePending = pending };
        return new(next, false, rows.Select(e => e.Decode()).ToArray()) { DiagnosticAfter = diagnosticAfter };
    }
}
