using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>
/// The live side of one session: its journal, the clients attached to it, and the gate that
/// keeps journal order, live delivery and replay consistent. A client that attaches during
/// a replay sees the whole history and then every later update exactly once.
/// </summary>
internal sealed partial class SessionFeed(string sessionId, SessionJournal? journal)
{
    // Both state ownership and delivery are serialized by gate, so a late host-loss callback
    // cannot replace a newer host's already-delivered observation.
    readonly Dictionary<string, (JsonObject Update, JsonRpcConnection Source)> subagentStates = new(StringComparer.Ordinal);
    JsonRpcConnection? importingHistory;

    public void BeginHistoryImport(JsonRpcConnection source) { lock (clientsGate) importingHistory = source; }
    public void EndHistoryImport(JsonRpcConnection source) { lock (clientsGate) if (ReferenceEquals(importingHistory, source)) importingHistory = null; }
    public bool IsHistoryImport(JsonRpcConnection? source) { lock (clientsGate) return source is not null && ReferenceEquals(importingHistory, source); }

    public SessionActivity Activity { get; init; } = new("standalone");
    // A completed native prompt is positive idle evidence only for that exact live route.
    JsonRpcConnection? confirmedIdleRoute;
    public void ConfirmIdle(JsonRpcConnection rpc) => Volatile.Write(ref confirmedIdleRoute, rpc);
    public bool HasConfirmedIdle(JsonRpcConnection rpc) => ReferenceEquals(Volatile.Read(ref confirmedIdleRoute), rpc);
    // Volatile in-memory evidence only; route lifecycle invalidation changes the epoch.
    JsonRpcConnection? strictLoadedIdleRoute;
    int evidencePrompts;
    bool strictIdleEligible;
    long assignmentActivityFence;
    internal long AssignmentActivityFence { get { lock (nativeActivityGate) return assignmentActivityFence; } }
    sealed class PendingEarlyIdle(string id, string generation, string prompt, JsonRpcConnection route, long epoch)
    {
        public string Id = id, Generation = generation, Prompt = prompt;
        public JsonRpcConnection Route = route; public long Epoch = epoch;
        public long EarlyFence = -1, ResponseFence = -1, TurnEpoch, IngressRevision;
        public string? NativeTurn, TerminalTurn; public bool Seen, Revoked, Terminal;
    }
    PendingEarlyIdle? pendingEarlyIdle;
    bool strictIdleFromEarly;
    // Invalidated for every removed route, even when the same RPC is reused.
    long routeEvidenceEpoch;
    (string Id, string Generation, string Prompt, JsonRpcConnection Route)? initialAssignmentTurn;
    internal long RouteEvidenceEpoch { get { lock (nativeActivityGate) return routeEvidenceEpoch; } }
    internal void InvalidateAssignmentEvidence(JsonRpcConnection source)
    {
        lock (nativeActivityGate) { routeEvidenceEpoch++; if (initialAssignmentTurn?.Route == source) { initialAssignmentTurn = null; strictIdleEligible = false; } if (pendingEarlyIdle?.Route == source) pendingEarlyIdle = null; if (strictLoadedIdleRoute == source) { strictLoadedIdleRoute = null; strictIdleFromEarly = false; } }
    }
    internal void BeginEarlyIdleCandidate(long epoch, string id, string generation, string prompt, JsonRpcConnection source)
    {
        lock (nativeActivityGate) if (routeEvidenceEpoch == epoch) pendingEarlyIdle = new(id, generation, prompt, source, epoch);
    }
    internal void ObserveInitialAssignmentTurn(long epoch, long responseFence, string id, string generation, string prompt, JsonRpcConnection source, string? nativeTurn = null)
    {
        lock (nativeActivityGate) if (routeEvidenceEpoch == epoch)
        {
            initialAssignmentTurn = (id, generation, prompt, source); strictLoadedIdleRoute = null; strictIdleFromEarly = false;
            strictIdleEligible = responseFence >= 0 && assignmentActivityFence == responseFence && !AgentTurnRunning && Asking == 0 && PendingRequests == 0;
            if (pendingEarlyIdle is { } pending && pending.Epoch == epoch && pending.Route == source && pending.Id == id &&
                pending.Generation == generation && pending.Prompt == prompt)
            { pending.Terminal = true; pending.TerminalTurn = nativeTurn; pending.ResponseFence = responseFence;
                if (pending.Revoked) strictIdleEligible = false;
                ApplyEarlyIdle(pending); }
        }
    }
    internal (bool Seen, bool Revoked) EarlyIdleStateForTests
    { get { lock (nativeActivityGate) return (pendingEarlyIdle?.Seen == true, pendingEarlyIdle?.Revoked == true); } }
    void ApplyEarlyIdle(PendingEarlyIdle pending)
    {
        if (pending.Terminal && pending.Seen && !pending.Revoked && pending.NativeTurn is not null &&
            pending.TerminalTurn == pending.NativeTurn && pending.EarlyFence >= 0 && pending.EarlyFence == pending.ResponseFence &&
            assignmentActivityFence == pending.ResponseFence && pending.Epoch == routeEvidenceEpoch && strictIdleEligible &&
            initialAssignmentTurn is { } fact && fact.Route == pending.Route && fact.Prompt == pending.Prompt &&
            fact.Id == pending.Id && fact.Generation == pending.Generation && evidencePrompts <= 1 &&
            !AgentTurnRunning && Asking == 0 && PendingRequests == 0)
        { strictLoadedIdleRoute = pending.Route; strictIdleFromEarly = true; }
    }
    internal void ObserveEarlyIdleFrame(JsonRpcConnection source, string prompt, string nativeTurn, long turnEpoch, long ingressRevision, bool revoked)
    {
        lock (nativeActivityGate)
        {
            if (pendingEarlyIdle is not { } pending || pending.Route != source || pending.Prompt != prompt || pending.Epoch != routeEvidenceEpoch) return;
            if (!revoked)
            {
                if (pending.Seen || pending.Revoked || pending.EarlyFence < 0) return;
                pending.Seen = true; pending.NativeTurn = nativeTurn; pending.TurnEpoch = turnEpoch; pending.IngressRevision = ingressRevision;
                ApplyEarlyIdle(pending);
            }
            else if (pending.Seen && !pending.Revoked && pending.NativeTurn == nativeTurn && pending.TurnEpoch == turnEpoch && pending.IngressRevision == ingressRevision)
            {
                pending.Revoked = true; assignmentActivityFence++; strictIdleEligible = false;
                if (strictIdleFromEarly && strictLoadedIdleRoute == source) { strictLoadedIdleRoute = null; strictIdleFromEarly = false; }
            }
        }
    }
    internal bool HasInitialAssignmentTurn(string id, string generation, JsonRpcConnection source)
    {
        lock (nativeActivityGate) return initialAssignmentTurn is { } fact && fact.Id == id && fact.Generation == generation && fact.Route == source;
    }
    internal void RevokeStrictLoadedIdle() { lock (nativeActivityGate) strictLoadedIdleRoute = null; }
    internal void ObserveStrictLoadedIdle(JsonRpcConnection source, bool strict, bool discontinuity)
    {
        lock (nativeActivityGate)
        {
            if (discontinuity) { assignmentActivityFence++; strictIdleEligible = false; }
            if (strict && pendingEarlyIdle is { } pending && pending.Route == source && pending.Epoch == routeEvidenceEpoch && !pending.Terminal)
                pending.EarlyFence = assignmentActivityFence;
            strictIdleFromEarly = false;
            strictLoadedIdleRoute = strict && strictIdleEligible && initialAssignmentTurn?.Route == source &&
                TurnGate.CurrentCount == 1 && evidencePrompts == 0 && !AgentTurnRunning && Asking == 0 && PendingRequests == 0 ? source : null;
        }
    }
    internal (bool Terminal, bool LoadedIdle) InitialAssignmentEvidence(JsonRpcConnection source, string id, string generation)
    {
        lock (nativeActivityGate)
        {
            var terminal = initialAssignmentTurn is { } fact && fact.Route == source && fact.Id == id && fact.Generation == generation;
            var idle = terminal && strictIdleEligible && strictLoadedIdleRoute == source && TurnGate.CurrentCount == 1 &&
                evidencePrompts == 0 && !AgentTurnRunning && Asking == 0 && PendingRequests == 0;
            return (terminal, idle);
        }
    }
    internal ClaudeObservationFence? ClaudeObservationFor(HostLink route, string id, string generation)
    {
        lock (nativeActivityGate)
        {
            if (route.Rpc.IsClosed || route.HostId is null || route.Info.Meta?[GorynychProtocol.CapHostClaudePromptObservation] is not JsonValue capability ||
                !capability.TryGetValue<bool>(out var supported) || !supported ||
                route.Info.Meta?[GorynychProtocol.CapHostBackgroundEvidence] is not JsonValue bgCapability || !bgCapability.TryGetValue<bool>(out var bgSupported) || !bgSupported ||
                !ReferenceEquals(route.Rpc, backgroundEvidenceRoute) || backgroundEvidence is not { Items.Length: 0 } bg || bg.HostId != route.HostId ||
                !ReferenceEquals(completeBackgroundRoute, route.Rpc) || completeBackgroundStream != bg.Stream || backgroundUse || knownBackgroundUse ||
                initialAssignmentTurn is not { } fact || fact.Route != route.Rpc || fact.Id != id || fact.Generation != generation || !strictIdleEligible ||
                TurnGate.CurrentCount != 1 || evidencePrompts != 0 || AgentTurnRunning || Asking != 0 || PendingRequests != 0) return null;
            return new ClaudeObservationFence(route.Rpc, route.HostId, fact.Prompt, routeEvidenceEpoch, assignmentActivityFence, bg.Stream, bg.Revision);
        }
    }

    int nativeActivity;
    bool backgroundUse;
    bool knownBackgroundUse;
    readonly Lock nativeActivityGate = new();
    JsonRpcConnection? backgroundEvidenceRoute;
    BackgroundEvidence? backgroundEvidence;
    string? backgroundEvidenceHost;
    long backgroundEvidenceRevision;
    internal void ObserveBackgroundEvidence(JsonRpcConnection source, JsonNode? value)
    {
        var observed = BackgroundEvidence.Parse(value);
        var stamped = BackgroundEvidence.TryStamp(value, out var host, out var revision);
        lock (nativeActivityGate)
        {
            if (stamped && host == backgroundEvidenceHost && (revision < backgroundEvidenceRevision ||
                revision == backgroundEvidenceRevision && backgroundEvidence is null && observed is not null)) return;
            backgroundEvidenceRoute = source; backgroundEvidence = observed;
            // An unstamped malformed observation revokes confidence but must not erase
            // the high-water mark and permit an older complete snapshot to revive it.
            if (stamped) { backgroundEvidenceHost = host; backgroundEvidenceRevision = revision; }
        }
    }
    internal void InvalidateBackgroundEvidence(JsonRpcConnection source)
    {
        lock (nativeActivityGate)
            if (ReferenceEquals(backgroundEvidenceRoute, source)) backgroundEvidence = null;
        // Preserve host/revision: a delayed old snapshot cannot revive a removed route.
    }
    internal long ObservedBackgroundRevision { get { lock (nativeActivityGate) return backgroundEvidenceRevision; } }
    // The caller must pass the current host route, not a remembered connection or client metadata.
    internal BackgroundEvidence? BackgroundEvidenceFor(HostLink? route)
    {
        lock (nativeActivityGate)
            return route is not null && !route.Rpc.IsClosed && ReferenceEquals(route.Rpc, backgroundEvidenceRoute) &&
                route.Info.Meta?[GorynychProtocol.CapHostBackgroundEvidence] is JsonValue cap && cap.TryGetValue<bool>(out var supported) && supported &&
                route.HostId is not null && route.HostId == backgroundEvidence?.HostId ? backgroundEvidence : null;
    }

    JsonRpcConnection? completeBackgroundRoute;
    string? completeBackgroundStream;
    // A full change stream remains authoritative across ordinary turns on the same
    // live host; null/invalid/exit or a different route revokes that evidence.
    public void InvalidateConfirmedIdle() => Volatile.Write(ref confirmedIdleRoute, null);
    public bool HasFreshCompleteBackground(JsonRpcConnection rpc)
    {
        lock (nativeActivityGate) return ReferenceEquals(completeBackgroundRoute, rpc) && completeBackgroundStream is not null;
    }
    internal int UsersOutsideBackground
    {
        get
        {
            lock (nativeActivityGate)
                return Volatile.Read(ref users) - (backgroundUse ? 1 : 0) - (knownBackgroundUse ? 1 : 0)
                    + (nativeUse is { Foreground: true } ? 1 : 0);
        }
    }

