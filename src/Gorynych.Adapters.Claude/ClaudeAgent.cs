using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Adapters.Claude;

public sealed class ClaudeAdapterOptions
{
    /// <summary>Where the adapter keeps per-session launch files and its session list.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>How Claude Code is driven: headless (<c>claude -p</c>, the default) or the TUI in a pseudo console.</summary>
    public ClaudeTransport Transport { get; init; } = ClaudeTransport.Headless;

    /// <summary>The <c>claude</c> executable; found on PATH when null.</summary>
    public string? Executable { get; init; }

    /// <summary>Passed as <c>--model</c> when set (for example <c>haiku</c>), unless the person picks a model.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Passed as <c>--permission-mode</c> unless the person picks a mode. <c>default</c> makes Claude
    /// ask, which becomes an ACP approval; a global <c>defaultMode: auto</c> would otherwise decide
    /// by itself. Never Full access (<c>bypassPermissions</c>): that is only the person's own pick, and
    /// is taken as <c>default</c> here.
    /// </summary>
    public string PermissionMode { get; init; } = "default";

    /// <summary>
    /// The command that runs the <c>gorynych</c> server for the live-note path: the TUI's development
    /// channel, or the reply route of a headless session; null for none.
    /// </summary>
    public IReadOnlyList<string>? ChannelServerCommand { get; init; }

    /// <summary>
    /// TUI only: whether Claude may be started with development channels, which makes Claude Code
    /// show a notice the adapter confirms on each launch. <see cref="ChannelConsent.Ask"/> asks the
    /// person once and keeps the answer in <c>channels.json</c> of <see cref="DataDirectory"/>.
    /// </summary>
    public ChannelConsent Channels { get; init; } = ChannelConsent.Ask;

    /// <summary>
    /// How long a launch may take: the TUI's first prompt, or a headless <c>initialize</c>, and then its
    /// first <c>system/init</c> (once its MCP servers are up), before which silence is no stall.
    /// </summary>
    public int StartupTimeoutSeconds { get; init; } = 90;

    /// <summary>
    /// TUI: when a launch that has not reached its prompt is given up; by default after
    /// <see cref="StartupTimeoutSeconds"/>. Tests give a condition on the screen (its tail) instead of a time.
    /// </summary>
    internal Func<Func<string>, CancellationToken, Task>? GiveUpStartup { get; init; }

    /// <summary>Tests: awaited just before a launch's <c>initialize</c>, to hold a startup a steer can race.</summary>
    internal Func<Task>? BeforeStartup { get; init; }

    public int PasteEnterDelayMs { get; init; } = 400;

    /// <summary>Headless: how long a closed Claude may take to exit before its process tree is killed.</summary>
    public int CloseTimeoutMs { get; init; } = 5000;

    /// <summary>Headless: how long after an interrupt Claude may take to end the turn before its process is stopped.</summary>
    public int InterruptGraceMs { get; init; } = 5000;

    /// <summary>Headless: how long Claude may stay silent with messages waiting and no turn running before they count as dropped.</summary>
    public int StallMs { get; init; } = 30_000;

    // Per-session process-local report receipt bound; tests can exercise backpressure.
    internal int ReportNoteLedgerLimit { get; init; } = 256;
    internal int ReportNoteGlobalLimit { get; init; } = 4096;
    internal int GuardedReceiptLimitForTests { get; init; } = 64;
    internal Func<Task>? BeforeGuardedWriteForTests { get; init; }
    internal Func<Task>? AfterReportNoteWrite { get; init; }
    /// <summary>Allow the enclosing host to negotiate private read-only prompt observations.</summary>
    public bool HostedPromptObservation { get; init; }
    public bool HostedCompletionGuarded { get; init; }
    public bool HostedPeerTerminal { get; init; }
    internal Func<JsonObject, JsonObject>? PeerTerminalWireOverrideForTests { get; init; }
    internal Action<ClaudePeerReplyWitness>? PeerReplyWitnessForTests { get; init; }
    internal Action<ClaudePeerTerminalEvidence>? PeerTerminalForTests { get; init; }
    internal bool DisableForceKillForTests { get; init; }
    internal Action<ClaudeProcess>? NativeProcessStartedForTests { get; init; }

    /// <summary>Headless, for tests: awaited before a cancel's interrupt takes the input.</summary>
    public Func<Task>? BeforeInterrupt { get; init; }

    /// <summary>Claude's <c>projects</c> folder, where transcripts are; null for Claude's own default. For tests.</summary>
    public string? ProjectsDirectory { get; init; }

    /// <summary>Claude's state file that records trusted folders; null for Claude's own default. For tests.</summary>
    public string? ClaudeStatePath { get; init; }

    /// <summary>Keeps the raw terminal output of each TUI launch in the session folder, for diagnosis.</summary>
    public bool KeepTerminalLog { get; init; } = true;

    /// <summary>
    /// Headless: with no kept model catalog, fetch one at start from a Claude launched only for its
    /// <c>initialize</c> (no prompt, no session saved), so the selectors show before any session runs.
    /// </summary>
    public bool FetchCatalog { get; init; } = true;

    /// <summary>For tests: awaited at the start of the background catalog fetch, before Claude launches.</summary>
    internal Func<Task>? CatalogFetchStarted { get; init; }

    /// <summary>
    /// Advertises native title generation to the service (<c>gorynych/autoTitle</c>) for the headless
    /// transport. The service turns it on; an adapter constructed by a harness or a test keeps it off.
    /// </summary>
    public bool AutoTitle { get; init; }

    /// <summary>How long an isolated title request may take before its process is stopped and the title dropped.</summary>
    public TimeSpan TitleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The first-prompt bytes a title request may carry, cut without splitting a character.</summary>
    public int TitleInputBytes { get; init; } = 2000;

    /// <summary>The longest generated title kept, in characters.</summary>
    public int TitleMaxChars { get; init; } = 60;

    public Action<string>? Log { get; init; }
}

