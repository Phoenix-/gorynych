namespace Gorynych.Service;

// The original snapshot probes share a bounded allowance of entry
// references. The pilot sends pages during the opening via Relay instead.
// Both paths use the same live ring after the adapter reply.
internal sealed partial class NativeIngress
{
    internal const int FollowMaxRows = 65536, FollowMaxBytes = 64 << 20;
    internal const int PageRows = 256, PageBytes = 512 << 10;
    internal sealed record Page(Batch Batch, long Through, Task<bool>? Changed)
    {
        internal bool Paced { get; init; }
    }

    sealed class Opening(Cursor start, Entry marker)
    {
        internal bool Accepted => marker.AcceptedReplay;
        internal readonly Cursor Start = start;
        internal Cursor Next = start;
        internal readonly Queue<(long Position, Entry Row)> Rows = [];
        internal long Bytes;
        internal long? Reply;
        internal string? Answer;
    }

    // A failed reader may release only its own unread pages. The original
    // start stays stable across page advances, unlike the next read cursor.
    internal void DiscardOpening(Cursor start)
    {
        lock (gate)
            if (follows.GetValueOrDefault(start.Root)?.Pending?.Start == start)
                RemoveFollow(start.Root);
    }

    // Only the ordered upstream reader sees this instant. Later live rows
    // must not fill a hole in the snapshot promised by the adapter reply.
    internal bool SealFollowReply(Cursor after)
    {
        lock (gate)
        {
            if (follows.GetValueOrDefault(after.Root)?.Pending is not { Reply: null } pending ||
                pending.Next != after) return false;
            pending.Reply = position;
            return true;
        }
    }

    // A replay marker invalidates only its own root. Once an opening has
    // completed, retain the position of its last evicted event, including
    // child events. This lets a quiet tab cross an eviction solely due to
    // other roots, without granting a general-purpose or input cursor.
    sealed class FollowState(Cursor start, Entry? marker)
    {
        internal Opening? Pending = marker is null ? null : new(start, marker);
        internal Retake? Completed;
        internal bool PeerQuiet;
        // A cancelled reader can leave its upstream resume in flight.
        // Keep the write barrier on this opening until the ordered reply.
        internal Relay? Refreshing;
        internal LiveWindow? Window;
        internal long Floor = start.Position;
    }

    readonly Dictionary<string, FollowState> follows = new(StringComparer.Ordinal);
    int pendingRows;
    long pendingBytes;

    void RemoveFollow(string root)
    {
        if (!follows.Remove(root, out var state)) return;
        state.Window?.Resume();
        if (state.Pending is { } pending)
        {
            pendingRows -= pending.Rows.Count;
            pendingBytes -= pending.Bytes;
        }
    }

    void Evicted(Entry row, long at)
    {
        if (!follows.TryGetValue(row.Owner ?? row.Session, out var state)) return;
        state.Floor = Math.Max(state.Floor, at);
        if (state.Completed is { } saved && saved.Start.Position <= at) state.Completed = null;
    }

    bool OnlyOtherRootsEvicted(Cursor after) =>
        follows.TryGetValue(after.Root, out var state) && state.Pending is null && after.Position >= state.Floor;

    readonly Dictionary<string, TaskCompletionSource<bool>> watches = new(StringComparer.Ordinal);

    // The host can keep one small open response per selected follow.
    // Its rows must still be in the ordinary live ring. Never keep a second
    // copy of the transcript, or accept a later state in place of the reply.
    internal sealed record Retake(Cursor Start, long Through, string Answer, bool Creation = false);

    internal static bool FitsOpening(string answer) => System.Text.Encoding.UTF8.GetByteCount(answer) <= PageBytes;

