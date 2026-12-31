using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service.Hosts;

/// <summary>Options of an <see cref="AdapterHost"/>.</summary>
public sealed class AdapterHostOptions
{
    internal NativeHostShadow? Shadow { get; init; }
    internal NativeIngress? Ingress { get; init; }
    /// <summary>The adapter it runs, as the conductor names it.</summary>
    public required string Adapter { get; init; }

    /// <summary>The token from the service's data folder that proves the host to its conductor.</summary>
    public required string Token { get; init; }

    /// <summary>This host's ID, new in every run: the first half of its <c>gorynych/hostSeq</c>s.</summary>
    public string HostId { get; init; } = $"h{GorynychProtocol.NewRunTag()}{Environment.ProcessId:x}";

    /// <summary>Which host of its adapter it is (<see cref="IHostLauncher"/>), as the conductor started it.</summary>
    public string Slot { get; init; } = "";

    /// <summary>What it runs: its build and its adapter's options; the conductor compares it with the generation it would start.</summary>
    public HostGeneration? Generation { get; init; }

    /// <summary>How long a host with nothing running waits for a conductor before it exits.</summary>
    public TimeSpan OrphanIdle { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Minimum quiet before an idle orphan exits.</summary>
    public TimeSpan OrphanQuietPeriod { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a host with a turn running, or a question waiting, waits for a conductor; then it cancels and exits.</summary>
    public TimeSpan OrphanBusy { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long the turns an orphan cancels get to end.</summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The pauses between the attempts to reach a conductor; the last one repeats.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    /// <summary>How many session updates it keeps for a conductor that comes back.</summary>
    public int BufferLimit { get; init; } = 16384;

    /// <summary>How many bytes of them, at most: a tool's output may be large.</summary>
    public long BufferBytes { get; init; } = 32 << 20;

    /// <summary>How many of the agent's questions may wait for a conductor at once; one more is refused to the agent.</summary>
    public int QuestionLimit { get; init; } = 1000;

    /// <summary>How long a conductor's <c>initialize</c> waits for the agent's answer to an earlier one.</summary>
    public TimeSpan InitializeWait { get; init; } = TimeSpan.FromSeconds(60);

    internal ReportStore? ReportStore { get; init; }
    internal Action<ReportCapture>? CaptureOpened { get; init; }
    internal Func<string, SessionRecord?>? NativeReportSession { get; init; }
    internal Action? BeforeProducerEvidence { get; init; }
    internal Action? OrderedWriteWaitingForTests { get; init; }
    internal Func<Task>? OrphanBeforeDecisionForTests { get; init; }
    internal Action? TerminalDeferredForTests { get; init; }
    internal bool PeerTerminal { get; init; }
    // Isolated protocol tests only. Production remains disabled until conductor integration.
    internal bool FilterCodexIdleForTests { get; init; }
    internal Action? IdleFrameProcessedForTests { get; init; }
    internal Func<string, Task>? BeforeIdleResponseAdmissionForTests { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>
/// An adapter host (docs/service-protocol.md, "Adapter hosts"): it runs one adapter and its agents
/// in a process of its own, so that the conductor can restart without breaking a turn. It is the
/// agent's end of ACP toward the conductor, and passes the lines through, in order; and since the
/// agent lives on while conductors come and go, it dials each next conductor itself, and keeps for it:
/// <list type="bullet">
/// <item>the agent's <c>initialize</c> answer, which a conductor that comes back gets again, the agent
/// being initialized once;</item>
/// <item>the sessions open in the agent, and the prompts running there with their <c>gorynych/promptId</c>,
/// whose end it reports (<c>_gorynych/turn_ended</c>) before their answer, so that a conductor that never
/// got the answer learns it;</item>
/// <item>the latest session updates, each with its place in the host's stream (<c>gorynych/hostSeq</c>),
/// which it sends again after the cursors a conductor gives it, so its journal misses none and
/// doubles none;</item>
/// <item>the agent's questions not yet answered, which it asks the next conductor again.</item>
/// </list>
/// With no conductor for a while it exits: at once when idle after <see cref="AdapterHostOptions.OrphanIdle"/>,
/// else after <see cref="AdapterHostOptions.OrphanBusy"/>, cancelling what still runs.
/// </summary>
public sealed partial class AdapterHost
{
    static readonly JsonSerializerOptions Wire = AcpJson.TextOptions;

    readonly AgentInstance agent;
    readonly Func<CancellationToken, Task<(Stream Input, Stream Output)>> connect;
    readonly AdapterHostOptions options;
    readonly Lock state = new();
    readonly SubagentRouting subagents = new();
    readonly Dictionary<string, IdleEligibility> idleEligibility = new(StringComparer.Ordinal); // under state
    readonly Dictionary<string, (Connection Owner, string Prompt, long Admission)> claudeObservations = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> idleAdmissions = new(StringComparer.Ordinal); // under state; one per live session
    long nextIdleAdmission;
    string? noteReceiptFailure;
    readonly SemaphoreSlim sendGate = new(1, 1); // what goes to the conductor in the agent's order, and the switch to the next one
    readonly SemaphoreSlim agentGate = new(1, 1); // writes to the agent
    internal SemaphoreSlim AgentGateForTests => agentGate;
    internal Action? AirStopStartedForTests { get; set; }
    readonly CancellationTokenSource stopping = new();
    readonly TaskCompletionSource<int> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // under sendGate
    Connection? current;

    // under state
    readonly Dictionary<long, Forwarded> forwarded = [];
    readonly Dictionary<long, TaskCompletionSource<JsonObject>> hostRequests = [];
    readonly HashSet<string> stoppingAirTurns = new(StringComparer.Ordinal);
    readonly Dictionary<string, TaskCompletionSource> airTurnEnds = new(StringComparer.Ordinal);
    readonly Dictionary<string, Asked> asked = new(StringComparer.Ordinal);
    readonly HashSet<string> live = new(StringComparer.Ordinal);
    // Only the conductor's own successful follow request can supply the
    // workspace of a busy opening. Never take it from adapter metadata.
    readonly Dictionary<string, string> nativeWorkspaces = new(StringComparer.Ordinal);
    readonly Dictionary<string, SessionConfiguration> configurations = new(StringComparer.Ordinal);
    readonly Dictionary<string, JsonObject> activities = new(StringComparer.Ordinal);
    readonly UpstreamAirTasks? airTasks;
    sealed class NativeReport(string child, string parent, string key)
    {
        public readonly string Child = child, Parent = parent, Key = key;
        public readonly StringBuilder Text = new();
        public string? CancelOrigin;
    }
    readonly Dictionary<string, NativeReport> nativeReports = new(StringComparer.Ordinal);
    readonly Queue<Kept> buffer = new();
    long bufferedBytes;
    // Private to this host lifetime. Never store journal rows here.
    readonly Dictionary<string, (long Through, string Digest)> unloaded = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> dropped = new(StringComparer.Ordinal); // per session, the newest update the buffer let go
    long seq;
    long nextToAgent;
    long nextConnection;
    JsonObject? initialize;
    bool initializing;
    long aloneSince = Stopwatch.GetTimestamp();
    long lastOrphanActivity = Stopwatch.GetTimestamp();
    bool reconnecting;
    bool orphanExitCommitted;

    public AdapterHost(AgentInstance agent, Func<CancellationToken, Task<(Stream Input, Stream Output)>> connect, AdapterHostOptions options)
    {
        this.agent = agent;
        this.connect = connect;
        this.options = options;
        if (UpstreamAirTasks.Supports(options.Adapter)) airTasks = new(options.Adapter);
    }

    public string HostId => options.HostId;

    /// <summary>
    /// Runs until the agent exits or a conductor stops the host (0), or no conductor comes for too
    /// long (2).
    /// </summary>
    // Fixture-only graceful stop for a detached host; never exposed on ACP.
    internal void StopForTests() => ended.TrySetResult(0);

    public async Task<int> RunAsync()
    {
        var reading = Task.Run(AgentLoopAsync);
        StartReconnecting();
        var code = await ended.Task;
        stopping.Cancel();
        Connection? last;
        await sendGate.WaitAsync();
        last = current;
        current = null;
        if (options.Shadow is { } shadow) shadow.Current = null;
        sendGate.Release();
        if (last is not null) Drop(last);
        // Stop new dispatches, then release all unsealed producers under the same state lock
        // used by admission, live capture and terminal sealing. Their spools stay recoverable.
        await agentGate.WaitAsync();
        try
        {
            lock (state)
                foreach (var request in forwarded.Values)
                    if (request.Capture is { } capture)
                    {
                        try { capture.Dispose(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"capture cleanup failed: {e.Message}"); }
                        request.Capture = null;
                    }
        }
        finally { agentGate.Release(); }
        try { await agent.DisposeAsync(); }
        catch (Exception e) { Log($"the agent did not stop cleanly: {e.Message}"); }
        _ = reading;
        return code;
    }

    // ---------------------------------------------------------------- the agent's side

    async Task AgentLoopAsync()
    {
        try
        {
            using var reader = new StreamReader(agent.Input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: true);
            while (await reader.ReadLineAsync(stopping.Token) is { } line)
            {
                if (line.Length == 0) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is null) continue;
                lock (state) lastOrphanActivity = Stopwatch.GetTimestamp();
                var method = Text(message["method"]);
                var id = message["id"];
                if (method is null) await AgentAnsweredAsync(id, message);
                else if (id is null) await AgentNotifiedAsync(method, message);
                else await AgentAsksAsync(id, method, message);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        catch (Exception e)
        {
            Log($"the host failed: {e.GetType().Name}: {e.Message}");
        }
        Log("the agent's connection ended; the host exits");
        ended.TrySetResult(0);
    }

    // Terminal records must follow the outcomes of steers already in flight, even if the
    // conductor is absent. Waiting in the conductor alone cannot fix the order of host replay.
    sealed record DeferredTerminal(JsonObject Message, long? Response, long[] Steering, int Bytes);
    readonly List<DeferredTerminal> deferredTerminals = []; // under state
    long deferredTerminalBytes;

    bool DeferTerminal(JsonObject message, long? response, string sessionId)
    {
        lock (state)
        {
            var dependencies = forwarded.Where(p => p.Value.JournalsSteer
                && p.Value.SessionId == sessionId).Select(p => p.Key).ToArray();
            if (dependencies.Length == 0) return false;
            var bytes = Encoding.UTF8.GetByteCount(message.ToJsonString());
            if (deferredTerminals.Count >= options.BufferLimit || deferredTerminalBytes + bytes > options.BufferBytes)
                throw new IOException("The host's pending terminal buffer overflowed while awaiting steering outcomes.");
            deferredTerminals.Add(new(message, response, dependencies, bytes));
            deferredTerminalBytes += bytes;
            options.TerminalDeferredForTests?.Invoke();
            return true;
        }
    }

    async Task FlushTerminalsAsync()
    {
        List<DeferredTerminal> ready;
        lock (state)
        {
            ready = deferredTerminals.Where(t => t.Steering.All(id => !forwarded.ContainsKey(id))).ToList();
            foreach (var terminal in ready)
            {
                deferredTerminals.Remove(terminal);
                deferredTerminalBytes -= terminal.Bytes;
            }
        }
        foreach (var terminal in ready)
            if (terminal.Response is { } id)
                await AgentAnsweredAsync(JsonValue.Create(id), terminal.Message, released: true);
            else
                await AgentNotifiedAsync(Text(terminal.Message["method"])!, terminal.Message, released: true);
    }

    async Task AgentAnsweredAsync(JsonNode? id, JsonObject message, bool released = false)
    {
        if (!TryId(id, out var key)) return;
        TaskCompletionSource<JsonObject>? own;
        lock (state) hostRequests.Remove(key, out own);
        if (own is not null) { own.TrySetResult(message); return; }
        if (!released)
            lock (state)
                if (forwarded.TryGetValue(key, out var arriving) && arriving.ExpectsTerminal)
                    arriving.TerminalReceived = true;
        Forwarded? request;
        await sendGate.WaitAsync();
        try
        {
            // How a turn ended goes first, numbered and kept as a session's update is: the conductor
            // marks the end by it, and one that went before it took it, killed or restarting, finds it
            // again after its cursor, though the answer itself was lost on the way. The prompt leaves
            // the running ones as its end enters the buffer, so a report (host_state) has one or the other.
            string? ended = null;
            lock (state)
            {
                if (stopping.IsCancellationRequested) return;
                if (!released && forwarded.TryGetValue(key, out var pending)
                    && pending.ExpectsTerminal && pending.SessionId is { } pendingSession
                    && DeferTerminal(message, key, pendingSession)) return;
                if (!forwarded.TryGetValue(key, out request)) return;
                forwarded.Remove(key);
                Track(request, message);
                if (request.ExpectsTerminal && request.SessionId is { } sessionId)
                {
                    var report = new JsonObject { ["sessionId"] = sessionId, ["turn"] = key };
                    if (request.PromptId is { } promptId) report["promptId"] = promptId;
                    if (request.ReportId is { } reportId)
                    {
                        SealReport(request, message);
                        report["_meta"] = new JsonObject { [GorynychProtocol.MetaReportId] = reportId,
                            [GorynychProtocol.MetaReportCapture] = new JsonObject { ["failure"] = request.CaptureFailure } };
                    }
                    (message["result"]?["_meta"] as JsonObject)?.Remove(GorynychProtocol.MetaPeerTerminal);
                    if (request.Delivery is { } delivery)
                    {
                        if (report["_meta"] is not JsonObject deliveryMeta) report["_meta"] = deliveryMeta = new JsonObject();
                        deliveryMeta[GorynychProtocol.MetaReportDelivery] = delivery.DeepClone();
                    }
                    if (message["result"] is { } r) report["result"] = r.DeepClone();
                    if (message["error"] is { } e) report["error"] = e.DeepClone();
                    ended = Number(Notification(GorynychProtocol.MethodTurnEnded, report));
                }
                // An accepted steer is kept before its answer, like a turn's end: a conductor that
                // journals it and then goes without recording the reply finds it after its cursor.
                else if (request.JournalsSteer && request.SessionId is { } steered
                    && message["result"] is JsonObject accepted && (string?)accepted["outcome"] is AcpSteering.Injected or AcpSteering.StartedNewTurn)
                {
                    var report = new JsonObject
                    {
                        ["sessionId"] = steered,
                        ["messageId"] = request.MessageId,
                        ["outcome"] = (string?)accepted["outcome"],
                        ["prompt"] = request.Prompt?.DeepClone(),
                    };
                    if (request.PromptId is { } promptId) report["promptId"] = promptId;
                    if (request.SteerOrigin is { } origin) report["origin"] = origin;
                    if (request.SteerMailboxMeta is { } mailboxMeta) report["mailboxMeta"] = mailboxMeta.DeepClone();
                    ended = Number(Notification(GorynychProtocol.MethodSteerAccepted, report));
                }
            }
            if (ended is not null && current is { IsLost: false } connection) await TryWriteLineAsync(connection, ended);
        }
        finally
        {
            sendGate.Release();
        }
        if (request.ClaudeObservationAdmission is { } queryAdmission)
        {
            await sendGate.WaitAsync();
            try
            {
                bool valid;
                lock (state) valid = current == request.Connection && !request.Connection.IsLost && ClaudeObservationSupported(request.Connection) &&
                    request.ClaudeObservationEpoch == request.Connection.ClaudeObservationEpoch &&
                    request.SessionId is { } querySession && request.PromptId is { } queryPrompt &&
                    live.Contains(querySession) && subagents.RootOf(querySession) is null &&
                    claudeObservations.TryGetValue(querySession, out var candidate) && candidate.Owner == request.Connection &&
                    candidate.Prompt == queryPrompt && candidate.Admission == queryAdmission && idleAdmissions.GetValueOrDefault(querySession) == queryAdmission;
                var meta = message["result"]?["_meta"] as JsonObject;
                if (!valid || meta is null || meta.Count != 6 || Text(meta["state"]) != "observed" ||
                    Text(meta["sessionId"]) != request.SessionId || Text(meta["promptId"]) != request.PromptId ||
                    !Guid.TryParseExact(Text(meta["nativeUuid"]), "D", out _) || !Guid.TryParseExact(Text(meta["stream"]), "N", out _) ||
                    meta["revision"] is not JsonValue revision || !revision.TryGetValue<long>(out var number) || number < 0)
                {
                    message["result"] = new JsonObject { ["_meta"] = new JsonObject { ["state"] = "unknown" } };
                }
                message.Remove("error"); message["id"] = request.ConductorId.DeepClone();
                if (!request.Connection.IsLost) await TryWriteAsync(request.Connection, message);
            }
            finally { sendGate.Release(); }
            return;
        }
        if (request.Method == AcpMethods.Agent.Initialize)
        {
            if (message["result"] is JsonObject result) message["result"] = WithHostMeta(result, request.Connection, reattached: false);
            initialized.TrySetResult();
        }
        if (request.ReportId is { } completedId && request.Method == AcpMethods.Agent.SessionPrompt)
        {
            var target = message["result"] as JsonObject ?? message["error"] as JsonObject;
            if (target is not null)
            {
                var meta = target["_meta"] as JsonObject ?? new JsonObject();
                meta[GorynychProtocol.MetaReportId] = completedId;
                meta[GorynychProtocol.MetaReportCapture] = new JsonObject { ["failure"] = request.CaptureFailure };
                target["_meta"] = meta;
            }
        }
        if (request.NoteStatusReport is { } statusReport && request.SessionId is { } statusSession &&
            message["result"]?["_meta"]?[GorynychProtocol.MetaReportNote] is JsonObject statusFacts &&
            Text(statusFacts["state"]) != "unknown")
        {
            try
            {
                if (Text(statusFacts["noInputProof"]) is { } proof)
                {
                    if (request.Method != GorynychProtocol.MethodReportNote || request.NoteAttempt is not { } attempt ||
                        request.NoteDigest is not { } digest || Text(statusFacts["reportId"]) != statusReport ||
                        Text(statusFacts["attemptId"]) != attempt || Text(statusFacts["digest"]) != digest)
                        throw new InvalidOperationException("No-input proof does not match the forwarded attempt");
                    var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
                    var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                    store.RecordNoteNoInput(statusReport, statusSession, options.HostId, generation, attempt, digest, proof);
                }
                else if (statusFacts.ContainsKey("ledgerNotRetained"))
                {
                    if ((bool?)statusFacts["ledgerNotRetained"] != true)
                        throw new InvalidOperationException("Ledger absence was not confirmed");
                    if (request.Method != GorynychProtocol.MethodReportNoteAck || request.NoteAckRevision is not { } absentRevision ||
                        Text(statusFacts["reportId"]) != statusReport || Text(statusFacts["attemptId"]) != request.NoteAttempt ||
                        Text(statusFacts["nativeMessageId"]) != request.NoteAckUuid || (long?)statusFacts["revision"] != absentRevision)
                        throw new InvalidOperationException("Ledger absence does not match the forwarded ACK request");
                    var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
                    var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                    if (!store.RecordNoteLedgerNotRetained(statusReport, statusSession, options.HostId, generation, request.NoteAttempt!, request.NoteAckUuid!, absentRevision))
                        throw new InvalidOperationException("Receipt changed before ledger absence publication");
                }
                else
                {
                    StoreNoteFacts(statusReport, statusSession, statusFacts);
                    if (request.NoteAckRevision is { } revision && (bool?)statusFacts["acknowledged"] == true)
                    {
                        if (Text(statusFacts["attemptId"]) != request.NoteAttempt || Text(statusFacts["nativeMessageId"]) != request.NoteAckUuid ||
                            (long?)statusFacts["revision"] != revision)
                            throw new InvalidOperationException("Adapter ACK does not match the requested receipt");
                        var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
                        var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                        if (!store.RecordNoteAcknowledged(statusReport, statusSession, options.HostId, generation, request.NoteAttempt!, revision))
                            throw new InvalidOperationException("Receipt changed before ACK publication");
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                lock (state) noteReceiptFailure = "Report note evidence could not be persisted: " + e.GetType().Name;
                Log($"Report note evidence could not be persisted: report {statusReport}, operation {request.Method}: {ServiceLog.ExceptionText(e)}");
                message.Remove("result");
                message["error"] = new JsonObject { ["code"] = JsonRpcException.InternalError, ["message"] = noteReceiptFailure };
            }
            if (message["error"] is null && (request.Method == GorynychProtocol.MethodReportNote ||
                request.NoteAckRevision is not null && ((bool?)statusFacts["acknowledged"] == true || (bool?)statusFacts["ledgerNotRetained"] == true)))
            {
                try { await EmitAsync(Notification(GorynychProtocol.MethodHostState, new JsonObject { ["_meta"] = new JsonObject
                    { [GorynychProtocol.CapHostReportNote] = new JsonObject { ["reportId"] = statusReport, ["sessionId"] = statusSession } } })); }
                catch (Exception notifyError) when (notifyError is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
        // Native errors cannot impersonate a host admission receipt.
        if (message["error"]?["data"] is JsonObject nativeErrorData)
            nativeErrorData.Remove(GorynychProtocol.MetaReportRefused);
        message["id"] = request.ConductorId.DeepClone();
        var answered = !request.Connection.IsLost && await TryWriteAsync(request.Connection, message);
        if (answered && IdleSupported(request.Connection) &&
            request.ExpectsTerminal && request.SessionId is { } eligibleSession &&
            request.PromptId is { Length: > 0 and <= 256 } eligiblePrompt &&
            Text(message["result"]?["stopReason"]) == "end_turn" &&
            Text(message["result"]?["_meta"]?[GorynychProtocol.MetaHistoryMark]) is { Length: > 0 and <= 256 } nativeTurn)
        {
            if (options.BeforeIdleResponseAdmissionForTests is { } beforeAdmission) await beforeAdmission(eligiblePrompt);
            await sendGate.WaitAsync();
            try
            {
                lock (state)
                    if (current == request.Connection && !current.IsLost && live.Contains(eligibleSession) && subagents.RootOf(eligibleSession) is null &&
                        request.IdleAdmission is { } admission && idleAdmissions.GetValueOrDefault(eligibleSession) == admission)
                        idleEligibility[eligibleSession] = new IdleEligibility(request.Connection, eligiblePrompt, nativeTurn);
            }
            finally { sendGate.Release(); }
        }
        if (answered && ClaudeObservationSupported(request.Connection) && request.ExpectsTerminal &&
            request.TurnKind != "report" && request.SessionId is { } observedSession && request.PromptId is { Length: > 0 and <= 256 } observedPrompt &&
            Text(message["result"]?["stopReason"]) == "end_turn")
        {
            await sendGate.WaitAsync();
            try
            {
                lock (state)
                {
                    if (current == request.Connection && !current.IsLost && live.Contains(observedSession) &&
                        subagents.RootOf(observedSession) is null && request.ClaudeObservationEpoch == request.Connection.ClaudeObservationEpoch &&
                        request.IdleAdmission is { } admission && idleAdmissions.GetValueOrDefault(observedSession) == admission)
                        claudeObservations[observedSession] = (request.Connection, observedPrompt, admission);
                }
            }
            finally { sendGate.Release(); }
        }
        if (request.JournalsSteer) await FlushTerminalsAsync();
    }

    /// <summary>Follows the sessions open in the agent and its prompts. Under <see cref="state"/>.</summary>
    void Track(Forwarded request, JsonObject response)
    {
        var result = response["result"] as JsonObject;
        if (request.ViewerClose && NativeHostRead.CloseRefused(result)) return;
        if (airTasks is not null && request.SessionId is { } importing && IsHistoryOperation(request.Method))
            airTasks.EndImport(importing);
        switch (request.Method)
        {
            case AcpMethods.Agent.Initialize when result is not null:
                initialize = (JsonObject)result.DeepClone();
                initializing = false;
                break;
            case AcpMethods.Agent.Initialize:
                initializing = false;
                break;
            case AcpMethods.Agent.SessionNew when Text(result?["sessionId"]) is { } created:
                unloaded.Remove(created);
                var added = live.Add(created);
                if (request.Pilot is not null && (!added || !NotePilotResult(request, created, result!)))
                {
                    // Without a bounded, unique host opening the conductor
                    // cannot confirm this creation to its client.
                    (result?["_meta"] as JsonObject)?.Remove(NativeHostRead.Key);
                    break;
                }
                nativeWorkspaces.Remove(created);
                Configuration(created).Capture(result);
                break;
            case AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume when result is not null && request.SessionId is { } opened:
                if (!UpstreamV2Projection.IsNegotiated(initialize?["_meta"]) && airTasks?.Snapshot(opened) is { } airSnapshot)
                {
                    if (result["_meta"] is not JsonObject meta) result["_meta"] = meta = new JsonObject();
                    meta["gorynych/airOpenSnapshot"] = new JsonObject
                    {
                        ["sequence"] = $"{options.HostId}/{++seq}",
                        ["tasks"] = airSnapshot,
                    };
                }
                unloaded.Remove(opened);
                live.Add(opened);
                request.Connection.PilotCreations.Remove(opened);
                if (request.FollowWorkspace is { } cwd) nativeWorkspaces[opened] = cwd;
                else nativeWorkspaces.Remove(opened);
                Configuration(opened).Capture(result);
                break;
            case AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume when result is null && request.SessionId is { } failed && !live.Contains(failed):
                airTasks?.Forget(failed);
                activities.Remove(failed);
                configurations.Remove(failed);
                break;
            case AcpMethods.Agent.SessionSetConfigOption when result is not null && request.SessionId is { } configured:
                Configuration(configured).Capture(result);
                break;
            case AcpMethods.Agent.SessionSetMode when result is not null && request.SessionId is { } modeSession:
                Configuration(modeSession).SetCurrent("modes", "currentModeId", JsonValue.Create(request.ModeId));
                break;
            case "session/set_model" when result is not null && request.SessionId is { } modelSession:
                Configuration(modelSession).SetCurrent("models", "currentModelId", JsonValue.Create(request.ModelId));
                break;
            case AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete when request.SessionId is { } closed:
                unloaded.Remove(closed);
                request.Connection.PilotCreations.Remove(closed);
                nativeWorkspaces.Remove(closed);
                if (live.Remove(closed) && request.Unload is { } saved && response.ContainsKey("result") &&
                    response["error"] is null) unloaded[closed] = saved;
                subagents.Forget(closed);
                configurations.Remove(closed);
                airTasks?.Forget(closed);
                activities.Remove(closed);
                break;
        }
    }

    // Under state. Only sessions open in this host have retained configuration.
    SessionConfiguration Configuration(string sessionId)
    {
        if (!configurations.TryGetValue(sessionId, out var configuration))
            configurations[sessionId] = configuration = new();
        return configuration;
    }

    JsonObject SessionConfigurations() => new(live.Where(configurations.ContainsKey)
        .Select(id => new KeyValuePair<string, JsonNode?>(id, configurations[id].Snapshot())));

    void StoreNoteFacts(string id, string session, JsonObject facts)
    {
        var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
        var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
        var bounded = (JsonObject)facts.DeepClone();
        foreach (var field in new[] { "nativeError", "nativeSubtype", "nativeStopReason", "nativeTerminalReason", "dropReason", "uncertainty" })
            if (bounded[field] is JsonValue value && value.TryGetValue<string>(out var text)) bounded[field] = BoundReceiptField(text);
        store.RecordNoteReceipt(id, session, options.HostId, generation, bounded);
    }

    async Task AgentNotifiedAsync(string method, JsonObject message, bool released = false)
    {
        if (method is GorynychProtocol.MethodCodexProvisionalIdle or GorynychProtocol.MethodHostCodexProvisionalIdle)
        {
            if (method == GorynychProtocol.MethodCodexProvisionalIdle) await FilterIdleFrameAsync(message);
            options.IdleFrameProcessedForTests?.Invoke();
            return;
        }
        // Host-state is generated only by this host; the adapter cannot forge its retained inventory.
        if (method == GorynychProtocol.MethodHostState) return;
        if (method == GorynychProtocol.MethodHostReportNoteReceipt)
        {
            string? failedSession = null, failedReport = null;
            try
            {
                var session = failedSession = Text(message["params"]?["sessionId"]) ?? throw new ArgumentException("Missing receipt session");
                var facts = message["params"]?["_meta"]?[GorynychProtocol.MetaReportNote] as JsonObject ?? throw new ArgumentException("Missing receipt facts");
                var id = failedReport = Text(facts["reportId"]) ?? throw new ArgumentException("Missing receipt report");
                StoreNoteFacts(id, session, facts);
                // A hint is emitted only after durable publication; recovery also scans
                // the manifest, so this notification need not survive host replay eviction.
                try { await EmitAsync(Notification(GorynychProtocol.MethodHostState, new JsonObject { ["_meta"] = new JsonObject
                    { [GorynychProtocol.CapHostReportNote] = new JsonObject { ["reportId"] = id, ["sessionId"] = session } } })); }
                catch (Exception notifyError) when (notifyError is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                lock (state) noteReceiptFailure = "Report note evidence could not be persisted: " + e.GetType().Name;
                Log($"Report note evidence could not be persisted: report {ServiceLog.Field(failedReport)}, operation receipt notification: {ServiceLog.ExceptionText(e)}");
                try { await EmitAsync(Notification(GorynychProtocol.MethodHostState, new JsonObject { ["_meta"] = new JsonObject
                    { [GorynychProtocol.CapHostReportNote] = new JsonObject { ["failure"] = noteReceiptFailure,
                        ["reportId"] = failedReport, ["sessionId"] = failedSession } } })); }
                catch (Exception notifyError) when (notifyError is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
            return; // private adapter-to-host evidence is not ordinary replay or a public update
        }
        if (!released && method == AcpMethods.Client.SessionUpdate
            && Text(message["params"]?["sessionId"]) is { } sessionId
            && Text(message["params"]?["update"]?["_meta"]?[GorynychProtocol.MetaAgentTurn]) == "ended"
            && DeferTerminal(message, null, sessionId)) return;
        if (method == AcpMethods.Protocol.CancelRequest)
        {
            // The agent withdraws a question: withdrawn from the conductor that has it.
            var agentId = message["params"]?["requestId"];
            Asked? question = null;
            lock (state)
                if (agentId is not null && asked.Remove(agentId.ToJsonString(), out var found)) question = found;
            if (question is { Connection: { IsLost: false } on, ConductorId: { } conductorId })
                await TryWriteAsync(on, Notification(AcpMethods.Protocol.CancelRequest, new JsonObject { ["requestId"] = conductorId }));
            return;
        }
        await EmitAsync(message);
    }

    bool ClaudeObservationSupported(Connection connection) => options.Adapter == "claude" && connection.AcceptsClaudeObservation &&
        initialize?["_meta"]?[GorynychProtocol.CapClaudePromptObservation] is JsonValue value && value.TryGetValue<bool>(out var supported) && supported;

    bool IdleSupported(Connection connection) => options.Adapter == "codex" && (options.FilterCodexIdleForTests ||
        (connection.AcceptsIdle && initialize?["_meta"]?[GorynychProtocol.CapCodexIdleAdapter] is JsonValue v && v.TryGetValue<bool>(out var supported) && supported));

    // Never enters Number/buffer/replay. Only the producing live adapter and the same
    // admitted conductor connection can use a successful response's exact identity.
    async Task FilterIdleFrameAsync(JsonObject message)
    {
        if (options.Adapter != "codex" || message["params"] is not JsonObject parameters ||
            parameters.Count != 1 || parameters["_meta"] is not JsonObject meta || meta.Count != 6 ||
            Text(meta["sessionId"]) is not { Length: > 0 and <= 256 } session ||
            Text(meta["promptId"]) is not { Length: > 0 and <= 256 } prompt ||
            Text(meta["nativeTurnId"]) is not { Length: > 0 and <= 256 } native ||
            Text(meta["state"]) is not ("confirmed" or "revoked") ||
            meta["turnEpoch"] is not JsonValue e || !e.TryGetValue<long>(out var epoch) || epoch < 1 ||
            meta["ingressRevision"] is not JsonValue r || !r.TryGetValue<long>(out var revision) || revision < 0) return;
        await sendGate.WaitAsync();
        try
        {
            Connection? destination;
            lock (state)
            {
                if (!live.Contains(session) || subagents.RootOf(session) is not null || current is null || current.IsLost || !IdleSupported(current) ||
                    !idleEligibility.TryGetValue(session, out var entry) || entry.Owner != current ||
                    entry.Prompt != prompt || entry.NativeTurn != native) return;
                var frameState = Text(meta["state"]);
                if (frameState == "confirmed")
                {
                    if (entry.Seen || entry.Revoked) return;
                    entry.Seen = true; entry.Epoch = epoch; entry.Revision = revision;
                }
                else
                {
                    if (!entry.Seen || entry.Revoked || entry.Epoch != epoch || entry.Revision != revision) return;
                    entry.Revoked = true;
                }
                destination = current;
            }
            await TryWriteAsync(destination, Notification(GorynychProtocol.MethodHostCodexProvisionalIdle,
                new JsonObject { ["_meta"] = meta.DeepClone() }));
        }
        finally { sendGate.Release(); }
    }

    async Task AgentAsksAsync(JsonNode id, string method, JsonObject message)
    {
        var question = new Asked { AgentId = id.DeepClone(), Message = message };
        var key = id.ToJsonString();
        bool full;
        lock (state)
        {
            full = asked.Count >= options.QuestionLimit;
            if (!full) asked[key] = question;
        }
        if (full)
        {
            Log($"{options.QuestionLimit} of the agent's questions wait already; {method} is refused");
            await WriteToAgentAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = JsonRpcException.InternalError,
                    ["message"] = $"Gorynych has {options.QuestionLimit} questions of this agent waiting for an answer already; ask again once they are answered.",
                },
            });
            return;
        }
        await sendGate.WaitAsync();
        try
        {
            // A conductor that took the host meanwhile asked it already (ActivateAsync); one the agent withdrew is asked no more.
            bool open;
            lock (state) open = asked.TryGetValue(key, out var still) && ReferenceEquals(still, question) && question.Connection is null;
            if (open && current is { IsLost: false } connection) await AskAsync(connection, question);
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>Asks the agent's question on a connection, under a number of the connection's own. Under <see cref="sendGate"/>.</summary>
    async Task AskAsync(Connection connection, Asked question)
    {
        JsonObject message;
        lock (state)
        {
            question.Connection = connection;
            question.ConductorId = ++connection.NextAsk;
            message = (JsonObject)question.Message.DeepClone();
        }
        message["id"] = question.ConductorId;
        await TryWriteAsync(connection, message);
    }

    /// <summary>
    /// A notification of the agent's for the conductor: numbered, kept (a session's update), and sent
    /// on if there is a conductor. A session update carries its number in its own <c>_meta</c>, so the
    /// conductor journals it with the update.
    /// </summary>
    async Task EmitAsync(JsonObject message)
    {
        await sendGate.WaitAsync();
        try
        {
            string line;
            lock (state)
            {
                if (airTasks is not null && Text(message["method"]) == AcpMethods.Client.SessionUpdate &&
                    message["params"] is JsonObject args && Text(args["sessionId"]) is { } sessionId &&
                    args["update"] is JsonObject update)
                {
                    (update["_meta"] as JsonObject)?.Remove("gorynych/airActivity");
                    if (live.Contains(sessionId))
                    {
                        if (!activities.TryGetValue(sessionId, out var observed)) activities[sessionId] = observed = [];
                        observed["lastUpdate"] = DateTimeOffset.UtcNow.ToString("O");
                    }
                    if (UpstreamAirTasks.IsTaskUpdate(update) || UpstreamAirTasks.IsReplayEnd(update))
                    {
                        var importing = forwarded.Values.Any(f => f.SessionId == sessionId && IsHistoryOperation(f.Method));
                        if ((!live.Contains(sessionId) && !importing) || !airTasks.AcceptLiveUpdate(sessionId, update, importing)) return;
                        var activity = airTasks.Apply(sessionId, update);
                        if (Text(activity?["_meta"]?[GorynychProtocol.MetaAgentTurn]) == "ended" && airTurnEnds.TryGetValue(sessionId, out var end))
                        {
                            airTurnEnds.Remove(sessionId);
                            stoppingAirTurns.Remove(sessionId);
                            end.TrySetResult();
                        }
                        args["update"] = activity ?? new JsonObject
                        { ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { ["gorynych/airActivity"] = true } };
                    }
                    else UpstreamAirTasks.StripTaskMarker(update);
                }
                if ((bool?)message["params"]?["update"]?["_meta"]?["gorynych/airActivity"] == true)
                    line = message.ToJsonString(Wire); // ephemeral; the snapshot retains its time
                else
                {
                    CaptureUpdate(message);
                    line = Number(message);
                }
            }
            if (current is { IsLost: false } connection) await TryWriteLineAsync(connection, line);
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>
    /// Numbers a notification of the agent's (<c>gorynych/hostSeq</c>) and keeps it, if it is a
    /// session's, within the buffer's bounds; returns its line. Under <see cref="sendGate"/> and
    /// <see cref="state"/>, so the numbers follow the order the conductor gets them in.
    /// </summary>
    string Number(JsonObject message)
    {
        var @params = message["params"] as JsonObject;
        var target = Text(@params?["sessionId"]);
        var root = target is null ? null : subagents.RootOf(target);
        var sessionId = root ?? target;
        if (Text(message["method"]) == AcpMethods.Client.SessionUpdate && target is not null
            && SubagentRouting.Announcement(@params?["update"]) is { } child)
            subagents.Announce(target, child, sessionId!);
        if (Text(message["method"]) == AcpMethods.Client.SessionUpdate && root is null && sessionId is not null
            && (live.Contains(sessionId) || forwarded.Values.Any(request => request.SessionId == sessionId && request.Method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume))
            && @params?["update"] is JsonObject update)
        {
            Configuration(sessionId).Apply(update);
            if (update["_meta"] is JsonObject activityMeta)
            {
                // Adapter-supplied values cannot impersonate this host-generated observation.
                activityMeta.Remove(GorynychProtocol.MetaHostBackgroundEvidence);
                // Private live evidence is only accepted from the actual Codex adapter while
                // the session is open and no history operation can emit historical updates.
                var discontinuity = activityMeta[GorynychProtocol.MetaCodexLoadedIdle] is JsonValue marker &&
                    marker.TryGetValue<string>(out var markerText) && markerText == "discontinuity";
                if (options.Adapter != "codex" || !live.Contains(sessionId) ||
                    !discontinuity && forwarded.Values.Any(f => f.SessionId == sessionId && IsHistoryOperation(f.Method)))
                    activityMeta.Remove(GorynychProtocol.MetaCodexLoadedIdle);
                var foreground = Text(activityMeta[GorynychProtocol.MetaForegroundState]);
                var turn = Text(activityMeta[GorynychProtocol.MetaAgentTurn]);
                var hasBackground = Text(update["sessionUpdate"]) == "session_info_update" && activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork);
                var hasKnown = Text(update["sessionUpdate"]) == "session_info_update" && activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown);
                var processExited = activityMeta[GorynychProtocol.MetaBackgroundProcessExited] is JsonValue exitValue && exitValue.TryGetValue<bool>(out var exited) && exited;
                if (foreground is "running" or "idle" or "requires_action" || turn is "started" or "ended" || hasBackground || hasKnown)
                {
                    if (!activities.TryGetValue(sessionId, out var activity)) activities[sessionId] = activity = [];
                    if (foreground is "running" or "idle" or "requires_action") activity["foreground"] = foreground;
                    if (turn is "started" or "ended")
                    {
                        activity["agentTurn"] = turn == "started";
                        activity["agentTurnKind"] = turn == "started" && Text(activityMeta[GorynychProtocol.MetaOrigin]) == "report" ? "report" : "unknown";
                        activity["agentReportDelivery"] = turn == "started" ? activityMeta[GorynychProtocol.MetaReportDelivery]?.DeepClone() : null;
                    }
                    if (hasBackground || hasKnown)
                    {
                        var historyInFlight = forwarded.Values.Any(f => f.SessionId == sessionId && IsHistoryOperation(f.Method));
                        var evidence = options.Adapter == "claude" && live.Contains(sessionId) && !historyInFlight && hasBackground && !processExited
                            ? BackgroundEvidence.FromSnapshot(options.HostId, seq + 1,
                                Text(activityMeta[GorynychProtocol.MetaBackgroundCompleteStream]), activityMeta[GorynychProtocol.MetaBackgroundWork]) : null;
                        var observation = evidence?.ToJson() ?? BackgroundEvidence.Unknown(options.HostId, seq + 1);
                        activity["backgroundEvidence"] = observation.DeepClone();
                        activityMeta[GorynychProtocol.MetaHostBackgroundEvidence] = observation;
                    }
                    if (hasBackground)
                    {
                        if (activityMeta.TryGetPropertyValue(GorynychProtocol.MetaUpstreamForeground, out var upstreamForeground))
                            activity["upstreamForeground"] = upstreamForeground?.DeepClone();
                        var raw = activityMeta[GorynychProtocol.MetaBackgroundWork];
                        var valid = BackgroundWorkSnapshot.TryParse(raw, out var background);
                        activity["background"] = valid ? background?.ToJson() : null;
                        activity["backgroundProcessExited"] = valid && raw is null && processExited;
                        if (valid && background is not null) activity["backgroundHeld"] = background.Count > 0;
                        else if (valid && raw is null && processExited) activity["backgroundHeld"] = false;
                        if (valid && raw is null && processExited) { activity["backgroundKnown"] = null; activity["backgroundKnownHeld"] = false; }
                    }
                    if (hasKnown)
                    {
                        var valid = BackgroundWorkSnapshot.TryParse(activityMeta[GorynychProtocol.MetaBackgroundKnown], out var known);
                        activity["backgroundKnown"] = valid ? known?.ToJson() : null;
                        if (valid && known is not null) activity["backgroundKnownHeld"] = known.Count > 0;
                    }
                }
            }
        }
        var number = ++seq;
        var carrier = Text(message["method"]) == AcpMethods.Client.SessionUpdate ? @params?["update"] as JsonObject : @params;
        if (SubagentRouting.IsCurrentSnapshot(carrier)) return message.ToJsonString(Wire);
        // Retain the snapshot separately; preserve any unrelated update in replay.
        var backgroundSnapshot = Text(message["method"]) == AcpMethods.Client.SessionUpdate
            && Text(carrier?["sessionUpdate"]) == "session_info_update"
            && carrier?["_meta"] is JsonObject backgroundMeta && (backgroundMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork) || backgroundMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown));
        var privateIdle = carrier?["_meta"] is JsonObject privateMeta && privateMeta.ContainsKey(GorynychProtocol.MetaCodexLoadedIdle);
        var replayMessage = backgroundSnapshot || privateIdle ? (JsonObject)message.DeepClone() : message;
        if (privateIdle && replayMessage["params"]?["update"]?["_meta"] is JsonObject privateReplay)
            privateReplay.Remove(GorynychProtocol.MetaCodexLoadedIdle);
        var replayCarrier = Text(message["method"]) == AcpMethods.Client.SessionUpdate ? replayMessage["params"]?["update"] as JsonObject : replayMessage["params"] as JsonObject;
        if (backgroundSnapshot && replayCarrier?["_meta"] is JsonObject replayMeta)
        {
            replayMeta.Remove(GorynychProtocol.MetaHostBackgroundEvidence);
            replayMeta.Remove(GorynychProtocol.MetaBackgroundCompleteStream);
            replayMeta.Remove(GorynychProtocol.MetaBackgroundWork);
            replayMeta.Remove(GorynychProtocol.MetaBackgroundKnown);
            replayMeta.Remove(GorynychProtocol.MetaBackgroundProcessExited);
            replayMeta.Remove(GorynychProtocol.MetaForegroundState);
            replayMeta.Remove(GorynychProtocol.MetaUpstreamForeground);
            if (Text(replayMeta[GorynychProtocol.MetaAgentTurn]) == "started"
                || (Text(replayMeta[GorynychProtocol.MetaAgentTurn]) == "ended"
                    && !replayMeta.ContainsKey(GorynychProtocol.MetaHistoryMark)
                    && !replayMeta.ContainsKey(GorynychProtocol.MetaPromptId)))
                replayMeta.Remove(GorynychProtocol.MetaAgentTurn);
            if (replayMeta.Count == 0) replayCarrier.Remove("_meta");
        }
        var emptyActivity = (backgroundSnapshot || privateIdle) && Text(replayCarrier?["sessionUpdate"]) == "session_info_update"
            && replayCarrier!.All(pair => pair.Key == "sessionUpdate" || pair.Key == "_meta" && pair.Value is JsonObject m &&
                m.All(entry => entry.Key == GorynychProtocol.MetaHostSeq));
        var kept = carrier is not null && sessionId is not null && !emptyActivity;
        if (kept)
        {
            if (carrier!["_meta"] is not JsonObject meta) carrier["_meta"] = meta = [];
            meta[GorynychProtocol.MetaHostSeq] = $"{options.HostId}/{number}";
            if ((backgroundSnapshot || privateIdle) && replayCarrier is not null)
            {
                if (replayCarrier["_meta"] is not JsonObject stampedMeta) replayCarrier["_meta"] = stampedMeta = [];
                stampedMeta[GorynychProtocol.MetaHostSeq] = $"{options.HostId}/{number}";
            }
        }
        var line = message.ToJsonString(Wire);
        if (!kept) return line;
        var replayLine = backgroundSnapshot || privateIdle ? replayMessage.ToJsonString(Wire) : line;
        buffer.Enqueue(new Kept(number, sessionId!, replayLine));
        bufferedBytes += replayLine.Length;
        while (buffer.Count > options.BufferLimit || (bufferedBytes > options.BufferBytes && buffer.Count > 1))
        {
            var old = buffer.Dequeue();
            bufferedBytes -= old.Line.Length;
            dropped[old.SessionId] = old.Seq;
        }
        return line;
    }

    // ---------------------------------------------------------------- the conductor's side

    void StartReconnecting()
    {
        lock (state)
        {
            if (reconnecting) return;
            reconnecting = true;
        }
        _ = Task.Run(ReconnectAsync);
    }

    async Task ReconnectAsync()
    {
        try
        {
            for (var attempt = 0; !stopping.IsCancellationRequested; attempt++)
            {
                if (await OrphanedAsync()) return;
                var delays = options.RetryDelays;
                var delay = delays.Count == 0 ? TimeSpan.Zero : delays[Math.Min(attempt, delays.Count - 1)];
                if (attempt > 0)
                    try { await Task.Delay(delay, stopping.Token); }
                    catch (OperationCanceledException) { return; }
                Connection? connection = null;
                try
                {
                    var streams = await connect(stopping.Token);
                    lock (state) connection = new Connection(++nextConnection, streams.Input, streams.Output);
                    _ = Task.Run(() => ConductorLoopAsync(connection));
                    var hello = new JsonObject
                    {
                        ["token"] = options.Token, ["hostId"] = options.HostId, ["adapter"] = options.Adapter,
                        ["link"] = GorynychProtocol.HostLinkVersion, ["pid"] = Environment.ProcessId, ["version"] = AgentHost.Version,
                        ["slot"] = options.Slot,
                    };
                    if (options.Shadow is not null)
                        hello["_meta"] = new JsonObject { [NativeHostShadow.Key] = true };
                    if (options.Ingress is not null)
                        (hello["_meta"] ??= new JsonObject())[NativeHostRead.Key] = true;
                    if (options.Generation is { } generation)
                    {
                        hello["build"] = generation.Build;
                        hello["options"] = new JsonArray(generation.Options.Select(o => (JsonNode)o).ToArray());
                    }
                    if (!await TryWriteAsync(connection, Notification(GorynychProtocol.MethodHostHello, hello))) continue;
                    // The conductor takes it, or closes it.
                    var outcome = await Task.WhenAny(connection.Activated.Task, connection.Gone.Task, Task.Delay(TimeSpan.FromSeconds(60), stopping.Token));
                    if (outcome == connection.Activated.Task)
                    {
                        Log($"connected to the conductor ({attempt + 1} attempt{(attempt == 0 ? "" : "s")})");
                        return;
                    }
                    Drop(connection);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    if (connection is not null) Drop(connection);
                    return;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (connection is not null) Drop(connection);
                }
            }
        }
        finally
        {
            lock (state) reconnecting = false;
            await AgainIfLostAsync();
        }
    }

    /// <summary>
    /// The connection the loop got was lost before the loop saw it was taken: LostAsync found the
    /// loop still running, and left it to it.
    /// </summary>
    async Task AgainIfLostAsync()
    {
        bool again;
        await sendGate.WaitAsync();
        try { again = current is null && !ended.Task.IsCompleted && !stopping.IsCancellationRequested; }
        finally { sendGate.Release(); }
        if (again) StartReconnecting();
    }

    /// <summary>
    /// No conductor for too long: an idle host exits; a busy one cancels its turns and exits. True
    /// once it is ending.
    /// </summary>
    async Task<bool> OrphanedAsync()
    {
        bool busy;
        TimeSpan alone, quiet;
        lock (state)
        {
            busy = forwarded.Values.Any(f => f.Method == AcpMethods.Agent.SessionPrompt) || asked.Count > 0
                || activities.Values.Any(ActivityRunning);
            if (busy) lastOrphanActivity = Stopwatch.GetTimestamp();
            alone = Stopwatch.GetElapsedTime(aloneSince);
            quiet = Stopwatch.GetElapsedTime(lastOrphanActivity);
        }
        if (alone < (busy ? options.OrphanBusy : options.OrphanIdle)) return false;
        if (!busy && quiet < options.OrphanQuietPeriod) return false;
        if (options.OrphanBeforeDecisionForTests is { } beforeDecision) await beforeDecision();
        List<string> running;
        lock (state)
        {
            if (orphanExitCommitted) return true;
            busy = forwarded.Values.Any(f => f.Method == AcpMethods.Agent.SessionPrompt) || asked.Count > 0 || activities.Values.Any(ActivityRunning);
            if (busy) lastOrphanActivity = Stopwatch.GetTimestamp();
            alone = Stopwatch.GetElapsedTime(aloneSince);
            quiet = Stopwatch.GetElapsedTime(lastOrphanActivity);
            if (alone < (busy ? options.OrphanBusy : options.OrphanIdle) || !busy && quiet < options.OrphanQuietPeriod) return false;
            running = forwarded.Values.Where(f => f.ExpectsTerminal).Select(f => f.SessionId).OfType<string>()
                .Concat(activities.Where(pair => (bool?)pair.Value["agentTurn"] == true).Select(pair => pair.Key)).Distinct().ToList();
            orphanExitCommitted = true;
        }
        Log($"no conductor for {alone.TotalSeconds:0} s; cancelling {running.Count} turns and exiting");
        foreach (var sessionId in running)
        {
            var turn = CapturedTurn(sessionId);
            var native = CapturedNativeTurn(sessionId);
            await WriteToAgentAsync(Notification(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId }),
                () => { MarkCancel(turn, "service"); MarkNativeCancel(native, "service"); }, ordered: true);
        }
        var grace = Stopwatch.StartNew();
        while (grace.Elapsed < options.CancelGrace)
        {
            lock (state)
                if (!forwarded.Values.Any(f => f.Method == AcpMethods.Agent.SessionPrompt) &&
                    !activities.Values.Any(activity => (bool?)activity["agentTurn"] == true)) break;
            await Task.Delay(100);
        }
        InterruptNativeReports();
        ended.TrySetResult(2);
        return true;
    }

    async Task ConductorLoopAsync(Connection connection)
    {
        try
        {
            using var reader = new StreamReader(connection.Input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: true);
            while (await reader.ReadLineAsync(connection.Lost.Token) is { } line)
            {
                if (line.Length == 0) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is null) continue;
                var method = Text(message["method"]);
                var id = message["id"];
                if (method is null) await ConductorAnsweredAsync(connection, id, message);
                else if (id is null) await ConductorNotifiedAsync(connection, method, message);
                else await ConductorAsksAsync(connection, id, method, message);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        catch (Exception e)
        {
            Log($"the connection to the conductor failed: {e.GetType().Name}: {e.Message}");
        }
        await LostAsync(connection);
    }

    async Task ConductorAnsweredAsync(Connection connection, JsonNode? id, JsonObject message)
    {
        if (!TryId(id, out var number)) return;
        Asked? question;
        lock (state)
        {
            question = asked.Values.FirstOrDefault(q => q.Connection == connection && q.ConductorId == number);
            if (question is not null) asked.Remove(question.AgentId.ToJsonString());
        }
        if (question is null) return;
        message["id"] = question.AgentId.DeepClone();
        await WriteToAgentAsync(message);
    }

    async Task ConductorNotifiedAsync(Connection connection, string method, JsonObject message)
    {
        (string Id, long Generation)? capturedAirTurn = null;
        if (method == AcpMethods.Agent.SessionCancel && Text(message["params"]?["sessionId"]) is { } airSession &&
            airTasks?.AutonomousTurn(airSession) is { } airTurn)
        {
            capturedAirTurn = airTurn;
            _ = StopAirTurnAsync(airSession, airTurn);
        }
        string? cancelSession = null, cancelOrigin = null;
        if (method == AcpMethods.Agent.SessionCancel && Text(message["params"]?["sessionId"]) is { } cancelled)
        {
            var meta = message["params"]?["_meta"] as JsonObject;
            var origin = Text(meta?["gorynych/cancelOrigin"]);
            meta?.Remove("gorynych/cancelOrigin");
            if (origin is "client" or "service" or "parent") { cancelSession = cancelled; cancelOrigin = origin; }
        }
        if (method is GorynychProtocol.MethodClaudePromptObservation or GorynychProtocol.MethodHostClaudePromptObservation) return;
        if (method == AcpMethods.Agent.SessionCancel && Text(message["params"]?["sessionId"]) is { } session && ClaudeObservationSupported(connection))
        {
            await sendGate.WaitAsync();
            try { lock (state) if (current == connection && !connection.IsLost) { claudeObservations.Remove(session);
                if (live.Contains(session)) idleAdmissions[session] = ++nextIdleAdmission; else idleAdmissions.Remove(session);
 } }
            finally { sendGate.Release(); }
        }
        if (method == AcpMethods.Protocol.CancelRequest)
        {
            var conductorId = message["params"]?["requestId"];
            long? key = null;
            lock (state)
                foreach (var (k, f) in forwarded)
                    if (f.Connection == connection && JsonNode.DeepEquals(f.ConductorId, conductorId)) { key = k; break; }
            if (key is { } found) await WriteToAgentAsync(Notification(AcpMethods.Protocol.CancelRequest, new JsonObject { ["requestId"] = found }));
            return;
        }
        var cancelledTurn = cancelSession is null ? null : CapturedTurn(cancelSession);
        var cancelledNative = cancelSession is null ? null : CapturedNativeTurn(cancelSession);
        await WriteToAgentAsync(message, cancelSession is null ? null : () =>
        { MarkCancel(cancelledTurn, cancelOrigin ?? "unknown"); MarkNativeCancel(cancelledNative, cancelOrigin ?? "unknown"); },
            ordered: cancelledNative is not null,
            beforeWrite: capturedAirTurn is { } exact && Text(message["params"]?["sessionId"]) is { } id && cancelledTurn is null
                ? () => airTasks?.AutonomousTurn(id) == exact : null);
    }

    async Task StopAirTurnAsync(string sessionId, (string Id, long Generation) turn)
    {
        var endedTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (state)
        {
            if (airTasks?.AutonomousTurn(sessionId) != turn) return;
            if (!stoppingAirTurns.Add(sessionId)) return;
            airTurnEnds[sessionId] = endedTurn;
        }
        AirStopStartedForTests?.Invoke();
        long key = 0;
        var deadline = Stopwatch.StartNew();
        var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lock (state) { key = ++nextToAgent; hostRequests[key] = response; }
            var request = Notification("_session/async_task/stop", new JsonObject { ["sessionId"] = sessionId, ["asyncTaskId"] = turn.Id });
            request["id"] = key;
            using var writeStop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            writeStop.CancelAfter(TimeSpan.FromSeconds(10));
            var writeToken = writeStop.Token;
            _ = endedTurn.Task.ContinueWith(_ => { try { writeStop.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
            async Task WriteRequestAsync()
            {
                await agentGate.WaitAsync(writeToken);
                try
                {
                    if (airTasks?.AutonomousTurn(sessionId) != turn) return;
                    var bytes = Encoding.UTF8.GetBytes(request.ToJsonString(Wire) + "\n");
                    await agent.Output.WriteAsync(bytes, writeToken);
                    await agent.Output.FlushAsync(writeToken);
                }
                finally { agentGate.Release(); }
            }
            await WriteRequestAsync().WaitAsync(writeToken);
            var responseTime = TimeSpan.FromSeconds(10) - deadline.Elapsed;
            if (responseTime <= TimeSpan.Zero) throw new TimeoutException("AIR stop timed out");
            if (await Task.WhenAny(response.Task, endedTurn.Task).WaitAsync(responseTime, stopping.Token) == endedTurn.Task) return;
            var answer = await response.Task;
            if (answer["error"] is null && (bool?)answer["result"]?["stopped"] == true)
            {
                var remaining = TimeSpan.FromSeconds(10) - deadline.Elapsed;
                if (remaining > TimeSpan.Zero && await Task.WhenAny(endedTurn.Task, Task.Delay(remaining, stopping.Token)) == endedTurn.Task) return;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        { Log($"{sessionId}: autonomous turn stop failed or timed out: {e.Message}"); }
        finally
        {
            lock (state)
            {
                hostRequests.Remove(key);
                if (airTurnEnds.TryGetValue(sessionId, out var registered) && ReferenceEquals(registered, endedTurn))
                { stoppingAirTurns.Remove(sessionId); airTurnEnds.Remove(sessionId); }
            }
        }
        await sendGate.WaitAsync();
        try
        {
            string? line = null;
            lock (state)
            {
                if (airTasks?.CancelAutonomousTurn(sessionId, turn) is { } update)
                {
                    Log($"{sessionId}: autonomous turn did not end after stop; marking it cancelled");
                    var message = Notification(AcpMethods.Client.SessionUpdate, new JsonObject { ["sessionId"] = sessionId, ["update"] = update });
                    CaptureUpdate(message);
                    line = Number(message);
                }
            }
            if (line is not null && current is { IsLost: false } connection) await TryWriteLineAsync(connection, line);
        }
        finally { sendGate.Release(); }
    }

    async Task ConductorAsksAsync(Connection connection, JsonNode id, string method, JsonObject message)
    {
        Task<bool> RespondAsync(JsonObject response) => TryWriteAsync(connection, response);
        string? observationSession = null, observationPrompt = null;
        long? observationAdmission = null, observationCapabilityEpoch = null;
        if (method == GorynychProtocol.MethodClaudePromptObservation)
        {
            await TryWriteAsync(connection, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = JsonRpcException.MethodNotFound, ["message"] = "Private adapter method" } });
            return;
        }
        if (method == GorynychProtocol.MethodHostClaudePromptObservation)
        {
            var args = message["params"] as JsonObject; var meta = args?["_meta"] as JsonObject;
            observationSession = Text(meta?["sessionId"]); observationPrompt = Text(meta?["promptId"]);
            await sendGate.WaitAsync();
            try
            {
                lock (state)
                    if (args?.Count == 1 && meta?.Count == 2 && observationSession is { Length: > 0 and <= 256 } session &&
                        observationPrompt is { Length: > 0 and <= 256 } prompt && current == connection && !connection.IsLost &&
                        ClaudeObservationSupported(connection) && live.Contains(session) && subagents.RootOf(session) is null &&
                        claudeObservations.TryGetValue(session, out var existing) && existing.Owner == connection && existing.Prompt == prompt &&
                        idleAdmissions.GetValueOrDefault(session) == existing.Admission)
                    { observationAdmission = existing.Admission; observationCapabilityEpoch = connection.ClaudeObservationEpoch; }
                if (observationAdmission is null)
                {
                    await TryWriteAsync(connection, Response(id, new JsonObject { ["_meta"] = new JsonObject { ["state"] = "unknown" } }));
                    return;
                }
            }
            finally { sendGate.Release(); }
            method = GorynychProtocol.MethodClaudePromptObservation; message["method"] = method;
        }
        string? noteStatusReport = null;
        string? noteAttempt = null, noteDigest = null, noteAckUuid = null;
        long? noteAckRevision = null;
        if (method == GorynychProtocol.MethodHostReportNoteAck)
        {
            try
            {
                var p = message["params"] as JsonObject ?? throw new ArgumentException("Missing request");
                if (p.ContainsKey("text")) throw new ArgumentException("ACK accepts no text");
                var session = Text(p["sessionId"]) ?? throw new ArgumentException("Missing session");
                var note = p["_meta"]?[GorynychProtocol.MetaReportNote];
                var report = Text(note?["reportId"]) ?? throw new ArgumentException("Missing report ID");
                var attempt = Text(note?["attemptId"]) ?? throw new ArgumentException("Missing attempt ID");
                var uuid = Text(note?["nativeMessageId"]) ?? throw new ArgumentException("Missing native UUID");
                if (note?["revision"] is not JsonValue rv || !rv.TryGetValue<long>(out var revision) || revision <= 0)
                    throw new ArgumentException("Invalid receipt revision");
                var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
                var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                if (!store.CanAcknowledgeNote(report, session, options.HostId, generation, attempt, uuid, revision))
                    throw new InvalidOperationException("Receipt is not durably settled at this revision");
                var meta = p["_meta"] as JsonObject ?? new JsonObject(); p["_meta"] = meta;
                meta[GorynychProtocol.MetaHostNoteTracking] = true;
                noteStatusReport = report; noteAttempt = attempt; noteAckUuid = uuid; noteAckRevision = revision;
                method = GorynychProtocol.MethodReportNoteAck; message["method"] = method;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                await TryWriteAsync(connection, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = JsonRpcException.InvalidRequest, ["message"] = "Report note ACK unresolved: " + e.Message } });
                return;
            }
        }
        if (method == GorynychProtocol.MethodHostReportNoteStatus)
        {
            try
            {
                var p = message["params"] as JsonObject ?? throw new ArgumentException("Missing request");
                if (p.ContainsKey("text")) throw new ArgumentException("Status accepts no text");
                var session = Text(p["sessionId"]) ?? throw new ArgumentException("Missing session");
                var note = p["_meta"]?[GorynychProtocol.MetaReportNote];
                var report = Text(note?["reportId"]) ?? throw new ArgumentException("Missing report ID");
                var attempt = Text(note?["attemptId"]) ?? throw new ArgumentException("Missing attempt ID");
                var store = options.ReportStore ?? throw new InvalidOperationException("Report storage is unavailable");
                var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                _ = store.ReadNoteReceipt(report, session, options.HostId, generation, attempt);
                noteStatusReport = report;
                method = GorynychProtocol.MethodReportNoteStatus; message["method"] = method;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                await TryWriteAsync(connection, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = JsonRpcException.InvalidRequest, ["message"] = "Report note status refused: " + e.Message } });
                return;
            }
        }
        if (method == GorynychProtocol.MethodHostReportNote)
        {
            try
            {
                var p = message["params"] as JsonObject ?? throw new ArgumentException("Missing request");
                var session = Text(p["sessionId"]) ?? throw new ArgumentException("Missing session");
                var text = Text(p["text"]) ?? throw new ArgumentException("Missing text");
                var note = p["_meta"]?[GorynychProtocol.MetaReportNote];
                var report = Text(note?["reportId"]) ?? throw new ArgumentException("Missing report ID");
                var attempt = Text(note?["attemptId"]) ?? throw new ArgumentException("Missing attempt ID");
                var store = options.ReportStore ?? throw new InvalidOperationException("Host receipt storage is unavailable");
                var generation = options.Generation?.Key ?? throw new InvalidOperationException("Host generation is unavailable");
                if ((bool?)initialize?["_meta"]?[GorynychProtocol.CapReportNote] != true)
                    throw new InvalidOperationException("Adapter cannot confirm report notes");
                if (!store.BeginHostNote(report, session, options.HostId, generation, attempt, text))
                {
                    var retained = store.ReadNoteReceipt(report, session, options.HostId, generation, attempt) ?? new JsonObject();
                    var proof = store.ReadNoteNoInput(report, session, options.HostId, generation, attempt);
                    if (proof is not null)
                    {
                        retained["noInputProof"] = proof;
                        retained["digest"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
                    }
                    retained["reportId"] = report; retained["attemptId"] = attempt;
                    retained["state"] = (bool?)retained["contradiction"] == true || (bool?)retained["cancelReceiptPending"] == true ? "uncertain" :
                        retained["cycleResult"] is not null ? "cycle_result" : (bool?)retained["nativeCancelled"] == true ? "dropped" : "uncertain";
                    await TryWriteAsync(connection, Response(id, new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.MetaReportNote] = retained } }));
                    return;
                }
                noteAttempt = attempt;
                noteDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
                var meta = p["_meta"] as JsonObject ?? new JsonObject(); p["_meta"] = meta;
                meta[GorynychProtocol.MetaHostNoteTracking] = true;
                noteStatusReport = report; // persist the initial response before acknowledging the caller
                method = GorynychProtocol.MethodReportNote; message["method"] = method;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                await TryWriteAsync(connection, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = e is IOException or UnauthorizedAccessException ? JsonRpcException.InternalError : JsonRpcException.InvalidRequest,
                        ["message"] = "Report note verification is unresolved; a prior native handoff may have occurred. Do not retry or fall back without evidence. " + e.Message } });
                return;
            }
        }
        switch (method)
        {
            case AcpMethods.Agent.Initialize:
            {
                if (message["params"] is not JsonObject initParams) message["params"] = initParams = new JsonObject();
                if (initParams["_meta"] is not JsonObject initMeta) initParams["_meta"] = initMeta = new JsonObject();
                connection.WantsShadow = initMeta[NativeHostShadow.Key] is JsonValue shadowFlag &&
                    shadowFlag.TryGetValue<bool>(out var wantsShadow) && wantsShadow;
                initMeta.Remove(NativeHostShadow.Key);
                initMeta.Remove(GorynychProtocol.CapPeerTerminalReceiver);
                if (options.PeerTerminal && options.ReportStore is not null && (options.Adapter is "claude" or "codex" or "claude-acp" or "omp"))
                    initMeta[GorynychProtocol.CapPeerTerminalReceiver] = true;
                var acceptsClaude = initMeta[GorynychProtocol.CapHostClaudePromptObservation] is JsonValue requestedClaude && requestedClaude.TryGetValue<bool>(out var acceptedClaude) && acceptedClaude;
                await sendGate.WaitAsync();
                try
                {
                    lock (state)
                    {
                        connection.ClaudeObservationEpoch++;
                        connection.AcceptsClaudeObservation = acceptsClaude;
                        foreach (var session in claudeObservations.Where(p => p.Value.Owner == connection).Select(p => p.Key).ToArray()) claudeObservations.Remove(session);
                    }
                }
                finally { sendGate.Release(); }
                initMeta.Remove(GorynychProtocol.CapHostClaudePromptObservation);
                initMeta.Remove(GorynychProtocol.CapClaudeObservationReceiver);
                initMeta[GorynychProtocol.CapClaudeObservationReceiver] = options.Adapter == "claude";
                connection.AcceptsIdle = initMeta[GorynychProtocol.CapHostCodexProvisionalIdle] is JsonValue requested && requested.TryGetValue<bool>(out var accepted) && accepted;
                initMeta.Remove(GorynychProtocol.CapHostCodexProvisionalIdle);
                initMeta.Remove(GorynychProtocol.CapCodexIdleHostReceiver);
                initMeta[GorynychProtocol.CapCodexIdleHostReceiver] = options.Adapter == "codex";
                JsonObject? known;
                bool forward;
                lock (state)
                {
                    known = initialize;
                    forward = known is null && !initializing;
                    if (forward) initializing = true;
                }
                if (forward && airTasks is not null)
                {
                    // Older hosts must not negotiate frames they cannot retain while disconnected.
                    if (message["params"]!["clientCapabilities"] is not JsonObject capabilities)
                        message["params"]!["clientCapabilities"] = capabilities = new JsonObject();
                    if (capabilities["_meta"] is not JsonObject metadata) capabilities["_meta"] = metadata = new JsonObject();
                    metadata["jetbrains"] = UpstreamAirTasks.ClientMeta(options.Adapter)!["jetbrains"]!.DeepClone();
                    if (options.Adapter == "claude-acp") metadata["terminal_output"] = true;
                }
                if (known is null && !forward)
                {
                    // An earlier conductor's initialize is still on its way: its answer is this one's too.
                    try
                    {
                        await initialized.Task.WaitAsync(options.InitializeWait, stopping.Token);
                    }
                    catch (TimeoutException)
                    {
                        await TryWriteAsync(connection, new JsonObject
                        {
                            ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                            ["error"] = new JsonObject
                            {
                                ["code"] = JsonRpcException.InternalError,
                                ["message"] = $"The agent has not answered its first initialize in {options.InitializeWait.TotalSeconds:0} seconds.",
                            },
                        });
                        return;
                    }
                    lock (state) known = initialize;
                }
                if (known is not null)
                {
                    await TryWriteAsync(connection, Response(id, WithHostMeta((JsonObject)known.DeepClone(), connection, reattached: true)));
                    return;
                }
                break;
            }
            case GorynychProtocol.MethodHostState:
                if (message["params"] is JsonObject args && args["_meta"] is JsonObject meta &&
                    meta[NativeHostRead.Key] is JsonObject read)
                {
                    var root = Text(read["root"]);
                    if (root is { Length: > 0 } && read.ContainsKey("relay") && options.Ingress is { } relayIngress)
                    {
                        _ = AnswerRelayAsync(connection, id, relayIngress, root, read);
                        return;
                    }
                    var revoke = read.Count == 1 ? NativeHostRead.Id(read["revokeKeys"]) : null;
                    var keys = read.Count == 2 && read["promptKeys"] is JsonValue flag &&
                        flag.TryGetValue<bool>(out var askKeys) && askKeys;
                    var beforeNew = (read.Count == 1 || keys) && read["beforeNew"] is JsonValue before &&
                        before.TryGetValue<bool>(out var requested) && requested;
                    bool allowed;
                    lock (state) allowed = current == connection && !connection.IsLost &&
                        (beforeNew || revoke is not null || root is { Length: > 0 } && live.Contains(root) && subagents.RootOf(root) is null);
                    var reply = new JsonObject();
                    Task<bool>? changed = null;
                    if (allowed && options.Ingress is { } ingress)
                    {
                        if (revoke is { } rejected) ingress.RevokeNewKeys(connection.Lost.Token, rejected);
                        else if (beforeNew && keys)
                        {
                            lock (state)
                                if (current == connection && live.Count == 0 && unloaded.Count == 0 &&
                                    options.Adapter is "codex-acp" or "claude-acp" &&
                                    UpstreamV2Projection.ReportsPromptAcceptance(initialize?["_meta"]))
                                    reply = NativeHostRead.NewBoundary(ingress, connection.Lost.Token);
                        }
                        else if (read.Count == 2 && Text(read["publishPilot"]) is { } scope && root is not null)
                        {
                            if (PublishPilot(connection, root, scope, ingress)) reply = NativeHostRead.PilotPublished();
                        }
                        else if (beforeNew) reply = NativeHostRead.NewBoundary(ingress);
                        else if (read.ContainsKey("retakeBackground"))
                        {
                            if (read["retakeBackground"] is JsonValue bg && bg.TryGetValue<bool>(out var requestedWork) && requestedWork)
                            {
                                if (read.Count == 2 && connection.ReturnedBackgrounds.TryGetValue(root!, out var previous))
                                    reply = NativeHostRead.RetakeReply(ingress, previous);
                                else if (read.Count == 3 && Text(read["neighbor"]) is { } busy &&
                                    ReturnedPilotTab(connection, ingress, root!, busy) is { } tab)
                                    reply = NativeHostRead.RetakeReply(ingress, tab);
                            }
                        }
                        else if (read.ContainsKey("retake"))
                        {
                            NativeIngress.Cursor? input = null;
                            var neighbor = Text(read["neighbor"]);
                            lock (state)
                                if (current == connection && !connection.IsLost && read.Count == (neighbor is null ? 3 : 4) &&
                                    read["turn"] is JsonValue t && t.TryGetValue<long>(out var turn) &&
                                    forwarded.TryGetValue(turn, out var f) && f.ExpectsTerminal &&
                                    f.SessionId == (neighbor ?? root) && f.PromptId is { Length: > 0 } idOfPrompt &&
                                    Text(read["retake"]) == idOfPrompt && f.Connection.IsLost && f.NativeInput is { } cursor)
                                {
                                    if (neighbor is null) input = cursor;
                                    else if (neighbor != root && connection.ReturnedTabs.TryGetValue(root!, out var tab) &&
                                        cursor.Connection == tab.Connection) input = tab;
                                }
                            if (input is { } previous) reply = NativeHostRead.RetakeReply(ingress, previous);
                        }
                        else if (read.ContainsKey("authorizeKey") || read.ContainsKey("activateKeys"))
                            reply = NativeHostRead.KeyControl(ingress, connection.Lost.Token, root!, read);
                        else reply = NativeHostRead.Reply(ingress, root!, read, out changed, connection.Lost.Token);
                    }
                    await TryWriteAsync(connection, Response(id, reply));
                    if (changed is not null) _ = AnnounceNativeChangeAsync(connection, root!, changed);
                    return;
                }
                await TryWriteAsync(connection, Response(id, Report()));
                return;
            case GorynychProtocol.MethodHostReplay:
                await TryWriteAsync(connection, Response(id, await ActivateAsync(connection, message["params"]?["after"] as JsonObject)));
                return;
            case GorynychProtocol.MethodHostStop:
                Log("the conductor stops the host");
                InterruptNativeReports();
                await TryWriteAsync(connection, Response(id, new JsonObject()));
                ended.TrySetResult(0);
                return;
        }
        long key = 0;
        var @params = message["params"] as JsonObject;
        var sessionId = observationSession ?? Text(@params?["sessionId"]);
        var viewerClose = options.Ingress is not null && method == AcpMethods.Agent.SessionClose &&
            @params?["_meta"] is JsonObject closing && closing.ContainsKey(NativeHostRead.Key);
        (long, string)? unload = null;
        if (method == AcpMethods.Agent.SessionClose && @params?["_meta"] is JsonObject close &&
            close.Remove(GorynychProtocol.MetaHost, out var stamp))
        {
            if (close.Count == 0) @params.Remove("_meta");
            if (stamp is JsonObject saved && saved["through"] is JsonValue at &&
                at.TryGetValue<long>(out var through) && through > 0 &&
                Text(saved["sha256"]) is { Length: 64 } digest) unload = (through, digest);
        }
        var reportId = method == AcpMethods.Agent.SessionPrompt ? Text(@params?["_meta"]?[GorynychProtocol.MetaReportId]) : null;
        ReportCapture? capture = null;
        PeerTurnIdentity? peerRoute = null;
        var requireBoundCapture = false;
        if (method == AcpMethods.Agent.SessionPrompt && @params?["_meta"] is JsonObject callerMeta)
            callerMeta.Remove(GorynychProtocol.MetaPeerTerminal);
        var provenUnstarted = reportId is not null;
        Exception? refusal = null;
        JsonObject? admissionRevocation = null;
        var sharedIdleAdmission = IsHistoryOperation(method) || method is AcpMethods.Agent.SessionPrompt or AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete;
        var claudeInputAdmission = method is GorynychProtocol.MethodSteering or GorynychProtocol.MethodNote or GorynychProtocol.MethodReportNote;
        var idleAdmissionGate = sessionId is not null && ((IdleSupported(connection) && sharedIdleAdmission) ||
            (ClaudeObservationSupported(connection) && (sharedIdleAdmission || claudeInputAdmission)));
        if (idleAdmissionGate) await sendGate.WaitAsync();
        try
        {
            lock (state)
            {
              try
              {
                if (stopping.IsCancellationRequested) throw new InvalidOperationException("The host is stopping");
                var nativeSteer = method == GorynychProtocol.MethodSteering && options.Ingress is not null &&
                    @params?["_meta"] is JsonObject steerMeta && steerMeta.ContainsKey(NativeHostRead.Key);
                if (nativeSteer && (current != connection || connection.IsLost || sessionId is null ||
                    !live.Contains(sessionId) || subagents.RootOf(sessionId) is not null))
                    throw new InvalidOperationException("The native turn is no longer available.");
                var receiptOnly = false;
                if (method == AcpMethods.Agent.SessionPrompt && options.Ingress is { } retained && @params is not null &&
                    (@params.ContainsKey("idempotencyKey") || @params["_meta"] is JsonObject inputMeta &&
                        inputMeta[NativeHostRead.Key] is JsonObject guard && guard.ContainsKey("keyPermit")))
                {
                    if (current != connection || sessionId is null || !live.Contains(sessionId) ||
                        !NativeHostRead.TakeKeyWrite(retained, connection.Lost.Token, sessionId, @params))
                        throw new InvalidOperationException("The private prompt permission is missing or stale.");
                    receiptOnly = true;
                }
                var history = IsHistoryOperation(method);
                long? idleAdmission = null;
                if (idleAdmissionGate && sessionId is not null && (sharedIdleAdmission || claudeInputAdmission))
                {
                    claudeObservations.Remove(sessionId);
                    if (idleEligibility.Remove(sessionId, out var oldIdle) && oldIdle.Seen && !oldIdle.Revoked && oldIdle.Owner == current && !oldIdle.Owner.IsLost)
                        admissionRevocation = oldIdle.Frame(sessionId, "revoked");
                    if (method is AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete || !live.Contains(sessionId)) idleAdmissions.Remove(sessionId);
                    else idleAdmissions[sessionId] = ++nextIdleAdmission;

                    if (method == AcpMethods.Agent.SessionPrompt && idleAdmissions.TryGetValue(sessionId, out var admitted)) idleAdmission = admitted;
                }
                if (sessionId is not null && (history || method == AcpMethods.Agent.SessionPrompt) &&
                    forwarded.Values.Any(f => f.SessionId == sessionId && f.Capture is not null))
                    throw new InvalidOperationException("A report capture is active for this session; retry after its turn ends");
                if (reportId is not null)
                {
                    if (options.ReportStore is null) throw new InvalidOperationException("This host does not support report capture");
                    var session = sessionId ?? throw new InvalidOperationException("Missing report session");
                    var prompt = Text(@params?["_meta"]?[GorynychProtocol.MetaPromptId]) ?? throw new InvalidOperationException("Missing report prompt ID");
                    if (forwarded.Values.Any(f => f.SessionId == session && (f.Method == AcpMethods.Agent.SessionPrompt || IsHistoryOperation(f.Method))))
                        throw new InvalidOperationException("A prompt or history operation is already running in this session");
                    // A failed open may mean another producer or an existing spool; it is
                    // not proof that this reservation was never handed off.
                    provenUnstarted = false;
                    capture = options.ReportStore.OpenReservedCapture(reportId, session, prompt);
                    if (options.PeerTerminal && (options.Adapter is "claude" or "codex" or "claude-acp" or "omp") &&
                        initialize?["_meta"]?[GorynychProtocol.CapPeerTerminalAdapter] is JsonValue capability &&
                        capability.TryGetValue<bool>(out var supported) && supported)
                    {
                        requireBoundCapture = options.Adapter == "claude-acp";
                        var reserved = options.ReportStore.GetReport(reportId);
                        if (reserved.Identity.PeerRoute is { } exact && reserved.Identity.HostId == options.HostId &&
                            reserved.Identity.HostGeneration == options.Generation?.Key && exact.Recipient == session && exact.PromptId == prompt)
                        {
                            peerRoute = exact;
                            if (@params!["_meta"] is not JsonObject peerMeta) @params["_meta"] = peerMeta = new JsonObject();
                            peerMeta[GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sourceMessageId"] = exact.MessageId };
                        }
                    }
                    provenUnstarted = true;
                    options.CaptureOpened?.Invoke(capture);
                    (@params?["_meta"] as JsonObject)?.Remove(GorynychProtocol.MetaReportId);
                }
                key = ++nextToAgent;
                forwarded[key] = new Forwarded
                {
                Connection = connection, ConductorId = id.DeepClone(), Method = method, SessionId = sessionId, IdleAdmission = idleAdmission,
                Unload = unload,
                Pilot = options.Ingress is not null && method == AcpMethods.Agent.SessionNew ? TakePilotStart(@params) : null,
                ReceiptOnly = receiptOnly,
                JournalsSteer = method == GorynychProtocol.MethodSteering && !nativeSteer,
                ViewerClose = viewerClose,
                FollowWorkspace = options.Ingress is not null &&
                    method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume &&
                    @params?["_meta"] is JsonObject follow &&
                    (Text(follow[NativeHostRead.Key]) == "follow" || NativeHostRead.RelayId(follow[NativeHostRead.Key]) is not null) &&
                    Text(@params["cwd"]) is { } cwd && Path.IsPathFullyQualified(cwd) ? cwd : null,
                NativeInput = options.Ingress is not null && !receiptOnly && sessionId is not null &&
                    method == AcpMethods.Agent.SessionPrompt && @params?["_meta"] is JsonObject inputOptions
                    ? NativeHostRead.InputCursor(inputOptions[NativeHostRead.Key], sessionId) : null,
                ClaudeObservationAdmission = observationAdmission,
                ClaudeObservationEpoch = observationCapabilityEpoch ?? connection.ClaudeObservationEpoch, PeerRoute = peerRoute, PromptId = observationPrompt ?? Text(@params?["_meta"]?[GorynychProtocol.MetaPromptId]), ReportId = reportId, Capture = capture, RequireBoundCapture = requireBoundCapture,
                NoteStatusReport = noteStatusReport, NoteAttempt = noteAttempt, NoteDigest = noteDigest,
                NoteAckUuid = noteAckUuid, NoteAckRevision = noteAckRevision,
                Delivery = method == AcpMethods.Agent.SessionPrompt && Text(@params?["_meta"]?[GorynychProtocol.MetaOrigin]) == "report"
                    ? @params?["_meta"]?[GorynychProtocol.MetaReportDelivery]?.DeepClone() as JsonObject : null,
                TurnKind = reportId is not null ? "work" : Text(@params?["_meta"]?[GorynychProtocol.MetaOrigin]) == "report" ? "report" : "unknown",
                ModeId = method == AcpMethods.Agent.SessionSetMode ? Text(@params?["modeId"]) : null,
                ModelId = method == "session/set_model" ? Text(@params?["modelId"]) : null,
                MessageId = method == GorynychProtocol.MethodSteering ? Text(@params?["_meta"]?[GorynychProtocol.MetaMessageId]) : null,
                SteerOrigin = method == GorynychProtocol.MethodSteering ? Text(@params?["_meta"]?[GorynychProtocol.MetaSteerOrigin]) : null,
                SteerMailboxMeta = method == GorynychProtocol.MethodSteering ? @params?["_meta"]?["gorynych/steerMailboxMeta"]?.DeepClone() as JsonObject : null,
                Prompt = method == GorynychProtocol.MethodSteering && !nativeSteer ? @params?["prompt"]?.DeepClone() as JsonArray : null,
                };
              }
              catch
              {
                  // Keep an unregistered lease inside the same shutdown exclusion.
                  capture?.Dispose(); capture = null;
                  throw;
              }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            capture?.Dispose(); refusal = e;
        }
        finally
        {
            if (idleAdmissionGate)
            {
                try { if (admissionRevocation is not null && current is { IsLost: false } target)
                    await TryWriteAsync(target, Notification(GorynychProtocol.MethodHostCodexProvisionalIdle, admissionRevocation)); }
                finally { sendGate.Release(); }
            }
        }
        if (refusal is not null)
        {
            await RespondAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = JsonRpcException.InvalidRequest, ["message"] = "Host request refused: " + refusal.Message,
                    ["data"] = !provenUnstarted ? null : new JsonObject { [GorynychProtocol.MetaReportRefused] = new JsonObject
                    { ["reportId"] = reportId, ["sessionId"] = sessionId, ["promptId"] = Text(@params?["_meta"]?[GorynychProtocol.MetaPromptId]) } } } });
            return;
        }
        message["id"] = key;
        if (method == AcpMethods.Agent.SessionClose && sessionId is not null)
        {
            // Order a successful close write before any resulting native end notification.
            var native = viewerClose ? null : CapturedNativeTurn(sessionId);
            await WriteToAgentAsync(message, () => MarkNativeCancel(native, "service"), ordered: true);
        }
        else await WriteToAgentAsync(message);
    }

    static bool IsHistoryOperation(string method) => method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume or GorynychProtocol.MethodCatchUp;

    // Called once for live agent notifications, under the ordered send gate and state lock.
    void CaptureUpdate(JsonObject message)
    {
        if (Text(message["method"]) != AcpMethods.Client.SessionUpdate) return;
        var args = message["params"] as JsonObject;
        var envelopeMeta = args?["_meta"] as JsonObject;
        var boundPrompt = Text(envelopeMeta?[GorynychProtocol.MetaBoundReportPrompt]);
        if (envelopeMeta?.Remove(GorynychProtocol.MetaBoundReportPrompt) == true && envelopeMeta.Count == 0) args!.Remove("_meta");
        var session = Text(args?["sessionId"]);
        var update = args?["update"];
        var type = Text(update?["sessionUpdate"]);
        if (session is not null && subagents.RootOf(session) is null && update is JsonObject ownUpdate)
            CaptureNativeUpdate(session, ownUpdate);
        if (session is null || type is not ("agent_message_chunk" or "tool_call")) return;
        var request = forwarded.Values.FirstOrDefault(f => f.Method == AcpMethods.Agent.SessionPrompt && f.SessionId == session && f.Capture is not null);
        if (request?.Capture is null) return;
        if (request.RequireBoundCapture && (boundPrompt is null || boundPrompt != request.PromptId)) return;
        if (request.CaptureFailure is not null && type != "tool_call") return;
        try
        {
            if (type == "tool_call") { request.Capture.ToolCall(); request.CaptureFailure = null; }
            else if (Text(update?["content"]?["type"]) == "text" && Text(update?["content"]?["text"]) is { } text) request.Capture.Append(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            request.CaptureFailure = BoundError(e.Message);
        }
    }

    // Called under the ordered host state lock; only the bounded tail is kept before an
    // interruption, so the resulting report explicitly describes the capture as incomplete.
    void CaptureNativeUpdate(string session, JsonObject update)
    {
        var meta = update["_meta"] as JsonObject;
        meta?.Remove("gorynych/nativeReportFailure");
        var mark = Text(meta?[GorynychProtocol.MetaAgentTurn]);
        if (options.Adapter == "claude" && mark == "started" && live.Contains(session) &&
            !forwarded.Values.Any(f => f.SessionId == session && IsHistoryOperation(f.Method)) &&
            Text(meta?[GorynychProtocol.MetaOrigin]) is null && options.ReportStore is not null && options.NativeReportSession is not null)
        {
            try
            {
                var record = options.NativeReportSession(session);
                if (record is null) throw new InvalidOperationException("session metadata is unavailable");
                if (record is { Deleted: false, ReportToParent: true, ParentSessionId: { } parent } && record.Agent == options.Adapter)
                    nativeReports[session] = new NativeReport(session, parent, $"native:{options.HostId}:{seq + 1}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                var failure = BoundError("Native report admission failed: " + e.Message);
                Log($"{session}: {failure}");
                if (meta is not null) meta["gorynych/nativeReportFailure"] = failure;
            }
        }
        if (!nativeReports.TryGetValue(session, out var report)) return;
        var type = Text(update["sessionUpdate"]);
        if (type == "tool_call") report.Text.Clear();
        else if (type == "agent_message_chunk" && Text(update["content"]?["text"]) is { } text)
        {
            report.Text.Append(text);
            if (report.Text.Length > 2000)
            {
                var drop = report.Text.Length - 2000;
                if (drop < report.Text.Length && char.IsLowSurrogate(report.Text[drop])) drop++;
                report.Text.Remove(0, drop);
            }
        }
        if (mark != "ended") return;
        nativeReports.Remove(session);
        if (Text(meta?["gorynych/nativeTurnOutcome"]) == "cancelled" && report.CancelOrigin is { } origin)
        {
            var failure = PublishNativeReport(report, origin);
            if (failure is not null && meta is not null) meta["gorynych/nativeReportFailure"] = failure;
        }
    }

    string? PublishNativeReport(NativeReport report, string origin)
    {
        if (options.ReportStore is not { } store) return "Native report store is unavailable";
        try
        {
            var identity = new ReportIdentity(report.Key, report.Child, report.Parent, ReportCause.Native);
            var id = store.Reserve(identity).ReportId;
            using (var capture = store.OpenCapture(id))
            {
                var text = report.Text.ToString();
                if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
                if (text.Length > 0) capture.Append(text);
                capture.SealIncomplete("Native turn output may be incomplete", "cancelled:" + origin);
                store.Commit(id, capture);
            }
            store.AcknowledgeProducer(id);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            var failure = BoundError("Native interrupted report failed: " + e.Message);
            Log($"{report.Child}: {failure}");
            return failure;
        }
    }

    static string BoundReceiptField(string text)
    {
        const string suffix = " [truncated]"; const int limit = 64;
        if (Encoding.UTF8.GetByteCount(text) <= limit) return text;
        var output = new StringBuilder(); var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > limit - suffix.Length) break;
            output.Append(rune.ToString()); bytes += rune.Utf8SequenceLength;
        }
        return output.Append(suffix).ToString();
    }

    static string BoundError(string text)
    {
        const string suffix = " [truncated]";
        if (Encoding.UTF8.GetByteCount(text) <= ReportCapture.ErrorBytes) return text;
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > ReportCapture.ErrorBytes - suffix.Length) break;
            result.Append(rune.ToString()); bytes += rune.Utf8SequenceLength;
        }
        return result.Append(suffix).ToString();
    }

    Forwarded? CapturedTurn(string session)
    {
        lock (state)
            return forwarded.Values.FirstOrDefault(f => f.SessionId == session &&
                f.Method == AcpMethods.Agent.SessionPrompt && f.Capture is not null);
    }

    NativeReport? CapturedNativeTurn(string session)
    {
        lock (state) return nativeReports.GetValueOrDefault(session);
    }

    void MarkNativeCancel(NativeReport? report, string origin)
    {
        lock (state)
            if (report is not null && nativeReports.TryGetValue(report.Child, out var current) && ReferenceEquals(report, current))
                report.CancelOrigin = report.CancelOrigin is null || report.CancelOrigin == origin ? origin : "unknown";
    }

    void InterruptNativeReports()
    {
        lock (state)
        {
            foreach (var report in nativeReports.Values) PublishNativeReport(report, report.CancelOrigin ?? "service");
            nativeReports.Clear();
        }
    }

    void MarkCancel(Forwarded? turn, string origin)
    {
        lock (state)
            if (turn is not null && !turn.TerminalReceived && forwarded.Values.Contains(turn))
                turn.CancelOrigin = turn.CancelOrigin is null || turn.CancelOrigin == origin ? origin : "unknown";
    }

    void SealReport(Forwarded request, JsonObject response)
    {
        if (request.Capture is not { } capture) return;
        var error = response["error"] is { } nativeError ? BoundError(nativeError.ToJsonString()) : null;
        var outcome = ReportTerminalOutcome.From(response["result"], error is not null);
        if (outcome == "cancelled" && request.CancelOrigin is { } origin) outcome += ":" + origin;
        PeerProducerEvidence? peerEvidence = null;
        var meta = response["result"]?["_meta"] as JsonObject;
        var peer = meta?[GorynychProtocol.MetaPeerTerminal] as JsonObject;
        // This is meaningful only for the exact host-opened reservation and negotiated adapter.
        if (request.PeerRoute is { } route && peer is { Count: 6 } && outcome == "ended" && error is null &&
            Text(peer["sessionId"]) == route.Recipient && Text(peer["promptId"]) == route.PromptId &&
            Text(peer["sourceMessageId"]) == route.MessageId && Text(peer["nativeUuid"]) is { } uuid &&
            Text(peer["stream"]) is { } stream && peer.ContainsKey("acceptedMessageId") &&
            (peer["acceptedMessageId"] is null || Text(peer["acceptedMessageId"]) is not null))
        {
            var candidate = new PeerProducerEvidence(route.PromptId, uuid, stream, Text(peer["acceptedMessageId"]));
            if (ReportStore.IsValidPeerEvidence(candidate)) peerEvidence = candidate;
        }
        meta?.Remove(GorynychProtocol.MetaPeerTerminal);
        try
        {
            if (request.CaptureFailure is { } failure) capture.SealIncomplete(failure, outcome, error);
            else capture.Seal(outcome, error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            request.CaptureFailure = BoundError(e.Message);
        }
        finally
        {
            try { capture.Dispose(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { request.CaptureFailure = BoundError(e.Message); }
        }
        if (request.ReportId is { } id && options.ReportStore is { } reports)
        {
            try
            {
                options.BeforeProducerEvidence?.Invoke();
                reports.RecordProducerEvidence(id, options.HostId, outcome, error, request.CaptureFailure, request.CaptureFailure is null ? peerEvidence : null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { request.CaptureFailure = BoundError("Producer evidence could not be saved: " + e.Message); }
        }
    }

    // Live snapshots survive eviction from the bounded notification replay buffer.
    JsonObject SessionActivities() => new(live.Where(activities.ContainsKey)
        .Select(id => new KeyValuePair<string, JsonNode?>(id, activities[id].DeepClone())));

    static bool ActivityRunning(JsonObject activity) => (bool?)activity["agentTurn"] == true
        || Text(activity["foreground"]) is "running" or "requires_action"
        || (bool?)activity["backgroundHeld"] == true || (bool?)activity["backgroundKnownHeld"] == true;

    internal JsonObject Report()
    {
        lock (state)
        {
            var buffered = buffer.Select(b => b.SessionId).ToHashSet(StringComparer.Ordinal);
            var checks = new JsonObject();
            foreach (var (id, saved) in unloaded)
                if (!buffered.Contains(id) && dropped.GetValueOrDefault(id) == saved.Through)
                    checks[id] = new JsonObject { ["through"] = saved.Through, ["sha256"] = saved.Digest };
            var host = new JsonObject { ["unloaded"] = checks };
            ReportPilot(host);
            // Classify the exact set counted in this report under the same lock.
            // Keep the full request count for shutdown and unload guards.
            if (options.Ingress is not null && asked.Count > 0 && asked.Values.All(q =>
                    q.Message["params"] is JsonObject p &&
                    NativeHostRead.IsAsyncForm(options.Adapter, UpdateMetadata.Text(q.Message["method"]), p)))
                host["onlyAsyncForms"] = true;
            if (nativeWorkspaces.Count != 0)
            {
                var folders = new JsonObject();
                foreach (var (id, cwd) in nativeWorkspaces) folders[id] = cwd;
                host["nativeWorkspaces"] = folders;
            }
            return new JsonObject
            {
                ["sessions"] = new JsonArray(live.Select(s => (JsonNode)s).ToArray()),
                ["sessionStates"] = SessionConfigurations(),
                ["sessionActivities"] = SessionActivities(),
                ["turns"] = new JsonArray(forwarded.Where(f => f.Value.ExpectsTerminal && f.Value.SessionId is not null)
                    .Select(f => (JsonNode)new JsonObject { ["sessionId"] = f.Value.SessionId, ["turn"] = f.Key, ["promptId"] = f.Value.PromptId,
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaReportId] = f.Value.ReportId,
                            [GorynychProtocol.MetaHostTurnKind] = f.Value.TurnKind,
                            [GorynychProtocol.MetaReportDelivery] = f.Value.Delivery?.DeepClone() } }).ToArray()),
                ["buffered"] = new JsonArray(buffered.Select(s => (JsonNode)s).ToArray()),
                ["requests"] = asked.Count,
                ["_meta"] = new JsonObject
                {
                    [GorynychProtocol.CapHostReportNote] = new JsonObject { ["failure"] = noteReceiptFailure },
                    [GorynychProtocol.MetaHost] = host,
                },
                ["seq"] = seq,
            };
        }
    }

    /// <summary>
    /// Sends the connection what the conductor's journal lacks, after the cursor of each session,
    /// then makes it the conductor's connection and asks the agent's waiting questions on it again.
    /// </summary>
    async Task<JsonObject> ActivateAsync(Connection connection, JsonObject? after)
    {
        await sendGate.WaitAsync();
        try
        {
            if (connection.IsLost) throw new IOException("the connection went");
            List<Kept> replay;
            List<string> trimmed;
            List<Asked> questions;
            lock (state)
            {
                long Cursor(string sessionId) => after?[sessionId] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
                replay = buffer.Where(b => b.Seq > Cursor(b.SessionId)).ToList();
                trimmed = dropped.Where(d => d.Value > Cursor(d.Key)).Select(d => d.Key).ToList();
                questions = asked.Values.ToList();
            }
            foreach (var kept in replay)
                if (!await TryWriteLineAsync(connection, kept.Line)) throw new IOException("the connection went");
            // A current snapshot after history: a replayed old option update must not replace a
            // newer value returned by set_config_option while no conductor was connected.
            JsonObject snapshot;
            lock (state) snapshot = new JsonObject { ["sessionStates"] = SessionConfigurations(), ["sessionActivities"] = SessionActivities(),
                ["_meta"] = new JsonObject { [GorynychProtocol.CapHostReportNote] = new JsonObject { ["failure"] = noteReceiptFailure } } };
            // Bind a possible background retake to this connection's
            // actual replay, before any client of the new service can open.
            if (options.Ingress is { } ingress)
                foreach (var prior in ingress.CompletedBoundaries())
                {
                    if (NativeHostRead.HasBackground(snapshot["sessionActivities"]?[prior.Root]))
                        connection.ReturnedBackgrounds.Add(prior.Root, prior);
                    else connection.ReturnedTabs.Add(prior.Root, prior);
                }
            if (!await TryWriteAsync(connection, Notification(GorynychProtocol.MethodHostState, snapshot)))
                throw new IOException("the connection went");
            current = connection;
            if (options.Shadow is { } shadow)
            {
                shadow.Current = null;
                if (connection.WantsShadow)
                {
                    var subscription = new NativeHostShadow.Subscription();
                    shadow.Current = subscription;
                    _ = subscription.DrainAsync(sample => TryWriteAsync(connection,
                        Notification(GorynychProtocol.MethodHostState, new JsonObject
                        {
                            ["_meta"] = new JsonObject { [NativeHostShadow.Key] = sample },
                        })), connection.Lost.Token);
                }
            }
            lock (state) { claudeObservations.Clear(); idleEligibility.Clear(); idleAdmissions.Clear(); aloneSince = long.MaxValue; }
            foreach (var question in questions) await AskAsync(connection, question);
            connection.Activated.TrySetResult();
            Log($"a conductor took the host: {replay.Count} updates sent again, {questions.Count} questions asked again");
            return new JsonObject
            {
                ["replayed"] = replay.Count,
                ["trimmed"] = new JsonArray(trimmed.Select(s => (JsonNode)s).ToArray()),
            };
        }
        finally
        {
            sendGate.Release();
        }
    }

    // A one-shot wakeup carries no updates or authority. The conductor
    // fetches the next range using the cursor it actually consumed.
    async Task AnnounceNativeChangeAsync(Connection connection, string root, Task<bool> signal)
    {
        try
        {
            if (await signal.WaitAsync(connection.Lost.Token))
                await TryWriteAsync(connection, Notification(GorynychProtocol.MethodHostState, NativeHostRead.Change(root)));
        }
        catch (OperationCanceledException) when (connection.IsLost) { }
        finally { options.Ingress!.Disarm(root, signal); }
    }

    async Task LostAsync(Connection connection)
    {
        Drop(connection);
        if (ended.Task.IsCompleted) return;
        bool wasCurrent;
        await sendGate.WaitAsync();
        try
        {
            wasCurrent = current == connection;
            if (wasCurrent)
            {
                current = null;
                if (options.Shadow is { } shadow) shadow.Current = null;
                lock (state) { claudeObservations.Clear(); idleEligibility.Clear(); idleAdmissions.Clear(); }
            }
        }
        finally
        {
            sendGate.Release();
        }
        if (!wasCurrent) return; // one that never got through its handshake: the attempt goes on
        lock (state) aloneSince = Stopwatch.GetTimestamp();
        Log("lost the conductor; waiting for the next one");
        StartReconnecting();
    }

    // ---------------------------------------------------------------- writing

    JsonObject WithHostMeta(JsonObject result, Connection connection, bool reattached)
    {
        var meta = result["_meta"] as JsonObject ?? [];
        // Capability belongs to the host implementation, not the wrapped adapter.
        var peerAdapter = meta[GorynychProtocol.CapPeerTerminalAdapter] is JsonValue pv && pv.TryGetValue<bool>(out var ps) && ps;
        meta.Remove(GorynychProtocol.CapPeerTerminalAdapter);
        meta.Remove(GorynychProtocol.CapPeerTerminalReceiver);
        meta.Remove(GorynychProtocol.CapHostPeerTerminal);
        if (options.PeerTerminal && (options.Adapter is "claude" or "codex" or "claude-acp" or "omp") && options.ReportStore is not null && peerAdapter)
            meta[GorynychProtocol.CapHostPeerTerminal] = true;
        meta.Remove(GorynychProtocol.CapHostBackgroundEvidence);
        meta.Remove(GorynychProtocol.CapHostCodexProvisionalIdle);
        meta.Remove(GorynychProtocol.CapHostClaudePromptObservation);
        var claudeObservation = meta[GorynychProtocol.CapClaudePromptObservation] is JsonValue co && co.TryGetValue<bool>(out var cs) && cs;
        meta.Remove(GorynychProtocol.CapClaudePromptObservation);
        if (options.Adapter == "claude" && connection.AcceptsClaudeObservation && claudeObservation) meta[GorynychProtocol.CapHostClaudePromptObservation] = true;
        var adapterIdle = meta[GorynychProtocol.CapCodexIdleAdapter] is JsonValue v && v.TryGetValue<bool>(out var supported) && supported;
        meta.Remove(GorynychProtocol.CapCodexIdleAdapter);
        if (options.Adapter == "codex" && ((connection.AcceptsIdle && adapterIdle) || options.FilterCodexIdleForTests)) meta[GorynychProtocol.CapHostCodexProvisionalIdle] = true;
        if (options.Adapter == "claude") meta[GorynychProtocol.CapHostBackgroundEvidence] = true;
        meta[GorynychProtocol.MetaHost] = new JsonObject
        {
            ["hostId"] = options.HostId, ["link"] = GorynychProtocol.HostLinkVersion, ["reattached"] = reattached,
            ["unloadDigest"] = true,
        };
        if (options.ReportStore is not null) meta[GorynychProtocol.MetaReportCapture] = new JsonObject { ["supported"] = true };
        if (options.Adapter == "claude" && options.ReportStore is not null && options.NativeReportSession is not null) meta["gorynych/nativeTurnReports"] = true;
        if (options.ReportStore is not null && options.Generation is not null &&
            (bool?)result["_meta"]?[GorynychProtocol.CapReportNote] == true)
            meta[GorynychProtocol.CapHostReportNote] = new JsonObject { ["supported"] = true,
                ["durableRouting"] = (bool?)result["_meta"]?[GorynychProtocol.CapReportNoteAck] == true };
        result["_meta"] = meta;
        return result;
    }

    async Task WriteToAgentAsync(JsonObject message, Action? written = null, bool ordered = false, Func<bool>? beforeWrite = null)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(Wire) + "\n");
        if (ordered) options.OrderedWriteWaitingForTests?.Invoke();
        await agentGate.WaitAsync();
        try
        {
            if (ordered) await sendGate.WaitAsync();
            try
            {
                if (stopping.IsCancellationRequested || beforeWrite?.Invoke() == false) return;
                await agent.Output.WriteAsync(bytes);
                await agent.Output.FlushAsync();
                written?.Invoke();
            }
            finally { if (ordered) sendGate.Release(); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException or InvalidOperationException)
        {
            ended.TrySetResult(0); // the agent is gone
        }
        finally
        {
            agentGate.Release();
        }
    }

    static Task<bool> TryWriteAsync(Connection connection, JsonObject message) => TryWriteLineAsync(connection, message.ToJsonString(Wire));

    static async Task<bool> TryWriteLineAsync(Connection connection, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        try
        {
            await connection.WriteGate.WaitAsync(connection.Lost.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            await connection.Output.WriteAsync(bytes, connection.Lost.Token);
            await connection.Output.FlushAsync(connection.Lost.Token);
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or NotSupportedException or InvalidOperationException)
        {
            connection.Lost.Cancel();
            return false;
        }
        finally
        {
            connection.WriteGate.Release();
        }
    }

    static void Drop(Connection connection)
    {
        connection.Lost.Cancel();
        connection.Gone.TrySetResult();
        try { connection.Output.Dispose(); } catch { }
        try { connection.Input.Dispose(); } catch { }
    }

    static JsonObject Notification(string method, JsonObject @params) => new() { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params };

    static JsonObject Response(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static bool TryId(JsonNode? id, out long value)
    {
        value = 0;
        return id is JsonValue v && (v.TryGetValue(out value) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out value)));
    }

    void Log(string message) => options.Log?.Invoke($"host {options.Adapter} {options.HostId}: {message}");

    /// <summary>A session's notification as the host sent it, kept for a conductor that comes back.</summary>
    sealed record Kept(long Seq, string SessionId, string Line);

    sealed class IdleEligibility(Connection owner, string prompt, string nativeTurn)
    {
        public Connection Owner { get; } = owner;
        public string Prompt { get; } = prompt;
        public string NativeTurn { get; } = nativeTurn;
        public bool Seen; public bool Revoked; public long Epoch; public long Revision;
        public JsonObject Frame(string session, string state) => new() { ["_meta"] = new JsonObject { ["sessionId"] = session,
            ["promptId"] = Prompt, ["nativeTurnId"] = NativeTurn, ["turnEpoch"] = Epoch, ["ingressRevision"] = Revision, ["state"] = state } };
    }

    /// <summary>A conductor's request on its way to the agent.</summary>
    sealed class Forwarded
    {
        public required Connection Connection { get; init; }
        public required JsonNode ConductorId { get; init; }
        public required string Method { get; init; }
        // A delegated v2 prompt reply reports insertion or a retained ID.
        // Its lifetime says nothing about the foreground turn.
        public bool ReceiptOnly { get; init; }
        // Only a journalled turn needs a synthetic acceptance before its terminal.
        public bool JournalsSteer { get; init; }
        public bool ViewerClose { get; init; }
        public PilotStart? Pilot { get; init; }
        public string? FollowWorkspace { get; init; }
        public NativeIngress.Cursor? NativeInput { get; init; }
        public bool ExpectsTerminal => Method == AcpMethods.Agent.SessionPrompt && !ReceiptOnly;
        public string? SessionId { get; init; }
        public string? PromptId { get; init; }
        public long? IdleAdmission { get; init; }
        public (long Through, string Digest)? Unload { get; init; }
        public long? ClaudeObservationAdmission { get; init; }
        public long ClaudeObservationEpoch { get; init; }
        public string? ReportId { get; init; }
        public PeerTurnIdentity? PeerRoute { get; init; }
        public string? NoteStatusReport { get; init; }
        public string? NoteAttempt { get; init; }
        public string? NoteDigest { get; init; }
        public string? NoteAckUuid { get; init; }
        public long? NoteAckRevision { get; init; }
        public JsonObject? Delivery { get; init; }
        public string TurnKind { get; init; } = "unknown";
        public ReportCapture? Capture { get; set; }
        public bool RequireBoundCapture { get; init; }
        public string? CaptureFailure { get; set; }
        public string? CancelOrigin { get; set; }
        public bool TerminalReceived { get; set; }
        public string? ModeId { get; init; }
        public string? ModelId { get; init; }

        /// <summary>For a steer: the service message ID under which its content is journaled and kept natively.</summary>
        public string? MessageId { get; init; }

        /// <summary>For a steer: the conductor's internal sender token, kept with the acceptance.</summary>
        public string? SteerOrigin { get; init; }

        /// <summary>Trusted mailbox provenance for replaying an accepted steer.</summary>
        public JsonObject? SteerMailboxMeta { get; init; }

        /// <summary>For a steer: its content, kept so the next conductor journals what was accepted.</summary>
        public JsonArray? Prompt { get; init; }
    }

    /// <summary>A question of the agent's no conductor has answered yet.</summary>
    sealed class Asked
    {
        public required JsonNode AgentId { get; init; }
        public required JsonObject Message { get; init; }
        public Connection? Connection { get; set; }
        public long? ConductorId { get; set; }
    }

    sealed class Connection(long number, Stream input, Stream output)
    {
        public long Number { get; } = number;
        public Stream Input { get; } = input;
        public Stream Output { get; } = output;
        public SemaphoreSlim WriteGate { get; } = new(1, 1);
        public CancellationTokenSource Lost { get; } = new();
        public TaskCompletionSource Activated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long NextAsk;
        public bool AcceptsIdle;
        public bool WantsShadow;
        public readonly Dictionary<string, PilotAnswer> PilotCreations = new(StringComparer.Ordinal);
        public readonly Dictionary<string, NativeIngress.Cursor> ReturnedTabs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, NativeIngress.Cursor> ReturnedBackgrounds = new(StringComparer.Ordinal);
        public bool AcceptsClaudeObservation;
        public long ClaudeObservationEpoch;
        public bool IsLost => Lost.IsCancellationRequested;
    }
}