/// <summary>
/// The ACP agent face of the Claude adapter. Runs in the service process and talks ACP over
/// an in-memory link, so moving it into its own process later means only wrapping it.
/// </summary>
internal sealed class ClaudeAgent : IAsyncDisposable
{
    readonly ClaudeAdapterOptions options;
    readonly JsonRpcConnection rpc;
    readonly ClaudeStateStore state;
    readonly ConcurrentDictionary<string, IClaudeSession> sessions = new(StringComparer.Ordinal);
    // An adapter-wide hard bound also retains unresolved facts when a session is closed.
    readonly Lock reportNoteIndexGate = new();
    readonly Dictionary<string, (string Session, ReportNoteAttempt Attempt)> reportNoteOwners = new(StringComparer.Ordinal);
    // Retired receipts contain bounded facts, not note bodies. Unresolved late
    // contradictions cannot be evicted; capacity then applies backpressure.
    readonly Dictionary<string, (string Session, ReportNoteAttempt Attempt)> reportNoteRetired = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> retiredByUuid = new(StringComparer.Ordinal);
    readonly Queue<string> retiredOrder = new();
    internal ReportNoteAttempt? FindRetiredReportNote(string uuid, string session)
    {
        lock (reportNoteIndexGate)
        {
            if (!retiredByUuid.TryGetValue(uuid, out var attempt) || !reportNoteRetired.TryGetValue(attempt, out var found) || found.Session != session) return null;
            lock (found.Attempt) found.Attempt.ObserverReferences++;
            return found.Attempt;
        }
    }
    internal (bool Ack, JsonObject? Snapshot) AcknowledgeReportNote(string attempt, string session, string report, string uuid, long revision)
    {
        lock (reportNoteIndexGate)
        {
            var retired = reportNoteRetired.TryGetValue(attempt, out var owner);
            if (!retired && !reportNoteOwners.TryGetValue(attempt, out owner)) return (false, null);
            if (owner.Session != session || owner.Attempt.ReportId != report || owner.Attempt.Uuid != uuid || !owner.Attempt.HostTracking)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note ACK identity does not match");
            var receipt = owner.Attempt;
            lock (receipt)
            {
                var snapshot = receipt.Receipt();
                var facts = snapshot["_meta"]![GorynychProtocol.MetaReportNote]!;
                if ((long?)facts["revision"] != revision || !receipt.Resolved || receipt.NotificationDirty || receipt.ObserverReferences != 0)
                    return (false, snapshot);
                if (retired) return (true, snapshot);
                var capacity = Math.Max(1, options.ReportNoteGlobalLimit);
                var scans = retiredOrder.Count;
                while (reportNoteRetired.Count >= capacity && scans-- > 0)
                {
                    var oldest = retiredOrder.Dequeue();
                    if (!reportNoteRetired.TryGetValue(oldest, out var candidate)) continue;
                    lock (candidate.Attempt)
                    {
                        if (!candidate.Attempt.Resolved || candidate.Attempt.NotificationActive || candidate.Attempt.NotificationDirty || candidate.Attempt.ObserverReferences != 0)
                        { retiredOrder.Enqueue(oldest); continue; }
                    }
                    reportNoteRetired.Remove(oldest); retiredByUuid.Remove(candidate.Attempt.Uuid);
                }
                if (reportNoteRetired.Count >= capacity) return (false, snapshot);
                reportNoteOwners.Remove(attempt); reportNoteRetired.Add(attempt, owner);
                retiredByUuid.Add(uuid, attempt); retiredOrder.Enqueue(attempt);
                return (true, snapshot);
            }
        }
    }
    // Ledger absence is only a release fact, never evidence of non-delivery or permission to resend.
    internal bool ReportNoteLedgerDoesNotRetain(string attempt, string uuid)
    {
        lock (reportNoteIndexGate)
            return !reportNoteOwners.ContainsKey(attempt) && !reportNoteRetired.ContainsKey(attempt) &&
                !reportNoteOwners.Values.Any(x => x.Attempt.Uuid == uuid) && !retiredByUuid.ContainsKey(uuid);
    }
    internal ReportNoteAttempt? FindReportNote(string attempt, string session)
    {
        lock (reportNoteIndexGate)
        {
            if (!reportNoteOwners.TryGetValue(attempt, out var owner) && !reportNoteRetired.TryGetValue(attempt, out owner)) return null;
            if (owner.Session != session) throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note attempt ID belongs to another session");
            return owner.Attempt;
        }
    }
    internal bool ClaimReportNote(string attempt, string session, ReportNoteAttempt receipt)
    {
        lock (reportNoteIndexGate)
        {
            if (reportNoteOwners.ContainsKey(attempt) || reportNoteRetired.ContainsKey(attempt)) throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note attempt ID is already retained");
            if (reportNoteOwners.Count >= Math.Max(1, options.ReportNoteGlobalLimit)) return false;
            reportNoteOwners.Add(attempt, (session, receipt));
            return true;
        }
    }
    internal void ReleaseReportNote(string attempt, string session)
    {
        lock (reportNoteIndexGate)
            if (reportNoteOwners.TryGetValue(attempt, out var owner) && owner.Session == session) reportNoteOwners.Remove(attempt);
    }

    readonly ConcurrentDictionary<string, long> cancelledAt = new(StringComparer.Ordinal);
    /// <summary>Each open session's last transcript mark (a catch-up's or a turn end's): the next turn end reads on from it.</summary>
    readonly ConcurrentDictionary<string, string> marks = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, TranscriptHistory.ReplayState> replayStates = new(StringComparer.Ordinal);
    readonly ChannelConsentStore consent;
    readonly ClaudeTrust trust;
    readonly ClaudeCatalogStore catalogStore;
    readonly CancellationTokenSource lifetime = new();
    internal SemaphoreSlim TitleGenerationGate { get; } = new(1, 1);
    Task? fetching;
    readonly ConcurrentDictionary<string, Lazy<Task>> trustQuestions = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Lazy<Task>> taskPrimes = new(StringComparer.Ordinal);
    readonly Lock consentGate = new();
    string? consentAsking; // the session whose development-channels question is open
    HookServer? hooks;

    public ClaudeAgent(ClaudeAdapterOptions options, JsonRpcConnection rpc)
    {
        this.options = options;
        this.rpc = rpc;
        state = new ClaudeStateStore(Path.Combine(options.DataDirectory, "sessions.json"), options.Log);
        consent = new ChannelConsentStore(Path.Combine(options.DataDirectory, "channels.json"), options.Log);
        trust = new ClaudeTrust(Path.Combine(options.DataDirectory, "trusted.json"), options.ClaudeStatePath, options.Log);
        catalogStore = new ClaudeCatalogStore(Path.Combine(options.DataDirectory, "catalog.json"), options.Log);
        Catalog = catalogStore.Load();
        Channel = options.ChannelServerCommand is { Count: > 0 } command ? new ChannelHost(command) : null;
        rpc.RequestHandler = HandleAsync;
        rpc.RequestArrived = OnRequestArrived;
        rpc.RequestDone = OnRequestDone;
        rpc.NotificationHandler = OnNotificationAsync;
        rpc.Log = Log;
    }

    sealed record Arrival(HeadlessSession Session, long Sequence, bool Ordered);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonRpcRequest, Arrival> arrivals = new();

    /// <summary>The stream's order of a prompt or steer is registered before its handler runs, so a steer behind a prompt waits for it and a cancel behind both waits for them.</summary>
    void OnRequestArrived(JsonRpcRequest request)
    {
        var ordered = request.Method is AcpMethods.Agent.SessionPrompt or GorynychProtocol.MethodSteering;
        if (!ordered && request.Method is not (GorynychProtocol.MethodNote or GorynychProtocol.MethodOpinion or GorynychProtocol.MethodReportNote)) return;
        if ((string?)request.Params?["sessionId"] is not { } id || !sessions.TryGetValue(id, out var session) || session is not HeadlessSession headless) return;
        headless.ObserveInputArrival();
        if (ordered) headless.NoteArrival(request.Sequence);
        arrivals.AddOrUpdate(request, new Arrival(headless, request.Sequence, ordered));
    }

    void OnRequestDone(JsonRpcRequest request)
    {
        if (arrivals.TryGetValue(request, out var arrival))
        {
            arrivals.Remove(request);
            if (arrival.Ordered) arrival.Session.AdmitArrival(arrival.Sequence);
            arrival.Session.ObserveInputDone();
        }
    }

    public ChannelHost? Channel { get; }

    bool Headless => options.Transport == ClaudeTransport.Headless;
    bool negotiatedPromptObservation;
    bool negotiatedPeerTerminal;
    bool negotiatedCompletionGuarded;
    readonly Lock guardedReceiptGate = new();
    readonly Dictionary<string, string> guardedReceiptOwners = new(StringComparer.Ordinal);
    internal bool TryReserveGuardedReceipt(string attempt, string session)
    {
        lock (guardedReceiptGate)
        {
            if (guardedReceiptOwners.Count >= 1024 || guardedReceiptOwners.ContainsKey(attempt)) return false;
            guardedReceiptOwners.Add(attempt, session); return true;
        }
    }

    internal bool GuardedReservationAbsent(string attempt)
    {
        lock (guardedReceiptGate) return !guardedReceiptOwners.ContainsKey(attempt);
    }

    internal void ReleaseGuardedReservation(string attempt, string session)
    {
        lock (guardedReceiptGate)
            if (guardedReceiptOwners.TryGetValue(attempt, out var owner) && owner == session) guardedReceiptOwners.Remove(attempt);
    }

    /// <summary>
    /// Claude's model catalog: kept from an earlier run (<c>catalog.json</c>), fetched at start, or from
    /// the latest headless launch's <c>initialize</c>; empty until one of them brings it.
    /// </summary>
    public IReadOnlyList<ClaudeModel> Catalog { get; private set; } = [];

    public async Task StartAsync()
    {
        hooks = await HookServer.StartAsync(OnHttpAsync);
        if (Channel is not null) Channel.BaseUrl = hooks.BaseUrl;
        Log($"claude adapter ({(Headless ? "headless" : "TUI")}): loopback server at {hooks.BaseUrl}");
        rpc.Start();
        // In the background: neither the service's start nor session/new waits for it.
        if (Headless && Catalog.Count == 0 && options.FetchCatalog) fetching = Task.Run(() => FetchCatalogAsync(lifetime.Token));
    }

    public string HookUrl(string sessionId, string token) => $"{hooks!.BaseUrl}/hook/{sessionId}/{token}";

