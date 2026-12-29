namespace Gorynych.Service;

// Read a single native resume even when it outgrows the live ring. Only the
// selected opening shares these entry references, only until its last page.
// The producer never waits for a reader or writes a file.
internal sealed partial class NativeIngress
{
    internal const int FollowMaxRows = 65536, FollowMaxBytes = 64 << 20;
    const int PageRows = 256, PageBytes = 512 << 10;
    internal sealed record Page(Batch Batch, long Through, Task<bool>? Changed);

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
            if (opening?.Start == start) opening = null;
    }

    // Only the ordered upstream reader sees this instant. Later live rows
    // must not fill a hole in the snapshot promised by the adapter reply.
    internal bool SealFollowReply(Cursor after)
    {
        lock (gate)
        {
            if (opening is not { Reply: null } pending || pending.Next != after) return false;
            pending.Reply = position;
            return true;
        }
    }

    // One explicitly chosen cold root per experimental host. A second
    // opening invalidates the first instead of borrowing its retained rows.
    Opening? opening;
    readonly Dictionary<string, TaskCompletionSource<bool>> watches = new(StringComparer.Ordinal);

    // The host can keep the small open response for one selected follow.
    // Its rows must still be in the ordinary live ring. Never keep a second
    // copy of the transcript, or accept a later state in place of the reply.
    internal sealed record Retake(Cursor Start, long Through, string Answer);
    Retake? completed;

    internal void RememberOpening(Cursor start, string answer)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(answer) > PageBytes) return;
        lock (gate)
            if (opening is { Accepted: true, Reply: not null, Answer: null } pending &&
                pending.Start == start && pending.Next == start)
                pending.Answer = answer;
    }

    // The host can advertise this boundary on a returning connection
    // when it still has background work after the prompt ended.
    internal Cursor? CompletedBoundary()
    {
        lock (gate) return completed is { } saved ? saved.Start with { Position = saved.Through } : null;
    }

    internal Retake? RetainedOpening(Cursor input)
    {
        lock (gate)
        {
            if (completed is not { } saved || saved.Start.Root != input.Root || input.Connection != connection ||
                input.Position < saved.Through || input.Position > position ||
                saved.Start.Position <= position - retained.Count || !CoversUnderGate(saved.Start))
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
        if (completed is { } saved && (entry is null || entry.Json is null && entry.Session == saved.Start.Root ||
            saved.Start.Position <= position - retained.Count))
            completed = null;
        if (keys is { } scope && (entry is null || entry.Json is null && entry.Session == scope.Root))
            scope.Revoked = true;
        if (entry is null)
        {
            opening = null;
            foreach (var signal in watches.Values) signal.TrySetResult(true);
            watches.Clear();
            return;
        }
        var root = entry.Owner ?? entry.Session;
        if (watches.Remove(root, out var changed)) changed.TrySetResult(true);
        if (opening is not { } pending || pending.Next.Root != root) return;
        if (pending.Reply is not null && entry.Json is not null) return; // Live ring only.
        if (entry.Json is null || pending.Rows.Count == FollowMaxRows || pending.Bytes + entry.Bytes > FollowMaxBytes)
        {
            opening = null;
            return;
        }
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

    // A viewer may release an idle session. Any intervening row for this
    // root or its children invalidates the sampled idle position.
    internal bool Unchanged(Cursor after)
    {
        lock (gate) return CoversUnderGate(after, unchanged: true);
    }

    bool CoversUnderGate(Cursor after, bool forInput = false, bool unchanged = false)
    {
        long floor = position - retained.Count;
        if (after.Connection != connection || string.IsNullOrWhiteSpace(after.Root) ||
            after.Position < floor || after.Position > position) return false;
        if (after.Position == position) return true;
        foreach (var row in retained)
            if (++floor > after.Position && (unchanged || row.Json is null || forInput && row.RestrictsInput) &&
                (row.Owner ?? row.Session) == after.Root)
                return false;
        return true;
    }

    // The watermark is sampled once for a whole paged read. Advances for
    // other roots count towards it and can produce an empty final page.
    internal Page Follow(Cursor after, long? through = null)
    {
        var selected = new List<Entry>();
        Cursor next;
        long end;
        Task<bool>? pulse = null;
        lock (gate)
        {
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
                selected.Add(row);
                return true;
            }

            if (opening is { } pending && pending.Next == after)
            {
                while (pending.Rows.TryPeek(out var item) && item.Position <= end)
                {
                    if (!Add(item.Position, item.Row)) break;
                    pending.Rows.Dequeue();
                    pending.Bytes -= item.Row.Bytes;
                }
                pending.Next = next;
                if (next.Position == end)
                {
                    if (pending.Answer is { } answer && pending.Reply == end &&
                        pending.Start.Position > position - retained.Count)
                        completed = new(pending.Start, end, answer);
                    opening = null;
                }
            }
            else
            {
                long at = position - retained.Count;
                if (at > after.Position) return Gap();
                foreach (var row in retained)
                {
                    if (++at > end) break;
                    if (at <= after.Position || (row.Owner ?? row.Session) != after.Root) continue;
                    if (row.Json is null) return Gap();
                    if (!Add(at, row)) break;
                }
            }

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
        return new(new(next, false, selected.Select(row => row.Decode()).ToArray()), end, pulse);
    }

    internal void Disarm(string root, Task<bool> signal)
    {
        lock (gate)
            if (watches.TryGetValue(root, out var current) && current.Task == signal)
                watches.Remove(root);
    }
}
