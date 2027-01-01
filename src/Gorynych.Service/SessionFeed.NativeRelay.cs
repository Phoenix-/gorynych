using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // One opening at a time for this root. Neither a different root nor the
    // normal client writer depends on this semaphore.
    internal readonly SemaphoreSlim NativeResume = new(1, 1);
    internal volatile bool Relaying;

    // A follow page can publish the terminal to a reader ahead of the
    // host's internal prompt result. Only join that particular turn. An
    // idle snapshot before the next prompt starts is no reason to await it.
    // The usual route, work and turn checks still run under OpenGate.
    internal async Task DrainRefetchTerminalAsync(ClientConnection client, CancellationToken ct, bool bindPeer = false)
    {
        NativeStream stream;
        Task ending;
        lock (clientsGate)
        {
            if (native is not { Idle: true, CurrentUnderGate: true,
                    PublishedTerminal: { IsCompleted: false } terminal } current ||
                !current.Partial && !bindPeer && !current.ClearPeers ||
                current.Readers.ContainsKey(client) || nativeUse is not null) return;
            stream = current;
            ending = terminal;
        }
        await ending.WaitAsync(ct);
        lock (clientsGate)
            if (!stream.CurrentUnderGate) throw Conductor.NativeHistoryUnavailable();
    }

    internal NativeStream? RefetchFor(ClientConnection client, bool bindPeer = false)
    {
        lock (clientsGate)
        {
            if (native is not { } stream || !stream.Partial && !bindPeer && !(stream.ClearPeers && stream.Idle)) return null;
            if (stream.AwaitingCreator || stream.Readers.ContainsKey(client) || !stream.CurrentUnderGate ||
                stream.Readers.Values.Any(r => r.Paused) || stream.KeyOpening is not null)
                throw Conductor.NativeHistoryUnavailable();
            return stream;
        }
    }

    // Only the last page waits for a successful answer. Earlier pages have
    // already reached the client and cannot grant a subscription or input.
    // A short opening can fit in the join window even after an early flush.
    internal sealed class NativeTransfer(SessionFeed feed, bool work)
    {
        internal readonly NativeTranscript Transcript = new(feed.SessionId, follow: true, work: work, streaming: true);
        internal readonly List<NativeTranscript.Frame> Tail = [];
        internal NativeIngress.Cursor Through;
        internal JsonObject Result = null!;
        internal List<NativeTranscript.Frame>? Shared = [];
        long remaining = NativeIngress.PageBytes;
        internal string? Activity;
        internal Guid? Interval;
        internal ReadOnlyState? Restriction;
        internal NativeSessionPeers? Automatic;

        internal async Task ReceiveAsync(ClientConnection client, HostLink link, Guid id, Task load,
            Func<bool> current, CancellationToken ct)
        {
            for (long number = 0; ; number++)
            {
                ct.ThrowIfCancellationRequested();
                var page = await NativeHostRead.RelayPageAsync(link, feed.SessionId, id, number, ct);
                // The host seals the last page on the adapter's ordered reply.
                // Its load handler can still own the upstream replay. A bad
                // tail must not release this root to an immediate retry until
                // that handler has finished. Earlier pages can fill the queue
                // while the load is pending and must keep draining.
                // If the load itself failed, let that RPC report the native
                // error even when its private page response arrived first.
                if (page is null || page.End is not null) await load.WaitAsync(ct);
                if (page is null || !current()) throw Conductor.NativeHistoryUnavailable();
                foreach (var item in page.Rows)
                {
                    if (feed.ProjectNative(Transcript, item, link, ref Restriction) is not { } row) continue;
                    // During a refetch the original pump receives live
                    // updates. Only the new history belongs to this reader.
                    if (row.Session == feed.SessionId && Automatic is { } peers && (!peers.Published || item.History))
                        peers.Observe(item);
                    if (row.Session == feed.SessionId && row.Kind == "state_update")
                    {
                        Activity = UpdateMetadata.Text(row.Value["state"]);
                        Interval = item.ForegroundInterval;
                    }
                    if (Shared is { } cache)
                    {
                        if (cache.Count + 1 >= NativeIngress.PageRows || (remaining -= row.Bytes) <= 0)
                            Shared = null;
                        else cache.Add(row);
                    }
                    if (page.End is not null) Tail.Add(row);
                    else await feed.SendNativeRowAsync(client, row.Value, current, ct, row.Session);
                }
                if (page.End is { } end)
                {
                    Through = end;
                    Transcript.ValidateOpening();
                    return;
                }
            }
        }
    }

    NativeTranscript.Frame? ProjectNative(NativeTranscript transcript, NativeSessionUpdate item, HostLink link, ref ReadOnlyState? restriction)
    {
        if (NativeSelection is { } reserved && SubagentRouting.Announcement(item.Update) is { } child &&
            reserved.Reserved(child)) throw Conductor.NativeHistoryUnavailable();
        if (transcript.Project(item) is not { } frame) return null;
        if (NativeSelection is { FullCatalog: true } && frame.Kind is "state_update" or "terminal_update" or "tool_call_update")
            transcript.ProjectCancellation(frame, item.Update, restriction is null && UpstreamV2Connection.HasWorkCancel(link));
        if (!item.History && frame.Session == SessionId && frame.Kind == "session_info_update" &&
            frame.Value["_meta"] is JsonObject meta && meta.ContainsKey(GorynychProtocol.MetaInteractivity))
        {
            if (Conductor.ReadOnlyOf(meta) is { } denied) restriction = denied;
            else if (UpdateMetadata.Text(meta[GorynychProtocol.MetaInteractivity]) == GorynychProtocol.InteractivityFull)
                restriction = null;
        }
        return frame;
    }

    internal Task<NativeReader> AcceptTransferAsync(ClientConnection client, HostLink link, long epoch,
        NativeTransfer transfer, NativeStream? previous, bool work, CancellationToken ct)
    {
        if (previous is not null)
        {
            if (previous.Link != link) throw Conductor.NativeHistoryUnavailable();
            return RegisterNativeAsync(client, previous, first: false, ct, transfer);
        }
        var stream = new NativeStream(this, link, epoch, transfer.Through, transfer.Result, created: false, work,
            replay: transfer.Transcript)
        {
            Automatic = transfer.Automatic,
            Partial = transfer.Shared is null, Idle = transfer.Activity == "idle",
            ActivityName = transfer.Activity ?? "unknown",
            ForegroundActive = transfer.Activity is "running" or "requires_action",
            SteerInterval = transfer.Activity == "running" ? transfer.Interval : null,
            Restriction = Conductor.ReadOnlyOf(transfer.Result["_meta"]) ?? transfer.Restriction,
        };
        if (transfer.Shared is { } cache) stream.AppendUnderGate(cache);
        return RegisterNativeAsync(client, stream, first: true, ct, transfer);
    }

    internal sealed partial class NativeStream
    {
        // A short opening can be shared locally. Once it falls out of the
        // window, late readers need another native replay from start. Absolute
        // offsets remain meaningful when a delivered prefix is released.
        long offset, bufferedBytes, droppedThrough;
        internal bool IsCurrent()
        {
            lock (feed.clientsGate) return CurrentUnderGate;
        }

        internal long End => offset + Frames.Count;
        internal bool Partial;

        internal NativeTranscript.Frame At(long index) =>
            index >= offset && index < End ? Frames[(int)(index - offset)] : throw Conductor.NativeHistoryUnavailable();

        internal NativeTranscript.Frame[] JoinThrough(NativeTransfer transfer)
        {
            var end = transfer.Through;
            if (end.Connection != next.Connection || end.Position > next.Position || droppedThrough > end.Position)
                throw Conductor.NativeHistoryUnavailable();
            return [.. transfer.Tail, .. Frames.Where(frame => frame.Position > end.Position)];
        }

        internal void AppendUnderGate(List<NativeTranscript.Frame> rows)
        {
            Frames.AddRange(rows);
            if (feed.NativeSelection is not { Pilot: true }) return;
            foreach (var frame in rows) bufferedBytes += frame.Bytes;
            if (Frames.Count > NativeIngress.PageRows || bufferedBytes > NativeIngress.PageBytes) Partial = true;
            TrimUnderGate();

            // Bound actual lag, never the number of frames already sent.
            // A stalled reader cannot force other readers to keep its data.
            while (Frames.Count > NativeIngress.FollowMaxRows ||
                Frames.Count > 1 && bufferedBytes > NativeIngress.FollowMaxBytes)
            {
                if (Readers.Count == 0) break;
                var slowest = Readers.Values.MinBy(r => r.Next)!;
                if (slowest.Next > offset) throw Conductor.NativeHistoryUnavailable();
                if (slowest.Active) _ = Task.Run(async () => await slowest.Client.Rpc.DisposeAsync());
                if (Readers.Count == 1) throw Conductor.NativeHistoryUnavailable();
                _ = feed.DetachNativeUnderGate(slowest.Client);
                TrimUnderGate();
            }
        }

        internal void TrimUnderGate()
        {
            if (!Partial || Frames.Count == 0) return;
            var old = 0;
            long through = End;
            foreach (var reader in Readers.Values) through = Math.Min(through, reader.Next);
            while (offset + old < through &&
                (Frames.Count - old > NativeIngress.PageRows || bufferedBytes > NativeIngress.PageBytes))
            {
                var row = Frames[old++];
                bufferedBytes -= row.Bytes;
                droppedThrough = Math.Max(droppedThrough, row.Position);
            }
            if (old == 0) return;
            Frames.RemoveRange(0, old);
            offset += old;
        }
    }
}
