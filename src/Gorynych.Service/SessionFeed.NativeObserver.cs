using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;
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

        internal bool ForFeed(AgentHost owner, SessionFeed feed) => host == owner &&
            scope.Root == feed.SessionId;
        internal bool OnRoute(JsonRpcConnection rpc) => link.Rpc == rpc && Current() && host.RouteOf(scope.Root) == link;

        internal sealed record Extension(NativeIngress.Cursor End, NativeSessionUpdate[] Rows);

        internal async Task<Extension?> ExtensionAsync(Preview preview, CancellationToken ct)
        {
            if (await NativeHostRead.SampleAsync(host, link, scope.Root, ct) is not { } latest ||
                latest.Next.Connection != preview.Sample.Next.Connection ||
                latest.Next.Position < preview.Sample.Next.Position || !Owns(latest.Next)) return null;
            int skip = preview.Sample.Tail.Count;
            var prefix = latest with { Next = preview.Sample.Next, Tail = latest.Tail.Take(skip).ToArray() };
            if (!preview.SameAs(new(preview.Previous, prefix))) return null;
            return new(latest.Next, latest.Tail.Skip(skip).ToArray());
        }

        internal Action? BeforeAdmissionForTests { get; set; }

        internal bool Admit(Preview preview, JsonRpcConnection rpc, Func<bool> tryJoin)
        {
            BeforeAdmissionForTests?.Invoke();
            return store.AdmitSubscriber(scope, token, preview.Sample.Next.Connection, preview.Previous, () =>
            {
                lock (host.linksGate) return OnRoute(rpc) && tryJoin();
            });
        }

        internal bool Owns(Observation sample) => sample.Attachment == token && Owns(sample.Next);
        internal bool Owns(NativeIngress.Cursor end) => Current() && end.Root == scope.Root &&
            end.Connection == link.NativeConnectionId && host.RouteOf(scope.Root) == link;

        internal sealed record Preview(SessionFeed.HistoricalDialogue Previous, NativeHostRead.ResumeSample Sample)
        {
            internal bool SameAs(Preview other) =>
                Previous.Checkpoint == other.Previous.Checkpoint && Previous.Digest == other.Previous.Digest &&
                Sample.Next == other.Sample.Next && Sample.Replay.End == other.Sample.Replay.End &&
                NativeRangeProof.Create(NativeHostRead.ReplayDomain, Sample.Replay.End, Sample.Replay.History) ==
                    NativeRangeProof.Create(NativeHostRead.ReplayDomain, other.Sample.Replay.End, other.Sample.Replay.History) &&
                NativeRangeProof.Create(Sample.Replay.End.Position, Sample.Next, Sample.Tail) ==
                    NativeRangeProof.Create(other.Sample.Replay.End.Position, other.Sample.Next, other.Sample.Tail);
        }

        internal async Task<Preview?> ReadPreviewAsync(CancellationToken ct)
        {
            if (scope.Adapter != "codex-acp" || !Current() || link.NativeConnectionId is not Guid connection ||
                await NativeHostRead.SampleAsync(host, link, scope.Root, ct) is not { } sample ||
                SessionFeed.ReadReplacementDialogue(scope, store, token, connection) is not { } old ||
                !NativeHybridPreview.Matches(old, sample) || !Owns(sample.Next)) return null;
            return new(old, sample);
        }

        internal async Task<Continuation?> ReadForObserverAsync(Observation sample, CancellationToken ct, bool allowGrowth)
        {
            if (!Owns(sample) || await ObserveReplacementAsync(sample, ct) is not { } latest ||
                (!allowGrowth && (latest.Next != sample.Next || latest.Prefix != sample.Prefix))) return null;
            return store.ReadContinuation(scope, sample);
        }

        // Follow owns this writer for the duration of the diagnostic. Never
        // advance the ordinary checkpoint or recover by skipping a lost prefix.
        internal Task<Stop> FollowAsync(SessionFeed.NativeObserver output, TimeSpan interval,
            TimeSpan timeout, CancellationToken ct, TimeSpan? idleLimit)
        {
            Observation? prior = null;
            return RunWorkerAsync(interval, timeout, ct, idleLimit, async token =>
            {
                if (!await output.ReadyAsync(this, token)) return null;
                var sample = await ObserveReplacementAsync(prior, token);
                if (sample == null) return null;
                if (prior?.Next == sample.Next && prior.Prefix == sample.Prefix)
                    return NativeCommitResult.Unchanged;
                if (!await output.ReadyAsync(this, token)) return null;
                var result = store.CommitContinuation(scope, sample);
                if (result is not (NativeCommitResult.Committed or NativeCommitResult.Unchanged)) return result;
                // The host can advance while writing this prefix. Publish only
                // the committed rows and verify the overlap again after output.
                var position = await output.PublishCommittedAsync(sample, token);
                token.ThrowIfCancellationRequested();
                if (position == null) return null;
                prior = sample;
                return NativeCommitResult.Committed;
            });
        }

        internal bool StillBound(Observation sample) => store.ReadRoute(scope) is { } route &&
            route.Token == sample.Attachment && route.Connection == sample.Next.Connection && Owns(sample);
    }
}

