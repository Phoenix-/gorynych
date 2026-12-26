using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;
using Continuation = Gorynych.Service.SqliteNativeIngressStore.HistoricalContinuation;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    // Private in-process output only. This connection never attaches to the
    // normal client list and cannot initiate a prompt, load or other operation.
    SessionFeed.NativeObserver CreateObserver(NativeWriter writer, string root, DuplexLink pipe) =>
        new(conductor, conductor.Feed(root), writer, pipe);

    internal sealed partial class NativeWriter
    {
        internal SessionFeed.NativeObserver ObserveOn(DuplexLink pipe) =>
            host.CreateObserver(this, scope.Root, pipe);

        internal bool Owns(Observation sample) => Current() && sample.Attachment == token &&
            sample.Next.Connection == link.NativeConnectionId && host.RouteOf(scope.Root) == link;

        internal async Task<Continuation?> ReadForObserverAsync(Observation sample, CancellationToken ct)
        {
            if (!Owns(sample) || await ObserveReplacementAsync(sample, ct) is not { } latest ||
                latest.Next != sample.Next || latest.Prefix != sample.Prefix) return null;
            return store.ReadContinuation(scope, sample);
        }

        internal bool StillBound(Observation sample) => store.ReadRoute(scope) is { } route &&
            route.Token == sample.Attachment && route.Connection == sample.Next.Connection && Owns(sample);
    }
}

internal sealed partial class SessionFeed
{
    // A witness for exactly one output, never a seed for the ordinary feed.
    internal sealed record ObserverPosition(Guid Attachment, NativeIngress.Cursor Marker,
        NativeIngress.Cursor End, NativeRangeProof Prefix, NativeIngress.Cursor Previous, string Digest);

    internal sealed class NativeObserver : IAsyncDisposable
    {
        readonly SessionFeed feed;
        readonly AgentHost.NativeWriter writer;
        readonly ClientConnection target;
        readonly SemaphoreSlim serial = new(1, 1);
        ObserverPosition? sent;
        bool failed;

        internal NativeObserver(Conductor service, SessionFeed feed, AgentHost.NativeWriter writer, DuplexLink pipe)
        {
            this.feed = feed;
            this.writer = writer;
            var (input, output) = pipe.AgentEnd;
            var rpc = new JsonRpcConnection(input, output, "isolated resume observer");
            target = new ClientConnection(service, rpc);
            var initialize = rpc.RequestHandler!;
            rpc.RequestHandler = (request, ct) => request.Method == AcpMethods.Agent.Initialize
                ? initialize(request, ct)
                : throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            rpc.RequestArrived = null;
            rpc.RequestDone = null;
            rpc.NotificationHandler = null;
            rpc.Start();
        }

        internal Action<string, string>? Trace { set => target.Rpc.Trace = value; }

        // Serialize output per observer. Neither slow writes nor SQLite reads
        // hold the shared publication gate. After partial output never retry
        // on this wire, even if the old position would otherwise still match.
        internal async Task<ObserverPosition?> PublishAsync(Observation sample, CancellationToken ct)
        {
            await serial.WaitAsync(ct);
            bool started = false;
            try
            {
                if (failed || !target.IsV2 || target.Rpc.IsClosed ||
                    await writer.ReadForObserverAsync(sample, ct) is not { } view) return null;
                var skip = sent?.Prefix.Count ?? 0;
                if (sent is { } prior && (prior.Attachment != sample.Attachment || prior.Marker != view.Marker ||
                    prior.Previous != view.Previous.Checkpoint || prior.Digest != view.Previous.Digest ||
                    view.End.Position < prior.End.Position || skip > view.Rows.Count ||
                    NativeRangeProof.Create(view.Marker.Position, prior.End, view.Rows.Take(skip).ToArray()) != prior.Prefix))
                    return null;
                var next = new ObserverPosition(sample.Attachment, view.Marker, view.End, sample.Prefix,
                    view.Previous.Checkpoint, view.Previous.Digest);
                if (!await CheckAsync(sample, null, ct)) return null;
                if (sent == next) return sent;
                started = true;
                Func<bool> owns = () => writer.Owns(sample);
                if (sent == null && !await ReplayAsync(owns, view, ct)) return null;
                foreach (var row in view.Rows.Skip(skip))
                {
                    ct.ThrowIfCancellationRequested();
                    if (V2ClientProjection.Update(row, false) is not { } patch ||
                        !await SendAsync(owns, row.SessionId, patch, false)) return null;
                }
                // The source may have resumed again or lost the overlap during a slow write.
                if (await writer.ObserveReplacementAsync(sample, ct) == null ||
                    !writer.StillBound(sample) || !await CheckAsync(sample, next, ct)) return null;
                started = false;
                return sent;
            }
            finally
            {
                if (started) failed = true;
                serial.Release();
            }
        }

        async Task<bool> CheckAsync(Observation sample, ObserverPosition? next, CancellationToken ct)
        {
            await feed.gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (feed.Retired || target.Rpc.IsClosed || !writer.Owns(sample) || feed.HasSuccessorInput)
                    return false;
                if (next != null) sent = next;
                return true;
            }
            finally { feed.gate.Release(); }
        }

        async Task<bool> ReplayAsync(Func<bool> owns, Continuation view, CancellationToken ct)
        {
            List<string> routes = [feed.SessionId];
            foreach (var (session, patch) in view.Previous.History)
            {
                ct.ThrowIfCancellationRequested();
                if (!await SendAsync(owns, session, patch.DeepClone().AsObject(), true)) return false;
                if (SubagentRouting.Announcement(patch) is { } child && !routes.Contains(child)) routes.Add(child);
            }
            foreach (var session in routes)
            {
                ct.ThrowIfCancellationRequested();
                if (!await SendAsync(owns, session, new() { ["sessionUpdate"] = "replay_complete" }, false)) return false;
            }
            return true;
        }

        // Stop at the next frame after local ownership is lost. No lock spans
        // the write. External SQLite changes are checked at acknowledgement.
        Task<bool> SendAsync(Func<bool> owns, string session, JsonObject patch, bool history) =>
            session != feed.SessionId && target.Subagents.RootOf(session) != feed.SessionId
                ? Task.FromResult(false)
                : feed.SendProjectedV2Async(target, patch, session, history, snapshot: false, batch: null,
                    native: true, observerOwns: owns);

        public ValueTask DisposeAsync() => target.Rpc.DisposeAsync();
    }
}