    public bool HasBackgroundWork
    {
        get { lock (nativeActivityGate) return backgroundUse || knownBackgroundUse || nativeUse is { Background: true }; }
    }
    public void PinBackground()
    {
        lock (nativeActivityGate)
            if (!backgroundUse) { EnterUse(); backgroundUse = true; }
    }
    public void PinKnownBackground()
    {
        lock (nativeActivityGate)
            if (!knownBackgroundUse) { EnterUse(); knownBackgroundUse = true; }
    }
    public bool ReportKnownBackground(BackgroundWorkSnapshot? tasks, bool replacesComplete = false)
    {
        lock (nativeActivityGate)
        {
            var needed = tasks is null ? knownBackgroundUse : tasks.Count > 0;
            if (needed && !knownBackgroundUse) { EnterUse(); knownBackgroundUse = true; }
            var clearComplete = replacesComplete && tasks is not null;
            Activity.ReportKnownBackground(tasks, clearComplete);
            if (clearComplete) { completeBackgroundRoute = null; completeBackgroundStream = null; }
            var released = !needed && knownBackgroundUse || clearComplete && backgroundUse;
            if (!needed && knownBackgroundUse) { knownBackgroundUse = false; ExitUse(); }
            if (clearComplete && backgroundUse) { backgroundUse = false; ExitUse(); }
            return released;
        }
    }
    public bool ReportBackground(BackgroundWorkSnapshot? tasks, JsonRpcConnection? observedFrom = null, string? stream = null,
        bool replacesKnown = false)
    {
        lock (nativeActivityGate)
        {
            var needed = tasks is null ? backgroundUse : tasks.Count > 0;
            if (needed && !backgroundUse) { EnterUse(); backgroundUse = true; }
            var clearKnown = replacesKnown && tasks is not null;
            Activity.ReportBackground(tasks, clearKnown, observedFrom);
            completeBackgroundRoute = tasks is { Count: 0 } && stream is not null ? observedFrom : null;
            completeBackgroundStream = completeBackgroundRoute is null ? null : stream;
            var released = !needed && backgroundUse || clearKnown && knownBackgroundUse;
            if (!needed && backgroundUse) { backgroundUse = false; ExitUse(); }
            if (clearKnown && knownBackgroundUse) { knownBackgroundUse = false; ExitUse(); }
            return released;
        }
    }
    public bool ReleaseBackground()
    {
        lock (nativeActivityGate)
        {
            Activity.ReportBackground(null);
            Activity.ReportKnownBackground(null);
            completeBackgroundRoute = null; completeBackgroundStream = null;
            var released = backgroundUse || knownBackgroundUse;
            if (backgroundUse) { backgroundUse = false; ExitUse(); }
            if (knownBackgroundUse) { knownBackgroundUse = false; ExitUse(); }
            return released;
        }
    }
    public void BeginNativeActivity()
    {
        lock (nativeActivityGate)
        {
            strictLoadedIdleRoute = null; strictIdleEligible = false; assignmentActivityFence++;
            if (Interlocked.Exchange(ref nativeActivity, 1) == 0) { Volatile.Write(ref confirmedIdleRoute, null); EnterUse(); }
        }
    }
    public bool EndNativeActivity()
    {
        lock (nativeActivityGate)
        {
            if (Interlocked.Exchange(ref nativeActivity, 0) == 0) return false;
            ExitUse();
            return true;
        }
    }
    readonly FeedGate gate = new(sessionId);
    readonly Lock clientsGate = new();
    readonly List<ClientConnection> clients = [];
    TaskCompletionSource clientsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int pendingRequests;

    static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    Queue<JsonObject>? replay; // under clientsGate
    long replayInputBytes;
    bool replayAll;
    int replayLimit;
    bool replayDropped;

    readonly SemaphoreSlim steerGate = new(1, 1); // one acceptance record and its response journal a message once
    HashSet<string>? steeredIds; // under clientsGate once read: steered message IDs already journaled

    int steeringCalls;
    TaskCompletionSource steeringIdle = Completed();

    /// <summary>
    /// A steering request on its way to the adapter, from before it is written until its outcome is
    /// known. A turn's end mark waits for these, so an accepted message is journaled before it.
    /// </summary>
    public IDisposable BeginSteering()
    {
        lock (clientsGate)
        {
            steeringCalls++;
            if (steeringCalls == 1) steeringIdle = NewSignal();
        }
        return new SteeringCall(this);
    }