internal sealed partial class SessionFeed
{
    // Only the test server supplies a writer. A failed partial replay cannot
    // fall back on this connection. The ordinary subscription starts at TryAttach.
    internal async Task<long> AttachSettledAsync(ClientConnection client, AgentHost.NativeWriter writer,
        JsonRpcConnection rpc, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        var position = await NativeObserver.JoinAsync(this, writer, client, rpc, timeout.Token);
        if (position == null) throw new JsonRpcException(JsonRpcException.InternalError,
            "Unproven diagnostic resume boundary. Discard this connection.");
        StopIdle();
        return position.Value;
    }

    // A witness for exactly one output, never a seed for the ordinary feed.
    internal sealed record ObserverPosition(Guid Attachment, NativeIngress.Cursor Marker,
        NativeIngress.Cursor End, NativeRangeProof Prefix, NativeIngress.Cursor Previous, string Digest);

    internal sealed class NativeObserver : IAsyncDisposable
    {
        readonly SessionFeed feed;
        readonly AgentHost.NativeWriter writer;
        readonly ClientConnection target;
        readonly SemaphoreSlim serial = new(1, 1);
        volatile ObserverPosition? sent;
        internal ObserverPosition? LastPublished => sent;
        volatile bool outputSealed;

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

        // One disposable output. No registration, durable continuation or
        // reusable publication position, even when every write succeeds.
        internal Task<bool> PreviewSettledAsync(CancellationToken ct) => PreviewAsync(ct);

        NativeObserver(SessionFeed feed, AgentHost.NativeWriter writer, ClientConnection target) =>
            (this.feed, this.writer, this.target) = (feed, writer, target);

        internal static Task<long?> JoinAsync(SessionFeed feed, AgentHost.NativeWriter writer, ClientConnection client,
            JsonRpcConnection rpc, CancellationToken ct) =>
            new NativeObserver(feed, writer, client).JoinAsync(rpc, ct);

