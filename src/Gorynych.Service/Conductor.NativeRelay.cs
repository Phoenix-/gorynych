using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // Begin a private pull before waiting for the adapter's answer. The
    // service consumes one page at a time, checking this exact route on
    // each downstream write. Neither the lease nor its position leaves ACP
    // on the private host link.
    async Task<SessionFeed.NativeReader> StreamNativeAsync(ClientConnection client, SessionUse use,
        AgentHost host, SessionFeed.NativeStream? previous, SessionOpenTiming timing, Func<bool> ready, CancellationToken ct,
        NativePeerApprovals.Offer? peer)
    {
        var feed = use.Feed;
        var root = feed.SessionId;
        var epoch = feed.RouteEvidenceEpoch;
        var on = host.RouteOf(root);
        var rpc = on?.Rpc ?? await host.OpenTargetAsync(root, ct, timing);
        NativeSessionPeers? offered = null;
        try
        {
            var refresh = previous is null ? null : await feed.PreparePeersAsync(previous, peer, ct);
            if (host.Links.FirstOrDefault(l => l.Rpc == rpc) is not { NativeRead: true } link ||
                previous is not null && previous.Link != link || !host.CanLoad || !Current() || !ready())
                throw NativeHistoryUnavailable();
            bool Current() => !client.Rpc.IsClosed && !rpc.IsClosed &&
                host.ApplyOpenState(root, rpc, () => feed.RouteEvidenceEpoch == epoch && !feed.Retired &&
                    (previous is null || previous.IsCurrent()) &&
                    (refresh is null || feed.PeerStillCurrent(previous!, refresh)));

            var id = Guid.NewGuid();
            var work = options.ReplayNativeWork;
            if (previous is null && options.NativeSelection?.CanWrite(root) == true)
                offered = OfferAutomatic(host.Name, root);
            var transfer = new SessionFeed.NativeTransfer(feed, work) { Automatic = offered ?? refresh?.Automatic };
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<JsonNode?>? response = null;
            Task? pages = null;
            try
            {
                var approved = await NativeHostRead.ReserveRelayAsync(link, root, id, previous is not null, ct,
                    refresh?.After, automatic: offered is not null);
                if (offered is not null && !approved)
                {
                    offered.Dispose();
                    transfer.Automatic = offered = null;
                }
                if (!Current() || !ready()) throw NativeHistoryUnavailable();
                var load = new LoadSessionRequest
                {
                    SessionId = root, Cwd = use.Record.Cwd,
                    McpServers = (refresh?.Server ?? offered?.Server) is { } server ? [server] : [],
                    Meta = new() { [NativeHostRead.Key] = NativeHostRead.RelayOption(id) },
                };
                response = SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionLoad,
                    AcpJson.ToNode(load), ct, null, timing);
                pages = transfer.ReceiveAsync(client, link, id, response, Current, stop.Token);
                // Either half can fail first. A failed load cannot produce
                // a final page. A failed pull must unblock the producer.
                var first = await Task.WhenAny(response, pages).WaitAsync(ct);
                await first;
                var result = await response.WaitAsync(ct) as JsonObject ?? throw NativeHistoryUnavailable();
                await pages;
                if (TakeNativeHistoryStart(root, result) != transfer.Through || !Current() || !ready() ||
                    !host.ApplyOpenState(root, rpc, () => feed.RouteEvidenceEpoch == epoch &&
                        (previous is not null || host.MarkLiveFromOpen(root, rpc))))
                    throw NativeHistoryUnavailable();
                if (refresh is not null)
                {
                    if (refresh.Server is null) feed.ClearedPeers(previous!);
                    else if (!transfer.Transcript.ExplicitIdle || transfer.Restriction is not null ||
                        ReadOnlyOf(result["_meta"]) is not null) throw NativeHistoryUnavailable();
                }
                if (offered is not null && (!transfer.Transcript.ExplicitIdle ||
                    transfer.Restriction is not null || ReadOnlyOf(result["_meta"]) is not null))
                {
                    // The ordinary transcript remains readable. A late idle
                    // cannot authorize an ambiguous peer opening.
                    offered.Dispose();
                    transfer.Automatic = offered = null;
                }
                transfer.Automatic?.Configuration(result);
                transfer.Result = result;
            }
            finally
            {
                stop.Cancel();
                await NativeHostRead.ReleaseRelayAsync(link, root, id);
                Observe(response);
                Observe(pages);
            }
            var reader = await feed.AcceptTransferAsync(client, link, epoch, transfer, previous, work, ct);
            offered = null;
            return reader;
        }
        finally
        {
            offered?.Dispose();
            if (on is null) host.DoneOpening(rpc);
        }

        static void Observe(Task? pending)
        {
            if (pending is null || pending.IsCompletedSuccessfully) return;
            _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
