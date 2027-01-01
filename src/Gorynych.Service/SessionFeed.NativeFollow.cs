using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // One explicitly selected v2 root. The host owns the source cursor. Here
    // we share an ordered, bounded sequence of immutable patches. A slow
    // reader holds only an index and never delays a peer or a host pull.
    NativeStream? native; // membership, frames and offsets under clientsGate
    // Keep only the last proven idle position while the idle timer runs.
    // The host will check for intervening work under its upstream writer.
    sealed record Unattended(HostLink Link, long Epoch, NativeIngress.Cursor Position, bool ReplayedRootInput);
    Unattended? unattended; // clientsGate

    internal NativeIngress.Cursor? TakeIdleNativePosition(HostLink link, bool requireReplay = false)
    {
        lock (clientsGate)
        {
            if (unattended is not { } last || last.Link != link || link.Rpc.IsClosed ||
                requireReplay && !last.ReplayedRootInput ||
                Volatile.Read(ref routeEvidenceEpoch) != last.Epoch || native is not null ||
                retired || clients.Count != 0 || Users != 0 || PendingRequests != 0 || Asking != 0)
                return null;
            unattended = null;
            return last.Position;
        }
    }

    // The administrative stop may encounter an open editor or the idle
    // timer of its last reader. Keep the proof on a refused stop. The host
    // still checks this exact cursor under its upstream writer.
    internal NativeIngress.Cursor? NativeStopPosition(HostLink link)
    {
        lock (clientsGate)
        {
            if (retired || link.Rpc.IsClosed || nativeUse is not null || Users != 0 ||
                PendingRequests != 0 || Asking != 0 || Relaying || PendingAdapterPrompt?.NativeTurn is not null)
                return null;
            if (native is { } stream)
                return stream.Link == link && stream.CurrentUnderGate && stream.GuardsClose &&
                    stream.HadActiveReader && !stream.UncertainInput && stream.Idle &&
                    stream.ForegroundActive == false && stream.SteeringInputs.Count == 0
                    ? stream.LastReadUnderGate : null;
            return unattended is { } last && last.Link == link && clients.Count == 0 &&
                Volatile.Read(ref routeEvidenceEpoch) == last.Epoch ? last.Position : null;
        }
    }

    internal (string State, bool Foreground, bool Background) NativeActivity()
    {
        lock (clientsGate)
        {
            var foreground = nativeUse?.Foreground == true || native?.ForegroundActive == true;
            var state = native is { CurrentUnderGate: true } stream ? stream.ActivityName :
                unattended is not null ? "idle" : "unknown";
            return (state, foreground, nativeUse?.Background == true);
        }
    }

    // Only the native reader consumes these lists. Pin this particular
    // route independently of the compatibility feed's activity snapshots.
    // An unreadable page must not turn a busy foreground or a nonempty
    // background list into an idle signal. Count a route only once.
    internal sealed record NativeUse(JsonRpcConnection Source, bool Foreground, bool Background, bool Returning = false);
    volatile NativeUse? nativeUse; // written under clientsGate
    internal NativeDiscovery? NativeSelection { get; init; }
    internal bool HasNativeWork => nativeUse is not null;
    internal bool HasNativeBackgroundOn(JsonRpcConnection source) =>
        nativeUse is { Background: true, Foreground: false } held && held.Source == source;

    // A compatibility snapshot can require us to wait for live work.
    // Only the original native stream can tell readers what that work is.
    internal void ExpectNativeBackground(JsonRpcConnection source)
    {
        lock (clientsGate)
            if (!retired && native is null && nativeUse is null)
                nativeUse = new(source, Foreground: false, Background: true, Returning: true);
    }

    // A failed live stream leaves its last work pinned. Only an explicit
    // idle report for that same hold can allow a new, complete replay.
    internal NativeUse? UnobservedUse
    {
        get
        {
            if (nativeUse is null) return null;
            lock (clientsGate)
                return !retired && native is null && adopted is null && PendingAdapterPrompt is null &&
                    (PendingRequests == 0 && Asking == 0 || OnlyAsyncFormsUnderGate(nativeUse?.Source)) ? nativeUse : null;
        }
    }

    internal bool ConfirmReturningIdle(NativeUse expected)
    {
        lock (clientsGate)
        {
            if (!ReferenceEquals(UnobservedUse, expected)) return false;
            nativeUse = null;
            return true;
        }
    }

    internal JsonRpcConnection? ReturningNativeBackground =>
        nativeUse is { Returning: true } held ? held.Source : null;

    internal bool HasNativeSubscription(ClientConnection client, HostLink link) =>
        ActiveNativeReader(client)?.Link == link;

    // Capture the exact reader before waiting for a turn. Closing and
    // resuming on the same pair of RPCs creates a different subscription.
    internal NativeReader? ActiveNativeReader(ClientConnection client)
    {
        lock (clientsGate)
            return native?.Readers.GetValueOrDefault(client) is { Active: true } reader &&
                reader.CurrentUnderGate && !client.IsClosingV2(SessionId) ? reader : null;
    }

    internal Task CancelNativeAsync(ClientConnection client, string origin)
    {
        NativeReader reader;
        lock (clientsGate)
        {
            // Both session/cancel and the implicit cancellation on close
            // come through here. Neither may affect work a viewer observes.
            if (NativeViewerUnderGate || native?.Readers.GetValueOrDefault(client) is not { Active: true } active)
                return Task.CompletedTask;
            reader = active;
            if (origin == "client" && reader.CurrentUnderGate)
            {
                native.UserStops++;
                if (native.Automatic is { } opening) opening.Cancel();
                else if (PublishedReader(reader) && NativeSelection?.CanWrite(SessionId) == true &&
                    reader.Link.NativeOwner is { } owner)
                    NativeUserObserver?.UserCancelled(new(owner.Name, SessionId));
            }
        }
        return reader.CancelAsync(origin);
    }

    internal void WakeNative(JsonRpcConnection source)
    {
        lock (clientsGate)
            if (native is { } stream && stream.Link.Rpc == source && stream.Wake.CurrentCount == 0)
                stream.Wake.Release();
    }

    internal void RevokeNative(JsonRpcConnection? source = null)
    {
        lock (clientsGate)
        {
            if (native is { } stream && (source is null || stream.Link.Rpc == source))
                stream.StopUnderGate(failed: true);
            if (source is null || nativeUse?.Source == source) nativeUse = null;
            if (source is null || unattended?.Link.Rpc == source) unattended = null;
        }
    }

    Task DetachNativeUnderGate(ClientConnection client)
    {
        if (native is not { } stream || !stream.Readers.Remove(client, out var reader))
            return Task.CompletedTask;
        // A disconnect does not finish a turn, answer a permission request
        // or stop background work. Another reader may join this same pump.
        if (stream.PeerOwner == reader) stream.DropPeerUnderGate();
        reader.CaughtUp?.TrySetResult();
        var drain = reader.Active ? reader.Finished.Task : Task.CompletedTask;
        // A pending replay, question or background job may retain this stream.
        // Only a published pilot writer lets another active reader continue
        // with plain input. Key ownership always ends with its last reader.
        if (stream.Created && !stream.Readers.Values.Any(r => r.Active && !r.Client.Rpc.IsClosed))
        {
            if (stream.KeyOpening is not null || NativeSelection?.CanWrite(SessionId) != true)
                stream.InputRetired = true;
            if (stream.KeyOpening is not null) drain = Task.WhenAll(drain, stream.RevokeKeysUnderGate());
        }
        if (stream.UnusedUnderGate) stream.StopUnderGate(failed: false);
        else stream.SignalUnderGate();
        return drain;
    }

    // The host can withdraw a question without changing the ACP state.
    internal void NativeRequestDone()
    {
        lock (clientsGate)
            if (native is { UnusedUnderGate: true } stream) stream.StopUnderGate(failed: false);
    }

    void CheckViewerIdleUnderGate()
    {
        if (NativeViewerUnderGate && (nativeUse is not null || native?.ForegroundActive == true ||
            PendingAdapterPrompt?.NativeTurn is { IsCompleted: false }))
            throw new JsonRpcException(JsonRpcException.InternalError,
                "A viewer cannot stop active work. Close the session after the work finishes.");
    }

    internal NativeIngress.Cursor? ViewerClosePosition(ClientConnection client, HostLink? link)
    {
        if (!NativeViewerByDefault) return null;
        lock (clientsGate)
        {
            if (!NativeViewerUnderGate) return null;
            CheckViewerIdleUnderGate();
            if (link is null) return null; // Only the local subscription will be released.
            if (native is not { GuardsClose: true } stream || stream.Link != link ||
                stream.Readers.GetValueOrDefault(client) is not { Paused: true, CurrentUnderGate: true } reader ||
                reader.Next != stream.End)
                throw Conductor.NativeHistoryUnavailable();
            return stream.LastReadUnderGate;
        }
    }

    // session/close must follow the actual foreground terminal on this
    // reader's wire. Only this reader pauses. A failed close resumes it.
    internal async Task<IDisposable> QuiesceNativeAsync(ClientConnection client, CancellationToken ct)
    {
        NativeStream stream;
        NativeReader reader;
        lock (clientsGate)
        {
            if (Relaying) throw Conductor.NativeHistoryUnavailable();
            stream = native ?? throw Conductor.NativeHistoryUnavailable();
            reader = stream.Readers.GetValueOrDefault(client) ?? throw Conductor.NativeHistoryUnavailable();
        }
        // A prompt can already be acknowledged while its first running
        // update is still in flight. Join exactly the dispatched request
        // that preceded cancellation, even if it ends during the first pull.
        var turn = PendingAdapterPrompt?.NativeTurn;
        await stream.RefreshAsync(ct);
        if (turn is not null)
        {
            lock (clientsGate) CheckViewerIdleUnderGate();
            await turn.WaitAsync(ct);
            await stream.RefreshAsync(ct);
        }
        while (true)
        {
            Task changed;
            lock (clientsGate)
            {
                if (!reader.CurrentUnderGate) throw Conductor.NativeHistoryUnavailable();
                CheckViewerIdleUnderGate();
                if (stream.ForegroundActive != true && reader.Next == stream.End &&
                    (stream.KeyWrites is null || stream.KeyWrites.CanClose(SessionId, stream.Frames)))
                {
                    reader.Paused = true;
                    return new NativeClose(this, stream, reader);
                }
                changed = stream.Changed.Task;
            }
            await changed.WaitAsync(ct);
        }
    }

    sealed class NativeClose(SessionFeed feed, NativeStream stream, NativeReader reader) : IDisposable
    {
        public void Dispose()
        {
            lock (feed.clientsGate)
            {
                if (reader.CurrentUnderGate)
                {
                    reader.Paused = false;
                    stream.SignalUnderGate();
                    return;
                }
                // A successful close has already detached this client. A
                // failed close can also remove the route (the host is pinned).
                // Never leave an attached client with no stream to wake it.
                if (!feed.clients.Contains(reader.Client)) return;
            }
            _ = reader.Client.Rpc.DisposeAsync();
        }
    }

    // Called with OpenGate held. A second reader never opens another
    // upstream replay while the first reader is still receiving history.
    internal Task<NativeReader>? JoinNativeAsync(ClientConnection client, CancellationToken ct)
    {
        NativeStream? stream;
        lock (clientsGate) stream = native;
        return stream is null ? null : RegisterNativeAsync(client, stream, first: false, ct);
    }

    internal Task<NativeReader> StartNativeAsync(ClientConnection client, HostLink link,
        long epoch, NativeIngress.Cursor start, JsonObject result, bool work, CancellationToken ct, long? priorReply = null,
        bool priorCreation = false) =>
        RegisterNativeAsync(client, new(this, link, epoch, start, result, created: false, work, priorCreation) { PriorReply = priorReply },
            first: true, ct);

    internal async Task AttachNewNativeAsync(ClientConnection client, HostLink link, NativeHostRead.NewStart start,
        CancellationToken ct, Action<Func<Task>> afterAnswer, bool work, ReadOnlyState? restriction,
        NativeSessionPeers? automatic = null, JsonArray? initialOptions = null)
    {
        if (start.Link != link || start.Connection == Guid.Empty || start.Position < 0)
            throw Conductor.NativeHistoryUnavailable();
        var stream = new NativeStream(this, link, RouteEvidenceEpoch,
            new(start.Connection, SessionId, start.Position), new() { ["sessionId"] = SessionId }, created: true, work)
            { KeyOpening = start.KeyOpening, Restriction = restriction, PriorReply = start.PilotThrough, Automatic = automatic };
        if (initialOptions is not null) stream.Result["configOptions"] = initialOptions.DeepClone();
        var reader = await RegisterNativeAsync(client, stream, first: true, ct);
        // No replay marker on session/new. Drain from index zero, including
        // notifications the host observed before we even knew the new ID.
        afterAnswer(reader.ActivateAsync);
    }

    async Task<NativeReader> RegisterNativeAsync(ClientConnection client, NativeStream stream, bool first,
        CancellationToken ct, NativeTransfer? transfer = null)
    {
        var reader = new NativeReader(this, stream, client);
        if (!NativeHistoryOnly || !client.IsV2 || !stream.OnRoute()) throw Conductor.NativeHistoryUnavailable();
        lock (clientsGate)
        {
            if (retired || client.Rpc.IsClosed || (first ? native is not null : native != stream || stream.AwaitingCreator))
                throw Conductor.NativeHistoryUnavailable();
            if (!stream.Readers.TryAdd(client, reader))
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "This client already follows the session.");
            // This reader already has its own replay. It will consume
            // only the suffix after the adapter's exact reply position.
            if (!first && transfer is not null) reader.Next = stream.End;
            unattended = null;
            native = stream;
        }
        try
        {
            await stream.RefreshAsync(ct, initial: first);
            lock (clientsGate)
            {
                var literal = transfer is not null || first && (stream.Created || stream.PriorReply is null);
                if (!reader.CurrentUnderGate || !literal && (stream.ForegroundActive is null || !stream.CanSnapshot))
                    throw Conductor.NativeHistoryUnavailable();
                if (!first || !stream.Created)
                {
                    if (transfer is not null)
                    {
                        reader.Prefix = stream.JoinThrough(transfer);
                        reader.Result = transfer.Result;
                        reader.AnswerPosition = transfer.Through.Position;
                        if (Conductor.ReadOnlyOf(transfer.Result["_meta"]) is { } denied) stream.Restriction = denied;
                    }
                    else
                    {
                        if (!first && stream.Partial) throw Conductor.NativeHistoryUnavailable();
                        reader.Prefix = stream.Frames.ToArray();
                    }
                    reader.LiteralReplay = literal;
                    reader.Next = stream.End;
                }
            }
            return reader;
        }
        catch
        {
            reader.Remove();
            throw;
        }
        finally
        {
            // The first reader may disconnect after a validated page pins
            // the route. A retained stream still has to observe a later
            // empty list. A discarded stream already cancelled its lifetime.
            if (first) _ = stream.PumpAsync();
        }
    }

    internal sealed partial class NativeStream(SessionFeed feed, HostLink link, long epoch, NativeIngress.Cursor start,
        JsonObject result, bool created, bool work = false, bool priorCreation = false, NativeTranscript? replay = null)
    {
        readonly SemaphoreSlim reading = new(1, 1);
        readonly CancellationTokenSource lifetime = new();
        // A returning reader replays a creation's rows without becoming
        // the creator or inheriting any right to use an idempotency key.
        internal readonly bool FromCreation = created || priorCreation;
        readonly NativeTranscript transcript = replay ?? new(feed.SessionId, follow: true, created || priorCreation, work,
            streaming: feed.NativeSelection is { Pilot: true });
        NativeIngress.Cursor next = start;
        internal NativeIngress.Cursor LastReadUnderGate => next;
        internal bool AwaitingCreator = created, InputRetired;
        internal bool GuardsInput, GuardsClose, HadActiveReader, UncertainInput;
        internal bool VerifiedIdleReplay;
        internal ReadOnlyState? Restriction = Conductor.ReadOnlyOf(result["_meta"]);
        internal readonly HostLink Link = link;
        internal readonly bool Created = created;
        internal long? PriorReply { get; init; }
        internal readonly long StartPosition = start.Position;
        internal Guid? KeyOpening;
        internal Task<bool>? KeyActivation;
        internal CancellationToken Lifetime => lifetime.Token;
        internal NativeKeyWrites? KeyWrites;
        internal bool? ForegroundActive;
        internal Guid? SteerInterval;
        internal readonly HashSet<NativeSteer> SteeringInputs = [];
        internal bool Idle, ExplicitIdle;
        bool replayedRootInput;
        internal string ActivityName = "unknown";
        internal Task? PublishedTerminal; // clientsGate, set only by a root terminal
        internal bool CanSnapshot;
        internal readonly JsonObject Result = result;
        internal readonly List<NativeTranscript.Frame> Frames = [];
        internal readonly Dictionary<ClientConnection, NativeReader> Readers = [];
        internal readonly SemaphoreSlim Wake = new(0, 1);
        internal TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool UnusedUnderGate => Readers.Count == 0 && feed.nativeUse is null &&
            (!work || feed.Asking == 0 && feed.PendingRequests == 0 && feed.PendingAdapterPrompt?.NativeTurn is null);

        internal bool CurrentUnderGate => feed.native == this && !feed.retired && !Link.Rpc.IsClosed &&
            Volatile.Read(ref feed.routeEvidenceEpoch) == epoch;

        // Never acquire the route lock from inside clientsGate.
        internal bool OnRoute() => Link.NativeRead && Link.NativeOwner is { } host &&
            host.OnCurrentRoute(feed.SessionId, Link.Rpc, current =>
                current == Link && feed.RouteEvidenceEpoch == epoch, false);

        internal void SignalUnderGate()
        {
            Changed.TrySetResult();
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Task RevokeKeysUnderGate()
        {
            if (KeyOpening is not { } opening) return Task.CompletedTask;
            KeyOpening = null;
            return NativeHostRead.RevokeKeysAsync(Link, opening);
        }

        internal void StopUnderGate(bool failed)
        {
            if (feed.native != this) return;
            RevokeAutomatic();
            if (!failed && work && GuardsClose && (HadActiveReader || VerifiedIdleReplay) && !UncertainInput &&
                CurrentUnderGate && UnusedUnderGate && ForegroundActive == false &&
                (feed.NativeSelection?.FullCatalog != true || Idle) &&
                (KeyWrites is null || KeyWrites.CanClose(feed.SessionId, Frames)))
                feed.unattended = new(Link, epoch, LastReadUnderGate, replayedRootInput);
            _ = RevokeKeysUnderGate();
            if (PeerOwner is not null) DropPeerUnderGate(disconnect: true);
            feed.native = null;
            _ = lifetime.CancelAsync();
            SignalUnderGate();
            if (!failed) return;
            // No local cursor or synthesized terminal can repair a broken
            // stream. Fail a pending replay, disconnect an active test link.
            foreach (var reader in Readers.Values)
                if (reader.Active && !reader.Paused)
                    _ = Task.Run(async () => await reader.Client.Rpc.DisposeAsync());
        }

        internal async Task RefreshAsync(CancellationToken ct, bool initial = false)
        {
            var pull = PullAsync(ct, initial);
            if (initial || ct == lifetime.Token)
            {
                await pull;
                return;
            }
            // Once the host has started paging, the shared cursor can
            // advance independently of this particular client's interest.
            try { await pull.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _ = pull.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }

        async Task PullAsync(CancellationToken ct, bool initial)
        {
            await reading.WaitAsync(ct);
            string? stage = null;
            try
            {
                if (!OnRoute()) throw Conductor.NativeHistoryUnavailable();
                using var stop = initial ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct)
                    : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var rows = new List<NativeTranscript.Frame>();
                Guid? interval = null;
                bool guarded = true, guardedClose = true;
                bool pace = feed.NativeSelection is { Pilot: true };
                var cursor = next;
                var restriction = Restriction;
                var openingRestriction = initial ? restriction : null;
                // Validate at the original adapter reply before using any
                // later work. Retake presents a joining reader's snapshot.
                if (initial && PriorReply is { } reply) await ReadThrough(reply);
                await ReadThrough(null);

                async Task ReadThrough(long? through)
                {
                    do
                    {
                        stop.CancelAfter(SendTimeout);
                        stage = "page";
                        var (batch, end, supportsGuard, supportsClose, supportsPacing) =
                            await NativeHostRead.PageAsync(Link, cursor, through, pace, stop.Token);
                        pace &= supportsPacing;
                        guarded &= supportsGuard;
                        guardedClose &= supportsClose;
                        through = end;
                        long last = cursor.Position;
                        foreach (var item in batch.Updates)
                        {
                            if (feed.NativeSelection is { Pilot: true } &&
                                (item.Position <= last || item.Position > batch.Next.Position))
                                throw Conductor.NativeHistoryUnavailable();
                            last = item.Position;
                            stage = UpdateMetadata.Text(item.Update["sessionUpdate"]) switch
                            {
                                "tool_call_update" => "tool",
                                "state_update" => "state",
                                "terminal_update" => "terminal",
                                "subagent_update" => "child",
                                _ => "update",
                            };
                            if (feed.ProjectNative(transcript, item, Link, ref restriction) is not { } frame) continue;
                            if (frame.Session == feed.SessionId) Volatile.Read(ref Automatic)?.Observe(item);
                            rows.Add(frame);
                            if (frame.Session == feed.SessionId && frame.Kind == "state_update")
                                interval = item.ForegroundInterval;
                        }
                        cursor = batch.Next;
                        // Release live rows in page-sized batches too. Only
                        // the final page carries the next admission cursor.
                        if (!initial && feed.NativeSelection is { Pilot: true } && cursor.Position < through)
                            Publish(tail: false);
                    } while (cursor.Position < through);
                    stage = "boundary";
                    transcript.ValidateOpening();
                    // The initial pages end at the reply. A restriction in
                    // that reply wins over any earlier full advertisement.
                    if (openingRestriction is not null) restriction = openingRestriction;
                    openingRestriction = null;
                }
                Publish(tail: true);

                void Publish(bool tail)
                {
                    var canSnapshot = transcript.CanSnapshot;
                    bool released = false;
                    if (!OnRoute()) throw Conductor.NativeHistoryUnavailable();
                    lock (feed.clientsGate)
                    {
                        if (!CurrentUnderGate) throw Conductor.NativeHistoryUnavailable();
                        if (tail) next = cursor;
                        paced = tail && pace;
                        // Publish alongside the cursor. A concurrent pull can
                        // already be decoding a newer state outside this gate.
                        ExplicitIdle = transcript.ExplicitIdle;
                        replayedRootInput = transcript.ReplayedRootInput;
                        GuardsInput = tail && guarded && !transcript.AwaitingQuiet;
                        GuardsClose = tail && guardedClose && !transcript.AwaitingQuiet;
                        Restriction = restriction;
                        if (restriction is not null && PeerOwner is not null) DropPeerUnderGate(disconnect: true);
                        if (restriction is not null) RevokeAutomatic();
                        if (rows.Count == 0 && !(initial && replay is not null))
                        {
                            if (tail && SteeringInputs.Count > 0) SignalUnderGate();
                            return;
                        }
                        if (SteeringInputs.Count > 0)
                            foreach (var row in rows)
                                if (row.Session == feed.SessionId)
                                    foreach (var attempt in SteeringInputs) attempt.Observe(row, Frames);
                        AppendUnderGate(rows);
                        if (!CurrentUnderGate) throw Conductor.NativeHistoryUnavailable();
                        CanSnapshot = canSnapshot;
                        if (rows.LastOrDefault(f => f.Session == feed.SessionId && f.Kind == "state_update") is { } state)
                        {
                            var activity = UpdateMetadata.Text(state.Value["state"]);
                            // As in the host projection, a foreground must
                            // precede idle. A stop reason alone cannot bind
                            // a stale snapshot to a newly submitted prompt.
                            ActivityName = transcript.AwaitingQuiet ? "unknown" : activity ?? "unknown";
                            Idle = ActivityName == "idle";
                            if (!Idle) PublishedTerminal = null;
                            else if (feed.PendingAdapterPrompt is { Insertion.ForwardedForAcceptance: true } pending &&
                                pending.Route == Link && (ForegroundActive == true ||
                                    rows.Any(f => f.Session == feed.SessionId && f.Kind == "state_update" &&
                                        UpdateMetadata.Text(f.Value["state"]) is "running" or "requires_action")))
                                PublishedTerminal = pending.NativeTurn;
                            ForegroundActive = transcript.AwaitingQuiet ? null : activity is "running" or "requires_action";
                            SteerInterval = activity == "running" ? interval : null;
                        }
                        var busy = work && ForegroundActive == true;
                        if (!busy && !transcript.HasBackground) feed.nativeUse = null;
                        else if (feed.nativeUse is not { Returning: false } held || held.Source != Link.Rpc ||
                            held.Foreground != busy || held.Background != transcript.HasBackground)
                            feed.nativeUse = new(Link.Rpc, busy, transcript.HasBackground);
                        if (tail && UnusedUnderGate)
                        {
                            StopUnderGate(failed: false);
                            released = true;
                        }
                        else SignalUnderGate();
                    }
                    if (released) feed.LastClientLeft?.Invoke();
                    rows.Clear();
                }
            }
            catch (Exception e)
            {
                if (!initial && !lifetime.IsCancellationRequested)
                    ServiceLog.Warn($"{feed.SessionId}: native follow failed at {stage ?? "route"} ({e.GetType().Name})");
                lock (feed.clientsGate) StopUnderGate(failed: true);
                throw;
            }
            finally { reading.Release(); }
        }

        internal async Task PumpAsync()
        {
            try
            {
                while (true)
                {
                    await Wake.WaitAsync(lifetime.Token);
                    await YieldToReaderAsync();
                    await RefreshAsync(lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception)
            {
                lock (feed.clientsGate) StopUnderGate(failed: true);
            }
        }
    }

    internal sealed partial class NativeReader(SessionFeed feed, NativeStream stream, ClientConnection client)
    {
        internal readonly ClientConnection Client = client;
        internal HostLink Link => stream.Link;
        internal bool Created => stream.Created;
        internal Guid? KeyOpening
        {
            get
            {
                lock (feed.clientsGate)
                    return Active && CurrentUnderGate && !stream.AwaitingCreator ? stream.KeyOpening : null;
            }
        }

        internal async Task<JsonObject> RequestKeyWriteAsync(Guid opening, CancellationToken ct)
        {
            Task<bool> activation;
            lock (feed.clientsGate)
            {
                if (KeyOpening != opening || stream.KeyActivation is not { } ready)
                    throw Conductor.NativeHistoryUnavailable();
                activation = ready;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stream.Lifetime, ct);
            stop.CancelAfter(SendTimeout);
            if (!await activation.WaitAsync(stop.Token)) throw Conductor.NativeHistoryUnavailable();
            return await NativeHostRead.RequestKeyWriteAsync(Link, opening, InputCursor(), stop.Token);
        }

        internal NativeIngress.Cursor InputCursor()
        {
            lock (feed.clientsGate)
            {
                if (!Active || !CurrentUnderGate || !stream.GuardsInput || stream.InputRetired || stream.Restriction is not null)
                    throw Conductor.NativeHistoryUnavailable();
                return stream.LastReadUnderGate;
            }
        }

        // The last reader can disconnect between the unkeyed ACK and
        // running. The host has observed the terminal when the turn ends.
        // Pull through it before releasing the stream, outside clientsGate.
        internal Task ReadUnattendedEndAsync()
        {
            lock (feed.clientsGate)
                if (!stream.CurrentUnderGate || stream.Readers.Count != 0) return Task.CompletedTask;
            return stream.RefreshAsync(stream.Lifetime);
        }

        internal void EndPrompt(bool uncertain, TaskCompletionSource ended)
        {
            lock (feed.clientsGate)
            {
                // A concurrent terminal page must see either the pending
                // prompt or its released turn gate, never a gap in between.
                feed.PendingAdapterPrompt = null;
                try
                {
                    if (!stream.CurrentUnderGate) return;
                    stream.UncertainInput |= uncertain;
                    if (stream.UnusedUnderGate) stream.StopUnderGate(failed: false);
                }
                finally
                {
                    feed.TurnGate.Release();
                    ended.TrySetResult();
                }
            }
        }

        internal Task RefreshAsync(CancellationToken ct) => stream.RefreshAsync(ct);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Active, LiteralReplay, Paused;
        internal long Next;
        internal long StalledAt = -1, CatchUpTo;
        internal TaskCompletionSource? CaughtUp;
        internal JsonObject? Result;
        internal long? AnswerPosition;
        internal NativeTranscript.Frame[] Prefix = [];

        internal bool CurrentUnderGate => stream.CurrentUnderGate && !Client.Rpc.IsClosed &&
            stream.Readers.GetValueOrDefault(Client) == this;

        bool Current()
        {
            if (!stream.OnRoute()) return false;
            lock (feed.clientsGate) return CurrentUnderGate;
        }

        internal void Remove()
        {
            lock (feed.clientsGate)
                if (feed.native == stream && stream.Readers.GetValueOrDefault(Client) == this)
                    feed.DetachNativeUnderGate(Client);
        }

        internal async Task<JsonObject> ReplayAsync(Action<Func<Task>> afterAnswer, CancellationToken ct,
            NativePeerApprovals.Offer? peer = null)
        {
            try
            {
                var history = LiteralReplay ? Prefix : NativeTranscript.Snapshot(feed.SessionId, Prefix, stream.FromCreation);
                // A tab applies the opening result after its replay. Only a
                // root snapshot newer than the adapter reply may replace it.
                var boundary = AnswerPosition ?? stream.PriorReply ?? stream.StartPosition;
                JsonArray? currentOptions = null;
                void ObserveOptions(NativeTranscript.Frame frame)
                {
                    if (frame.Position > boundary && frame.Session == feed.SessionId &&
                        frame.Kind == "config_option_update" && frame.Value["configOptions"] is JsonArray options)
                        currentOptions = options;
                }
                // Snapshot coalesces current values and discards positions.
                if (feed.NativeSelection is { FullCatalog: true } &&
                    Prefix.LastOrDefault(f => f.Kind == "config_option_update" && f.Session == feed.SessionId) is { } latest)
                    ObserveOptions(latest);
                foreach (var row in history) await WriteAsync(row, ct);
                Prefix = [];
                // Check for a gap during client I/O, then finish a fixed
                // suffix. Anything later is already queued by index.
                await stream.RefreshAsync(ct);
                long end;
                lock (feed.clientsGate) end = stream.End;
                while (Next < end)
                {
                    NativeTranscript.Frame row;
                    lock (feed.clientsGate) row = stream.At(Next);
                    // An in-flight live list may still lack its child state
                    // mirror. Deliver it and the rest as live after the reply.
                    if (row.Kind == "state_update" && row.Value["background"] is JsonArray { Count: > 0 }) break;
                    await WriteAsync(row, ct);
                    ObserveOptions(row);
                    lock (feed.clientsGate) Next++;
                    // The initial history is already on the wire. This
                    // child's first update belongs to the live suffix, so
                    // its replay for this one reader is empty.
                    if (row.LiveChild is { } child) await WriteAsync(NativeTranscript.Frame.ReplayEnd(child), ct);
                }
                ct.ThrowIfCancellationRequested();
                if (!Current()) throw Conductor.NativeHistoryUnavailable();
                var result = (Result ?? stream.Result).DeepClone().AsObject();
                if (currentOptions is not null && feed.NativeSelection is { FullCatalog: true })
                    result["configOptions"] = currentOptions.DeepClone();
                if (peer is not null) feed.EnrollPeer(stream, this, peer);
                // The client may leave as soon as the reply is readable,
                // before AfterResult gets a turn. Retain the proven host
                // position for a guarded close only. This grants no input.
                if (feed.NativeSelection is { FullCatalog: true } && !stream.Created)
                    lock (feed.clientsGate)
                        if (CurrentUnderGate && stream.GuardsClose && stream.Idle && stream.ExplicitIdle)
                            stream.VerifiedIdleReplay = true;
                afterAnswer(ActivateAsync);
                return result;
            }
            catch
            {
                Remove();
                throw;
            }
        }

        internal Task ActivateAsync()
        {
            // AfterResult runs only after the open response is written.
            // Admission does not wait for any slow downstream writes.
            if (stream.OnRoute())
            {
                lock (feed.clientsGate)
                    if (CurrentUnderGate)
                    {
                        if (stream.AwaitingCreator && stream.KeyOpening is { } opening)
                            stream.KeyActivation = NativeHostRead.ActivateKeysAsync(Link, feed.SessionId, opening);
                        stream.AwaitingCreator = false;
                        stream.HadActiveReader = true;
                        Active = true;
                        feed.Attach(Client);
                    }
            }
            if (Active) _ = DrainAsync();
            else _ = Client.Rpc.DisposeAsync();
            return Task.CompletedTask;
        }

        internal async Task CancelAsync(string origin)
        {
            if (!Current()) return;
            feed.CancelV2Prompts();
            var closingPilot = origin == "service" && feed.NativeSelection is { Pilot: true };
            if (closingPilot) await stream.RefreshAsync(stream.Lifetime);
            await feed.ForwardGate.WaitAsync();
            try
            {
                // A tab can be closed while its neighbor is running. Only
                // omit the implicit cancel on positive evidence from this
                // opening. An accepted prompt can still be waiting for its
                // first state update. An explicit user cancel always passes.
                if (closingPilot)
                {
                    lock (feed.clientsGate)
                    {
                        // The terminal can reach clients before the host's internal
                        // result. QuiesceNativeAsync still joins that exact turn.
                        // A previous turn's idle cannot cover a new insertion.
                        var pending = feed.PendingAdapterPrompt;
                        if (!CurrentUnderGate || stream.Idle && !stream.UncertainInput &&
                            (pending is null || pending.NativeTurn is { } turn && turn == stream.PublishedTerminal) &&
                            feed.PendingRequests == 0 && feed.Asking == 0)
                            return;
                    }
                }
                await stream.Link.Rpc.SendGuardedNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject
                {
                    ["sessionId"] = feed.SessionId,
                    ["_meta"] = new JsonObject { ["gorynych/cancelOrigin"] = origin },
                }, Current);
            }
            finally { feed.ForwardGate.Release(); }
        }

        Task WriteAsync(NativeTranscript.Frame row, CancellationToken ct) =>
            feed.SendNativeRowAsync(Client, row.Value.DeepClone(), Current, ct, row.Session);

        async Task DrainAsync()
        {
            try
            {
                while (true)
                {
                    NativeTranscript.Frame? row = null;
                    Task? changed = null;
                    lock (feed.clientsGate)
                    {
                        if (!CurrentUnderGate) return;
                        if (!Paused && Next < stream.End) row = stream.At(Next);
                        else changed = stream.Changed.Task;
                    }
                    if (changed is not null)
                    {
                        await changed;
                        continue;
                    }
                    await WriteAsync(row!, CancellationToken.None);
                    lock (feed.clientsGate)
                    {
                        Next++;
                        if (Next == CatchUpTo) CaughtUp?.TrySetResult();
                        stream.TrimUnderGate();
                        if (Client.IsClosingV2(feed.SessionId)) stream.SignalUnderGate();
                    }
                }
            }
            catch (Exception)
            {
                bool close;
                lock (feed.clientsGate) close = CurrentUnderGate;
                if (close) await Client.Rpc.DisposeAsync();
            }
            finally { Finished.TrySetResult(); }
        }
    }
}