    // A published session/new has no replay marker. Its first row is
    // strictly after Start, which may be zero on an empty connection.
    // Keep only the real opening reply. Any lost part of the interval
    // still vetoes retake, including a close or a replay for this root.
    internal bool RememberCreation(Cursor start, long through, string answer)
    {
        if (!FitsOpening(answer)) return false;
        lock (gate)
        {
            if (start.Position < 0 || through < start.Position || through > position ||
                follows.Count >= ConcurrentOpenings || follows.ContainsKey(start.Root) ||
                !CoversUnderGate(start)) return false;
            var state = new FollowState(start, null) { Completed = new(start, through, answer, Creation: true) };
            if (FullCatalog)
            {
                var at = position - retained.Count;
                foreach (var row in retained)
                    if (++at > start.Position && row.Session == start.Root && row.PeerQuiet is { } quiet)
                        state.PeerQuiet = quiet;
            }
            follows.Add(start.Root, state);
            return true;
        }
    }

    internal void RememberOpening(Cursor start, string answer)
    {
        if (!FitsOpening(answer)) return;
        lock (gate)
            if (follows.GetValueOrDefault(start.Root)?.Pending is { Accepted: true, Reply: not null, Answer: null } pending &&
                pending.Start == start && pending.Next == start)
                pending.Answer = answer;
    }

    // The host can advertise this boundary on a returning connection
    // when it still has background work after the prompt ended.
    internal Cursor[] CompletedBoundaries()
    {
        lock (gate)
            return follows.Values.Select(state => state.Completed).OfType<Retake>()
                .Select(saved => saved.Start with { Position = saved.Through }).ToArray();
    }

    internal Retake? RetainedOpening(Cursor input)
    {
        lock (gate)
        {
            if (follows.GetValueOrDefault(input.Root)?.Completed is not { } saved || input.Connection != connection ||
                input.Position < saved.Through || input.Position > position ||
                (!saved.Creation && saved.Start.Position <= position - retained.Count) || !CoversUnderGate(saved.Start))
                return null;
            return saved;
        }
    }
    internal (Guid Connection, long Position) Boundary()
    {
        lock (gate) return (connection, position);
    }

    void Changed(Entry? entry)
    {
        if (keys is { } scope && (entry is null || entry.Json is null && entry.Session == scope.Root))
            scope.Revoked = true;
        if (entry is null)
        {
            foreach (var active in relays.Values)
                if (active.Start is not null) active.Fail();
            foreach (var active in follows.Values) active.Window?.Resume();
            follows.Clear();
            pendingBytes = pendingRows = 0;
            foreach (var signal in watches.Values) signal.TrySetResult(true);
            watches.Clear();
            return;
        }
        var root = entry.Owner ?? entry.Session;
        if (watches.Remove(root, out var changed)) changed.TrySetResult(true);
        if (entry.Json is null)
        {
            // Forget or a different opening invalidates any queued pages,
            // even if the same root immediately gets a new follow.
            if (relays.GetValueOrDefault(root) is { Start: not null } active) active.Fail();
            RemoveFollow(root);
            return;
        }
        if (!follows.TryGetValue(root, out var state)) return;
        if (entry.PeerQuiet is { } quiet) state.PeerQuiet = quiet;
        state.Window?.Produced(entry);
        if (state.Pending is not { Reply: null } pending) return; // Live ring only.
        if (pendingRows == FollowMaxRows || pendingBytes + entry.Bytes > FollowMaxBytes)
        {
            RemoveFollow(root);
            return;
        }
        pendingRows++;
        pendingBytes += entry.Bytes;
        pending.Rows.Enqueue((position, entry));
        pending.Bytes += entry.Bytes;
    }

    // Final read-only admission under the adapter write gate. Updates that
    // are still readable are fine. A gap or a close/reopen invalidates the
    // old subscription even if its change notification is still in flight.
    internal bool Covers(Cursor after)
    {
        lock (gate) return CoversUnderGate(after);
    }

    // A view change is still readable. It fences input and pending approvals
    // based on an older position, even if a later full update restores access.
    internal bool CoversInput(Cursor after)
    {
        lock (gate) return CoversUnderGate(after, forInput: true);
    }