    sealed class SteeringCall(SessionFeed feed) : IDisposable
    {
        int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            lock (feed.clientsGate)
                if (--feed.steeringCalls == 0) feed.steeringIdle.TrySetResult();
        }
    }

    /// <summary>Whether a steering request of the session is still on its way.</summary>
    public bool HasSteeringInFlight
    {
        get { lock (clientsGate) return steeringCalls > 0; }
    }

    /// <summary>Completes once no steering request of the session is still on its way.</summary>
    public Task WaitForSteeringAsync()
    {
        lock (clientsGate) return steeringCalls == 0 ? Task.CompletedTask : steeringIdle.Task;
    }

    HashSet<string> SteeredIds()
    {
        if (Volatile.Read(ref steeredIds) is { } known) return known;
        var read = Journal.SteeredMessageIds(SessionId);
        lock (clientsGate) return steeredIds ??= read;
    }

    /// <summary>Whether an accepted steer with this service message ID is already in the journal.</summary>
    public bool HasSteeredMessage(string messageId)
    {
        var ids = SteeredIds();
        lock (clientsGate) return ids.Contains(messageId);
    }

    /// <summary>A prompt's ordered host boundary. Unsupported or unproven boundaries are not P7.</summary>
    internal sealed record AgentTurnBoundary(string PromptId, string HostId, bool HasP7);

    /// <summary>
    /// Whether this ordered turn made a visible agent step after a steered journal entry.
    /// A missing boundary, lost entry or untrusted order is unknown, not an unread message.
    /// </summary>
    internal bool? AgentStepAfter(string position, AgentTurnBoundary turn, string? messageId = null, string? hostSeq = null)
    {
        if (!turn.HasP7 || Journal.Trimmed || string.IsNullOrEmpty(turn.PromptId) || string.IsNullOrEmpty(turn.HostId) ||
            !SessionJournal.TryParsePosition(position, out var insertedAt) || insertedAt <= 0) return null;
        long? start = null;
        long? insertSequence = null;
        long? firstStep = null;
        var unknownStep = false;
        foreach (var item in Journal.RootEvents(SessionId))
        {
            if (item.Position < insertedAt)
            {
                if (item.Boundary != JournalBoundary.None)
                    start = item.Boundary == JournalBoundary.Start && item.PromptId == turn.PromptId
                        ? item.Position : null;
                continue;
            }

            // The insertion can have a prompt ID of its own. Match its execution instead.
            if (start is null) return null;
            if (item.Position == insertedAt)
            {
                // Positions can be reused after a rebuild. A different insertion
                // must never authorize redelivery of this batch.
                if (!item.IsSteeredInput || item.ExecutionStart != start ||
                    (messageId is not null && item.MessageId != messageId) ||
                    (hostSeq is not null && UpdateMetadata.Text(item.Row["_meta"]?[GorynychProtocol.MetaHostSeq]) != hostSeq) ||
                    !HostPosition(item.Row, turn.HostId, out var acceptedAt)) return null;
                insertSequence = acceptedAt;
                continue;
            }
            if (insertSequence is null || item.Boundary == JournalBoundary.Start) return null;
            if (item.Boundary == JournalBoundary.End)
            {
                if (Journal.Trimmed || item.ExecutionStart != start || item.PromptId != turn.PromptId ||
                    !HostPosition(item.Row, turn.HostId, out var endSequence) || endSequence <= insertSequence) return null;
                // A step recorded inside the interval but sequenced at or past its
                // terminal cannot prove absence of work. Only a clean empty interval can.
                if (firstStep is { } step) return step < endSequence ? true : null;
                return unknownStep ? null : false;
            }
            if (!item.IsAgentStep) continue;
            if (item.ExecutionStart != start || !HostPosition(item.Row, turn.HostId, out var sequence) ||
                sequence <= insertSequence)
                unknownStep = true;
            else if (firstStep is null || sequence < firstStep)
                firstStep = sequence;
        }
        return null;
    }

    static bool HostPosition(JsonObject row, string expectedHost, out long sequence)
    {
        sequence = 0;
        return row["_meta"] is JsonObject meta && meta[GorynychProtocol.MetaHostSeq] is JsonValue value && value.TryGetValue<string>(out var text) &&
            SessionJournal.TryParseHostSeq(text, out var host, out sequence) && host == expectedHost;
    }

    /// <summary>
    /// Journals a confirmed accepted steer as one user message (its blocks share
    /// <paramref name="messageId"/>) and publishes it to the clients except <paramref name="except"/>.
    /// Returns the first block's journal position, including when a host record already journaled it.
    /// The acceptance record's place in the host stream goes on the first
    /// block, so the journal itself remembers the cursor.
    /// </summary>
    internal sealed record SteeredTurn(string PromptId, string? HostSeq);
    internal sealed record JournaledSteer(string? Position, SteeredTurn? Turn);

    public async Task<JournaledSteer> PublishSteeredAsync(List<JsonObject> blocks, string messageId, string? hostSeq,
        ClientConnection? except, Action remember, JournalUpdateFormat.InsertionDetails insertion,
        Action<SteeredTurn?, string>? onJournaled = null)
    {
        await steerGate.WaitAsync();
        try
        {
            if (Retired) return new(null, null);
            var ids = SteeredIds();
            bool already;
            lock (clientsGate) already = ids.Contains(messageId);
            if (already) return new(Journal.InputPosition(SessionId, messageId, steered: true), null);
            for (var i = 0; i < blocks.Count; i++)
            {
                var meta = blocks[i]["_meta"] as JsonObject ?? [];
                meta[GorynychProtocol.MetaSteered] = true;
                if (i == 0 && hostSeq is not null) meta[GorynychProtocol.MetaHostSeq] = hostSeq;
                blocks[i]["_meta"] = meta;
            }
            await gate.WaitAsync();
            try
            {
                if (Retired) return new(null, null);
                foreach (var block in blocks)
                {
                    StampMessageId(block);
                    RememberToolTitle(block);
                }
                var model = Journal.AppendModel(blocks, insertion);
                lock (clientsGate) ids.Add(messageId);
                var position = (string?)blocks[0]["_meta"]?[GorynychProtocol.MetaPosition];
                var prompts = HandedPromptIds();
                var turn = prompts.Length == 1 ? new SteeredTurn(prompts[0], hostSeq) : null;
                if (position is not null) onJournaled?.Invoke(turn, position);
                remember();
                for (var index = 0; index < blocks.Count; index++)
                    BufferReplayTail(blocks[index], model[index] as JsonObject, except: except);
                foreach (var client in PublishingClients())
                    if (client.IsV2 || !ReferenceEquals(client, except))
                        for (var index = 0; index < blocks.Count; index++)
                            if (!await SendUpdateAsync(client, blocks[index], model[index] as JsonObject)) break;
                return new(position, turn);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            steerGate.Release();
        }
    }

    /// <summary>
    /// From now until <see cref="EndReplay"/>, the parts of turns the agent sends are its history
    /// replayed for a catch-up (<see cref="HistoryCatchUp"/>): kept aside, neither journaled nor
    /// sent. Only the last <paramref name="limit"/> are kept (the journal could keep no more);
    /// anything else (a title, the commands, usage) is published as usual.
    /// </summary>
    public void BeginReplay(int limit, bool all = false)
    {
        lock (clientsGate)
        {
            replay = new Queue<JsonObject>();
            replayAll = all;
            replayLimit = Math.Max(1, limit);
            replayDropped = false;
            replayInputBytes = 0;
        }
    }

    /// <summary>Keeps <paramref name="update"/> aside while a replay is collected; false otherwise.</summary>
    public bool CollectReplay(JsonObject update, int frameBytes = 0)
    {
        lock (clientsGate)
        {
            if (replay is null) return false;
            if (!replayAll && !HistoryCatchUp.IsHistoryKind((string?)update["sessionUpdate"]) && !SubagentRouting.IsPreview(update)) return false;
            replayInputBytes += frameBytes;
            replay.Enqueue(update);
            if (replay.Count > replayLimit)
            {
                replay.Dequeue();
                replayDropped = true;
            }
            return true;
        }
    }

    /// <summary>The bytes collected before replay-buffer eviction.</summary>
    public long ReplayInputBytes { get { lock (clientsGate) return replayInputBytes; } }

    /// <summary>The updates collected since <see cref="BeginReplay"/>, and whether older ones were dropped.</summary>
    public (List<JsonObject> Updates, bool Dropped) EndReplay()
    {
        lock (clientsGate)
        {
            var got = (replay?.ToList() ?? [], replayDropped);
            replay = null;
            return got;
        }
    }

    /// <summary>Orders a prompt and a later <c>session/cancel</c> on their way to the agent.</summary>
    public SemaphoreSlim ForwardGate { get; } = new(1, 1);

    // Access only under ForwardGate. This tracks the client prompt that owns TurnGate,
    // rather than the longer-lived journal/end-mark record in HandedPromptIds().
    internal long? ForwardedClientTurn { get; set; }
    internal long? ForwardedMailboxTurn { get; set; }

    // A reminder's mode must remain stable until the native turn answers; ACP write
    // completion alone does not prove the adapter has started processing the prompt.
    public SemaphoreSlim ReminderModeGate { get; } = new(1, 1);

    /// <summary>One resume or load of the session in its agent at a time.</summary>
    public SemaphoreSlim OpenGate { get; } = new(1, 1);
    internal bool ProgressiveOpen { get; set; } // under OpenGate

    // Close timestamp for the next open of a Claude ACP session moved by this conductor.
    // Set and consumed under OpenGate, never persisted across restarts.
    internal long? ClaudeMoveClosedAt { get; set; }

    /// <summary>One prompt turn at a time: the user's turns and mailbox messages delivered as turns.</summary>
    public SemaphoreSlim TurnGate { get; } = new(1, 1);

    readonly Lock promptCancelGate = new();
    long promptCancelEpoch;
    internal long PromptCancelEpoch => Volatile.Read(ref promptCancelEpoch);

    internal void CancelV2Prompts()
    {
        lock (promptCancelGate) Interlocked.Increment(ref promptCancelEpoch);
    }

    /// <summary>
    /// Held for the whole of a draft's discard or a deletion. An operation that uses the session
    /// takes it briefly to register (<see cref="EnterUse"/>), so it waits for a discard under way
    /// and a discard never starts under it.
    /// </summary>
    public SemaphoreSlim LifeGate { get; } = new(1, 1);

    int users;

    /// <summary>
    /// Operations using the session now: loads, resumes, prompts, opinions, forwarded requests, and
    /// the agent's requests on their way to a client. Native work holds the
    /// route even while it has no clients.
    /// </summary>
    public int Users => Volatile.Read(ref users) + (HasNativeWork ? 1 : 0);

    public void EnterUse()
    {
        Interlocked.Increment(ref users);
        StopIdle();
    }
    public void ExitUse() => Interlocked.Decrement(ref users);

    volatile bool clientTurn;
    readonly Lock discardGate = new();
    long discardVersion;
    bool discardAfterClose;

    /// <summary>
    /// True while the turn that holds <see cref="TurnGate"/> is a client's prompt; false for a
    /// service turn (a message or report) and a spawned session's first turn. A client's
    /// <c>session/close</c> cancels only a client's turn.
    /// </summary>
    public bool ClientTurn
    {
        get => clientTurn;
        set => clientTurn = value;
    }

    /// <summary>An explicit close's generation, or zero when no close asks for a discard retry.</summary>
    public long DiscardAfterCloseVersion
    {
        get { lock (discardGate) return discardAfterClose ? discardVersion : 0; }
    }

    long RequestDiscardAfterClose()
    {
        lock (discardGate)
        {
            discardAfterClose = true;
            return ++discardVersion;
        }
    }

    public void CancelDiscardAfterClose()
    {
        lock (discardGate)
        {
            discardAfterClose = false;
            discardVersion++;
        }
    }

    public bool IsDiscardAfterClose(long version)
    {
        lock (discardGate) return discardAfterClose && discardVersion == version;
    }

    public void CompleteDiscardAfterClose(long version)
    {
        lock (discardGate)
            if (discardVersion == version) discardAfterClose = false;
    }

    int otherText;

    /// <summary>
    /// True from the moment another session's text reaches the agent in the middle of its work (a
    /// question or a child's report through its live-note path: Claude's input or channel, which
    /// may join a client's turn), or a turn of the agent's own begins (which such text, or anything
    /// but a client's prompt, starts), until the session is idle again (<see cref="TurnEnded"/>). A
    /// client's prompt that joins such a turn finds it set too. So a spawn the agent says the user
    /// asked for is asked all the same: the request may come from that text.
    /// </summary>
    public bool HasOtherSessionText => Volatile.Read(ref otherText) != 0;

    /// <summary>Marks <see cref="HasOtherSessionText"/>; returns whether it was marked already.</summary>
    readonly Lock otherTextGate = new();
    long otherTextVersion;
    public bool MarkOtherSessionText() => MarkOtherSessionText(out _);
    internal bool MarkOtherSessionText(out long version)
    {
        lock (otherTextGate)
        {
            version = ++otherTextVersion;
            return Interlocked.Exchange(ref otherText, 1) != 0;
        }
    }

    /// <summary>Takes back a mark whose text did not reach the agent after all (it has no live-note path), unless it was marked before.</summary>
    public void UnmarkOtherSessionText(bool markedBefore)
    {
        lock (otherTextGate)
            if (!markedBefore) { otherTextVersion++; Interlocked.Exchange(ref otherText, 0); }
    }
    internal void UnmarkOtherSessionText(bool markedBefore, long version)
    {
        lock (otherTextGate)
            if (!markedBefore && otherTextVersion == version) Interlocked.Exchange(ref otherText, 0);
    }

    /// <summary>
    /// A turn ended: clears <see cref="HasOtherSessionText"/> once neither a client's turn nor one of
    /// the agent's own runs, and notes when (<see cref="LastTurnEnded"/>).
    /// </summary>
    public void TurnEnded()
    {
        Interlocked.Exchange(ref lastTurnEnded, DateTimeOffset.UtcNow.UtcTicks);
        lock (otherTextGate)
            if (!ClientTurn && Volatile.Read(ref agentTurn) == 0) { otherTextVersion++; Interlocked.Exchange(ref otherText, 0); }
    }

    long lastTurnEnded;

    /// <summary>
    /// When the last turn this service saw end ended (null: none in this run): the session's time in
    /// the list while its agent's own time is behind it (an agent that notes a turn's end a moment late).
    /// </summary>
    public DateTimeOffset? LastTurnEnded => Interlocked.Read(ref lastTurnEnded) is var ticks and > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    int agentTurn;
    readonly Lock agentActivityGate = new();
    string? agentTurnCancelOrigin;

    // Kept through host shutdown for captures that received no end marker.
    public string? AgentTurnCancelOrigin { get { lock (agentActivityGate) return agentTurnCancelOrigin; } }

    /// <summary>Records cancellation on the current native turn, even while report capture is being registered.</summary>
    public void RecordAgentTurnCancellation(string origin)
    {
        lock (agentActivityGate)
            if (agentTurn != 0)
                agentTurnCancelOrigin = agentTurnCancelOrigin is null || agentTurnCancelOrigin == origin ? origin : "unknown";
    }

    /// <summary>
    /// Marks the start of a turn the agent runs that the service did not start; false when one was
    /// already marked, so a turn counts as one operation (<see cref="EnterUse"/>) however often
    /// its start is marked.
    /// </summary>
    bool staleTurnStopRequested;
    internal bool RequestStaleTurnStop()
    {
        lock (agentActivityGate)
        {
            if (agentTurn == 0 || staleTurnStopRequested) return false;
            staleTurnStopRequested = true;
            return true;
        }
    }

    public bool BeginAgentTurn()
    {
        lock (agentActivityGate)
        {
            lock (nativeActivityGate)
            {
                strictLoadedIdleRoute = null; strictIdleEligible = false; assignmentActivityFence++;
                if (Interlocked.Exchange(ref agentTurn, 1) != 0) return false;
                staleTurnStopRequested = false;
                agentTurnCancelOrigin = null;
            }
            InvalidateConfirmedIdle();
            Activity.Begin();
            return true;
        }
    }

    /// <summary>Marks the end of the agent's own turn; false when none was marked.</summary>
    public bool EndAgentTurn(out string? cancelOrigin)
    {
        lock (agentActivityGate)
        {
            cancelOrigin = agentTurnCancelOrigin;
            if (Interlocked.Exchange(ref agentTurn, 0) != 1) return false;
            Activity.End();
            Quieted();
            return true;
        }
    }

    /// <summary>A turn of the agent's own runs (<see cref="BeginAgentTurn"/>).</summary>
    public bool AgentTurnRunning => Volatile.Read(ref agentTurn) != 0 || Volatile.Read(ref nativeActivity) != 0;

    /// <summary>Why a session is read-only, in words for a person, and who holds it, if another app does.</summary>
    public sealed record ReadOnlyState(string Reason, string? OpenElsewhere);

    ReadOnlyState? readOnly;

    /// <summary>
    /// Read-only, as its agent said last (<c>gorynych/interactivity</c> on its open or in an update);
    /// null: full, a client may prompt it (docs/service-protocol.md, "Read-only sessions").
    /// </summary>
    public ReadOnlyState? ReadOnly => Volatile.Read(ref readOnly);

    /// <summary>Sets <see cref="ReadOnly"/>; true when that changed it.</summary>
    public bool SetReadOnly(ReadOnlyState? state) => !Equals(Interlocked.Exchange(ref readOnly, state), state);

    public sealed record ReadOnlyRelease(JsonRpcConnection Source, string? Mark);
    ReadOnlyRelease? pendingReadOnlyRelease;

    /// <summary>A writer release that still needs catch-up, including one received before the host route is live.</summary>
    public ReadOnlyRelease? PendingReadOnlyRelease
    {
        get => Volatile.Read(ref pendingReadOnlyRelease);
        set => Volatile.Write(ref pendingReadOnlyRelease, value);
    }

    public void ClearReadOnlyRelease(ReadOnlyRelease release) =>
        Interlocked.CompareExchange(ref pendingReadOnlyRelease, null, release);

    readonly Lock nativeOpenGate = new();
    JsonRpcConnection? reattachedOpenRoute;

    /// <summary>The exact host connection whose native open has not been rechecked.</summary>
    public JsonRpcConnection? ReattachedOpenRoute
    {
        get => Volatile.Read(ref reattachedOpenRoute);
    }

    public void RequireReattachedOpen(JsonRpcConnection source)
    {
        lock (nativeOpenGate) { Volatile.Write(ref openedReadOnly, 1); Volatile.Write(ref reattachedOpenRoute, source); }
    }

    public bool NeedsRetakeFor(JsonRpcConnection source) => OpenedReadOnly || ReferenceEquals(ReattachedOpenRoute, source);

    public bool ApplyNativeOpen(JsonRpcConnection source, bool readOnly, Action apply)
    {
        lock (nativeOpenGate)
        {
            if (reattachedOpenRoute is { } route && !ReferenceEquals(route, source)) return false;
            apply();
            Volatile.Write(ref openedReadOnly, readOnly ? 1 : 0);
            return true;
        }
    }

    public bool TrySetReadOnlyFromOpen(JsonRpcConnection source, ReadOnlyState? state, out bool changed)
    {
        lock (nativeOpenGate)
        {
            if (reattachedOpenRoute is { } route && !ReferenceEquals(route, source)) { changed = false; return false; }
            changed = SetReadOnly(state);
            return true;
        }
    }

    public void ClearReattachedOpenRoute(JsonRpcConnection source)
    {
        lock (nativeOpenGate) if (ReferenceEquals(reattachedOpenRoute, source)) Volatile.Write(ref reattachedOpenRoute, null);
    }

    int openedReadOnly;

    /// <summary>
    /// Its agent opened it for reading only, or a reattached Codex host has not proved its native
    /// open was writable. Even once it is writable again, the agent has not taken it yet (Codex takes the thread at its next resume),
    /// so a turn opens it again first, which also catches its journal up with what was made meanwhile.
    /// </summary>
    public bool OpenedReadOnly
    {
        get => Volatile.Read(ref openedReadOnly) != 0;
    }

    int asking;

    /// <summary>
    /// How many of the agent's requests (approvals, forms) wait for an answer: the session does not
    /// move meanwhile. One counts from the moment its connection read it (<see cref="Conductor.OnAgentRequestArrived"/>).
    /// </summary>
    public int Asking => Volatile.Read(ref asking);

    public void BeginAsking(JsonRpcConnection? asyncForm = null)
    {
        lock (nativeActivityGate)
        {
            strictLoadedIdleRoute = null;
            strictIdleEligible = false;
            assignmentActivityFence++;
            Interlocked.Increment(ref asking);
        }
        if (asyncForm is not null)
            lock (clientsGate) (asyncForms ??= []).Add(asyncForm);
    }

    public void EndAsking(JsonRpcConnection? asyncForm = null)
    {
        if (asyncForm is not null)
            lock (clientsGate) asyncForms!.Remove(asyncForm);
        Interlocked.Decrement(ref asking);
        Quieted();
    }

    TaskCompletionSource quieter = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes the next time the agent's own turn ends or one of its questions is answered: what a
    /// prompt for a session in a stale host waits for before the session moves. Taken before the
    /// state is looked at, so an end in between is not missed.
    /// </summary>
    public Task Quieter => Volatile.Read(ref quieter).Task;

    void Quieted() => Interlocked.Exchange(ref quieter, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    long lastActivity = DateTimeOffset.MinValue.UtcTicks;
    long lastCleanupActivity = DateTimeOffset.MinValue.UtcTicks;

    public DateTimeOffset LastCleanupActivity => new(Interlocked.Read(ref lastCleanupActivity), TimeSpan.Zero);
    public void CleanupActivity(DateTimeOffset now) => Interlocked.Exchange(ref lastCleanupActivity, now.UtcTicks);

    /// <summary>When the agent last sent an update for the session, on the conductor's clock.</summary>
    public DateTimeOffset LastActivity => new(Interlocked.Read(ref lastActivity), TimeSpan.Zero);

    public void Active(DateTimeOffset now)
    {
        Volatile.Write(ref confirmedIdleRoute, null);
        Interlocked.Exchange(ref lastActivity, now.UtcTicks);
        CleanupActivity(now);
    }

    readonly Lock idleGate = new();
    CancellationTokenSource? idleStop;
    long idleTimer;

    /// <summary>
    /// Stops the session's idle timer (a client attached, an operation registered): cancels its
    /// wait, and makes it no longer the current one. Returns the new current number.
    /// </summary>
    public long StopIdle() => SwapIdle(null);

    /// <summary>
    /// Starts a new idle timer, stopping the one before: its number, and the token that stops its
    /// wait (with <paramref name="shutdown"/> too).
    /// </summary>
    public (long Timer, CancellationToken Stop) StartIdle(CancellationToken shutdown)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        return (SwapIdle(stop), stop.Token);
    }

    long SwapIdle(CancellationTokenSource? next)
    {
        CancellationTokenSource? stopped;
        long timer;
        lock (idleGate)
        {
            stopped = idleStop;
            idleStop = next;
            timer = ++idleTimer;
        }
        if (stopped is not null)
        {
            try { stopped.Cancel(); }
            catch (ObjectDisposedException) { }
            stopped.Dispose();
        }
        return timer;
    }

    /// <summary>The current idle timer (see <see cref="StopIdle"/>).</summary>
    public long IdleTimer
    {
        get { lock (idleGate) return idleTimer; }
    }

    /// <summary>
    /// Runs when a detach leaves the session with no client attached (a client that stopped
    /// answering, a send that failed), so the conductor can start its idle timer. A close or a
    /// disconnect detaches without it and starts the timer itself.
    /// </summary>
    public Action? LastClientLeft { get; init; }

    bool retired;

    /// <summary>True once the session is deleted: nothing more is journaled or sent.</summary>
    public bool Retired
    {
        get { lock (clientsGate) return retired; }
    }

    /// <summary>Marks the session deleted: detaches its clients and fails requests waiting for one.</summary>
    public void Retire()
    {
        TaskCompletionSource signal;
        lock (clientsGate)
        {
            retired = true;
            native?.StopUnderGate(failed: true);
            clients.Clear();
            attachments.Clear();
            unanswered.Clear();
            signal = clientsChanged;
        }
        signal.TrySetResult();
        StopIdle();
    }

    JsonObject? pendingConfigWarning;

    // Native reopen can precede client attachment or happen with clients already watching.
    public async Task SendConfigWarningAsync(JsonObject? notice = null)
    {
        if (notice is not null) Interlocked.Exchange(ref pendingConfigWarning, notice);
        if (Volatile.Read(ref pendingConfigWarning) is not null && Clients().Any(c => c.TakesNotices) &&
            Interlocked.Exchange(ref pendingConfigWarning, null) is { } warning)
            await SendLiveAsync(warning, c => c.TakesNotices);
    }

    readonly SessionConfiguration configuration = new();
    int reminderModeUncertain;
    internal bool ReminderModeUncertain => Volatile.Read(ref reminderModeUncertain) != 0;
    internal void InvalidateReminderMode() => Volatile.Write(ref reminderModeUncertain, 1);
    void ConfirmReminderMode() => Volatile.Write(ref reminderModeUncertain, 0);
    static bool HasModeOption(JsonNode? options) => options is JsonArray array &&
        array.OfType<JsonObject>().Any(option => (string?)option["category"] == "mode" && option["currentValue"] is not null);

    /// <summary>
    /// Takes the session state from an agent's response (<c>session/new</c>, <c>session/load</c>,
    /// <c>session/resume</c>, <c>session/set_config_option</c>): the fields it has replace ours.
    /// </summary>
    internal void ClearConfiguration() { configuration.Clear(); InvalidateReminderMode(); }

    internal void RestoreConfiguration(JsonObject snapshot, bool modeUncertain)
    {
        configuration.Replace(snapshot);
        Volatile.Write(ref reminderModeUncertain, modeUncertain ? 1 : 0);
    }

    public void CaptureState(JsonNode? response)
    {
        configuration.Capture(response);
        if (response?["modes"]?["currentModeId"] is not null || HasModeOption(response?["configOptions"])) ConfirmReminderMode();
    }

    /// <summary>
    /// Follows the agent's <c>config_option_update</c> and <c>current_mode_update</c>. The list of
    /// commands is state too, but goes through the feed's gate (<see cref="PublishCommandsAsync"/>).
    /// </summary>
    public void ApplyStateUpdate(JsonObject update)
    {
        configuration.Apply(update);
        if (((string?)update["sessionUpdate"] == "current_mode_update" && update["currentModeId"] is not null) ||
            ((string?)update["sessionUpdate"] == "config_option_update" && HasModeOption(update["configOptions"]))) ConfirmReminderMode();
    }

    JsonObject? commands; // under gate

    /// <summary>
    /// Follows the agent's <c>available_commands_update</c>. In ACP each one replaces the list
    /// before it, so it is the session's state, not its history: it is not journaled. The attached
    /// clients get a new list as it comes, and a client that loads or resumes the session gets the
    /// current one (<see cref="ReplayAndAttachAsync"/>, <see cref="ResumeAndAttachAsync"/>), as does
    /// the one that created it, once it has its answer (<see cref="AnsweredAsync"/>). A list
    /// the same as the current one is not sent again: Kimi sends it twice on every load and resume.
    /// </summary>
    public async Task PublishCommandsAsync(JsonObject update)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired || JsonNode.DeepEquals(commands, update)) return;
            commands = update.DeepClone().AsObject();
            MarkReplayCommandsChanged();
            foreach (var client in PublishingClients())
                if (!IsUnanswered(client))
                    await SendUpdateAsync(client, update);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether the agent has sent a list of commands for the session (for tests).</summary>
    internal bool HasCommands => Volatile.Read(ref commands) is not null;
    internal JsonNode? AvailableCommands() => Volatile.Read(ref commands)?["availableCommands"]?.DeepClone();

    readonly HashSet<ClientConnection> unanswered = []; // under clientsGate

    bool IsUnanswered(ClientConnection client)
    {
        lock (clientsGate) return unanswered.Contains(client);
    }

    /// <summary>
    /// Attaches the client that created the session with <c>session/new</c>, before its answer is
    /// written. A client knows the session only from that answer and drops its updates before it
    /// (Zed does), while the agent may send its list of commands right after its own answer (Kimi
    /// does), before the client has the session's ID. So the list is not sent to this client until
    /// <see cref="AnsweredAsync"/>.
    /// </summary>
    public void AttachUnanswered(ClientConnection client)
    {
        lock (clientsGate)
            if (!retired) unanswered.Add(client);
        Attach(client);
    }

    /// <summary>
    /// The answer to the client's <c>session/new</c> is written (<see cref="AttachUnanswered"/>):
    /// sends it the current list of commands, if the agent has sent one. A list that comes later
    /// reaches it live, so it gets each list once.
    /// </summary>
    public async Task AnsweredAsync(ClientConnection client)
    {
        await gate.WaitAsync();
        try
        {
            bool attached; // and still unanswered: a detach or a deletion meanwhile took it out
            lock (clientsGate) attached = unanswered.Remove(client);
            if (!attached) return;
            if (client.IsV2)
            {
                var state = CurrentV2State();
                var activity = Activity.Snapshot();
                if ((UpdateMetadata.Text(state["state"]) != "idle" || activity["background"] is not null ||
                    activity["backgroundKnown"] is not null || v2Approvals.Length > 0) &&
                    !await SendV2UpdateAsync(client, state, snapshot: true)) return;
            }
            if (commands is not null) await SendUpdateAsync(client, commands);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Sets the current value of a part of the state, such as <c>modes.currentModeId</c> after <c>session/set_mode</c>.</summary>
    public void SetCurrent(string key, string field, JsonNode? value)
    {
        configuration.SetCurrent(key, field, value);
        if (key == "modes" && field == "currentModeId" && value is not null) ConfirmReminderMode();
    }

    /// <summary>A copy of the session state as the agent last reported it; empty if it reported none.</summary>
    public JsonObject State()
    {
        return configuration.Snapshot();
    }

    System.Text.StringBuilder? turnText;
    int turnTextLimit;
    bool turnTextStale; // a tool call came after the text kept so far
    bool turnTextHasText;

    /// <summary>
    /// Starts keeping the agent's final message of a turn whose end is reported to a parent: at
    /// most the first <paramref name="limit"/> characters of it.
    /// </summary>
    public void BeginTurnText(int limit)
    {
        lock (clientsGate) { turnText = new(); turnTextLimit = limit; turnTextStale = false; turnTextHasText = false; }
    }

    /// <summary>
    /// Stops keeping the turn's text and returns its final message: the agent's text after its
    /// last tool call, empty when no text followed that call.
    /// </summary>
    public string EndTurnText()
    {
        lock (clientsGate)
        {
            var text = turnTextStale ? "" : turnText?.ToString() ?? "";
            turnText = null;
            turnTextStale = false; turnTextHasText = false;
            return text;
        }
    }

    internal string? SnapshotTurnText()
    {
        lock (clientsGate) return turnText is null || turnTextStale || !turnTextHasText ? null : turnText.ToString();
    }

    /// <summary>Captures the final text of a reportable turn.</summary>
    public void CaptureTurnText(JsonObject update)
    {
        var kind = (string?)update["sessionUpdate"];
        var text = kind == "agent_message_chunk" ? (string?)update["content"]?["text"] : null;
        lock (clientsGate)
        {
            if (turnText is null) return;
            if (kind == "tool_call") turnTextStale = true;
            if (text is null) return;
            if (turnTextStale) { turnText.Clear(); turnTextStale = false; turnTextHasText = false; }
            turnTextHasText = true;
            var room = turnTextLimit - turnText.Length;
            if (room > 0) turnText.Append(text, 0, Math.Min(room, text.Length));
        }
    }

    public string SessionId { get; } = sessionId;
    public SessionJournal Journal => journal ?? throw new InvalidOperationException("The native runtime has no compatibility journal.");
    internal bool NativeHistoryOnly { get; init; }
    public int PendingRequests => Volatile.Read(ref pendingRequests);

    public ClientConnection[] Clients()
    {
        lock (clientsGate) return clients.Where(c => !c.Rpc.IsClosed).ToArray();
    }

    /// <summary>Attaches a client and notifies outstanding requests.</summary>
    public void Attach(ClientConnection client)
    {
        lock (clientsGate)
        {
            if (retired) return;
            clients.Remove(client);
            clients.Add(client);
            CancelDiscardAfterClose();
            if (attachments.TryAdd(client, new object())) ClientsChanged();
        }
        client.Hold(SessionId);
        StopIdle();
    }

    /// <summary>Detaches for an explicit close and, if this was the last client, atomically requests its discard generation.</summary>
    public long DetachForClose(ClientConnection client)
    {
        lock (clientsGate)
        {
            if (native is not null) DetachNativeUnderGate(client);
            clients.Remove(client);
            if (attachments.Remove(client)) ClientsChanged();
            unanswered.Remove(client);
            return clients.Any(c => !c.Rpc.IsClosed) ? 0 : RequestDiscardAfterClose();
        }
    }

    /// <param name="notify">False for a close or a disconnect, which deal with the session themselves; otherwise
    /// <see cref="LastClientLeft"/> runs when this detach leaves no client attached.</param>
    /// <returns>True when the client was attached.</returns>
    public bool Detach(ClientConnection client, bool notify = true) => Detach(client, notify, null);

    bool Detach(ClientConnection client, bool notify, object? generation)
    {
        bool detached, none;
        lock (clientsGate)
        {
            if (generation is not null && attachments.GetValueOrDefault(client) != generation) return false;
            if (native is not null) DetachNativeUnderGate(client);
            detached = clients.Remove(client);
            if (attachments.Remove(client)) ClientsChanged();
            unanswered.Remove(client);
            none = !clients.Any(c => !c.Rpc.IsClosed);
        }
        if (detached && none && notify) LastClientLeft?.Invoke();
        return detached;
    }

    // One entry per attachment, not per resume. A detach followed immediately by
    // reattaching the same connection must still invalidate the old response.
    readonly Dictionary<ClientConnection, object> attachments = [];

    void ClientsChanged()
    {
        var signal = clientsChanged;
        clientsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult(); // continuations run outside clientsGate
    }

    // One entry per outstanding async Codex form, under clientsGate. Do
    // not subtract these from Asking, PendingRequests or the session's uses.
    // They still pin their host and must reach a real form-capable client.
    List<JsonRpcConnection>? asyncForms;
    int pendingAsyncForms; // handlers actually waiting in AskClientsAsync

    bool OnlyAsyncFormsUnderGate(JsonRpcConnection? source) =>
        source is { IsClosed: false } && asyncForms is { Count: > 0 } forms &&
        forms.Count == Asking && pendingAsyncForms == PendingRequests && forms.TrueForAll(rpc => rpc == source);

    internal bool QuestionsAllowReplay(JsonRpcConnection? source, NativeStream? previous = null)
    {
        lock (clientsGate)
            return Asking == 0 && PendingRequests == 0 || OnlyAsyncFormsUnderGate(source) &&
                !HasBackgroundWork && PendingAdapterPrompt is null &&
                (previous is null || previous is { CurrentUnderGate: true, ExplicitIdle: true, UncertainInput: false, HadActiveReader: true });
    }

    /// <summary>One logical question, with an independent cancellable RPC per recipient.</summary>
    internal async Task<T> AskClientsAsync<T>(string method, Func<ClientConnection, CancellationToken, Task<T>> ask,
        CancellationToken ct, string? childId = null, bool asyncForm = false)
    {
        var active = new Dictionary<ClientConnection, (object Generation, CancellationTokenSource Stop, Task<T> Answer)>();
        var failed = new Dictionary<ClientConnection, (object Generation, Exception Error)>();
        void Withdraw(ClientConnection client)
        {
            var copy = active[client];
            active.Remove(client);
            copy.Stop.Cancel();
            copy.Stop.Dispose();
            // The connection may still be unwinding its write or v2 foreground cleanup.
            _ = copy.Answer.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        lock (clientsGate)
        {
            Interlocked.Increment(ref pendingRequests);
            if (asyncForm) pendingAsyncForms++;
        }
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Task changed;
                Dictionary<ClientConnection, object> targets;
                lock (clientsGate)
                {
                    if (retired) throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Session {SessionId} was deleted");
                    var open = clients.Where(c => !c.Rpc.IsClosed && c.TakesRequests).ToArray();
                    // A plain client's synthetic decline for a free-text form must
                    // never beat a real form. Use the compatibility path only as a last resort.
                    var native = open.Where(c => c.Accepts(method)).ToArray();
                    // Reopening without form support must not answer an async
                    // question through the free-text fallback on the user's behalf.
                    var eligible = native.Length > 0 || asyncForm ? native : open;
                    // Prefer clients that can show the actual child over root-only fallbacks.
                    if (childId is not null)
                    {
                        var exact = eligible.Where(c => c.Subagents.RootOf(childId) == SessionId).ToArray();
                        if (exact.Length > 0) eligible = exact;
                    }
                    targets = eligible.ToDictionary(c => c, c => attachments[c]);
                    // Never duplicate unrelated client operations (e.g. writes).
                    if (method is not (AcpMethods.Client.SessionRequestPermission or AcpMethods.Client.ElicitationCreate) && targets.Count > 1)
                    {
                        var single = targets.Keys.FirstOrDefault(active.ContainsKey) ?? eligible[^1];
                        targets = new() { [single] = attachments[single] };
                    }
                    changed = clientsChanged.Task;
                }
                foreach (var (client, copy) in active.ToArray())
                    if (targets.GetValueOrDefault(client) != copy.Generation) Withdraw(client);
                foreach (var client in failed.Keys.ToArray())
                    if (targets.GetValueOrDefault(client) != failed[client].Generation) failed.Remove(client);

                foreach (var (client, generation) in targets)
                {
                    if (active.ContainsKey(client) || failed.ContainsKey(client)) continue;
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    active.Add(client, (generation, stop, InvokeAsync(client, stop.Token)));
                }
                if (active.Count == 0 && failed.Count > 0) throw failed.Values.First().Error;
                var completed = await Task.WhenAny(active.Values.Select(x => (Task)x.Answer).Append(changed)).WaitAsync(ct);
                if (completed == changed) continue;
                var winner = active.First(pair => pair.Value.Answer == completed);
                var recipient = winner.Key;
                active.Remove(recipient);
                winner.Value.Stop.Dispose();
                try
                {
                    var answer = await winner.Value.Answer;
                    ct.ThrowIfCancellationRequested();
                    lock (clientsGate)
                    {
                        if (attachments.GetValueOrDefault(recipient) == winner.Value.Generation) return answer;
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    if (e is IOException or TimeoutException or OperationCanceledException)
                        Detach(recipient, true, winner.Value.Generation);
                    else
                        failed[recipient] = (winner.Value.Generation, e);
                }
            }
        }
        finally
        {
            foreach (var client in active.Keys.ToArray()) Withdraw(client);
            lock (clientsGate)
            {
                if (asyncForm) pendingAsyncForms--;
                Interlocked.Decrement(ref pendingRequests);
            }
        }

        async Task<T> InvokeAsync(ClientConnection client, CancellationToken token) => await ask(client, token);
    }

    string? lastTitle;

    /// <summary>
    /// True for a <c>session_info_update</c> that only repeats the title already published
    /// (the service's first-prompt title and Kimi's own are the same text).
    /// </summary>
    public bool IsRepeatedTitle(JsonObject update)
    {
        if ((string?)update["sessionUpdate"] != "session_info_update" || !update.ContainsKey("title")) return false;
        if (update.Count > 2 && !(update.Count == 3 && update.ContainsKey("updatedAt"))) return false;
        lock (clientsGate)
        {
            var title = (string?)update["title"];
            if (title is not null && title == lastTitle) return true;
            lastTitle = title;
            return false;
        }
    }

    /// <summary>A new ACP <c>messageId</c> for a message the service writes or names.</summary>
    public static string NewMessageId() => Guid.NewGuid().ToString();

    // The message that chunks without a messageId of their own continue (see StampMessageId).
    string? runKind;
    string? runId;

    /// <summary>
    /// Gives a message chunk that has no <c>messageId</c> (Kimi sends none) the ID of the message it
    /// belongs to, so clients and the journal see every chunk with one and replay shows the same IDs
    /// as the live stream: consecutive chunks of one kind without an ID are one message, as a client
    /// would infer without IDs, and any other part of a turn (a chunk with its own ID, a chunk of
    /// another kind, a tool call, a plan) ends it. Chunks with their own ID pass unchanged. Runs
    /// under <see cref="gate"/>, in publishing order.
    /// </summary>
    void StampMessageId(JsonObject update)
    {
        var kind = (string?)update["sessionUpdate"];
        if (!SessionJournal.IsTurnKind(kind)) return; // a title or usage update does not end a message
        if (SessionJournal.IsChunkKind(kind) && update["messageId"] is null)
        {
            if (runKind != kind) { runKind = kind; runId = NewMessageId(); }
            update["messageId"] = runId;
            return;
        }
        runKind = null;
    }

    readonly Dictionary<string, JsonObject> toolTitles = [];
    readonly Queue<string> toolTitleOrder = new();

    /// <summary>
    /// The title of a tool call published on this feed, for an approval that names the call by
    /// <c>toolCallId</c> alone, as ACP allows (docs/adapter-contract.md, §8). Kept for the latest 64 calls.
    /// </summary>
    public string? ToolTitle(string toolCallId)
    {
        lock (toolTitles) return (string?)toolTitles.GetValueOrDefault(toolCallId)?["title"];
    }

    /// <summary>The last published title and structured identity for an approval naming only a call ID.</summary>
    public JsonObject? ToolIdentity(string toolCallId)
    {
        lock (toolTitles) return toolTitles.GetValueOrDefault(toolCallId)?.DeepClone().AsObject();
    }

    internal string? ClaudeToolName(string toolCallId)
    {
        var known = UpstreamClaudeTerminal.ToolName(ToolIdentity(toolCallId));
        if (known is not null) return known;
        return Journal.ReadAll().OfType<JsonObject>().Reverse()
            .Where(row => (string?)row["toolCallId"] == toolCallId)
            .Select(UpstreamClaudeTerminal.ToolName)
            .FirstOrDefault(name => name is not null);
    }

    void RememberToolTitle(JsonObject update)
    {
        if ((string?)update["sessionUpdate"] is not ("tool_call" or "tool_call_update")
            || (string?)update["toolCallId"] is not { Length: > 0 } id) return;
        lock (toolTitles)
        {
            if (!toolTitles.ContainsKey(id))
            {
                toolTitleOrder.Enqueue(id);
                if (toolTitleOrder.Count > 64) toolTitles.Remove(toolTitleOrder.Dequeue());
            }
            if (!toolTitles.TryGetValue(id, out var saved) || (string?)update["sessionUpdate"] == "tool_call")
                toolTitles[id] = saved = new JsonObject();
            if (update.ContainsKey("title")) saved["title"] = update["title"]?.DeepClone();
            if (update.ContainsKey("name")) saved["name"] = IdentityValue(update["name"]);
            if (update.ContainsKey("rawInput"))
                saved["rawInput"] = update["rawInput"] is JsonObject input
                    ? new JsonObject { ["server"] = IdentityValue(input["server"]), ["tool"] = IdentityValue(input["tool"]) } : null;
            if (update["_meta"] is JsonObject meta && meta["claudeCode"] is JsonObject code && code.ContainsKey("toolName"))
                saved["_meta"] = new JsonObject { ["claudeCode"] = meta["claudeCode"] is JsonObject claude
                    ? new JsonObject { ["toolName"] = IdentityValue(claude["toolName"]) } : null };
        }
    }

    static JsonNode? IdentityValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length <= 128
        ? JsonValue.Create(text) : null;

    /// <summary>
    /// Sends an update to the attached clients that <paramref name="to"/> picks, without journaling
    /// it: something live, not the session's history (a notice).
    /// </summary>
    public async Task SendLiveAsync(JsonObject update, Func<ClientConnection, bool> to)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            BufferReplayTail(update, null, noticeTo: to);
            foreach (var client in PublishingClients())
                if (to(client))
                    await SendUpdateAsync(client, update);
        }
        finally
        {
            gate.Release();
        }
    }

    sealed class KeyedPrompt
    {
        public readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Cancel = new();
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeyedPrompt> pendingKeyedPrompts = new(StringComparer.Ordinal);

    internal async Task<string> InsertKeyedPromptAsync(string key, Func<CancellationToken, Task<string>> insert, CancellationToken ct)
    {
        var submission = new KeyedPrompt();
        var pending = pendingKeyedPrompts.GetOrAdd(key, submission);
        if (!ReferenceEquals(pending, submission))
        {
            try { return await pending.Result.Task.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                pending.Cancel.Cancel();
                throw;
            }
        }
        using var registration = ct.Register(submission.Cancel.Cancel);
        try
        {
            pending.Cancel.Token.ThrowIfCancellationRequested();
            var messageId = await insert(pending.Cancel.Token);
            submission.Result.TrySetResult(messageId);
            return messageId;
        }
        catch (OperationCanceledException)
        {
            var cancelled = new JsonRpcException(JsonRpcException.RequestCancelled, "The prompt did not reach insertion.");
            submission.Result.TrySetException(cancelled);
            _ = submission.Result.Task.Exception;
            throw cancelled;
        }
        catch (Exception e)
        {
            submission.Result.TrySetException(e);
            _ = submission.Result.Task.Exception;
            throw;
        }
        finally { pendingKeyedPrompts.TryRemove(key, out _); }
    }

    // The turn gate admits only one such request. The client can leave after
    // dispatch. Its route, and the evidence that ends the wait, must still match.
    internal sealed record AdapterPrompt(string PromptId, HostLink Route, V2Insertion Insertion)
    {
        public bool Revoked; // AgentHost route lock, including reopen on the same connection
        internal Task? NativeTurn { get; init; }
    }
    internal volatile AdapterPrompt? PendingAdapterPrompt;

    internal void MarkReplayGap()
    {
        try { Journal.MarkReplayGap(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ServiceLog.Warn($"{SessionId}: could not mark a journal gap ({e.GetType().Name})"); }
    }

    internal sealed class V2Insertion(Action? checkReservation = null,
        Action<SessionJournal.PromptReceiptState>? commitReceipt = null)
    {
        public TaskCompletionSource Acknowledged { get; } = NewSignal();
        public string? MessageId { get; set; }
        public bool ForwardedForAcceptance { get; set; }
        public bool JournalAttempted { get; private set; }
        public bool Journaled { get; private set; }
        public bool Keyed => commitReceipt is not null;

        public void BeforeAppend()
        {
            checkReservation?.Invoke();
            JournalAttempted = true;
        }

        public void AfterAppend()
        {
            Journaled = true;
            if (!Keyed) Acknowledged.TrySetResult();
        }

        public void Complete(SessionJournal.PromptReceiptState state)
        {
            if (commitReceipt is null) return;
            try
            {
                commitReceipt(state);
                Acknowledged.TrySetResult();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ServiceLog.Warn("Could not commit a keyed prompt receipt: " + e.Message);
                Acknowledged.TrySetException(UncertainKeyedPrompt());
            }
        }
    }

    internal static JsonRpcException UncertainKeyedPrompt() =>
        new(JsonRpcException.InternalError, "The keyed prompt's handoff is uncertain. It may have been carried out.");

    /// <summary>Commits the entire v2 submission, with the same journal rows for v1 watchers.</summary>
    internal async Task PublishV2PromptAsync(List<JsonObject> blocks, Action remember, V2Insertion insertion,
        Func<bool> cancelled, CancellationToken ct, string? confirmedId = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            IReadOnlyList<JsonNode> model;
            lock (promptCancelGate)
            {
                ct.ThrowIfCancellationRequested();
                if (Retired || cancelled())
                    throw new JsonRpcException(JsonRpcException.RequestCancelled, "The prompt did not reach insertion.");
                if (confirmedId is not null)
                {
                    // Insertion happened at the adapter. A cache failure can
                    // affect replay, never the truth of this response.
                    insertion.MessageId = confirmedId;
                    insertion.Acknowledged.TrySetResult();
                }
                insertion.BeforeAppend();
                try
                {
                    model = Journal.AppendModel(blocks);
                    insertion.AfterAppend();
                }
                catch (Exception e) when (confirmedId is not null && e is IOException or UnauthorizedAccessException)
                {
                    ServiceLog.Warn($"{SessionId}: could not cache accepted input ({e.GetType().Name})");
                    MarkReplayGap();
                    // A failed append can have assigned a position which the next write will reuse.
                    var writer = new JournalUpdateFormat.Writer();
                    foreach (var block in blocks)
                        if (block["_meta"] is JsonObject meta && meta.Remove(GorynychProtocol.MetaPosition) && meta.Count == 0)
                            block.Remove("_meta");
                    model = blocks.Select(block => writer.Encode(block)).ToArray();
                }
            }
            for (var index = 0; index < blocks.Count; index++)
                RememberConductorStart(blocks[index], model[index] as JsonObject);
            remember();
            for (var index = 0; index < blocks.Count; index++)
                BufferReplayTail(blocks[index], model[index] as JsonObject);
            foreach (var client in PublishingClients())
                for (var index = 0; index < blocks.Count; index++)
                    if (!await SendUpdateAsync(client, blocks[index], model[index] as JsonObject)) break;
        }
        finally { gate.Release(); }
    }

    /// <summary>Journals an update, runs <paramref name="remember"/>, and sends it to the attached clients.</summary>
    /// <param name="journal">False sends it without journaling it.</param>
    /// <param name="tolerateJournalFailure">For live agent updates: log a journal failure and still deliver the update.</param>
    public async Task PublishAsync(JsonObject update, ClientConnection? except, Action remember, bool journal = true,
        JsonRpcConnection? stateSource = null, bool historical = false, bool tolerateJournalFailure = false)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return; // a late update of a deleted session must not bring its journal back
            if (stateSource?.IsClosed == true) return;
            if (!historical && stateSource is not null && SubagentRouting.Announcement(update) is { } child && update["state"] is JsonObject)
                subagentStates[child] = (update.DeepClone().AsObject(), stateSource);
            var root = SubagentRouting.SessionOf(update) is null;
            if (root)
            {
                StampMessageId(update);
                RememberToolTitle(update);
            }
            var endingPrompt = journal && !historical && root &&
                UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaAgentTurn]) == "ended"
                ? UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaPromptId]) : null;
            var alreadyPublished = endingPrompt is not null && endingPrompt == publishedForegroundEnd;
            JsonObject? model;
            try
            {
                model = journal ? Journal.AppendModel([update])[0] as JsonObject : null;
            }
            catch (Exception e) when (endingPrompt is not null && e is IOException or UnauthorizedAccessException)
            {
                // Insertion was already acknowledged. Finish the live v2 turn while
                // letting the caller retry its durable marker through report recovery.
                if (!alreadyPublished && (conductorForegroundPrompt is null || conductorForegroundPrompt == endingPrompt) &&
                    JournalUpdateFormat.TurnState(update) is { } terminal)
                    await SendV2StateUnderGateAsync(terminal, nonIdleOnly: true);
                throw;
            }
            catch (Exception e) when (journal && endingPrompt is null && tolerateJournalFailure &&
                e is IOException or UnauthorizedAccessException or OutOfMemoryException)
            {
                // A journal fault must not take the live update from the agent or the clients.
                // The position was assigned before the failed write and may be assigned again
                // after the journal reloads, so do not advertise it on this unjournaled update.
                ServiceLog.Warn($"{SessionId}: journal append failed; delivering the update without it: {e.Message}");
                // A missing row on either the root or a child makes a full replay
                // of this adapter-owned prompt impossible, even after its ACK.
                if (PendingAdapterPrompt is not null) MarkReplayGap();
                // A missing step would make a nonempty interval look empty on restart.
                else if (root && JournalEvent.IsAgentStepRow(update))
                {
                    try { Journal.MarkTrimmed(); }
                    catch (Exception markerError) when (markerError is IOException or UnauthorizedAccessException)
                    { ServiceLog.Warn($"{SessionId}: could not mark a journal gap: {markerError.Message}"); }
                }
                if (update["_meta"] is JsonObject meta && meta.Remove(GorynychProtocol.MetaPosition) && meta.Count == 0)
                    update.Remove("_meta");
                model = null;
            }
            finally
            {
                if (endingPrompt is not null && conductorForegroundPrompt == endingPrompt)
                    conductorForegroundPrompt = null;
            }
            if (alreadyPublished) publishedForegroundEnd = null;
            if (!historical && root && !alreadyPublished) RememberConductorStart(update, model);
            remember();
            var outgoing = historical ? WithoutHistoricalState(update) : update;
            BufferReplayTail(outgoing, model, except: except, v2: alreadyPublished ? false : null);
            foreach (var client in PublishingClients())
                if (client.IsV2 ? !alreadyPublished : !ReferenceEquals(client, except))
                    await SendUpdateAsync(client, outgoing, model);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Appends what the agent's own history gained (<see cref="HistoryCatchUp"/>) with one write,
    /// then sends it to the attached clients, as <see cref="PublishAsync"/> does one update.
    /// <paramref name="trimmed"/>: it is only the end of what the history gained, and the journal
    /// is marked so.
    /// </summary>
    public async Task AppendHistoryAsync(List<JsonObject> updates, bool trimmed = false)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            foreach (var update in updates)
            {
                if (SubagentRouting.SessionOf(update) is null)
                {
                    StampMessageId(update);
                    RememberToolTitle(update);
                }
            }
            var model = Journal.AppendModel(updates);
            if (trimmed) Journal.MarkTrimmed();
            for (var index = 0; index < updates.Count; index++)
                BufferReplayTail(updates[index], model[index] as JsonObject, history: true);
            foreach (var client in PublishingClients())
                for (var index = 0; index < updates.Count; index++)
                    if (!await SendUpdateAsync(client, WithoutHistoricalState(updates[index]), model[index] as JsonObject, history: client.IsV2)) break;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Replaces the journal with the agent's history imported again (<see cref="SessionJournal.Replace"/>,
    /// with the new <paramref name="mark"/>) and sends the new entries to the attached clients,
    /// which saw the earlier ones.
    /// </summary>
    public async Task ReplaceHistoryAsync(List<JsonObject> entries, DateTimeOffset now, string? mark, bool trimmed)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            runKind = null;
            Journal.Replace(entries, now, mark, trimmed);
            JsonObject[]? model = null;
            if (HasReplayTails())
            {
                model = Journal.ReadModel();
                foreach (var entry in entries)
                    BufferReplayTail(entry, null, history: true, v2: false);
                foreach (var row in model)
                    BufferReplayTail(row, row, history: true, v2: true);
            }
            foreach (var client in PublishingClients())
            {
                if (client.IsV2)
                {
                    model ??= Journal.ReadModel();
                    foreach (var row in model)
                        if (!await SendV2UpdateAsync(client, row, history: true)) break;
                }
                else
                    foreach (var entry in entries)
                        if (!await SendUpdateAsync(client, WithoutHistoricalState(entry))) break;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    int clientOpened;
    internal bool MarkClientOpen() => Interlocked.Exchange(ref clientOpened, 1) == 0;

    /// <summary>Older Codex adapters used a command's working directory as its sole file location.
    /// Remove that shape from the parsed journal entry to keep clients from trying to open the directory.</summary>
    static void RemoveLegacyCodexCommandLocation(JsonNode update)
    {
        if (update is JsonObject call
            && call["sessionUpdate"] is JsonValue kind && kind.TryGetValue<string>(out var type) && type is "tool_call" or "tool_call_update"
            && call["rawInput"] is JsonObject input && input["command"] is JsonValue command && command.TryGetValue<string>(out _)
            && input["cwd"] is JsonValue directory && directory.TryGetValue<string>(out var cwd) && cwd is { Length: > 0 }
            && call["locations"] is JsonArray { Count: 1 } locations && locations[0] is JsonObject { Count: 1 } location
            && location["path"] is JsonValue path && path.TryGetValue<string>(out var file) && file == cwd)
            call.Remove("locations");
    }

    readonly Dictionary<long, (string? PromptId, bool Handed)> prompts = []; // under clientsGate: the client prompts in progress, by a number of the feed's own
    long promptCount;
    internal sealed class DeferredTerminal(HostLink link)
    {
        internal HostLink Link => link;
        internal readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Dictionary<long, DeferredTerminal> deferredEnds = []; // under clientsGate

    // A P7 terminal precedes its request reply. Only join an end already
    // received for one handed execution, never a future frame or replay.
    internal DeferredTerminal? RegisterDeferredEnd(string promptId, HostLink link)
    {
        lock (clientsGate)
        {
            long? match = null;
            foreach (var (key, prompt) in prompts)
            {
                if (!prompt.Handed || prompt.PromptId != promptId) continue;
                if (match != null) return null;
                match = key;
            }
            if (match is not { } turn || deferredEnds.ContainsKey(turn)) return null;
            var terminal = new DeferredTerminal(link);
            deferredEnds.Add(turn, terminal);
            return terminal;
        }
    }

    internal async Task WaitForDeferredEndAsync(long key, JsonRpcConnection rpc, AgentHost host)
    {
        DeferredTerminal? end;
        lock (clientsGate)
            if (!deferredEnds.TryGetValue(key, out end) || end.Link.Rpc != rpc) return;

        // Only a still-current dispatch can skip the rest of the handler
        // (including client output). Never wait under clientsGate or ForwardGate.
        var finished = end.Finished.Task;
        if (await Task.WhenAny(finished, end.Settled.Task) != finished &&
            !Retired && WasHanded(key) && ReferenceEquals(host.RouteOf(SessionId), end.Link)) return;
        await finished;
    }

    /// <summary>
    /// A client's prompt for the session is in progress, from its arrival to its answer, waiting for
    /// the turn before it included; <paramref name="promptId"/> is the ID its client gave it, if any
    /// (<c>gorynych/promptId</c>). Returns what <see cref="EndPrompt"/> takes.
    /// </summary>
    public long BeginPrompt(string? promptId)
    {
        lock (nativeActivityGate) { strictLoadedIdleRoute = null; strictIdleEligible = false; strictIdleFromEarly = false; pendingEarlyIdle = null; assignmentActivityFence++; evidencePrompts++; }
        long key;
        lock (clientsGate)
        {
            key = ++promptCount;
            prompts[key] = (promptId, false);
        }
        Activity.Begin();
        return key;
    }

    /// <summary>The prompt went to its agent: in a host, it runs on whatever happens to this service.</summary>
    public void Handed(long key)
    {
        lock (clientsGate)
            if (prompts.TryGetValue(key, out var prompt)) prompts[key] = (prompt.PromptId, true);
    }

    /// <summary>Whether the prompt reached its agent (<see cref="Handed"/>).</summary>
    public bool WasHanded(long key)
    {
        lock (clientsGate) return prompts.TryGetValue(key, out var prompt) && prompt.Handed;
    }

    public void EndPrompt(long key)
    {
        bool removed;
        lock (clientsGate)
        {
            deferredEnds.Remove(key);
            removed = prompts.Remove(key);
        }
        if (removed) { lock (nativeActivityGate) evidencePrompts--; Activity.End(); }
    }

    /// <summary>The IDs of the client prompts in progress that reached their agent (<see cref="Handed"/>).</summary>
    public string[] HandedPromptIds()
    {
        lock (clientsGate) return prompts.Values.Where(p => p.Handed).Select(p => p.PromptId).OfType<string>().ToArray();
    }

    /// <summary>The IDs of the client prompts in progress that have one.</summary>
    public string[] PromptsInProgress()
    {
        lock (clientsGate) return prompts.Values.Select(p => p.PromptId).OfType<string>().ToArray();
    }

    /// <summary>Client prompts in progress that have not reached their agent yet: a restart with hosts waits only for them.</summary>
    public int PromptsOnTheirWay
    {
        get { lock (clientsGate) return prompts.Values.Count(p => !p.Handed); }
    }

    /// <summary>
    /// A turn this service did not start but found running in a host that came back to it: it holds
    /// <see cref="TurnGate"/> and counts as a client's prompt in progress until the host reports its end.
    /// </summary>
    /// <param name="HostTurn">The host's number for it, which its <c>_gorynych/turn_ended</c> carries.</param>
    /// <param name="HostId">The host it runs in.</param>
    public sealed record AdoptedTurn(long Key, string? PromptId, string Agent, long? HostTurn, string? HostId = null,
        string TurnKind = "unknown", string? ReportId = null)
    {
        internal JsonRpcConnection? NativeOwner { get; init; }

        internal bool MatchesNativeEnd(string agent, string? hostId, JsonRpcConnection? source, JsonObject report) =>
            NativeOwner is not null && NativeOwner == source && Agent == agent && HostId == hostId &&
            PromptId is { Length: > 0 } && PromptId == UpdateMetadata.Text(report["promptId"]) &&
            report["turn"] is JsonValue turn && turn.TryGetValue<long>(out var n) && n > 0 && HostTurn == n &&
            (report["result"] is JsonObject ^ report["error"] is JsonObject) &&
            report["_meta"] is JsonObject meta &&
            SessionJournal.TryParseHostSeq(UpdateMetadata.Text(meta[GorynychProtocol.MetaHostSeq]),
                out var producer, out var end) && producer == hostId && end > 0;
    }

    AdoptedTurn? adopted; // under clientsGate

    public AdoptedTurn? Adopted
    {
        get { lock (clientsGate) return adopted; }
    }

    /// <summary>Holds the session for a turn a host came back with; false if one is held already.</summary>
    public bool Adopt(AdoptedTurn turn)
    {
        lock (clientsGate)
        {
            if (adopted is not null) return false;
            adopted = turn;
            return true;
        }
    }

    /// <summary>Lets go of the adopted turn; null when there was none (or it was another one).</summary>
    public AdoptedTurn? EndAdopted(long? hostTurn = null, bool any = false)
    {
        lock (clientsGate)
        {
            if (adopted is null || (!any && (hostTurn is null || adopted.HostTurn != hostTurn))) return null;
            var turn = adopted;
            adopted = null;
            return turn;
        }
    }

    internal SemaphoreSlim EndMarkGate { get; } = new(1, 1);

    internal AdoptedTurn? EndAdoptedIf(AdoptedTurn expected)
    {
        lock (clientsGate)
        {
            if (!ReferenceEquals(adopted, expected)) return null;
            adopted = null;
            return expected;
        }
    }

    HashSet<string>? endMarks; // under clientsGate once read: the prompts whose end the journal has

    HashSet<string> EndMarks()
    {
        if (Volatile.Read(ref endMarks) is { } known) return known;
        var read = Journal.EndMarkedPromptIds(); // outside clientsGate: the journal has a lock of its own
        lock (clientsGate) return endMarks ??= read;
    }

    /// <summary>Whether the end of the prompt is marked in the journal.</summary>
    public bool HasEndMark(string promptId)
    {
        var marks = EndMarks();
        lock (clientsGate) return marks.Contains(promptId);
    }

    /// <summary>Claims the mark of the prompt's end: false when it is marked already, once per prompt.</summary>
    public bool ClaimEndMark(string promptId)
    {
        var marks = EndMarks();
        lock (clientsGate) return marks.Add(promptId);
    }

    // A failed durable journal append must remain retryable by inventory or replay.
    public void ReleaseEndMark(string promptId)
    {
        // The write may have reached disk despite throwing. Preserve its claim if the
        // reloaded journal proves it; otherwise allow inventory/replay to retry.
        bool durable;
        try { durable = Journal.EndMarkedPromptIds().Contains(promptId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { durable = false; }
        if (durable) return;
        var marks = EndMarks();
        lock (clientsGate) marks.Remove(promptId);
    }

    readonly Dictionary<string, long> hostSeen = new(StringComparer.Ordinal); // under clientsGate: per host, the last of its updates taken
    string? lastTaken; // under clientsGate

    /// <summary>What the service that ran before took from a host for this session (<see cref="SessionRecord.HostSeen"/>).</summary>
    readonly Dictionary<string, long> keptCursors = new(StringComparer.Ordinal);

    internal void RestoreHostCursors(SessionRecord? record)
    {
        void Keep(string? stamp)
        {
            if (SessionJournal.TryParseHostSeq(stamp, out var host, out var number))
                keptCursors[host] = Math.Max(keptCursors.GetValueOrDefault(host), number);
        }
        Keep(record?.HostSeen);
        if (record?.OtherHostSeen is { } others)
            foreach (var stamp in others) Keep(stamp);
    }

    // Called after host disconnect. Keep the last host in the original field for older services.
    internal List<string>? OtherHostCursors(string? latest)
    {
        lock (clientsGate)
        {
            var cursors = new Dictionary<string, long>(keptCursors, StringComparer.Ordinal);
            foreach (var (host, number) in hostSeen)
                if (number > 0) cursors[host] = number;
            if (SessionJournal.TryParseHostSeq(latest, out var current, out _)) cursors.Remove(current);
            return cursors.Count == 0 ? null : cursors.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => FormattableString.Invariant($"{p.Key}/{p.Value}")).ToList();
        }
    }

    /// <summary>The newest place taken from a host in this run, <c>"&lt;hostId&gt;/&lt;n&gt;"</c>, which the record keeps at exit.</summary>
    public string? LastTakenFromHost
    {
        get { lock (clientsGate) return lastTaken; }
    }

    /// <summary>
    /// The last place in a host's stream this session has (<c>gorynych/hostSeq</c>), from what it took
    /// in this run, else the newer of the journal's and what the service before kept: what the host
    /// sends again must follow it.
    /// </summary>
    public long HostCursor(string hostId)
    {
        lock (clientsGate)
        {
            if (hostSeen.TryGetValue(hostId, out var seen)) return seen;
            var kept = keptCursors.GetValueOrDefault(hostId);
            var cursor = !NativeHistoryOnly && PendingJournalRepair is null ? Math.Max(Journal.LastHostSeq(hostId), kept) : kept;
            hostSeen[hostId] = cursor;
            return cursor;
        }
    }

    /// <summary>
    /// Takes an update or a report from a host once: false for one at or before the session's place
    /// in that host's stream, which the journal has already.
    /// </summary>
    public bool TakeFromHost(string hostSeq)
    {
        if (!SessionJournal.TryParseHostSeq(hostSeq, out var hostId, out var number)) return true;
        lock (clientsGate)
        {
            // Compare and advance under the same lock, including the first lazy read.
            if (number <= HostCursor(hostId)) return false;
            hostSeen[hostId] = number;
            lastTaken = hostSeq;
            return true;
        }
    }

    /// <summary>
    /// True while a turn runs (a client's, a service turn, one of the agent's own) or a client's
    /// prompt waits for one: what a client resuming the session is told (<c>gorynych/turn</c>), and
    /// what a restart waits for.
    /// </summary>
    public bool TurnRunning
    {
        get
        {
            lock (clientsGate)
                if (prompts.Count > 0) return true;
            return TurnGate.CurrentCount == 0 || AgentTurnRunning;
        }
    }

    /// <summary>
    /// Sends to one client. A client that is gone, or stops reading for <see cref="SendTimeout"/>,
    /// is detached and disconnected, so it cannot stall the agent that produced the update.
    /// </summary>
    public Task<bool> SendAsync(ClientConnection client, string method, JsonNode? @params)
    {
        if (!client.IsV2 && method == AcpMethods.Client.SessionUpdate && @params?["update"] is JsonObject update &&
            (!client.TakesTerminalOutput || update["_meta"] is JsonObject meta && meta.ContainsKey(TerminalProjection)))
        {
            @params = @params.DeepClone();
            ProjectTerminalOutput((JsonObject)@params["update"]!, client.TakesTerminalOutput);
        }
        return SendPreparedAsync(client, method, @params);
    }

    Task<bool> SendPreparedAsync(ClientConnection client, string method, JsonNode? parameters,
        JsonRpcConnection.NotificationBatch? batch = null) =>
        WriteClientAsync(client, batch is null ? client.Rpc.SendNotificationAsync(method, parameters) : batch.AddAsync(method, parameters));

    async Task<bool> WriteClientAsync(ClientConnection client, Task write)
    {
        try
        {
            await write.WaitAsync(SendTimeout);
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            return ClientWriteFailed(client, e);
        }
    }

    bool ClientWriteFailed(ClientConnection client, Exception error)
    {
        Detach(client);
        if (error is TimeoutException)
        {
            ServiceLog.Warn($"{client.Rpc.Name}: not reading; disconnecting it");
            _ = client.Rpc.DisposeAsync().AsTask();
        }
        return false;
    }

    // A v2 terminal frame stores a normal v1 snapshot for replay and a private
    // suffix for clients that can append to a display terminal.
    internal const string TerminalProjection = "gorynych/terminalProjection";

    internal static void ProjectTerminalOutput(JsonObject update, bool takesTerminalOutput)
    {
        if (update["_meta"] is JsonObject privateMeta) privateMeta.Remove(JournalTerminalDelta.Marker);
        if (!takesTerminalOutput)
        {
            TerminalOutputFallback(update);
            return;
        }
        if (update["_meta"] is not JsonObject meta || !meta.Remove(TerminalProjection, out var projection))
            return;
        if (meta.Remove("terminal_output", out var snapshot) && snapshot is JsonObject output &&
            projection is JsonObject incremental && incremental["data"] is JsonValue data)
        {
            output["data"] = data.DeepClone();
            meta[(bool?)incremental["delta"] == true ? "terminal_output_delta" : "terminal_output"] = output;
        }
        if (meta.Count == 0) update.Remove("_meta");
    }

    internal static void TerminalOutputFallback(JsonObject update)
    {
        if (update["_meta"] is not JsonObject meta) return;
        var data = (string?)meta["terminal_output"]?["data"];
        // Upstream Claude sends its output in a separate metadata-only update.
        // Plain clients still need a content patch for that update.
        if (data is not null && update["content"] is null && meta["terminal_output"]?["terminal_id"] is JsonValue id && id.TryGetValue<string>(out var terminalId))
            update["content"] = new JsonArray(new JsonObject { ["type"] = "terminal", ["terminalId"] = terminalId });
        if (update["content"] is JsonArray content)
        {
            for (var i = content.Count - 1; i >= 0; i--)
            {
                if ((string?)content[i]?["type"] != "terminal") continue;
                if (data is null) { content.RemoveAt(i); continue; }
                var longest = System.Text.RegularExpressions.Regex.Matches(data, "`+").Select(m => m.Length).DefaultIfEmpty(0).Max();
                var fence = new string('`', Math.Max(3, longest + 1));
                content[i] = new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"{fence}\n{data}\n{fence}" } };
            }
        }
        meta.Remove("terminal_info");
        meta.Remove("terminal_output");
        meta.Remove("terminal_output_delta");
        meta.Remove("terminal_exit");
        meta.Remove(TerminalProjection);
        if (meta.Count == 0) update.Remove("_meta");
    }

    /// <summary>
    /// What a client gets: the update, without its place in a host's stream (<c>gorynych/hostSeq</c>),
    /// which is for the journal. <paramref name="update"/> is a copy of the service's own.
    /// </summary>
    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static TaskCompletionSource Completed()
    {
        var done = NewSignal();
        done.TrySetResult();
        return done;
    }

    internal async Task PublishV2ConfigurationAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            var update = V2ClientProjection.ConfigurationUpdate(State());
            BufferReplayTail(update, null, v2: true);
            foreach (var client in PublishingClients())
                if (client.IsV2) await SendV2UpdateAsync(client, update);
        }
        finally { gate.Release(); }
    }

    async Task<bool> SendUpdateAsync(ClientConnection client, JsonNode update, JsonObject? model = null, bool history = false,
        JsonRpcConnection.NotificationBatch? batch = null, HashSet<string>? replayed = null)
    {
        if (!client.ServiceGroups && update is JsonObject rowWithAttributes && rowWithAttributes["_meta"]?[GorynychProtocol.MetaAttributes] is JsonObject)
        {
            update = update.DeepClone();
            client.ProjectAttributes(update["_meta"]);
            model = null;
        }
        if (client.IsV2)
        {
            if (update is not JsonObject row) return true;
            if (!history && !SubagentRouting.IsPreview(row) &&
                UpdateMetadata.Text(row["sessionUpdate"]) is "current_mode_update" or "config_option_update")
                return await SendV2UpdateAsync(client, V2ClientProjection.ConfigurationUpdate(State()), batch: batch);
            return await SendV2UpdateAsync(client, model ?? new JournalUpdateFormat.Writer().Encode(row), history, batch: batch, replayed: replayed);
        }
        if (SubagentRouting.IsPreview(update) && !client.TakesSubagents) return true;
        var target = SubagentRouting.SessionOf(update);
        if (target is not null && client.Subagents.RootOf(target) != SessionId) return true;
        var outgoing = update.DeepClone();
        if (!client.TakesSubagents && outgoing["content"] is JsonArray content)
            for (var index = content.Count - 1; index >= 0; index--)
                if ((string?)content[index]?["type"] == "session") content.RemoveAt(index);
        if (outgoing is JsonObject objectUpdate) ProjectTerminalOutput(objectUpdate, client.TakesTerminalOutput);
        if (outgoing is JsonObject projected)
        {
            foreach (var part in SessionMessageProjection.Project(projected, SessionId, client.TakesSubagents && target is null))
                if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(part), batch)) return false;
        }
        else if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(outgoing), batch)) return false;
        if (SubagentRouting.Announcement(update) is { } child)
            client.Subagents.Announce(target ?? SessionId, child, SessionId);
        return true;
    }

    internal Func<JsonRpcConnection?>? V2CurrentRoute { get; init; }
    JsonRpcConnection? upstreamForegroundSource;

    bool HasAuthoritativeV2Foreground() => upstreamForegroundSource is { IsClosed: false } source &&
        ReferenceEquals(source, V2CurrentRoute?.Invoke());
    string? conductorForegroundPrompt;
    // Live presentation only. The prompt still owns its journal end and delivery obligations.
    string? publishedForegroundEnd;
    volatile string? lastV2Foreground;
    internal sealed record V2Approval(string? ToolId, string? TerminalId);
    volatile V2Approval[] v2Approvals = [];
    JsonNode? publishedV2Background;
    JsonNode? publishedV2KnownBackground;

    JsonObject CurrentV2State() => new()
    {
        ["sessionUpdate"] = "state_update",
        ["state"] = lastV2Foreground ?? UpdateMetadata.Text(Activity.Snapshot()["state"]) ?? "idle",
    };

    internal async Task PublishV2BackgroundAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            var activity = Activity.Snapshot();
            if (JsonNode.DeepEquals(publishedV2Background, activity["background"]) &&
                JsonNode.DeepEquals(publishedV2KnownBackground, activity["backgroundKnown"])) return;
            publishedV2Background = activity["background"]?.DeepClone();
            publishedV2KnownBackground = activity["backgroundKnown"]?.DeepClone();
            await SendV2StateUnderGateAsync(CurrentV2State(), remember: false);
        }
        finally { gate.Release(); }
    }

    internal async Task<V2Approval?> BeginV2ApprovalAsync(string? toolId, string? terminalId)
    {
        await gate.WaitAsync();
        try
        {
            // A foreground stream is authoritative while its route owns this session.
            if (Retired || HasAuthoritativeV2Foreground() ||
                UpdateMetadata.Text(CurrentV2State()["state"]) != "running") return null;
            var approval = new V2Approval(toolId, terminalId);
            var activity = Activity.Snapshot();
            if (IsBackgroundApproval(approval, activity)) return null;
            var alreadyBlocked = v2Approvals.Any(pending => !IsBackgroundApproval(pending, activity));
            v2Approvals = [.. v2Approvals, approval];
            if (!alreadyBlocked) await SendV2StateUnderGateAsync(CurrentV2State(), remember: false);
            return approval;
        }
        finally { gate.Release(); }
    }

    internal async Task EndV2ApprovalAsync(V2Approval approval)
    {
        await gate.WaitAsync();
        try
        {
            if (!v2Approvals.Any(pending => ReferenceEquals(pending, approval))) return;
            v2Approvals = v2Approvals.Where(pending => !ReferenceEquals(pending, approval)).ToArray();
            if (!Retired) await SendV2StateUnderGateAsync(CurrentV2State(), remember: false);
        }
        finally { gate.Release(); }
    }

    static bool IsBackgroundApproval(V2Approval approval, JsonObject activity) =>
        (activity["background"] ?? activity["backgroundKnown"]) is JsonArray work && work.Any(item =>
            approval.ToolId is not null && UpdateMetadata.Text(item?["toolCallId"]) == approval.ToolId ||
            approval.TerminalId is not null && UpdateMetadata.Text(item?["terminalId"]) == approval.TerminalId);

    void CompleteV2State(JsonObject update)
    {
        var activity = Activity.Snapshot();
        if (UpdateMetadata.Text(update["state"]) == "running" &&
            v2Approvals.Any(approval => !IsBackgroundApproval(approval, activity)))
            update["state"] = "requires_action";
        if (activity["background"] is JsonArray background) update["background"] = background.DeepClone();
        else if (activity["backgroundKnown"] is JsonArray known) SetKnownV2Background(update, known.DeepClone().AsArray());
    }

    void RememberV2Foreground(string? state)
    {
        lastV2Foreground = state;
        if (state is "idle" or "unknown") v2Approvals = [];
    }

    // Called under gate when a live prompt is committed. Ownership outlasts TurnGate
    // until the terminal result is published, even when writing its marker fails.
    void RememberConductorStart(JsonObject update, JsonObject? model)
    {
        if (model is null || UpdateMetadata.Text(JournalUpdateFormat.TurnState(model)?["state"]) is not { } state) return;
        RememberV2Foreground(state);
        if (state == "running" && UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaPromptId]) is { Length: > 0 } promptId)
            conductorForegroundPrompt = promptId;
    }

    internal async Task ObserveUpstreamForegroundAsync(JsonObject snapshot, JsonRpcConnection source)
    {
        var state = UpdateMetadata.Text(snapshot["state"]);
        if (state is not ("running" or "requires_action" or "idle" or "unknown")) return;
        await gate.WaitAsync();
        try
        {
            if (Retired || source.IsClosed) return;
            if (state == "idle" && (conductorForegroundPrompt is not null || Adopted is not null))
            {
                // A host can defer the prompt response behind an unresolved Steer.
                // A snapshot without a proven current execution must wait for that response.
                if (conductorForegroundPrompt is not { } prompt || publishedForegroundEnd == prompt ||
                    !HasSteeringInFlight || !ReferenceEquals(source, V2CurrentRoute?.Invoke()) ||
                    UpdateMetadata.Text(snapshot["promptId"]) != prompt ||
                    UpdateMetadata.Text(snapshot["stopReason"]) is null or "" or "none") return;
                publishedForegroundEnd = prompt;
            }
            upstreamForegroundSource = source;
            v2Approvals = [];
            var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state };
            if (state == "idle" && UpdateMetadata.Text(snapshot["stopReason"]) is { Length: > 0 } reason)
            {
                update["stopReason"] = reason;
                if (reason == "error" && snapshot["error"] is JsonObject error) update["error"] = error.DeepClone();
            }
            await SendV2StateUnderGateAsync(update);
        }
        finally { gate.Release(); }
    }

    internal async Task PublishV2HostStoppedAsync(JsonRpcConnection source)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired || conductorForegroundPrompt is not null || Adopted is not null) return;
            // Opening a replacement says nothing about foreground state until it reports one.
            if (upstreamForegroundSource != source && HasAuthoritativeV2Foreground()) return;
            if (upstreamForegroundSource == source) upstreamForegroundSource = null;
            await SendV2StateUnderGateAsync(new JsonObject
            {
                ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "cancelled",
            }, nonIdleOnly: true);
        }
        finally { gate.Release(); }
    }

    internal async Task PublishV2StateAsync(string state, string? error = null)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state };
            if (error is not null)
            {
                conductorForegroundPrompt = null;
                update["stopReason"] = "error";
                update["error"] = new JsonObject { ["code"] = JsonRpcException.InternalError, ["message"] = error };
            }
            await SendV2StateUnderGateAsync(update);
        }
        finally { gate.Release(); }
    }

    async Task SendV2StateUnderGateAsync(JsonObject update, bool nonIdleOnly = false, bool remember = true)
    {
        if (remember) RememberV2Foreground(UpdateMetadata.Text(update["state"]));
        BufferReplayTail(update, update, v2: true, nonIdleOnly: nonIdleOnly);
        foreach (var client in PublishingClients())
            if (client.IsV2 && (!nonIdleOnly || client.HasNonIdleV2State(SessionId)))
                await SendV2UpdateAsync(client, update);
    }

    TaskCompletionSource v2StateChanged = NewSignal();

    internal async Task WaitForV2IdleAsync(ClientConnection client, CancellationToken ct)
    {
        while (true)
        {
            await gate.WaitAsync(ct);
            Task changed;
            try
            {
                if (!client.HasNonIdleV2State(SessionId) || client.Rpc.IsClosed) return;
                changed = v2StateChanged.Task;
            }
            finally { gate.Release(); }
            await changed.WaitAsync(ct);
        }
    }

    internal async Task DetachV2Async(ClientConnection client, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        Task drain = Task.CompletedTask;
        try
        {
            if (NativeHistoryOnly) lock (clientsGate) drain = DetachNativeUnderGate(client);
            Detach(client, notify: false);
        }
        finally { gate.Release(); }
        await drain;
    }

    async Task<bool> SendV2UpdateAsync(ClientConnection client, JsonObject row, bool history = false, bool snapshot = false,
        string? target = null, JsonRpcConnection.NotificationBatch? batch = null, HashSet<string>? replayed = null)
    {
        target = SubagentRouting.SessionOf(row) ?? target ?? SessionId;
        if (target != SessionId && client.Subagents.RootOf(target) != SessionId) return true;
        if (!history && target == SessionId && UpdateMetadata.Text(row["sessionUpdate"]) != "state_update" &&
            JournalUpdateFormat.TurnState(row) is { } companion &&
            !await SendV2UpdateAsync(client, companion, batch: batch))
            return false;
        foreach (var terminal in V2ClientProjection.Terminals(row))
            if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(terminal, target), batch)) return false;
        var update = V2ClientProjection.Update(row, history);
        if (update is null) return true;
        if (target != SessionId && UpdateMetadata.Text(update["sessionUpdate"]) == "state_update" &&
            row["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray known)
            SetKnownV2Background(update, known.DeepClone().AsArray());
        return await SendProjectedV2Async(client, update, target, history, snapshot, batch, native: false, replayed);
    }

    // Per-observer output for a reconciled native stream. The caller chooses one
    // source per observer. This does not append, acknowledge or admit input.
    internal async Task<bool> SendNativeV2Async(ClientConnection client, NativeSessionUpdate observation,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (Retired || !client.IsV2 || !PublishingClients().Contains(client)) return false;
            var target = observation.SessionId;
            if (target == SessionId ? observation.OwnerSessionId is not null :
                observation.OwnerSessionId != SessionId || client.Subagents.RootOf(target) != SessionId)
                return false;
            var update = V2ClientProjection.Update(observation, observation.History);
            return update is null || await SendProjectedV2Async(client, update, target,
                observation.History, snapshot: false, batch: null, native: true);
        }
        finally { gate.Release(); }
    }

    async Task<bool> SendProjectedV2Async(ClientConnection client, JsonObject update, string target,
        bool history, bool snapshot, JsonRpcConnection.NotificationBatch? batch, bool native, HashSet<string>? replayed = null)
    {
        if (UpdateMetadata.Text(update["sessionUpdate"]) == "tool_call_content_chunk" &&
            update["content"] is JsonObject block && UpdateMetadata.Text(block["type"]) == "session" &&
            client.Subagents.RootOf(UpdateMetadata.Text(block["sessionId"]) ?? "") != SessionId)
            return true;
        if (update["content"] is JsonArray content && UpdateMetadata.Text(update["sessionUpdate"]) == "tool_call_update")
            for (var index = content.Count - 1; index >= 0; index--)
                if (UpdateMetadata.Text(content[index]?["type"]) == "session" &&
                    client.Subagents.RootOf(UpdateMetadata.Text(content[index]?["sessionId"]) ?? "") != SessionId)
                    content.RemoveAt(index);
        // A route first established in the live tail has no captured history.
        // Its marker must still precede the first live child notification.
        async Task<bool> FinishChildReplayAsync(string child) =>
            replayed is null || !replayed.Add(child) ||
            await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" }, target: child, batch: batch);

        // Reserve the exact parent and root before any child association reaches the wire.
        var needsIntroduction = false;
        if (native && UpdateMetadata.Text(update["sessionUpdate"]) == "subagent_update")
        {
            if (SubagentRouting.Announcement(update) is not { Length: > 0 } candidate) return false;
            needsIntroduction = client.Subagents.RootOf(candidate) is null;
            if (!client.Subagents.Announce(target, candidate, SessionId)) return false;
        }
        var announcedChild = false;
        if (SubagentRouting.Announcement(update) is { } childId && update["state"] is JsonObject childState)
        {
            FilterV2Background(client, childState);
            foreach (var header in BackgroundTerminalHeaders(childState))
            {
                if (needsIntroduction || client.Subagents.RootOf(childId) is null)
                {
                    needsIntroduction = false;
                    // Establish the route before sending the child's first terminal.
                    // Refresh the parent's state only after the child snapshot below.
                    var announcement = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = childId };
                    if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(announcement, target), batch)) return false;
                    announcedChild = client.Subagents.Announce(target, childId, SessionId);
                }
                if (client.Subagents.RootOf(childId) != SessionId || !await FinishChildReplayAsync(childId) ||
                    !await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(header, childId), batch)) return false;
            }
        }
        var isState = UpdateMetadata.Text(update["sessionUpdate"]) == "state_update";
        if (isState)
        {
            if (!native && target == SessionId) CompleteV2State(update);
            FilterV2Background(client, update);
            // A native state can patch metadata or repeat the current state at
            // the replay boundary even when the foreground and work list match.
            if (!client.RememberV2State(target, update) && !native && update["stopReason"] is null && !snapshot) return true;
            foreach (var header in BackgroundTerminalHeaders(update))
                if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(header, target), batch)) return false;
        }
        var sent = true;
        var parts = native ? [update] : SessionMessageProjection.Project(update, target, client.TakesSubagents && target == SessionId);
        foreach (var part in parts)
            if (!await SendPreparedAsync(client, AcpMethods.Client.SessionUpdate, Notification(part, target), batch)) { sent = false; break; }
        if (sent && SubagentRouting.Announcement(update) is { } child)
        {
            var added = announcedChild || client.Subagents.RootOf(child) is null && client.Subagents.Announce(target, child, SessionId);
            if (client.Subagents.RootOf(child) == SessionId && !await FinishChildReplayAsync(child)) return false;
            if (added && !history && !snapshot && !native)
                await SendV2UpdateAsync(client, CurrentV2State(), batch: batch);
        }
        if (isState && target == SessionId)
        {
            v2StateChanged.TrySetResult();
            v2StateChanged = NewSignal();
        }
        return sent;
    }

    static JsonNode WithoutHistoricalState(JsonNode update)
    {
        if (SubagentRouting.Announcement(update) is null || update is not JsonObject obj || !obj.ContainsKey("state")) return update;
        var copy = (JsonObject)obj.DeepClone();
        copy.Remove("state");
        return copy;
    }

    /// <summary>Sends the current states after a client has attached and received its open answer.</summary>
    public async Task SendCurrentSubagentStatesAsync(ClientConnection client, JsonRpcConnection source)
    {
        if (!client.TakesSubagents) return;
        await gate.WaitAsync();
        try
        {
            if (Retired || source.IsClosed || client.Rpc.IsClosed || !Clients().Contains(client)) return;
            foreach (var (update, observedFrom) in subagentStates.Values)
                if (ReferenceEquals(observedFrom, source) && !await SendUpdateAsync(client, update)) break;
        }
        finally { gate.Release(); }
    }

    /// <summary>Withdraw only snapshots last observed on this lost connection.</summary>
    public async Task SubagentHostLostAsync(JsonRpcConnection source)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            foreach (var (child, snapshot) in subagentStates.Where(p => ReferenceEquals(p.Value.Source, source)).ToArray())
            {
                subagentStates.Remove(child);
                var update = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child,
                    ["state"] = new JsonObject { ["state"] = "unknown" } };
                if (SubagentRouting.SessionOf(snapshot.Update) is { } parent && parent != SessionId)
                    SubagentRouting.SetSession(update, parent);
                BufferReplayTail(update, null);
                foreach (var client in PublishingClients()) await SendUpdateAsync(client, update);
            }
        }
        finally { gate.Release(); }
    }

    JsonObject Notification(JsonNode update, string? target = null)
    {
        target ??= SubagentRouting.SessionOf(update) ?? SessionId;
        if (update["_meta"] is JsonObject meta)
        {
            var hasPrivate = meta.Remove(Gorynych.Acp.Hosting.GorynychProtocol.MetaHostSeq);
            hasPrivate |= meta.Remove(SubagentRouting.MetaSession);
            if (hasPrivate && meta.Count == 0) ((JsonObject)update).Remove("_meta");
        }
        return new() { ["sessionId"] = target, ["update"] = update };
    }
}

internal sealed record ClaudeObservationFence(JsonRpcConnection Route, string Host, string Prompt, long Epoch, long ActivityFence, string BackgroundStream, long BackgroundRevision);
