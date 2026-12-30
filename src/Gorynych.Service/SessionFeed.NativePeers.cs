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

    bool MayChangePeersUnderGate(NativeStream stream) =>
        stream.CurrentUnderGate && stream.Idle && stream.ForegroundActive == false && !stream.UncertainInput &&
        stream.GuardsInput && !stream.InputRetired && stream.Restriction is null && !NativeViewerUnderGate &&
        !stream.AwaitingCreator && stream.KeyOpening is null && !HasNativeWork && !HasBackgroundWork &&
        !AgentTurnRunning && PendingAdapterPrompt is null && Asking == 0 && PendingRequests == 0 &&
        stream.Readers.Values.Any(r => r.Active && !r.Paused && r.CurrentUnderGate && !r.Client.IsClosingV2(SessionId));

    internal sealed record PeerRefresh(NativeIngress.Cursor After, McpServerStdio? Server, NativeReader? Owner);

    // Empty joins need no credential. An idle refetch for a long history
    // must supply the same declaration as long as that owner is still live.
    internal async Task<PeerRefresh?> PreparePeersAsync(NativeStream stream, NativePeerApprovals.Offer? offer,
        CancellationToken ct)
    {
        lock (clientsGate)
            if (offer is null && stream.PeerOwner is null && !stream.ClearPeers) return null;
        await stream.RefreshAsync(ct);
        lock (clientsGate)
        {
            if (!MayChangePeersUnderGate(stream)) throw Conductor.NativeHistoryUnavailable();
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
            return stream.CurrentUnderGate && stream.PeerOwner == refresh.Owner &&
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