    // Close needs a retained idle position. A live Follow can advance past
    // unrelated evictions and take a fresh sample. An unattended timer has
    // no reader to do so and must fail closed on its old position.
    internal bool Unchanged(Cursor after)
    {
        lock (gate) return CoversUnderGate(after, unchanged: true);
    }

    bool CoversUnderGate(Cursor after, bool forInput = false, bool unchanged = false, Relay? refreshing = null)
    {
        long floor = position - retained.Count;
        if (after.Connection != connection || string.IsNullOrWhiteSpace(after.Root) ||
            after.Position > position || after.Position < floor) return false;
        if ((forInput || unchanged) && follows.GetValueOrDefault(after.Root)?.Refreshing != refreshing)
            return false;
        if (after.Position == position) return true;
        foreach (var row in retained)
            if (++floor > after.Position && (unchanged || row.Json is null || forInput && row.RestrictsInput) &&
                (row.Owner ?? row.Session) == after.Root)
                return false;
        return true;
    }

    // The watermark is sampled once for a whole paged read. Advances for
    // other roots count towards it and can produce an empty final page.
    internal Page Follow(Cursor after, long? through = null, CancellationToken? consumer = null)
    {
        bool paced;
        var selected = new List<(long At, Entry Row)>();
        Cursor next;
        long end;
        Task<bool>? pulse = null;
        lock (gate)
        {
            var state = follows.GetValueOrDefault(after.Root);
            var opening = state?.Pending;
            var reply = opening?.Next == after ? opening.Reply : null;
            end = through ?? reply ?? position;
            next = new(connection, after.Root, end);
            Page Gap() => new(new(new(connection, after.Root, position), true, []), position, null);
            if (after.Connection != connection || after.Position < 0 || after.Position > end || end > position ||
                reply is not null && reply != end)
                return Gap();

            long bytes = 0, last = after.Position;
            bool Add(long at, Entry row)
            {
                if (selected.Count == PageRows || selected.Count != 0 && bytes + row.Bytes > PageBytes)
                {
                    next = next with { Position = last };
                    return false;
                }
                last = at;
                bytes += row.Bytes;
                selected.Add((at, row));
                return true;
            }

            if (opening is { } pending && pending.Next == after)
            {
                while (pending.Rows.TryPeek(out var item) && item.Position <= end)
                {
                    if (!Add(item.Position, item.Row)) break;
                    pending.Rows.Dequeue();
                    pendingRows--;
                    pendingBytes -= item.Row.Bytes;
                    pending.Bytes -= item.Row.Bytes;
                }
                pending.Next = next;
                if (next.Position == end)
                {
                    if (pending.Answer is { } answer && pending.Reply == end &&
                        pending.Start.Position > position - retained.Count)
                        state!.Completed = new(pending.Start, end, answer);
                    state!.Floor = Math.Max(end, state.Floor);
                    state.Pending = null;
                }
            }
            else
            {
                long at = position - retained.Count;
                if (at > after.Position && !OnlyOtherRootsEvicted(after)) return Gap();
                foreach (var row in retained)
                {
                    if (++at > end) break;
                    if (at <= after.Position || (row.Owner ?? row.Session) != after.Root) continue;
                    if (row.Json is null) return Gap();
                    if (!Add(at, row)) break;
                }
            }

            paced = PaceLiveUnderGate(state, consumer, next.Position, selected);
            if (next.Position == end)
            {
                // Arm within the same critical section as the read. An append
                // while the reply is on the wire cannot slip past the watcher.
                if (watches.Remove(after.Root, out var old)) old.TrySetResult(false);
                if (end < position) pulse = Task.FromResult(true);
                else
                {
                    var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    watches.Add(after.Root, signal);
                    pulse = signal.Task;
                }
            }
        }
        return new(new(next, false, selected.Select(item => item.Row.Decode() with { Position = item.At }).ToArray()), end, pulse)
        {
            Paced = paced,
        };
    }

    internal void Disarm(string root, Task<bool> signal)
    {
        lock (gate)
            if (watches.TryGetValue(root, out var current) && current.Task == signal)
                watches.Remove(root);
    }
}