    public void Log(string message) => options.Log?.Invoke(message);

    // ---------------------------------------------------------------- ACP

    async Task<JsonNode?> HandleAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if ((string?)request.Params?["sessionId"] is { } nativeTarget && nativeTarget.StartsWith("claude-subagent:", StringComparison.Ordinal))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "Native subagent sessions cannot be opened or controlled directly.");
        switch (request.Method)
        {
            case AcpMethods.Agent.Initialize:
            {
                negotiatedPeerTerminal = Headless && options.HostedPeerTerminal &&
                    request.Params?["_meta"]?[GorynychProtocol.CapPeerTerminalReceiver] is JsonValue peer && peer.TryGetValue<bool>(out var enabledPeer) && enabledPeer;
                negotiatedPromptObservation = Headless && options.HostedPromptObservation &&
                    request.Params?["_meta"]?[GorynychProtocol.CapClaudeObservationReceiver] is JsonValue observation && observation.TryGetValue<bool>(out var accepted) && accepted;
                negotiatedCompletionGuarded = Headless && options.HostedCompletionGuarded &&
                    request.Params?["_meta"]?[GorynychProtocol.CapCompletionGuardedReceiver] is JsonValue guard && guard.TryGetValue<bool>(out var guarded) && guarded;
                ClientHasForms = request.ParamsAs<InitializeRequest>().ClientCapabilities?.Elicitation?.Form is not null;
                ClientHasSubagents = Headless && request.ParamsAs<InitializeRequest>().ClientCapabilities?.Subagents is not null;
                ClientMarksSubagentLive = request.Params?["_meta"]?[GorynychProtocol.MetaSubagentLiveState] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;
                var initialization = AcpJson.ToNode(new InitializeResponse
                {
                    ProtocolVersion = AcpMethods.ProtocolVersion,
                    AgentInfo = new Implementation
                    {
                        Name = "claude-code",
                        Title = Headless ? "Claude Code" : "Claude Code (interactive)",
                        Version = "gorynych-adapter",
                    },
                    AgentCapabilities = new AgentCapabilities
                    {
                        LoadSession = false,
                        PromptCapabilities = new PromptCapabilities { Image = Headless, Audio = false, EmbeddedContext = false },
                        SessionCapabilities = new SessionCapabilities
                        {
                            List = new SessionListCapabilities(),
                            Resume = new SessionResumeCapabilities(),
                            Close = new SessionCloseCapabilities(),
                            // append only: --append-system-prompt adds to Claude Code's own prompt
                            SystemPrompt = new SessionSystemPromptCapabilities(),
                        },
                        Meta = new JsonObject
                        {
                            // It replays a session's transcript after the last entry the service saw (TranscriptHistory).
                            [GorynychProtocol.CapReplayFrom] = true,
                            // Headless sessions write Claude's own title through rename_session.
                            [GorynychProtocol.CapSetTitle] = Headless,
                            // Headless Claude writes no ai-title, so the service may ask for one.
                            [GorynychProtocol.CapAutoTitle] = Headless && options.AutoTitle,
                        },
                    },
                    AuthMethods = [],
                    // The shared steering extension: headless only. The TUI queues typed input, not
                    // an ACP steer, so it says false rather than leaving clients to probe.
                    Meta = new JsonObject
                    {
                        [GorynychProtocol.MetaSteering] = new JsonObject { ["supported"] = Headless },
                        [GorynychProtocol.CapReportNote] = Headless && Channel is not null,
                        [GorynychProtocol.CapReportNoteAck] = Headless && Channel is not null,
                        [GorynychProtocol.CapClaudePromptObservation] = negotiatedPromptObservation,
                        [GorynychProtocol.CapPeerTerminalAdapter] = negotiatedPeerTerminal,
                    },
                })!;
                if (negotiatedCompletionGuarded) initialization["_meta"]![GorynychProtocol.CapCompletionGuardedAdapter] = true;
                return initialization;
            }
            case GorynychProtocol.MethodCompletionGuardedSubmit:
            case GorynychProtocol.MethodCompletionGuardedStatus:
            case GorynychProtocol.MethodCompletionGuardedAck:
            case GorynychProtocol.MethodCompletionGuardedAbort:
            case GorynychProtocol.MethodCompletionGuardedRetire:
            {
                if (!negotiatedCompletionGuarded || request.Params?["_meta"] is not JsonObject meta ||
                    meta["sessionId"] is not JsonValue sessionNode || !sessionNode.TryGetValue<string>(out var guardedSession) ||
                    meta["attemptId"] is not JsonValue attemptNode || !attemptNode.TryGetValue<string>(out var guardedAttempt) ||
                    !sessions.TryGetValue(guardedSession, out var target) || target is not HeadlessSession guardedHeadless)
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, "Guarded bridge unavailable");
                var prompt = (string?)meta["promptId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing prompt");
                var uuid = (string?)meta["nativeUuid"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing UUID");
                var stream = (string?)meta["stream"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing stream");
                var revision = (long?)meta["observationRevision"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing revision");
                var digest = (string?)meta["digest"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing digest");
                var witness = new HeadlessSession.PromptObservation(guardedSession, prompt, uuid, stream, revision);
                if (request.Method == GorynychProtocol.MethodCompletionGuardedSubmit)
                {
                    var text = (string?)meta["text"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing text");
                    var actualDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
                    if (actualDigest != digest) throw new JsonRpcException(JsonRpcException.InvalidRequest, "Digest mismatch");
                    await guardedHeadless.SubmitGuardedReceiptAsync(witness, guardedAttempt, text, TimeSpan.FromSeconds(10), ct);
                }
                if (request.Method == GorynychProtocol.MethodCompletionGuardedAbort)
                {
                    var verdict = guardedHeadless.AbortGuardedForBridge(guardedAttempt, witness, digest);
                    return new JsonObject { ["_meta"] = new JsonObject { ["state"] = verdict.State, ["revision"] = verdict.Revision, ["attemptId"] = guardedAttempt,
                        ["sessionId"] = witness.SessionId, ["promptId"] = witness.PromptId, ["witnessUuid"] = witness.NativeUuid,
                        ["stream"] = witness.Stream, ["observationRevision"] = witness.IngressRevision, ["digest"] = digest } };
                }
                if (request.Method == GorynychProtocol.MethodCompletionGuardedRetire)
                {
                    if (meta["receiptRevision"] is not JsonValue retireValue || !retireValue.TryGetValue<long>(out var retireRevision) || retireRevision < 0 ||
                        !guardedHeadless.RetireGuardedReceiptForBridge(guardedAttempt, witness, digest, retireRevision))
                        return new JsonObject { ["_meta"] = new JsonObject { ["state"] = "unknown" } };
                    return new JsonObject { ["_meta"] = new JsonObject { ["state"] = "retired", ["attemptId"] = guardedAttempt,
                        ["revision"] = retireRevision, ["sessionId"] = witness.SessionId, ["promptId"] = witness.PromptId,
                        ["witnessUuid"] = witness.NativeUuid, ["stream"] = witness.Stream, ["observationRevision"] = witness.IngressRevision, ["digest"] = digest } };
                }
                if (request.Method == GorynychProtocol.MethodCompletionGuardedAck)
                {
                    if (meta["receiptRevision"] is not JsonValue ackValue || !ackValue.TryGetValue<long>(out var ackRevision) || ackRevision < 0 ||
                        !guardedHeadless.ReleaseGuardedReceiptForBridge(guardedAttempt, witness, digest, ackRevision))
                        return new JsonObject { ["_meta"] = new JsonObject { ["state"] = "unknown" } };
                    return new JsonObject { ["_meta"] = new JsonObject { ["state"] = "acknowledged", ["attemptId"] = guardedAttempt,
                        ["nativeUuid"] = Guid.ParseExact(guardedAttempt, "N").ToString("D"), ["revision"] = ackRevision,
                        ["sessionId"] = witness.SessionId, ["promptId"] = witness.PromptId, ["witnessUuid"] = witness.NativeUuid,
                        ["stream"] = witness.Stream, ["observationRevision"] = witness.IngressRevision, ["digest"] = digest } };
                }
                var matched = guardedHeadless.GuardedReceiptForBridge(guardedAttempt, witness, digest);
                var receipt = matched?.Snapshot;
                return new JsonObject { ["_meta"] = receipt is null ? new JsonObject { ["state"] = "unknown" } : new JsonObject {
                    ["state"] = "receipt", ["attemptId"] = receipt.AttemptId, ["nativeUuid"] = receipt.NativeUuid,
                    ["sessionId"] = matched!.Value.Witness.SessionId, ["promptId"] = matched.Value.Witness.PromptId,
                    ["witnessUuid"] = matched.Value.Witness.NativeUuid, ["stream"] = matched.Value.Witness.Stream,
                    ["observationRevision"] = matched.Value.Witness.IngressRevision, ["digest"] = matched.Value.Digest,
                    ["revision"] = receipt.Revision, ["committed"] = receipt.Committed, ["noInput"] = receipt.NoInput,
                    ["writeCompleted"] = receipt.WriteCompleted, ["taken"] = receipt.Taken, ["cycleResult"] = receipt.CycleResult,
                    ["nativeCancelled"] = receipt.NativeCancelled, ["cancelRequested"] = receipt.CancelRequested,
                    ["uncertain"] = receipt.Uncertain, ["contradiction"] = receipt.Contradiction,
                    ["nativeStop"] = receipt.NativeStop, ["nativeSubtype"] = receipt.NativeSubtype, ["nativeTerminal"] = receipt.NativeTerminal,
                    ["cancelObservers"] = receipt.CancelObservers, ["cancelUnresolved"] = receipt.CancelUnresolved } };
            }
            case GorynychProtocol.MethodClaudePromptObservation:
            {
                if (!negotiatedPromptObservation || request.Params is not JsonObject args || args.Count != 1 ||
                    args["_meta"] is not JsonObject observationArgs || observationArgs.Count != 2 ||
                    observationArgs["sessionId"] is not JsonValue sessionValue || !sessionValue.TryGetValue<string>(out var sessionId) || sessionId.Length is < 1 or > 256 ||
                    observationArgs["promptId"] is not JsonValue promptValue || !promptValue.TryGetValue<string>(out var promptId) || promptId.Length is < 1 or > 256)
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, "Prompt observation unavailable");
                var witness = sessions.TryGetValue(sessionId, out var existing) && existing is HeadlessSession headless ? headless.ReadPromptObservation(promptId) : null;
                return new JsonObject { ["_meta"] = witness is null ? new JsonObject { ["state"] = "unknown" } : new JsonObject
                    { ["state"] = "observed", ["sessionId"] = witness.SessionId, ["promptId"] = witness.PromptId,
                      ["nativeUuid"] = witness.NativeUuid, ["stream"] = witness.Stream, ["revision"] = witness.IngressRevision } };
            }
            case AcpMethods.Agent.SessionNew:
            {
                var p = request.ParamsAs<NewSessionRequest>();
                var cwd = RequireDirectory(p.Cwd);
                var systemPrompt = ClaudeHooks.SystemPromptText(p.SystemPrompt);
                var id = Guid.NewGuid().ToString();
                // Recorded at the first prompt: a session nobody prompts never reaches the list.
                var session = NewSession(id, cwd, resume: false);
                session.McpServers = p.McpServers;
                session.SystemPrompt = systemPrompt;
                sessions[id] = session;
                // The service is about to set config options that need the model catalog. Wait for a
                // fetch already under way (never launch one for this), so the answer already has them.
                await AwaitRequiredOptionsAsync(session, p.Meta, ct);
                return AcpJson.ToNode(new NewSessionResponse { SessionId = id, ConfigOptions = ConfigOptionsOf(session) });
            }
            case AcpMethods.Agent.SessionList:
            {
                var p = request.ParamsAs<ListSessionsRequest>();
                var list = state.All()
                    .Where(r => p.Cwd is null || SamePath(r.Cwd, p.Cwd))
                    .OrderByDescending(r => r.UpdatedAt)
                    .Select(r => new SessionInfo
                    {
                        SessionId = r.SessionId,
                        Cwd = r.Cwd,
                        Title = r.Title,
                        UpdatedAt = r.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    }).ToList();
                return AcpJson.ToNode(new ListSessionsResponse { Sessions = list });
            }
            case AcpMethods.Agent.SessionResume:
            {
                var p = request.ParamsAs<ResumeSessionRequest>();
                var systemPrompt = ClaudeHooks.SystemPromptText(p.SystemPrompt);
                // A draft the service kept while this adapter restarted: nothing of it was written
                // before its first prompt, so it starts afresh under its ID.
                var session = IsDraft(p.Meta) && !Knows(p.SessionId, p.Cwd)
                    ? sessions.GetOrAdd(p.SessionId, id => NewSession(id, RequireDirectory(p.Cwd), resume: false))
                    : Session(p.SessionId, p.Cwd);
                if (p.McpServers is { } servers) session.McpServers = servers;
                session.SystemPrompt = systemPrompt; // it applies per request: none now means none
                var replayed = p.Meta?[GorynychProtocol.MetaReplayFrom] is JsonObject from ? await ReplayAsync(session, from) : null;
                return AcpJson.ToNode(new ResumeSessionResponse
                {
                    ConfigOptions = ConfigOptionsOf(session),
                    Meta = replayed is null ? null : new JsonObject { [GorynychProtocol.MetaReplay] = replayed },
                });
            }
            case AcpMethods.Agent.SessionPrompt:
            {
                var p = request.ParamsAs<PromptRequest>();
                var session = Session(p.SessionId, null);
                if (!StreamJson.HasContent(p.Prompt)) throw new JsonRpcException(JsonRpcException.InvalidParams, "The prompt has no text.");
                var sequence = request.Sequence;
                state.Update(session.Id, session.Cwd, r => KeepSettings(session, r));
                var reminder = p.Meta?[GorynychProtocol.MetaReplyReminder] as JsonObject;
                var stream = (string?)reminder?["backgroundStream"];
                if (reminder is not null && (session is not HeadlessSession || string.IsNullOrWhiteSpace(stream)))
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, "A reminder requires a confirmed live headless Claude process.");
                Func<bool> cancelled = () => cancelledAt.TryGetValue(session.Id, out var at) && at > sequence;
                var observedPromptId = p.Meta?[GorynychProtocol.MetaPromptId] is JsonValue promptValue && promptValue.TryGetValue<string>(out var promptText)
                    ? promptText : null;
                ClaudePeerTerminalEvidence? peerTerminal = null;
                var source = negotiatedPeerTerminal && reminder is null && observedPromptId is not null &&
                    p.Meta?[GorynychProtocol.MetaPeerTerminal] is JsonObject requested && requested.Count == 1 &&
                    requested["sourceMessageId"] is JsonValue sourceValue && sourceValue.TryGetValue<string>(out var sourceText) &&
                    sourceText is { Length: > 0 and <= 256 } ? sourceText : null;
                var stop = reminder is not null
                    ? await ((HeadlessSession)session).ReminderPromptAsync(p.Prompt, cancelled, ct, request.Sequence, stream!)
                    : session is HeadlessSession observed
                        ? await observed.ObservedPromptAsync(p.Prompt, cancelled, ct, request.Sequence, observedPromptId,
                            source is null ? null : e => peerTerminal = e)
                        : await session.PromptAsync(p.Prompt, cancelled, ct, request.Sequence);
                state.Update(session.Id, session.Cwd, r => r.UpdatedAt = DateTimeOffset.UtcNow);
                var resultMeta = await MarkMetaAsync(session);
                if (source is not null && peerTerminal is { } terminal && terminal.SessionId == session.Id && terminal.PromptId == observedPromptId)
                {
                    var accepted = terminal.Replies.Where(r => r.TriggerMessageId == source).Select(r => r.AcceptedMessageId).Distinct(StringComparer.Ordinal).ToArray();
                    if (accepted.Length <= 1) (resultMeta ??= new JsonObject())[GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sessionId"] = terminal.SessionId,
                        ["promptId"] = terminal.PromptId, ["sourceMessageId"] = source, ["nativeUuid"] = terminal.NativeUuid,
                        ["stream"] = terminal.Stream, ["acceptedMessageId"] = accepted.SingleOrDefault() };
                }
                if (options.PeerTerminalWireOverrideForTests is { } mutate)
                {
                    resultMeta ??= new JsonObject();
                    var proof = resultMeta[GorynychProtocol.MetaPeerTerminal] as JsonObject ?? new JsonObject();
                    resultMeta[GorynychProtocol.MetaPeerTerminal] = mutate(proof.DeepClone().AsObject());
                }
                return AcpJson.ToNode(new PromptResponse { StopReason = stop, Meta = resultMeta });
            }
            case GorynychProtocol.MethodRefreshSubagentStates:
            {
                var sessionId = (string?)request.Params?["sessionId"] ?? "";
                if (Headless && sessions.TryGetValue(sessionId, out var active) && active is HeadlessSession headlessSession)
                    await headlessSession.RefreshNativeSubagentsAsync();
                return new JsonObject();
            }
            case GorynychProtocol.MethodSteering:
            {
                if (!Headless)
                    throw AcpSteering.Refused("notSupported", "Claude's TUI transport does not take ACP steering; a person's typed input stays in its own queue.");
                var steering = AcpSteering.Parse(request.Params, image: true);
                if (!StreamJson.HasContent(steering.Prompt))
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "The steering message has no text or image.");
                var messageId = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaMessageId] ?? Guid.NewGuid().ToString();
                var session = Session(steering.SessionId, null);
                if (session is not HeadlessSession headless)
                    throw AcpSteering.Refused("notSupported", "This Claude session does not take ACP steering.");
                return await headless.SteerAsync(steering, messageId, request.Sequence, ct);
            }
            case AcpMethods.Agent.SessionSetConfigOption:
            {
                var p = request.ParamsAs<SetSessionConfigOptionRequest>();
                if (Session(p.SessionId, null) is not HeadlessSession headless)
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, "Claude's TUI sessions have no options.");
                if (p is not SetSessionConfigOptionRequestValueId { Value: var value })
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "Claude's options are selects.");
                var configOptions = await headless.SetOptionAsync(p.ConfigId, value, ct);
                // A draft is recorded at its first prompt, which keeps its choices then.
                if (state.Get(headless.Id) is not null) state.Update(headless.Id, headless.Cwd, r => KeepSettings(headless, r));
                return AcpJson.ToNode(new SetSessionConfigOptionResponse { ConfigOptions = configOptions });
            }
            case GorynychProtocol.MethodSetTitle:
            {
                var id = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
                var title = (string?)request.Params?["title"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "title is required");
                if (Session(id, null) is not HeadlessSession headless)
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, "Claude's TUI sessions cannot be renamed by Gorynych.");
                await headless.SetTitleAsync(title, ct);
                return new JsonObject();
            }
            case GorynychProtocol.MethodGenerateTitle:
            {
                var id = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
                var input = (string?)request.Params?["input"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "input is required");
                if (!Headless || Session(id, null) is not HeadlessSession headless)
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, "Only headless Claude sessions take a generated title.");
                await headless.GenerateTitleAsync(input, (string?)request.Params?["title"]);
                return new JsonObject();
            }
            case AcpMethods.Agent.SessionClose:
            {
                var id = (string?)request.Params?["sessionId"] ?? "";
                if (sessions.TryRemove(id, out var s)) await s.DisposeAsync();
                marks.TryRemove(id, out _);
                replayStates.TryRemove(id, out _);
                taskPrimes.TryRemove(id, out _);
                return new JsonObject();
            }
            case GorynychProtocol.MethodOpinion:
                return await OpinionAsync(request, ct);
            case GorynychProtocol.MethodReportNote:
                return await ReportNoteAsync(request, ct);
            case GorynychProtocol.MethodReportNoteStatus:
                return ReportNoteStatus(request);
            case GorynychProtocol.MethodReportNoteAck:
                return ReportNoteAck(request);
            case GorynychProtocol.MethodNote:
                return await NoteAsync(request, ct);
            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
        }
    }

    /// <summary>Where Claude keeps the session's transcript.</summary>
    public string TranscriptOf(IClaudeSession session) => TranscriptTitles.ExpectedPath(session.Cwd, session.Id, options.ProjectsDirectory);

    /// <summary>
    /// Reads Claude's whole transcript once into the session's task plan, so a task update that
    /// names a task created before the process or the service last saw it can still be shown. A
    /// replay that already read the task history marks the plan primed and this does nothing.
    /// </summary>
    public async Task EnsureTasksPrimedAsync(IClaudeSession session)
    {
        if (session.TasksPrimed) return;
        var priming = taskPrimes.GetOrAdd(session.Id, _ => new Lazy<Task>(() => PrimeTasksAsync(session)));
        try
        {
            await priming.Value;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A plan is an addition to the feed: reading it must never fail a hook or a stream line.
            Log($"claude {session.Id}: its task history could not be primed: {e.Message}");
        }
        finally
        {
            taskPrimes.TryRemove(new KeyValuePair<string, Lazy<Task>>(session.Id, priming));
        }
    }

    async Task PrimeTasksAsync(IClaudeSession session)
    {
        var path = TranscriptOf(session);
        var plan = await Task.Run(() => TranscriptHistory.ReadTasks(path, message => Log($"claude {session.Id}: {message}")));
        if (plan is null)
        {
            Log($"claude {session.Id}: its task history could not be read; the plan stays as it is");
            return;
        }
        session.TaskPlan.CopyFrom(plan);
        session.TasksPrimed = true;
        Log($"claude {session.Id}: task plan primed from Claude's transcript");
    }

    /// <summary>
    /// <c>_meta</c> with the transcript's mark (<c>gorynych/historyMark</c>) at the end of a turn: the
    /// service's journal now holds the conversation up to there. Taken once the transcript settles
    /// (<see cref="TranscriptHistory.SettledMarkAsync"/>), read on from the session's last mark, so
    /// it costs what the turn wrote. Null when there is no transcript; it never fails the turn.
    /// </summary>
    public async Task<JsonObject?> MarkMetaAsync(IClaudeSession session)
    {
        try
        {
            var mark = await TranscriptHistory.SettledMarkAsync(TranscriptOf(session), after: marks.GetValueOrDefault(session.Id));
            Remember(session.Id, mark);
            return mark is null ? null : new JsonObject { [GorynychProtocol.MetaHistoryMark] = mark };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"claude {session.Id}: the transcript's mark could not be taken: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Replays the session's conversation after the service's mark from Claude's transcript
    /// (docs/adapter-contract.md, §4), or all of it. Answers <c>gorynych/replay</c>, or null when
    /// the transcript cannot be read (the service then leaves its journal as it is).
    /// </summary>
    async Task<JsonObject?> ReplayAsync(IClaudeSession session, JsonObject from)
    {
        var mark = (string?)from["type"] == GorynychProtocol.ReplayAfterMark ? (string?)from["mark"] : null;
        var path = TranscriptOf(session);
        var nativeHistory = ClientHasSubagents && Headless ? new ClaudeSubagentHistory(session.Id, path, EmitAsync, Log) : null;
        var replay = await TranscriptHistory.ReadAsync(path, mark, update => rpc.SendUpdateAsync(session.Id, update),
            m => Log($"claude {session.Id}: {m}"), taskState: session.TaskPlan,
            replayState: replayStates.GetOrAdd(session.Id, _ => new TranscriptHistory.ReplayState()));
        if (replay is null)
        {
            Log($"claude {session.Id}: no readable transcript at {path}; the service's journal is not caught up");
            return null;
        }
        // A background child can finish after the parent's last mark without adding a parent
        // turn. Reconstruct the active parent chain separately, even for an empty after-mark slice.
        if (nativeHistory is not null)
            await TranscriptHistory.ReadAsync(path, null, _ => Task.CompletedTask,
                m => Log($"claude {session.Id}: subagent history: {m}"), observe: nativeHistory.ObserveAsync);
        if (replay.TasksPrimed) session.TasksPrimed = true;
        Log($"claude {session.Id}: {replay.Sent} updates replayed {(replay.FromMark ? "after the mark" : "from the start")} ({replay.BytesRead} bytes read)");
        Remember(session.Id, replay.Mark);
        return new JsonObject { ["from"] = replay.FromMark ? "mark" : "start", ["mark"] = replay.Mark };
    }

    void Remember(string session, string? mark)
    {
        if (mark is null) marks.TryRemove(session, out _);
        else marks[session] = mark;
    }

    IClaudeSession NewSession(string id, string cwd, bool resume)
    {
        if (Headless)
        {
            var headless = new HeadlessSession(this, options, id, cwd, resume);
            if (state.Get(id) is { } known)
            {
                headless.Settings.Model = known.Model;
                headless.Settings.Effort = known.Effort;
                headless.Settings.Mode = known.Mode;
            }
            return headless;
        }
        if (!OperatingSystem.IsWindows())
            throw new JsonRpcException(JsonRpcException.InternalError, "Claude's TUI transport needs ConPTY, which only Windows has.");
        return new ClaudeSession(this, options, id, cwd, resume);
    }

    /// <summary>Keeps a headless session's choices in its record, so they outlive its process and the service.</summary>
    static void KeepSettings(IClaudeSession session, ClaudeSessionRecord record)
    {
        if (session is not HeadlessSession headless) return;
        record.Model = headless.Settings.Model;
        record.Effort = headless.Settings.Effort;
        record.Mode = headless.Settings.Mode;
    }

    List<SessionConfigOption>? ConfigOptionsOf(IClaudeSession session) =>
        session is HeadlessSession headless ? ClaudeOptions.ConfigOptions(headless.Settings, Catalog) : null;

    Task OnNotificationAsync(string method, JsonNode? @params)
    {
        if (method == AcpMethods.Agent.SessionCancel && (string?)@params?["sessionId"] is { } id)
        {
            cancelledAt[id] = rpc.NotificationSequence;
            if (sessions.TryGetValue(id, out var s)) s.Cancel(rpc.NotificationSequence);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// <c>_gorynych/opinion</c>: another agent asks this session for an opinion on the live-note path,
    /// the development channel (TUI) or Claude's input (headless); the result carries Claude's <c>reply</c>.
    /// </summary>
    async Task<JsonNode?> OpinionAsync(JsonRpcRequest request, CancellationToken ct)
    {
        // Without a channel the service falls back to asking in an ordinary turn.
        if (Channel is null) throw new JsonRpcException(JsonRpcException.MethodNotFound, "Claude sessions run without a live-note path.");
        var id = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        var text = (string?)request.Params?["text"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "text is required");
        var session = Session(id, null);
        if (!session.IsRunning) throw new JsonRpcException(JsonRpcException.InvalidRequest, "The Claude session is not running; prompt it first.");
        if (session is HeadlessSession headless)
        {
            var (messageId, reply) = Channel.OpenRequest();
            try
            {
                var meta = (request.Params?["_meta"] as JsonObject)?.DeepClone().AsObject() ?? [];
                meta[GorynychProtocol.MetaOpinion] = messageId;
                var dropped = await headless.DeliverAsync(LiveOpinionText(text, messageId), meta, ct);
                if (await Task.WhenAny(reply, dropped).WaitAsync(ct) != reply)
                    // Cancelled with the client's turn, or lost with the process: the service asks in a turn instead.
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, "Claude did not take the request on its live-note path.");
                return new JsonObject { ["text"] = await reply };
            }
            finally { Channel.Forget(messageId); }
        }
        if (!OperatingSystem.IsWindows() || session is not ClaudeSession { ChannelLoaded: true })
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "This Claude session runs without a channel.");
        var answer = await Channel.AskAsync(id, text, request.Params?["_meta"] as JsonObject, ct);
        return new JsonObject { ["text"] = answer };
    }

    /// <summary>The service's text unchanged, with how to answer it after it.</summary>
    internal static string LiveOpinionText(string text, string messageId) =>
        $"{text}\n\n" + ChannelHost.OpinionInvestigationRules +
        $"Send your complete answer with the reply tool of the gorynych MCP server, passing message_id \"{messageId}\". " +
        ChannelHost.OpinionReplyRules;

    /// <summary>
    /// <c>_gorynych/note</c>: something for a running session that needs no answer (a child's
    /// report), on the live-note path. Without one, or with Claude not running, the service
    /// delivers it as a turn instead.
    /// </summary>
    async Task<JsonNode?> NoteAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (Channel is null) throw new JsonRpcException(JsonRpcException.MethodNotFound, "Claude sessions run without a live-note path.");
        var id = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        var text = (string?)request.Params?["text"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "text is required");
        var session = Session(id, null);
        if (!session.IsRunning) throw new JsonRpcException(JsonRpcException.InvalidRequest, "The Claude session is not running.");
        if (session is HeadlessSession headless)
        {
            var meta = (request.Params?["_meta"] as JsonObject)?.DeepClone().AsObject() ?? [];
            var dropped = await headless.DeliverAsync(text, meta, ct);
            _ = dropped.ContinueWith(_ => Log($"claude {id}: a report was not taken (cancelled with a turn, or Claude exited)"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            return new JsonObject();
        }
        if (!OperatingSystem.IsWindows() || session is not ClaudeSession { ChannelLoaded: true })
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "This Claude session runs without a channel.");
        await Channel.NotifyAsync(id, text, request.Params?["_meta"] as JsonObject, ct);
        return new JsonObject();
    }

    static string ReportNoteField(JsonRpcRequest request, string name)
    {
        var meta = request.Params?["_meta"]?[GorynychProtocol.MetaReportNote];
        if (meta?[name] is not JsonValue value || !value.TryGetValue<string>(out var id) || !Guid.TryParseExact(id, "N", out var parsed))
            throw new JsonRpcException(JsonRpcException.InvalidParams, name + " must be a 32-digit ID");
        return parsed.ToString("N");
    }

    HeadlessSession ReportNoteSession(JsonRpcRequest request)
    {
        if (!Headless || Channel is null)
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "Report note receipts are unsupported on this Claude transport; use a queued turn before handoff.");
        if (request.Params?["sessionId"] is not JsonValue value || !value.TryGetValue<string>(out var id) || string.IsNullOrWhiteSpace(id))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        if (Session(id, null) is not HeadlessSession headless)
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "Report note receipts require a headless Claude session.");
        return headless;
    }

    async Task<JsonNode?> ReportNoteAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var session = ReportNoteSession(request);
        var reportId = ReportNoteField(request, "reportId");
        var attemptId = ReportNoteField(request, "attemptId");
        if (request.Params?["text"] is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "text is required");
        int bytes;
        try { bytes = new UTF8Encoding(false, true).GetByteCount(text); }
        catch (EncoderFallbackException) { throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note must contain valid Unicode"); }
        if (bytes > 16384)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note exceeds 16384 UTF-8 bytes");
        return await session.DeliverReportAsync(reportId, attemptId, text, ct,
            (bool?)request.Params?["_meta"]?[GorynychProtocol.MetaHostNoteTracking] == true);
    }

    JsonNode ReportNoteStatus(JsonRpcRequest request)
    {
        if (request.Params is JsonObject p && p.ContainsKey("text"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note status accepts no text");
        var session = ReportNoteSession(request);
        return session.ReportNoteStatus(ReportNoteField(request, "reportId"), ReportNoteField(request, "attemptId"));
    }

    JsonNode ReportNoteAck(JsonRpcRequest request)
    {
        if ((bool?)request.Params?["_meta"]?[GorynychProtocol.MetaHostNoteTracking] != true || request.Params is JsonObject p && p.ContainsKey("text"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Report note ACK requires trusted host tracking and no text");
        var session = ReportNoteSession(request); var note = request.Params?["_meta"]?[GorynychProtocol.MetaReportNote];
        var uuid = (string?)note?["nativeMessageId"];
        if (!Guid.TryParse(uuid, out _) || note?["revision"] is not JsonValue value || !value.TryGetValue<long>(out var revision) || revision <= 0)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Native message identity and receipt revision are required");
        return session.AcknowledgeReportNote(ReportNoteField(request, "reportId"), ReportNoteField(request, "attemptId"), uuid!, revision);
    }

    static bool IsDraft(JsonObject? meta) => meta?[GorynychProtocol.MetaDraft] is JsonValue v && v.TryGetValue<bool>(out var draft) && draft;

    /// <summary>Whether a session is open here, recorded, or has a transcript of Claude's: not a draft to start afresh.</summary>
    bool Knows(string id, string? cwd) =>
        sessions.ContainsKey(id) || state.Get(id) is not null
        || cwd is not null && File.Exists(TranscriptTitles.ExpectedPath(cwd, id, options.ProjectsDirectory));

    IClaudeSession Session(string id, string? cwd)
    {
        if (sessions.TryGetValue(id, out var live)) return live;
        var known = state.Get(id);
        var dir = known?.Cwd ?? cwd;
        if (dir is null || !File.Exists(TranscriptTitles.ExpectedPath(dir, id, options.ProjectsDirectory)) && known is null)
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"Unknown Claude session {id}");
        var session = sessions.GetOrAdd(id, _ => NewSession(id, RequireDirectory(dir), resume: true));
        if (known is null) state.Update(id, dir, _ => { });
        return session;
    }

    public Task EmitAsync(string sessionId, SessionUpdate update) => rpc.SendUpdateAsync(sessionId, update);

    internal void QueueReportReceipt(string sessionId, ReportNoteAttempt receipt)
    {
        if (!receipt.HostTracking) return;
        lock (receipt)
        {
            receipt.NotificationDirty = true;
            if (receipt.NotificationActive) return;
            receipt.NotificationActive = true;
        }
        _ = DrainReportReceiptAsync(sessionId, receipt);
    }

    async Task DrainReportReceiptAsync(string sessionId, ReportNoteAttempt receipt)
    {
        while (true)
        {
            lock (receipt) receipt.NotificationDirty = false;
            await EmitReportReceiptAsync(sessionId, receipt);
            lock (receipt)
            {
                if (receipt.NotificationDirty) continue;
                receipt.NotificationActive = false;
                return;
            }
        }
    }

    async Task EmitReportReceiptAsync(string sessionId, ReportNoteAttempt receipt)
    {
        if (!receipt.HostTracking) return;
        try
        {
            var snapshot = receipt.Receipt();
            await rpc.SendNotificationAsync(GorynychProtocol.MethodHostReportNoteReceipt,
                new JsonObject { ["sessionId"] = sessionId, ["_meta"] = snapshot["_meta"]?.DeepClone() });
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { Log($"claude {sessionId}: report receipt observer unavailable: {e.GetType().Name}"); }
    }

    // ---------------------------------------------------------------- headless: catalog and trust

    /// <summary>
    /// A headless <c>initialize</c> answered (a session's launch, or the fetch at start). A catalog that is
    /// new or changed is kept and shown to every headless session at once, so open threads get their
    /// selectors without being reopened; otherwise only the launching session hears its options.
    /// </summary>
    public async Task OnInitializeAsync(HeadlessSession? session, JsonObject initialize)
    {
        var changed = false;
        if (initialize["models"] is JsonArray models && ClaudeOptions.Catalog(initialize) is { Count: > 0 } catalog && catalogStore.Save(models))
        {
            Catalog = catalog;
            changed = true;
        }
        if (session is not null) await OnSettingsReportedAsync(session);
        if (!changed) return;
        // The other sessions hear it apart from the launch, which neither waits for them nor fails with them.
        var others = sessions.Values.OfType<HeadlessSession>().Where(s => s != session).ToList();
        _ = Task.Run(async () =>
        {
            foreach (var open in others) await OnSettingsReportedAsync(open);
        });
    }

    /// <summary>
    /// Fetches the catalog without a session: Claude launched as every headless session is (the same
    /// flags, the same cleaned environment and native configuration), in the adapter's own folder, with
    /// no prompt and nothing saved (<c>--no-session-persistence</c>), asked only <c>initialize</c>. It
    /// keeps native settings, including credential helpers and provider configuration. Per-launch
    /// <c>disableAllHooks</c> suppresses user hooks; managed hooks follow Claude's policy. No configured
    /// MCP server is started (<c>--strict-mcp-config</c> with an empty config). Stopping the adapter stops it.
    /// </summary>
    async Task FetchCatalogAsync(CancellationToken ct)
    {
        try
        {
            if (options.CatalogFetchStarted is { } started) await started().WaitAsync(ct);
            var exe = options.Executable ?? ExecutableLocator.Find("claude");
            if (exe is null)
            {
                Log("claude: not on PATH, so no model catalog yet");
                return;
            }
            var folder = Path.Combine(options.DataDirectory, "catalog");
            Directory.CreateDirectory(folder);
            var settingsPath = Path.Combine(folder, "settings.json");
            var settings = StreamJson.Settings();
            settings["disableAllHooks"] = true;
            File.WriteAllText(settingsPath, settings.ToJsonString(AcpJson.TextOptions));
            var id = Guid.NewGuid().ToString();
            var mcpPath = Path.Combine(folder, "mcp.json");
            File.WriteAllText(mcpPath, """{"mcpServers":{}}""");
            var args = new List<string>(StreamJson.BaseArgs)
            {
                "--settings", settingsPath, "--strict-mcp-config", "--mcp-config", mcpPath,
                "--no-session-persistence", "--session-id", id,
            };
            args.AddRange(ClaudeOptions.LaunchArgs(new ClaudeSettings(), options.PermissionMode, options.Model));
            Log($"claude: fetching the model catalog in {folder} (session {id}, not kept)");
            await using var claude = ClaudeProcess.Start(exe, args, folder, ClaudeEnvironment.Clean(), Path.Combine(folder, "stderr.log"),
                _ => Task.CompletedTask, Log);
            claude.BeginReading();
            try
            {
                var init = await claude.ControlAsync(new JsonObject { ["subtype"] = "initialize" }, TimeSpan.FromSeconds(options.StartupTimeoutSeconds), ct);
                ct.ThrowIfCancellationRequested();
                await OnInitializeAsync(null, init);
                Log($"claude: fetched the model catalog ({Catalog.Count} models) from Claude Code {(string?)init["claude_code_version"]}");
            }
            finally
            {
                await claude.StopAsync(TimeSpan.FromMilliseconds(options.CloseTimeoutMs));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log("claude: the model catalog fetch stopped with the adapter");
        }
        catch (Exception e)
        {
            Log($"claude: could not fetch the model catalog: {e.Message}");
        }
    }

    /// <summary>
    /// The service says which config options it is about to set on a new session. If one of them is
    /// missing only because the model catalog is still being fetched at start, wait for that fetch
    /// (no prompt and no paid task; it is the same bare <c>initialize</c> fetch) before answering.
    /// With no fetch under way, or one that brought nothing, the answer is as it is and the service
    /// refuses the unavailable option loudly instead of falling back.
    /// </summary>
    async Task AwaitRequiredOptionsAsync(IClaudeSession session, JsonObject? meta, CancellationToken ct)
    {
        if (session is not HeadlessSession) return;
        var required = (meta?[GorynychProtocol.MetaRequiredConfigOptions] as JsonArray)?
            .Select(id => (string?)id).OfType<string>().ToArray() ?? [];
        if (required.Length == 0) return;
        if (ConfigOptionsOf(session) is not { } options) return;
        if (required.All(id => options.Any(option => option.Id == id))) return;
        if (fetching is not { IsCompleted: false } fetch) return;
        try
        {
            await fetch.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The fetch ended some other way; its result, or the lack of one, is in Catalog now.
        }
    }

    /// <summary>Claude reported its model or mode: the session's options may have changed.</summary>
    public async Task OnSettingsReportedAsync(HeadlessSession session)
    {
        // News, not a step of anything: a session that is gone or not announced yet fails nothing else.
        try { await EmitAsync(session.Id, new ConfigOptionUpdate { ConfigOptions = ClaudeOptions.ConfigOptions(session.Settings, Catalog) }); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"claude {session.Id}: its options were not sent: {e.Message}");
        }
    }

    /// <summary>
    /// Before the first headless launch in a folder: Claude's own trust flag, or Gorynych's kept
    /// allow, or the person's answer now (one question per folder at a time). A deny fails the prompt.
    /// </summary>
    public async Task EnsureTrustedAsync(string sessionId, string cwd, CancellationToken ct)
    {
        if (trust.IsTrusted(cwd)) return;
        var asking = trustQuestions.GetOrAdd(cwd, _ => new Lazy<Task>(() => AskTrustAsync(sessionId, cwd)));
        // The question is forgotten once answered, not when one of its waiters gives up.
        _ = asking.Value.ContinueWith(_ => trustQuestions.TryRemove(new KeyValuePair<string, Lazy<Task>>(cwd, asking)), TaskScheduler.Default);
        await asking.Value.WaitAsync(ct);
    }

    async Task AskTrustAsync(string sessionId, string cwd)
    {
        if (trust.IsTrusted(cwd)) return;
        Log($"claude {sessionId}: asking the person whether to trust {cwd}");
        RequestPermissionResponse response;
        try { response = await RequestPermissionAsync(ClaudeHooks.TrustFolder(sessionId, cwd), CancellationToken.None); }
        catch (Exception e) when (e is IOException or JsonRpcException)
        {
            throw new JsonRpcException(JsonRpcException.InternalError, $"Gorynych could not ask whether to trust {cwd}: {e.Message}");
        }
        if (!ClaudeHooks.IsAllowed(response.Outcome))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Claude does not start in {cwd}: the folder was not trusted.");
        trust.Remember(cwd);
    }

    // ---------------------------------------------------------------- TUI: development channels

    /// <summary>
    /// Whether this launch of the session loads the channel. Never without a channel server; the
    /// answer given up front or kept from before when there is one; otherwise the person is asked,
    /// on this session. One question at a time, and it holds up no other session: while it is
    /// open, other launches go without the channel and ask nothing. A question left unanswered
    /// (dismissed, or no client could take it) runs this launch without the channel and is asked
    /// again at a later one. Cancelling <paramref name="ct"/> withdraws the question.
    /// </summary>
    public async Task<bool> UseChannelAsync(string sessionId, CancellationToken ct)
    {
        if (Channel is null) return false;
        if (options.Channels != ChannelConsent.Ask) return options.Channels == ChannelConsent.Accept;
        lock (consentGate)
        {
            if (consent.Answer is { } known) return known;
            if (consentAsking is { } other)
            {
                Log($"claude {sessionId}: starts without the channel while the development-channels question on {other} is open");
                return false;
            }
            consentAsking = sessionId;
        }
        try
        {
            Log($"claude {sessionId}: asking the person about development channels");
            bool? accepted;
            try
            {
                var response = await RequestPermissionAsync(ClaudeHooks.ChannelConsentQuestion(sessionId), ct);
                accepted = response.Outcome is SelectedPermissionOutcome ? ClaudeHooks.IsAllowed(response.Outcome) : null;
            }
            catch (Exception e) when (e is IOException or JsonRpcException)
            {
                Log($"claude {sessionId}: the development-channels question failed: {e.Message}");
                accepted = null;
            }
            catch (OperationCanceledException)
            {
                Log($"claude {sessionId}: the development-channels question was withdrawn");
                await CloseChannelQuestionAsync(sessionId, ToolCallStatus.Failed,
                    "Withdrawn: the prompt was cancelled. Gorynych asks again at the next launch.");
                throw;
            }
            if (accepted is { } answer)
            {
                // Saved before the question counts as closed, so a launch that finds none open finds the answer.
                consent.Save(answer, sessionId);
                Log($"claude {sessionId}: development channels {(answer ? "allowed" : "declined")} by the person; kept in {consent.Path}");
            }
            await CloseChannelQuestionAsync(sessionId, accepted == true ? ToolCallStatus.Completed : ToolCallStatus.Failed,
                accepted switch
                {
                    true => "Allowed. Gorynych starts Claude with development channels and confirms the notice on each launch.",
                    false => "Not allowed. Claude runs without the channel; other agents' messages reach it as turns.",
                    null => "Not answered. This launch runs without the channel; Gorynych asks again at the next one.",
                });
            return accepted ?? false;
        }
        finally
        {
            lock (consentGate) consentAsking = null;
        }
    }

    /// <summary>Ends the <c>development-channels</c> tool call the question opened; best effort.</summary>
    async Task CloseChannelQuestionAsync(string sessionId, ToolCallStatus status, string text)
    {
        try { await EmitAsync(sessionId, ClaudeHooks.ToolCallStatusUpdate(ClaudeHooks.ChannelConsentToolCallId, status, text)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or JsonRpcException)
        {
            Log($"claude {sessionId}: the development-channels tool call was not closed: {e.Message}");
        }
    }

    public Task<RequestPermissionResponse> RequestPermissionAsync(RequestPermissionRequest request, CancellationToken ct) =>
        rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(AcpMethods.Client.SessionRequestPermission, request, ct);

    /// <summary>True when the ACP client declared form elicitation in <c>initialize</c>.</summary>
    public bool ClientHasForms { get; private set; }
    public bool ClientHasSubagents { get; private set; }
    public bool ClientMarksSubagentLive { get; private set; }

    public Task<CreateElicitationResponse> ElicitAsync(CreateElicitationRequest request, CancellationToken ct) =>
        rpc.RequestAsync<CreateElicitationRequest, CreateElicitationResponse>(AcpMethods.Client.ElicitationCreate, request, ct);

    public async Task OnTitleAsync(string sessionId, string title)
    {
        var record = state.Get(sessionId);
        if (record?.Title == title) return;
        state.Update(sessionId, record?.Cwd ?? "", r => { r.Title = title; r.UpdatedAt = DateTimeOffset.UtcNow; });
        try
        {
            await EmitAsync(sessionId, new SessionInfoUpdate
            {
                Title = title,
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            });
        }
        catch (IOException) { }
    }

    public Task TouchAsync(string sessionId)
    {
        if (state.Get(sessionId) is { } r) state.Update(sessionId, r.Cwd, x => x.UpdatedAt = DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- HTTP from Claude and the gorynych server

    async Task<JsonNode?> OnHttpAsync(string kind, string sessionId, string token, JsonObject? body, CancellationToken ct)
    {
        if (!sessions.TryGetValue(sessionId, out var session) || !TokenMatches(session.Token, token)) return null;
        switch (kind)
        {
            case "hook" when body is not null && OperatingSystem.IsWindows() && session is ClaudeSession tui:
                return await tui.OnHookAsync(body, ct);
            case "channel-next" when Channel is not null:
                return await Channel.NextAsync(sessionId, ct);
            case "channel-reply" when Channel is not null:
                return Channel.Reply(body);
            default:
                return null;
        }
    }

    static bool TokenMatches(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    static string RequireDirectory(string cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathRooted(cwd) || !Directory.Exists(cwd))
            throw new JsonRpcException(JsonRpcException.InvalidParams, $"cwd must be an existing absolute directory: '{cwd}'");
        return Path.GetFullPath(cwd);
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        if (fetching is not null) await fetching; // it never throws
        foreach (var s in sessions.Values)
            try { await s.DisposeAsync(); } catch (Exception e) { Log($"claude {s.Id}: stop failed: {e.Message}"); }
        sessions.Clear();
        if (hooks is not null) await hooks.DisposeAsync();
        await rpc.DisposeAsync();
    }
}

/// <summary>The Claude Code adapter: an in-process ACP agent driving <c>claude</c> sessions, headless or in the TUI.</summary>
public sealed class ClaudeAdapter(ClaudeAdapterOptions options) : IAgentAdapter
{
    public string Name => "claude";
    public string DisplayName => "Claude Code";
    public Gorynych.Acp.PromptCapabilities PromptCapabilities => new() { Image = options.Transport == ClaudeTransport.Headless, Audio = false, EmbeddedContext = false };

    public async Task<AgentInstance> StartAsync(CancellationToken ct)
    {
        if (options.Transport == ClaudeTransport.Tui && !OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Claude's TUI transport needs ConPTY; a Unix PTY host is not written yet. Use the headless transport.");
        Directory.CreateDirectory(options.DataDirectory);
        var link = new DuplexLink();
        var (agentIn, agentOut) = link.AgentEnd;
        var agent = new ClaudeAgent(options, new JsonRpcConnection(agentIn, agentOut, "claude-adapter"));
        await agent.StartAsync();
        var (clientIn, clientOut) = link.ClientEnd;
        var exited = new TaskCompletionSource();
        return new AgentInstance(clientIn, clientOut, exited.Task, async () =>
        {
            await agent.DisposeAsync();
            exited.TrySetResult();
        });
    }
}
