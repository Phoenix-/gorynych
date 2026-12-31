using Gorynych.Acp;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal sealed partial class NativeStream
    {
        // The lifetime of the dedicated supervisor reader bounds the
        // declaration. Ordinary readers may join, but cannot take ownership.
        internal NativeReader? PeerOwner;
        internal McpServerStdio? PeerServer;
        internal bool ClearPeers;

        internal void DropPeerUnderGate(bool disconnect = false)
        {
            var owner = PeerOwner;
            PeerOwner = null;
            PeerServer = null;
            // A failed ACP resume may have changed the upstream server set
            // already. Force the next idle reader through a real empty resume.
            ClearPeers = true;
            if (disconnect && owner is not null)
                _ = Task.Run(async () => await owner.Client.Rpc.DisposeAsync());
        }
    }

    bool PublishedReader(NativeReader reader) => reader.Active && !reader.Paused &&
        reader.CurrentUnderGate && !reader.Client.IsClosingV2(SessionId);

    // The last editor can leave a published automatic declaration alive
    // while a form waits. Reuse that same declaration on this exact stream.
    // Never enroll another owner or change the server set on that evidence.
    bool ReusingForFormsUnderGate(NativeStream stream) =>
        stream.Automatic is { Published: true } && stream.PeerOwner is null && !stream.ClearPeers &&
        stream.HadActiveReader && OnlyAsyncFormsUnderGate(stream.Link.Rpc);

    bool MayChangePeersUnderGate(NativeStream stream, bool clearing = false, bool reuse = false) =>
        stream.CurrentUnderGate && stream.ExplicitIdle && stream.ForegroundActive == false && !stream.UncertainInput &&
        (clearing ? stream.GuardsClose :
            stream.GuardsInput && !stream.InputRetired && stream.Restriction is null && !NativeViewerUnderGate) &&
        !stream.AwaitingCreator && stream.KeyOpening is null && !HasNativeWork && !HasBackgroundWork &&
        !AgentTurnRunning && PendingAdapterPrompt is null &&
        (Asking == 0 && PendingRequests == 0 || reuse) &&
        (stream.Readers.Values.Any(PublishedReader) || reuse && stream.Readers.Count == 0);

    internal sealed record PeerRefresh(NativeIngress.Cursor After, McpServerStdio? Server, NativeReader? Owner,
        NativeSessionPeers? Automatic = null);

    // Empty joins need no credential. An idle refetch for a long history
    // must supply the same declaration as long as that owner is still live.
    internal async Task<PeerRefresh?> PreparePeersAsync(NativeStream stream, NativePeerApprovals.Offer? offer,
        CancellationToken ct)
    {
        NativeReader? publishing = null;
        lock (clientsGate)
        {
            if (offer is null && stream.PeerOwner is null && stream.Automatic is null && !stream.ClearPeers) return null;
            if ((offer is not null || stream.Automatic is not null && !ReusingForFormsUnderGate(stream)) &&
                !stream.Readers.Values.Any(PublishedReader))
                publishing = stream.Readers.Values.FirstOrDefault(r => !r.Active && r.CurrentUnderGate)
                    ?? throw Conductor.NativeHistoryUnavailable();
        }
        if (publishing is not null) await publishing.Client.AwaitNativeReaderAsync(SessionId, ct);
        await stream.RefreshAsync(ct);
        lock (clientsGate)
        {
            if (publishing is not null && !PublishedReader(publishing) ||
                !MayChangePeersUnderGate(stream, clearing: offer is null && stream.PeerOwner is null && stream.Automatic is null,
                    reuse: offer is null && ReusingForFormsUnderGate(stream)))
                throw Conductor.NativeHistoryUnavailable();
            if (stream.Automatic is { } automatic)
            {
                if (offer is not null) throw Conductor.NativeHistoryUnavailable();
                return new(stream.LastReadUnderGate, automatic.Server, null, automatic);
            }
            if (stream.PeerOwner is { } owner)
            {
                if (offer is not null || !owner.Active || owner.Paused || !owner.CurrentUnderGate ||
                    owner.Client.IsClosingV2(SessionId)) throw Conductor.NativeHistoryUnavailable();
                return new(stream.LastReadUnderGate, stream.PeerServer!, owner);
            }
            if (offer is not null)
            {
                (NativeSelection?.Peers ?? throw Conductor.NativeHistoryUnavailable()).Take(offer);
                stream.ClearPeers = true;
            }
            return new(stream.LastReadUnderGate, offer?.Server, null);
        }
    }

    internal bool PeerStillCurrent(NativeStream stream, PeerRefresh refresh)
    {
        lock (clientsGate)
            return stream.CurrentUnderGate && stream.PeerOwner == refresh.Owner && stream.Automatic == refresh.Automatic &&
                (refresh.Owner is null || refresh.Owner.CurrentUnderGate && !refresh.Owner.Client.IsClosingV2(SessionId));
    }

    internal void ClearedPeers(NativeStream stream)
    {
        lock (clientsGate)
            if (stream.CurrentUnderGate && stream.PeerOwner is null) stream.ClearPeers = false;
    }

    void EnrollPeer(NativeStream stream, NativeReader owner, NativePeerApprovals.Offer offer)
    {
        lock (clientsGate)
        {
            if (!owner.CurrentUnderGate || stream.PeerOwner is not null || !MayChangePeersUnderGate(stream))
                throw Conductor.NativeHistoryUnavailable();
            stream.PeerOwner = owner;
            stream.PeerServer = offer.Server;
            stream.ClearPeers = false;
        }
    }
}