        async Task<long?> JoinAsync(JsonRpcConnection rpc, CancellationToken ct)
        {
            if (!await ReadyAsync(writer, ct) || await writer.ReadPreviewAsync(ct) is not { } preview) return null;
            var tail = new ReplayTail();
            bool Owns() => !tail.Overflowed && !target.Rpc.IsClosed && !feed.Retired &&
                writer.OnRoute(rpc) && Interlocked.Read(ref feed.nativeReceiptVersion) == 0;
            bool Quiet() => Owns() && !feed.HasSuccessorInput && !feed.AgentTurnRunning &&
                feed.TurnGate.CurrentCount == 1 && feed.Asking == 0 && feed.PendingRequests == 0;
            await feed.gate.WaitAsync(ct);
            try
            {
                if (!Quiet() || feed.Clients().Contains(target)) return null;
                lock (feed.clientsGate) feed.replayTails.Add(target, tail);
            }
            finally { feed.gate.Release(); }

            try
            {
                // Refuse ambiguous overlap before the first frame. From this
                // point onwards the feed alone orders live events for this client.
                if (await writer.ReadPreviewAsync(ct) is not { } again || !preview.SameAs(again)) return null;
                await feed.gate.WaitAsync(ct);
                try { if (!Quiet() || !tail.IsEmpty || tail.CommandsChanged) return null; }
                finally { feed.gate.Release(); }
                using var interrupt = ct.Register(() => { _ = target.Rpc.DisposeAsync().AsTask(); });
                if (!await PrefixAsync(Owns, preview, ct)) return null;

                List<JsonObject> delivered = [];
                long deliveredBytes = 0;
                target.DiagnosticFrame = frame => delivered.Add(frame);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    ReplayRow? row;
                    (Guid Connection, string Service, string Native)? binding;
                    long position = 0;
                    await feed.gate.WaitAsync(ct);
                    try
                    {
                        if (!Owns() || tail.CommandsChanged) return null;
                        binding = tail.Binding;
                        row = tail.IsEmpty ? null : tail.Take();
                        if (row == null) position = feed.Journal.LastPosition;
                    }
                    finally { feed.gate.Release(); }
                    if (row != null)
                    {
                        deliveredBytes += row.Bytes;
                        if (deliveredBytes > ReplayTailMaxBytes || delivered.Count >= ReplayTailMaxRows ||
                            !await DeliverAsync(row, Owns)) return null;
                        continue;
                    }
                    var extension = await writer.ExtensionAsync(preview, ct);
                    if (extension == null) return null;
                    bool covered = NativeHybridPreview.Covers(preview.Sample.Next, extension.Rows, delivered, binding);
                    var capture = covered && binding is { } ids && writer.CaptureHybrid
                        ? new HybridCapture(feed, writer, preview, new(preview.Sample.Next, extension.End, extension.Rows,
                            delivered.ToArray(), ids))
                        : null;

                    // Pin the SQLite route, then the local writer. Never wait
                    // for the feed gate with either held. Retry on new rows.
                    bool retry = false;
                    bool TryJoin()
                    {
                        if (!feed.gate.TryEnter()) return retry = true;
                        try
                        {
                            if (!Owns() || tail.CommandsChanged || ct.IsCancellationRequested) return false;
                            if (!tail.IsEmpty || binding != tail.Binding) return retry = true;
                            if (!covered) return false;
                            lock (feed.clientsGate)
                            {
                                if (!Owns() || !feed.TryAttach(target)) return false;
                                target.Hybrid = capture;
                                feed.replayTails.Remove(target);
                            }
                            return true;
                        }
                        finally { feed.gate.Release(); }
                    }
                    if (!writer.Admit(preview, rpc, TryJoin)) return null;
                    if (!retry) return position;
                }
            }
            finally
            {
                target.DiagnosticFrame = null;
                lock (feed.clientsGate) feed.replayTails.Remove(target);
            }
        }

        async Task<bool> DeliverAsync(ReplayRow row, Func<bool> owns)
        {
            if (row.History || row.NativeTarget != null && row.NativeTarget != feed.SessionId) return false;
            if (row.NonIdleOnly && !target.HasNonIdleV2State(feed.SessionId)) return true;
            var patch = JsonNode.Parse(row.Model ?? row.Update)!.AsObject();
            if (SubagentRouting.SessionOf(patch) != null || SubagentRouting.Announcement(patch) != null ||
                UpdateMetadata.Text(patch["sessionUpdate"]) is "subagent_update" or "replay_complete") return false;
            if (row.NativeTarget != null) return await SendAsync(owns, feed.SessionId, patch, false);
            return await feed.SendV2UpdateAsync(target, row.Model == null
                ? new JournalUpdateFormat.Writer().Encode(patch) : patch, observerOwns: owns);
        }

