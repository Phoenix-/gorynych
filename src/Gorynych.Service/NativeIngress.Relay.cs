using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // Private to a single session/load and its requesting host connection.
    // The adapter reader hands off pages while the request is still in flight.
    // No disk, transcript-length counter, or lock held while waiting for space.
    internal sealed record RelayPage(List<NativeSessionUpdate> Rows, Cursor? End = null);
    static readonly TimeSpan PartialPageInterval = TimeSpan.FromMilliseconds(250);

    internal sealed class Relay(string root, Guid id, CancellationToken owner, bool repeat)
    {
        internal readonly string Root = root;
        internal readonly Guid Id = id;
        internal readonly CancellationToken Owner = owner;
        internal readonly bool Repeat = repeat;
        internal bool Automatic { get; init; }
        internal Cursor? Start, End;
        internal Cursor? Idle { get; init; }
        internal bool Failed, Released, Dispatched;
        internal bool WaitingForQuiet;
        internal CancellationTokenRegistration Disconnect;
        internal bool Reading;
        internal long Page;
        internal readonly Channel<RelayPage> Pages = Channel.CreateBounded<RelayPage>(
            new BoundedChannelOptions(2) { SingleReader = true, AllowSynchronousContinuations = false });
        internal List<NativeSessionUpdate> Rows = [];
        internal long Bytes;
        // A time-based flush can split a short replay across pages.
        // Eligibility for retake depends only on the bounded live window.
        internal int RowsLeft = PageRows;
        internal long BytesLeft = PageBytes;
        internal bool CanRetake => !Repeat && RowsLeft > 0 && BytesLeft > 0;

        internal void BeginPage()
        {
            Rows = [];
            Bytes = 0;
        }

        internal void Fail()
        {
            Failed = true;
            Rows = [];
            Pages.Writer.TryComplete();
        }
    }

    readonly Dictionary<string, Relay> relays = new(StringComparer.Ordinal);

    // A surviving host is the only witness to activity between service
    // generations. An earlier editor's idle state is not sufficient.
    internal Cursor? PeerCheckpoint(string root)
    {
        lock (gate) return FullCatalog && follows.GetValueOrDefault(root) is
            { PeerQuiet: true, Refreshing: null, Pending: null } ? new(connection, root, position) : null;
    }

    internal Guid? ReserveRelay(string root, Guid id, CancellationToken owner, bool repeat, Cursor? idle = null,
        bool automatic = false)
    {
        lock (gate)
        {
            if (id == Guid.Empty || owner.IsCancellationRequested || relays.Count >= ConcurrentOpenings ||
                relays.ContainsKey(root) || repeat && !follows.ContainsKey(root)) return null;
            if (idle is { } cursor && (!repeat || cursor.Root != root || !CoversUnderGate(cursor, unchanged: true)))
                return null;
            if (automatic && (!FullCatalog || repeat != (idle is not null))) return null;
            var relay = new Relay(root, id, owner, repeat) { Idle = idle, Automatic = automatic };
            relays.Add(root, relay);
            relay.Disconnect = owner.Register(() => ReleaseRelay(root, owner, relay.Id));
            return owner.IsCancellationRequested ? null : relay.Id;
        }
    }

    // Install the input fence before joining the upstream writer queue.
    // Keep using the previous session projection until actual dispatch.
    internal Relay? StagePeerRefresh(string root, Guid id, bool active)
    {
        lock (gate) return relays.GetValueOrDefault(root) is { Idle: not null } queued && queued.Id == id
            ? StartRelay(root, id, active) : null;
    }

    // A repeat seals ordinary writes, including prompts, until the adapter
    // answers. Only this reserved repeat can use its own idle checkpoint.
    internal bool AdmitPeerRefresh(Relay relay)
    {
        lock (gate)
        {
            if (relay is not { Repeat: true, Dispatched: false, Failed: false, Released: false, Start: not null,
                End: null, Idle: { } idle } || relay.Owner.IsCancellationRequested ||
                relays.GetValueOrDefault(relay.Root) != relay || follows.GetValueOrDefault(relay.Root)?.Refreshing != relay ||
                !CoversUnderGate(idle, unchanged: true, refreshing: relay)) return false;
            relay.Dispatched = true;
            return true;
        }
    }

    internal void ReleaseRelay(string root, CancellationToken owner, Guid id)
    {
        lock (gate)
        {
            if (!relays.TryGetValue(root, out var relay) || relay.Owner != owner || relay.Id != id) return;
            relay.Disconnect.Unregister();
            relay.Released = true;
            // Keep swallowing a cancelled repeat's history until its ordered
            // reply. Never leak a replay into an existing reader's live feed.
            if (relay.Start is null || relay.End is not null) relays.Remove(root);
            if (relay.End is null) relay.Fail();
        }
    }

    internal Relay StartRelay(string root, Guid id, bool active)
    {
        lock (gate)
        {
            if (!relays.TryGetValue(root, out var relay) || relay.Id != id || relay.Failed ||
                relay.Start is not null || relay.Owner.IsCancellationRequested || relay.Repeat && !active ||
                relay.Automatic && !relay.Repeat && active)
                throw Conductor.NativeHistoryUnavailable();
            if (!relay.Repeat)
            {
                if (Retain(new(root, null, new()), null) is null || follows.Count >= ConcurrentOpenings)
                    throw Conductor.NativeHistoryUnavailable();
                follows[root] = new(new(connection, root, position), null);
            }
            else
            {
                if (!follows.TryGetValue(root, out var state) || state.Refreshing is not null)
                    throw Conductor.NativeHistoryUnavailable();
                state.Refreshing = relay;
            }
            relay.Start = new(connection, root, position);
            return relay;
        }
    }

    internal void EndRelay(Relay relay, bool success, SessionFeed.ReadOnlyState? restriction = null)
    {
        lock (gate)
        {
            if (relays.GetValueOrDefault(relay.Root) != relay || relay.End is not null) return;
            if (relay.Repeat && follows.GetValueOrDefault(relay.Root) is { } state && state.Refreshing == relay)
            {
                state.Refreshing = null;
                // The ordered answer is the boundary. An idle advertised
                // after it cannot make this reset safe retrospectively.
                if (relay.WaitingForQuiet)
                {
                    Forget(relay.Root);
                    success = false;
                }
                // The answer belongs to the adapter session, even when
                // the requesting client left or could not consume a page.
                // Publish only its input restriction to existing readers.
                // This also fences old cursors before any subsequent write.
                else if (restriction is not null)
                {
                    var meta = new JsonObject();
                    Conductor.DescribeNativeViewer(meta, restriction);
                    Append(new(relay.Root, null, new() { ["sessionUpdate"] = "session_info_update", ["_meta"] = meta }));
                }
            }
            if (!success || relay.Failed || relay.Owner.IsCancellationRequested || relay.Start is null ||
                !follows.ContainsKey(relay.Root))
                relay.Fail();
            relay.End = new(connection, relay.Root, position);
            relay.Pages.Writer.TryComplete();
            if (relay.Released) relays.Remove(relay.Root);
        }
    }

    // Only a short opening still in the live ring can be taken over
    // without asking the adapter. This optimization never gates admission.
    internal void RememberRelay(Relay relay, string answer)
    {
        if (!relay.CanRetake || !FitsOpening(answer)) return;
        lock (gate)
            if (!relay.Failed && relay.Start is { } start && relay.End is { } end &&
                start.Position > position - retained.Count && follows.TryGetValue(start.Root, out var state))
                state.Completed = new(start, end.Position, answer);
    }

    internal ValueTask<bool> AppendAsync(NativeSessionUpdate update)
    {
        Relay relay;
        RelayPage page;
        bool history;
        var root = update.OwnerSessionId ?? update.SessionId;
        lock (gate)
        {
            if (relays.GetValueOrDefault(root) is not { Start: not null, End: null } current ||
                current is { Idle: not null, Dispatched: false })
            {
                // Activity observed before the write belongs to the old
                // reader and invalidates the sampled idle position.
                Append(update);
                return AfterLiveAppendUnderGate(root);
            }
            relay = current;
            history = update.History || UpdateMetadata.Text(update.Update["sessionUpdate"]) == "replay_complete";
            // Codex can reset the root between replay_complete and the
            // response to a server replacement. Preserve both updates,
            // including unknown. Only explicit idle with no background
            // before the reply resolves that uncertainty.
            if (relay.Dispatched && !history && update.OwnerSessionId is null &&
                UpdateMetadata.Text(update.Update["sessionUpdate"]) == "state_update")
            {
                var state = UpdateMetadata.Text(update.Update["state"]);
                if (state == "unknown")
                {
                    relay.WaitingForQuiet = true;
                    update = update with { PeerReset = true };
                }
                else if (state == "idle" && update.Update["background"] is JsonArray { Count: 0 })
                    relay.WaitingForQuiet = false;
            }
            // Current state after a marker is live for existing readers too.
            // A second resume must never replay history to the first reader.
            if (!history) Append(update);
            if (relay.Failed) return ValueTask.FromResult(history);
            var row = update.Update.DeepClone().AsObject();
            var size = Encoding.UTF8.GetByteCount(row.ToJsonString()) + (long)Encoding.UTF8.GetByteCount(update.SessionId)
                + Encoding.UTF8.GetByteCount(update.OwnerSessionId ?? "");
            relay.Bytes += size;
            relay.Rows.Add(update with { Update = row });
            // The final indivisible notification may take the page over
            // budget. The optional retake ring cannot limit a replay.
            if (relay.CanRetake)
            {
                relay.RowsLeft--;
                relay.BytesLeft = size > maxBytes ? 0 : relay.BytesLeft - size;
                if (history && relay.CanRetake) Append(update);
            }
            if (relay.Rows.Count < PageRows && relay.Bytes < PageBytes && size <= maxBytes)
                return ValueTask.FromResult(history);
            page = new(relay.Rows);
            relay.BeginPage();
        }
        if (relay.Pages.Writer.TryWrite(page)) return ValueTask.FromResult(history);
        return WaitForSpaceAsync(relay, page, history);
    }

    async ValueTask<bool> WaitForSpaceAsync(Relay relay, RelayPage page, bool history)
    {
        try
        {
            // One page can take minutes on an active, slow client. Its
            // writer enforces a timeout per notification. Loss of either
            // connection or an explicit release wakes this waiter.
            await relay.Pages.Writer.WriteAsync(page, relay.Owner);
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException)
        {
            lock (gate) relay.Fail();
        }
        return history;
    }

    // A slow source may keep making progress without ever filling a
    // page during a bridge handshake. Flush only for the waiting pull.
    // The adapter and this timer exchange the list under the same lock.
    void FlushPartial(Relay relay, long index)
    {
        lock (gate)
        {
            if (relay.Failed || relay.Released || relay.End is not null || !relay.Reading ||
                relay.Page != index || relay.Rows.Count == 0 || !relay.Rows[^1].History) return;
            if (relay.Pages.Writer.TryWrite(new(relay.Rows))) relay.BeginPage();
        }
    }

    // Only a failed load that has actually ended has an ordered response
    // on its way. A malformed request or a failure mid-stream must still
    // abort the transfer immediately, so that a full producer can unwind.
    internal bool RelayLoadFailed(string root, CancellationToken owner, Guid id, long index)
    {
        lock (gate)
            return relays.GetValueOrDefault(root) is { Failed: true, End: not null, Released: false } relay &&
                relay.Owner == owner && relay.Id == id && relay.Page == index && !owner.IsCancellationRequested;
    }

    internal async Task<RelayPage?> NextRelayPageAsync(string root, CancellationToken owner, Guid id, long index)
    {
        Relay relay;
        lock (gate)
        {
            if (relays.GetValueOrDefault(root) is not { } found || found.Owner != owner || found.Id != id ||
                found.Page != index || found.Reading || found.Failed || owner.IsCancellationRequested) return null;
            relay = found;
            relay.Reading = true;
        }
        try
        {
            var available = relay.Pages.Reader.WaitToReadAsync(owner);
            using var flush = available.IsCompleted ? null :
                new Timer(_ => FlushPartial(relay, index), null, PartialPageInterval, PartialPageInterval);
            var ready = await available;
            lock (gate)
            {
                if (relay.Failed || relay.Released || relay.Page != index || relay.Start is null) return null;
                if (ready && relay.Pages.Reader.TryRead(out var page))
                {
                    relay.Page++;
                    return page;
                }
                if (relay.End is not { } end) return null;
                relay.Page = -1;
                return new(relay.Rows, end);
            }
        }
        finally { lock (gate) relay.Reading = false; }
    }
}