        async Task<bool> PrefixAsync(Func<bool> owns, AgentHost.NativeWriter.Preview preview, CancellationToken ct)
        {
            if (!await ReplayAsync(owns, preview.Previous, ct)) return false;
            foreach (var row in preview.Sample.Tail)
            {
                ct.ThrowIfCancellationRequested();
                if (V2ClientProjection.Update(row, false) is not { } patch ||
                    !await SendAsync(owns, row.SessionId, patch, false)) return false;
            }
            return true;
        }

        async Task<bool> PreviewAsync(CancellationToken ct)
        {
            await serial.WaitAsync(ct);
            try
            {
                if (outputSealed || sent != null || !await ReadyAsync(writer, ct) ||
                    await writer.ReadPreviewAsync(ct) is not { } preview) return false;
                bool Owns() => writer.Owns(preview.Sample.Next) && Interlocked.Read(ref feed.nativeReceiptVersion) == 0;
                if (!await ReadyAsync(writer, ct) || !Owns()) return false;
                outputSealed = true; // Seal the connection before the first possible write.
                using var interrupt = ct.Register(() => { _ = target.Rpc.DisposeAsync().AsTask(); });
                if (!await PrefixAsync(Owns, preview, ct)) return false;
                if (await writer.ReadPreviewAsync(ct) is not { } after || !preview.SameAs(after)) return false;
                await feed.gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    return !feed.Retired && !target.Rpc.IsClosed && Owns() && !feed.HasSuccessorInput;
                }
                finally { feed.gate.Release(); }
            }
            finally { serial.Release(); }
        }

        internal Task<AgentHost.NativeWriter.Stop> FollowAsync(TimeSpan interval, TimeSpan timeout,
            CancellationToken ct, TimeSpan? idleLimit = null) =>
            writer.FollowAsync(this, interval, timeout, ct, idleLimit);

        internal async Task<bool> ReadyAsync(AgentHost.NativeWriter owner, CancellationToken ct)
        {
            if (outputSealed || owner != writer || !target.IsV2 || target.Rpc.IsClosed) return false;
            await feed.gate.WaitAsync(ct);
            try { return !feed.Retired && !feed.HasSuccessorInput; }
            finally { feed.gate.Release(); }
        }

        internal async Task<ObserverPosition?> PublishCommittedAsync(Observation sample, CancellationToken ct)
        {
            // A stalled pipe must not keep the attachment alive past its deadline.
            using var interrupt = ct.Register(() => { _ = target.Rpc.DisposeAsync().AsTask(); });
            return await PublishCoreAsync(sample, ct, committed: true);
        }

        // Serialize output per observer. Neither slow writes nor SQLite reads
        // hold the shared publication gate. After partial output never retry
        // on this wire, even if the old position would otherwise still match.
        internal Task<ObserverPosition?> PublishAsync(Observation sample, CancellationToken ct) =>
            PublishCoreAsync(sample, ct, committed: false);

        async Task<ObserverPosition?> PublishCoreAsync(Observation sample, CancellationToken ct, bool committed)
        {
            await serial.WaitAsync(ct);
            bool started = false;
            try
            {
                if (outputSealed || !target.IsV2 || target.Rpc.IsClosed) return null;
                var view = await writer.ReadForObserverAsync(sample, ct, allowGrowth: committed);
                if (view == null) return null;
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
                if (sent == null && !await ReplayAsync(owns, view.Previous, ct)) return null;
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
                if (started) outputSealed = true;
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

        async Task<bool> ReplayAsync(Func<bool> owns, HistoricalDialogue previous, CancellationToken ct)
        {
            List<string> routes = [feed.SessionId];
            foreach (var (session, patch) in previous.History)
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
