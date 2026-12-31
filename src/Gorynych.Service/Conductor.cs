using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Management;
using Gorynych.Service.Hosts;
using OpenPhase = Gorynych.Service.SessionOpenTiming.Phase;

namespace Gorynych.Service;

public sealed class ConductorOptions
{
    internal Action<NativeHostSample>? ObserveNative { get; init; }
    internal Func<SessionStore>? SessionStoreFactory { get; init; }
    internal Func<MailboxStore>? MailboxStoreFactory { get; init; }
    internal Func<ReportStore>? ReportStoreFactory { get; init; }
    internal Func<UiMetadataStore>? UiMetadataStoreFactory { get; init; }
    internal Action? SessionCleanExit { get; init; }
    internal JsonObject? ServiceSettings { get; init; }
    public required string DataDirectory { get; init; }
    public required string ServiceId { get; init; }
    internal string MachineName { get; init; } = Environment.MachineName;
    internal TimeSpan MachineRetryWindow { get; init; } = TimeSpan.FromSeconds(30);
    internal Func<Task>? MachineAcceptedForTests { get; init; }
    internal Action<string>? MachineResultLogForTests { get; init; }
    internal Action<string>? SessionOpenLogForTests { get; init; }
    internal Func<Task>? BeforeStoppingAgentsForTests { get; init; }
    public string? DefaultAgent { get; init; }
    public IReadOnlyCollection<string>? OfferedAgents { get; init; }
    internal bool TestPeerTurnRouting { get; init; }
    internal bool PeerTurnReplies { get; init; }
    internal Func<bool>? DeferPeerAdmissionForTests { get; init; }

    /// <summary>
    /// Per-agent choices for new sessions, from <c>session-defaults.json</c> in the data folder.
    /// They are applied after <c>session/new</c> and before a spawn's first prompt, never when an
    /// existing session is loaded or resumed. Null means none.
    /// </summary>
    internal SessionDefaults? SessionDefaults { get; init; }
    public bool JournalShadow { get; init; }
    internal bool VerifyHostJournalForTests { get; init; }
    // Native Runtime borrows adapter history. Only isolated probes select a
    // fixed inventory, direct input keys or a single adapter for creation.
    internal bool NativeRuntime { get; init; }
    internal string? NativeHistoryRootForTests { get; init; }
    internal NativeDiscovery? NativeSelection { get; init; }
    internal NativeArchiveOverlay? NativeArchive { get; init; }
    internal INativeCoordinator? NativePeers { get; init; }
    internal bool NativePeersRequested { get; init; }
    internal bool FollowNativeHistory { get; init; }
    internal bool ReplayNativeWork { get; init; }
    internal string? NativeNewAdapterForTests { get; init; }
    internal string? NativeContinueAdapterForTests { get; init; }
    internal bool NativePromptKeysForTests { get; init; }
    public int JournalMaxEntries { get; init; } = 5000;
    public long JournalMaxBytes { get; init; } = SessionJournal.DefaultMaxJournalBytes;
    internal bool WriteV2JournalRecords { get; init; } = SessionJournal.WriteV2RecordsByDefault;
    public int ListPageSize { get; init; } = 50;

    /// <summary>Maximum time to wait for a spawn approval, including client reconnects.</summary>
    public TimeSpan SpawnApprovalTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The command that runs the peers MCP server (<see cref="PeersServer"/>), given to every
    /// session in <c>mcpServers</c> with a token; null gives agents no peer tools.
    /// </summary>
    public IReadOnlyList<string>? PeerServerCommand { get; init; }

    /// <summary>
    /// How often a session's bare activity (a new <c>updatedAt</c>) may be announced with
    /// <c>_gorynych/sessions_changed</c>; the last change in an interval is announced at its end.
    /// </summary>
    public TimeSpan ActivityNoticeInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a session stays loaded in its agent once it is idle (no turn running, no operation
    /// registered) with no client attached; then it is closed there. Zero closes it at once.
    /// </summary>
    public TimeSpan UnloadAfter { get; init; } = DefaultUnloadAfter;

    /// <summary>Minimum uninterrupted quiet time before automatic session cleanup.</summary>
    public TimeSpan CleanupQuietPeriod { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The default of <see cref="UnloadAfter"/>: ten minutes.</summary>
    public static readonly TimeSpan DefaultUnloadAfter = TimeSpan.FromMinutes(10);

    /// <summary>The clock of <see cref="UnloadAfter"/>; tests pass one they move by hand.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public bool AcpV2 { get; init; }

    /// <summary>
    /// How long a draft waits for a client on the resumable link that went (its connection dropped,
    /// the service restarted) before it is discarded: longer than the link keeps trying.
    /// </summary>
    public TimeSpan ComeBackGrace { get; init; } = DefaultComeBackGrace;

    /// <summary>The default of <see cref="ComeBackGrace"/>: two minutes.</summary>
    public static readonly TimeSpan DefaultComeBackGrace = TimeSpan.FromMinutes(2);

    /// <summary>For tests: awaited when a catch-up of the journal starts, after the agent answered the open.</summary>
    internal Func<string, Task>? CatchingUp { get; init; }

    /// <summary>For tests: awaited in <c>session/new</c> once its client is attached, before the answer is written.</summary>
    internal Func<string, Task>? Answering { get; init; }

    /// <summary>
    /// Runs every adapter in an adapter host of its own (docs/service-protocol.md, "Adapter hosts"),
    /// so a restart breaks no turn; null runs them in this process, as before.
    /// </summary>
    public IHostLauncher? Hosts { get; init; }

    /// <summary>The token a host proves itself with (<c>host.token</c> in the data folder).</summary>
    public string? HostToken { get; init; }

    /// <summary>
    /// Why the data folder, or something inside it, could not be closed to other accounts at this start
    /// (<see cref="DataFolder"/>); null when it is closed. <c>gorynych status</c> says it.
    /// </summary>
    public string? DataFolderOpen { get; init; }

    /// <summary>
    /// The generation of host the conductor would start now for an adapter: this executable's build
    /// and the adapter's options. A host of another is stale; its sessions move as they go idle. Null,
    /// or a null answer: every host counts as current.
    /// </summary>
    public Func<string, HostGeneration?>? HostGeneration { get; init; }

    /// <summary>The adapters that run each session in a host of its own (Claude), rather than all in one.</summary>
    public IReadOnlySet<string> SessionHosts { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Adapters a management command stopped before this service started
    /// (<see cref="ManagementState"/>): their sessions are listed but no work starts for them, and no
    /// host is started, until <c>_gorynych/start</c>. Empty for a service nobody stopped.
    /// </summary>
    public IReadOnlySet<string> StoppedAgents { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>How often the conductor looks for idle sessions to move off stale hosts, besides when a session goes idle.</summary>
    public TimeSpan MoveSweep { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>For tests: awaited when a restart has waited for the running turns.</summary>
    internal Func<Task>? Drained { get; init; }

    /// <summary>For tests: awaited before a forced restart cancels a session's turn.</summary>
    internal Func<string, Task>? Cancelling { get; init; }

    /// <summary>For tests: awaited, with the question's askId, when its asker's wait for the answer is cancelled.</summary>
    internal Func<string, Task>? AskWaitEnded { get; init; }

    /// <summary>For tests: awaited, with the host's ID, when a host that connected is through its handshake, just before it is taken.</summary>
    internal Func<string, Task>? TakingHost { get; init; }
    internal Func<string, Task>? BeforeHostAdoptionForTests { get; init; }
    internal TimeSpan? MailboxRecoveryWaitForTests { get; init; }
    internal Func<string, TimeSpan?>? MailboxRecoveryWaitForSessionForTests { get; init; }
}

/// <summary>
/// The ACP conductor: an ACP agent with many sessions for its clients and an ACP client of
/// every adapter. It routes each session to the adapter that owns it, journals the feed,
/// replays it on <c>session/load</c> and relays the agents' requests (approvals) to a
/// client attached to the session, holding them until one attaches.
/// </summary>
public sealed partial class Conductor : IAsyncDisposable
{
    internal Func<Task>? BeforeMachineMessageUseForTests { get; set; }
    readonly ConductorOptions options;
    readonly NativeHostShadow.Receiver? nativeReceiver;
    internal bool WantsNativeShadow => nativeReceiver is not null;
    readonly Dictionary<string, AgentHost> agents = new(StringComparer.Ordinal);
    readonly SessionStore store;
    readonly SemaphoreSlim nativeDiscoveryGate = new(1, 1);
    readonly UiMetadataStore? metadataStore;
    UiMetadataStore uiMetadata => metadataStore ?? throw new InvalidOperationException("No UI overlay in the native runtime.");
    internal UiMetadataStore UiMetadata => uiMetadata;
    readonly SemaphoreSlim uiMetadataGate = new(1, 1);
    const string AttributesKey = GorynychProtocol.MetaAttributes;
    readonly string journalDirectory;
    readonly ConcurrentDictionary<string, SessionFeed> feeds = new(StringComparer.Ordinal);
    readonly SubagentRouting subagents = new();
    internal bool AcpV2Enabled => options.AcpV2;
    internal bool NativeRuntime => options.NativeRuntime;
    internal bool SelectedNativeRoot(string sessionId) =>
        options.NativeSelection?.Contains(sessionId) ?? ((options.NativeHistoryRootForTests ?? nativeNewRoot) == sessionId);
    internal long PromptCancelEpoch(string sessionId) =>
        feeds.TryGetValue(sessionId, out var feed) ? feed.PromptCancelEpoch : 0;

    internal void CancelV2Prompts(string sessionId)
    {
        if (feeds.TryGetValue(sessionId, out var feed) && !feed.NativeHistoryOnly) feed.CancelV2Prompts();
    }
    readonly ConcurrentDictionary<ClientConnection, byte> clients = new();
    // The isolated native profile has no peer tools, recovery workers or
    // storage for accepted work. An accidental call into any of these
    // services must fail rather than opening a store on first use.
    sealed record CoordinationServices(ReportStore Reports, MailboxStore Mailbox, OutsideService Outside, MachinePeers Machines);
    readonly CoordinationServices? coordination;
    CoordinationServices Coordination => coordination ?? throw new InvalidOperationException("Agent coordination is disabled.");
    MachinePeers machinePeers => Coordination.Machines;
    internal string MachineName => options.MachineName;
    internal string? AddMachinePeer(string name, ClientConnection connection) => machinePeers.Accept(name, connection);
    internal void RemoveMachinePeer(string name, ClientConnection connection) => machinePeers.Disconnected(name, connection);
    internal void PeerConnected(string name, JsonRpcConnection rpc) => machinePeers.BindIncoming(name, rpc);
    internal void PeerDirectoryChanged(string name, JsonRpcConnection rpc) => machinePeers.DirectoryChanged(name, rpc);
    readonly string activityEpoch = Guid.NewGuid().ToString("N");

    void ActivityChanged(string sessionId, JsonObject snapshot)
    {
        // A native reader receives state directly. The compatibility feed
        // does not see those turns and can report idle during a real turn.
        if (NativeRuntime || removed.ContainsKey(sessionId) || store.Get(sessionId) is not { } record) return;
        coordination?.Machines.LocalChanged();
        if (options.AcpV2 && feeds.TryGetValue(sessionId, out var feed))
            Track(feed.PublishV2BackgroundAsync());
        foreach (var client in clients.Keys)
        {
            if (client.Init is null || (client.AgentScope is { } scope && !SameFamily(scope, record.Agent))) continue;
            var notification = snapshot.DeepClone().AsObject();
            notification["sessionId"] = sessionId;
            client.Notify(GorynychProtocol.MethodSessionState, notification);
        }
    }
    readonly CancellationTokenSource shutdown = new();
    readonly ConcurrentDictionary<string, string> peerTokens = new(StringComparer.Ordinal);   // token -> session
    readonly ConcurrentDictionary<string, string> sessionTokens = new(StringComparer.Ordinal); // session -> token
    readonly ConcurrentDictionary<string, ClientConnection> steerOrigins = new(StringComparer.Ordinal); // internal token -> sender, for a host record
    readonly ConcurrentDictionary<string, SteerJournalCallback> steerCallbacks = new(StringComparer.Ordinal);
    sealed class SteerJournalCallback(Action<SessionFeed.SteeredTurn?, string>? callback, JsonRpcConnection source, string? idempotencyKey)
    {
        internal JsonRpcConnection Source { get; } = source;
        internal string? IdempotencyKey { get; } = idempotencyKey;
        internal SessionFeed.SteeredTurn? Turn;
        internal string? Position;
        internal Exception? Failure;
        internal void Journaled(SessionFeed.SteeredTurn? turn, string position)
        {
            Turn = turn; Position = position;
            try { callback?.Invoke(turn, position); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            { Failure = e; }
        }
    }
    readonly ConcurrentDictionary<string, byte> removed = new(StringComparer.Ordinal); // deleted in this run
    readonly List<string> startupDrafts;
    readonly ConcurrentDictionary<Task, byte> cleanups = new();
    readonly CancellationTokenSource cleanupStop = new();
    readonly ConcurrentDictionary<string, long> lastUpdateNotice = new(StringComparer.Ordinal); // session -> tick of its last "added" or "updated"
    readonly ConcurrentDictionary<string, byte> trailingUpdateNotice = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<Task, byte> backgroundTurns = new();
    readonly ConcurrentDictionary<Task, byte> autoTitleTasks = new();
    readonly SemaphoreSlim autoTitleGate = new(4, 4); // bounded asks to adapters; generation itself is bounded there
    readonly SemaphoreSlim archiveGate = new(1, 1); // archive changes, so their session_info_updates keep the flag's order

    sealed class PendingNativeTitle
    {
        public readonly List<JsonObject> Updates = [];
    }
    readonly Lock nativeTitleGate = new();
    readonly Dictionary<string, PendingNativeTitle> pendingNativeTitles = new(StringComparer.Ordinal);

    long spawnCount;

    /// <summary>
    /// The gorynych tools whose approval the service answers yes for an agent that asks for MCP tools
    /// (Kimi): all of them (docs/service-protocol.md, "Approvals"). The service itself asks the person
    /// where it must: before a spawn the user did not ask for, and before a session not in full access
    /// asks one that is.
    /// </summary>
    static readonly HashSet<string> PreAllowedTools = [.. GorynychProtocol.PeerTools];

    /// <summary>The title source of a name given to <c>spawn_session</c>: harness titles do not replace it.</summary>
    const string SpawnTitle = "spawn";

    public Conductor(ConductorOptions options, IEnumerable<IAgentAdapter> adapters)
    {
        this.options = options;
        if (options.ObserveNative is { } observe) nativeReceiver = new(observe);
        Directory.CreateDirectory(options.DataDirectory);
        journalDirectory = Path.Combine(options.DataDirectory, "journal");
        if (NativeRuntime)
        {
            store = SessionStore.NativeCatalog();
            startupDrafts = [];
        }
        else
        {
            Directory.CreateDirectory(journalDirectory);
            store = options.SessionStoreFactory?.Invoke() ?? new SessionStore(Path.Combine(options.DataDirectory, "gorynych.db"));
            store.ReconcileSpawnAssignments();
            foreach (var r in store.All().Where(r => (r.Hold is not null || (bool?)r.SpawnAssignment?["heldBeforeClaim"] == true) && (string?)r.SpawnAssignment?["delivery"] == "queued" && r.SpawnAssignment?["initialPrompt"] is JsonValue))
                recoveredHeldSpawns.TryAdd(r.SessionId, 0);
            metadataStore = options.UiMetadataStoreFactory?.Invoke() ?? new UiMetadataStore(Path.Combine(options.DataDirectory, "gorynych.db"));
            startupDrafts = store.All().Where(r => r.Draft).Select(r => r.SessionId).ToList();
        }
        foreach (var a in adapters) agents[a.Name] = new AgentHost(a, this);
        // Embedded conductors can supply a reduced adapter set; retain a native family
        // when its ACP member is absent.
        OfferedAgents = options.OfferedAgents is null
            ? !agents.ContainsKey("claude-acp") && !agents.ContainsKey("codex-acp")
                ? agents.Keys.ToArray()
                : DefaultOfferedAgents.Where(agents.ContainsKey).Concat(agents.Keys.Where(a => !DefaultOfferedAgents.Contains(a) &&
                    (a is not ("claude" or "codex") || !agents.ContainsKey(a + "-acp")))).ToArray()
            : agents.Keys.Where(options.OfferedAgents.Contains).ToArray();
        if (OfferedAgents.Count == 0 || (options.OfferedAgents is not null && options.OfferedAgents.Any(a => !agents.ContainsKey(a))))
            throw new ArgumentException("offered agents must name available adapters");
        if (options.DefaultAgent is not null && !OfferedAgents.Contains(options.DefaultAgent))
            throw new ArgumentException("default agent must be offered");
        DefaultAgent = options.DefaultAgent ?? OfferedAgents.First();
        store.Changed = OnRecordChanged;
        store.Removed = r => { if (r.Listed) AnnounceList(r.SessionId, r.Agent, "removed"); };
        store.Active = AnnounceActivity;
        stoppedAgents = new HashSet<string>(options.StoppedAgents.Where(agents.ContainsKey), StringComparer.Ordinal);
        if (NativeRuntime)
        {
            StartupReportRecovery = Task.CompletedTask;
            return;
        }

        // A session's peer token outlives this run: the agent's peers server (in a host) keeps it.
        foreach (var r in store.All())
            if (r.PeerToken is { Length: > 0 } token && !r.Deleted)
            {
                peerTokens[token] = r.SessionId;
                sessionTokens[r.SessionId] = token;
            }
        coordination = new(
            options.ReportStoreFactory?.Invoke() ?? ReportStore.ForDataDirectory(options.DataDirectory),
            options.MailboxStoreFactory?.Invoke() ?? new MailboxStore(Path.Combine(options.DataDirectory, "gorynych.db"), clock: options.Time),
            new OutsideService(this),
            new MachinePeers(options.MachineName, PeerConfiguration.Read(PeerConfiguration.PathIn(options.DataDirectory)),
                PeerSessions, ReceiveMachineMessageAsync));
        InitializeMailbox();
        machinePeers.Start();
        ReconcileSpawnParentNotices();
        StartupReportRecovery = Task.Run(() => { QueueReportDeliveries(); return ReconcileReportInventoryAsync(); });
        Track(StartupReportRecovery);
        foreach (var session in recoveredHeldSpawns.Keys)
            if (store.Get(session)?.Hold is null) QueueRecoveredHeldSpawn(session);
    }

    public string DefaultAgent { get; }
    internal static readonly string[] DefaultOfferedAgents = ["claude-acp", "codex-acp", "kimi", "dsh", "omp"];
    internal IReadOnlyList<string> OfferedAgents { get; }

    internal string? OfferedAgent(string? name) => name is null ? null : OfferedAgents.Contains(name) ? name :
        agents.ContainsKey(name) ? OfferedAgents.Where(a => SameFamily(a, name)).SingleOrDefault() : null;

    /// <summary>Starts the adapter hosts; null when the adapters run in this process.</summary>
    internal IHostLauncher? Hosts => options.Hosts;

    // Snapshot once, before the service starts accepting clients. Other
    // adapters still use the slot recorded in each durable session.
    internal string[] ReturningNativeSlots(string adapter) =>
        NativeCatalog && adapter is ("claude-acp" or "codex-acp") && Hosts is { } hosts
            ? HostNames.NativeSlots(options.DataDirectory, adapter).Where(slot => hosts.IsAlive(adapter, slot)).ToArray()
            : [];

    internal Func<string, Task>? TakingHost => options.TakingHost;
    internal Task StartupReportRecovery { get; }
    internal Func<string, Task>? BeforeHostAdoptionForTests => options.BeforeHostAdoptionForTests;

    internal HostGeneration? ExpectedGeneration(string adapter) => options.HostGeneration?.Invoke(adapter);

    internal bool HostPerSession(string adapter) => options.SessionHosts.Contains(adapter);

    /// <summary>
    /// Whether the hosts stop with this conductor: yes when the service shuts down; no for a
    /// restart, after which they come back to the next conductor with their agents.
    /// </summary>
    public bool StopHostsOnExit { get; private set; } = true;

    // ---------------------------------------------------------------- adapter hosts

    /// <summary>
    /// A host connected to the host pipe: it must say hello first, with the token from the data
    /// folder, an adapter this service has, and a link version it takes; then its adapter's
    /// <see cref="AgentHost"/> takes it on (<see cref="AgentHost.AttachAsync"/>).
    /// </summary>
    public async Task ServeHostAsync(Stream input, Stream output, string name)
    {
        var rpc = new JsonRpcConnection(input, output, name) { Log = m => ServiceLog.Warn(m) };
        var hello = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.NotificationHandler = (method, p) =>
        {
            if (method == GorynychProtocol.MethodHostHello && p is JsonObject said) hello.TrySetResult(said);
            return Task.CompletedTask;
        };
        rpc.Start();
        var handshakeStage = "hello";
        try
        {
            var said = await hello.Task.WaitAsync(TimeSpan.FromSeconds(10), shutdown.Token);
            // What a process of the user's sends, before it proved anything: read as it may be.
            static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            var adapter = Text(said["adapter"]);
            var hostId = Text(said["hostId"]);
            var link = said["link"] is JsonValue l && l.TryGetValue<int>(out var version) ? version : 0;
            var slot = Text(said["slot"]) ?? "";
            var build = Text(said["build"]);
            var hostOptions = (said["options"] as JsonArray ?? []).Select(Text).OfType<string>().ToList();
            var pid = said["pid"] is JsonValue p && p.TryGetValue<int>(out var processId) ? processId : 0;
            string? refusal = null;
            if (!HostNames.SameToken(Text(said["token"]), options.HostToken)) refusal = "its token is not this service's";
            else if (adapter is null || !agents.ContainsKey(adapter)) refusal = $"this service has no adapter '{adapter}'";
            else if (string.IsNullOrEmpty(hostId)) refusal = "it has no ID";
            else if (link < GorynychProtocol.MinHostLinkVersion || link > GorynychProtocol.HostLinkVersion)
                refusal = $"it speaks host link {link}, and this service takes {GorynychProtocol.MinHostLinkVersion} to {GorynychProtocol.HostLinkVersion}";
            else if (options.Hosts is null) refusal = "this service runs its adapters in its own process";
            else if (adapter is not null && IsStopping(adapter)) refusal = $"the {adapter} adapter is stopped by a management command";
            if (refusal is not null)
            {
                // Stopped, not only closed: else it would try again until it is an orphan, and keep the
                // adapter's mutex, so that no host of this service's could start meanwhile.
                ServiceLog.Warn($"{name}: a host was refused, and stopped: {refusal}");
                // The greeting's PID is not trusted until its token has been verified.
                if (HostNames.SameToken(Text(said["token"]), options.HostToken))
                    HostStopWatchdog.Arm(pid, AgentHost.ProcessStartedAt(pid), name);
                try { await rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { }
                await rpc.DisposeAsync();
                return;
            }
            var greeting = new HostHello(hostId!, slot, build is null ? null : new HostGeneration(build, hostOptions), pid,
                said["_meta"] is JsonObject capabilities && capabilities[NativeHostShadow.Key] is JsonValue flag &&
                flag.TryGetValue<bool>(out var shadow) && shadow,
                said["_meta"] is JsonObject features && features[NativeHostRead.Key] is JsonValue readFlag &&
                readFlag.TryGetValue<bool>(out var read) && read);
            handshakeStage = "attach";
            if (!await agents[adapter!].AttachAsync(rpc, greeting, shutdown.Token)) await rpc.DisposeAsync();
        }
        catch (Exception e)
        {
            ServiceLog.Warn($"{name}: a host did not get through its handshake during {handshakeStage}: {ServiceLog.ExceptionText(e)}");
            await rpc.DisposeAsync();
        }
    }

    /// <summary>
    /// The turns a host that came back has running: each holds its session as a turn would
    /// (<see cref="SessionFeed.AdoptedTurn"/>), so a new prompt waits for it, a resuming client is
    /// told it is in progress, and the end the host reports later is marked.
    /// </summary>
    internal async Task AdoptAsync(AgentHost host, HostLink link, JsonObject report, CancellationToken ct)
    {
        if (coordination is not null && (string?)report["_meta"]?[GorynychProtocol.CapHostReportNote]?["failure"] is { } receiptFailure)
            Volatile.Write(ref reportRecoveryFailure, receiptFailure);
        foreach (var turn in (report["turns"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)turn["sessionId"] is not { } sessionId || removed.ContainsKey(sessionId)) continue;
            var promptId = (string?)turn["promptId"];
            long? hostTurn = turn["turn"] is JsonValue t && t.TryGetValue<long>(out var number) ? number : null;
            var feed = Feed(sessionId);
            if (feed.Adopted is not null) continue;
            // Nothing takes the turn of a session of this adapter before its host is here; were it
            // taken all the same, the turn runs untaken, and its end is marked when it comes.
            if (!await feed.TurnGate.WaitAsync(AdoptWait, ct))
            {
                ServiceLog.Warn($"{host.Name} {sessionId}: the session's turn stayed taken for {AdoptWait.TotalSeconds:0} s; its turn in the host is not taken back");
                continue;
            }
            var kind = (string?)turn["_meta"]?[GorynychProtocol.MetaHostTurnKind] ?? "unknown";
            var reportId = (string?)turn["_meta"]?[GorynychProtocol.MetaReportId];
            if (coordination is not null && kind == "unknown" && promptId is not null)
            {
                try
                {
                    var candidates = reports.FindByPrompt(sessionId, promptId).Where(r => r.Identity.HostId == link.HostId && !r.EndJournaled).ToArray();
                    if (candidates.Length == 1) { kind = "work"; reportId = candidates[0].ReportId; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    Volatile.Write(ref reportRecoveryFailure, "Cannot read adopted report identity: " + e.Message);
                }
            }
            var key = feed.BeginPrompt(promptId);
            feed.Handed(key);
            var adopted = new SessionFeed.AdoptedTurn(key, promptId, host.Name, hostTurn, link.HostId, kind, reportId)
            {
                NativeOwner = NativeRuntime && link.NativeRead ? link.Rpc : null,
            };
            if (!feed.Adopt(adopted))
            {
                feed.EndPrompt(key);
                feed.TurnGate.Release();
                continue;
            }
            feed.ClientTurn = true;
            feed.EnterUse();
            // A spawned session reports the end of its turn to its parent: with the text that comes from now on.
            if (store.Get(sessionId)?.ParentSessionId is not null) feed.BeginTurnText(ReportLimit + 1);
            ServiceLog.Info($"{host.Name} {sessionId}: took back a turn running in its host{(promptId is null ? "" : $" (prompt {promptId})")}");
        }
    }

    internal static TimeSpan AdoptWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The end of an adopted turn: the session is free again.</summary>
    void EndAdopted(SessionFeed feed, SessionFeed.AdoptedTurn turn)
    {
        feed.EndPrompt(turn.Key);
        feed.ClientTurn = false;
        feed.TurnEnded();
        feed.TurnGate.Release();
        feed.ExitUse();
        IdleFromNow(feed.SessionId);
    }

    static bool SameList(List<string>? a, List<string>? b) => (a ?? []).SequenceEqual(b ?? [], StringComparer.Ordinal);

    /// <summary>
    /// After a host is taken: the sessions a service before left open in it (<see cref="SessionRecord.HostOf"/>)
    /// are settled by what it reported: the turns it does not run and whose end is not in the journal
    /// ended nowhere (they were cut off with an earlier host of theirs), and each ends cancelled, with
    /// its mark. So are those of the adapter's sessions whose host is gone for good: it runs no more,
    /// or another host has its slot now. A host that came back has sent the ends it had by now.
    /// </summary>
    /// <param name="report">What a host that came back reported; null for a new host, which runs none of them.</param>
    internal async Task SettleAsync(AgentHost host, HostLink link, JsonObject? report)
    {
        var running = (report?["turns"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(t => (string?)t["promptId"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var record in store.All())
        {
            if (record.Agent != host.Name || removed.ContainsKey(record.SessionId)) continue;
            if (record.HostOf is null && record.HostPrompts is not { Count: > 0 }) continue;
            // A record of an earlier version names no host: its prompts were left to the one adapter-wide host.
            var its = record.HostOf == link.HostId || (record.HostOf is null && link.Slot.Length == 0);
            if (!its && host.HostIsAround(record)) continue;
            // One of this host's keeps its host named until the host is taken (HostTaken): until then
            // requests do not see it (AgentHost.AttachAsync), and a resume of the session waits for it by
            // that name, rather than open it in a second host.
            await SettlePromptsAsync(host, record, its ? running : [], keepHost: its && record.HostOf is not null);
        }
    }

    /// <summary>
    /// A host that came back is taken: its sessions are routed to it now, so their records no longer
    /// name it (SettleAsync kept it named until now). The exit names again where each one is open.
    /// </summary>
    // Build feeds outside the host route lock. Only a route successfully published for
    // this reattaching host may apply the conservative native-open authority below.
    internal Dictionary<string, SessionFeed> PrepareReattachedCodexRetake(IEnumerable<string> sessions) =>
        sessions.Where(id => !removed.ContainsKey(id) && store.Get(id) is { Deleted: false, Agent: "codex" })
            .Distinct(StringComparer.Ordinal).ToDictionary(id => id, Feed, StringComparer.Ordinal);

    internal void HostTaken(AgentHost host, HostLink link)
    {
        // The host's final snapshot follows replay but precedes route publication. Only
        // now can its state be persisted, and only for routes this host actually acquired.
        if (hostConfigSnapshots.TryGetValue(link.Rpc, out var snapshots))
            foreach (var id in snapshots.Keys)
                if (host.RouteOf(id)?.Rpc == link.Rpc)
                    SaveCurrentUpstreamConfig(host.Name, id, Feed(id), source: link.Rpc);
        if (link.HostId is not { } hostId) return;
        foreach (var record in store.All())
            if (record.Agent == host.Name && record.HostOf == hostId && record.HostPrompts is null && !removed.ContainsKey(record.SessionId))
                store.Update(record.SessionId, record.Agent, r =>
                {
                    if (r.HostOf != hostId) return;
                    r.HostOf = null;
                    r.HostSlot = null;
                });
    }

    /// <summary>A session's host from before is gone for good (<see cref="AgentHost.AwaitHostOfAsync"/>): its turns there ended nowhere.</summary>
    internal async Task SettleGoneAsync(AgentHost host, SessionRecord record)
    {
        await SettlePromptsAsync(host, record, [], keepHost: false);
        ClearAgentTurnNotice(record.SessionId);
    }

    async Task SettlePromptsAsync(AgentHost host, SessionRecord record, HashSet<string> running, bool keepHost)
    {
        var feed = Feed(record.SessionId);
        var unresolved = new List<string>();
        foreach (var promptId in record.HostPrompts ?? [])
        {
            if (running.Contains(promptId) || feed.HasEndMark(promptId)) continue;
            ReportInfo[] retained;
            try { retained = reports.FindByPrompt(record.SessionId, promptId).Where(r => r.Identity.HostId is not null).ToArray(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
            {
                Volatile.Write(ref reportRecoveryFailure, "Cannot settle report identity: " + e.Message);
                unresolved.Add(promptId);
                continue;
            }
            if (retained.Length > 0)
            {
                foreach (var report in retained) await ReconcileReportInventoryAsync(report.Identity.HostId);
                if (!feed.HasEndMark(promptId)) unresolved.Add(promptId);
                continue; // unresolved report persistence is not native cancellation
            }
            ServiceLog.Warn($"{host.Name} {record.SessionId}: prompt {promptId} went on in a host that is gone; it ends cancelled");
            await MarkPromptEndAsync(feed, promptId, null, new IOException("its host went"));
        }
        if (unresolved.Count > 0) { store.Update(record.SessionId, record.Agent, r => r.HostPrompts = unresolved); return; }
        if (keepHost && record.HostPrompts is null) return;
        store.Update(record.SessionId, record.Agent, r =>
        {
            r.HostPrompts = null;
            if (keepHost) return;
            r.HostOf = null;
            r.HostSlot = null;
        });
    }

    // ---------------------------------------------------------------- moving sessions off stale hosts

    int sweeping; // a sweep of stale hosts runs

    /// <summary>A host connected: if any of the adapter's is stale, its idle sessions move now, and a sweep looks again now and then.</summary>
    internal void HostAttached(AgentHost host, HostLink link)
    {
        host.Reap();
        // This runs after routes become visible; earlier inventory may have run during handshake.
        QueueReportDeliveries();
        if (host.Links.Any(l => !l.Current)) RunCleanup(() => MoveIdleAsync(host));
        if (Interlocked.Exchange(ref sweeping, 1) == 0) Track(Task.Run(SweepStaleAsync));
    }

    async Task SweepStaleAsync()
    {
        try
        {
            while (!cleanupStop.IsCancellationRequested)
            {
                await Task.Delay(options.MoveSweep, cleanupStop.Token);
                foreach (var host in agents.Values)
                {
                    host.RefreshGenerationIdentity();
                    if (host.Links.Any(l => !l.Current)) await MoveIdleAsync(host);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Moves every idle session off the adapter's stale hosts, and stops those that are left with none.</summary>
    async Task MoveIdleAsync(AgentHost host)
    {
        foreach (var link in host.Links.Where(l => !l.Current))
            foreach (var sessionId in host.SessionsOf(link))
                try { await TryMoveAsync(sessionId, holdingTurn: false, cleanupStop.Token); }
                catch (Exception e) when (e is not OperationCanceledException) { ServiceLog.Warn($"{host.Name} {sessionId}: not moved: {e.Message}"); }
        host.Reap();
    }

    /// <summary>A session went idle: if it is open in a stale host, it moves now.</summary>
    void MoveIfStale(string sessionId)
    {
        if (options.Hosts is null || store.Get(sessionId) is not { } record || !agents.TryGetValue(record.Agent, out var host) || !host.IsStale(sessionId)) return;
        RunCleanup(async () =>
        {
            try { await TryMoveAsync(sessionId, holdingTurn: false, cleanupStop.Token); }
            catch (Exception e) when (e is not OperationCanceledException) { ServiceLog.Warn($"{host.Name} {sessionId}: not moved: {e.Message}"); }
        });
    }

    /// <summary>What became of a session that a move was tried for (<see cref="TryMoveAsync"/>).</summary>
    internal enum Move
    {
        /// <summary>It is open in no stale host now: nowhere (its next use opens it in a current one), or already in a current one.</summary>
        Done,
        /// <summary>Its agent runs a turn of its own in it, asks something in it, or a turn of a client's runs or waits: it moves once that ends.</summary>
        Wait,
        /// <summary>It stays where it is for now: retained background work, a draft its agent cannot open elsewhere, or a host that goes only as a whole while another session of it is busy.</summary>
        Stay,
    }

    /// <summary>How long the close of a session that moves may take before the move counts as failed.</summary>
    internal static TimeSpan MoveCloseTimeout { get; set; } = TimeSpan.FromSeconds(30);

    static readonly TimeSpan ClaudeMoveWriterGrace = TimeSpan.FromSeconds(5);
    static readonly TimeSpan ClaudeMoveWriterPoll = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan StaleAgentTurnQuiet = TimeSpan.FromMinutes(30);

    /// <summary>How often a turn that waits for its session to move tries again, besides when its agent's turn or question ends.</summary>
    internal static TimeSpan MoveRetry { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Whether the session could open in another instance of its agent: it had a turn, or its agent
    /// keeps a draft (Kimi, DSH) or opens one afresh under its ID (the Claude adapter, <c>gorynych/draft</c>).
    /// Codex keeps nothing of a thread before its first turn (<c>gorynych/draftsNotDurable</c>): its
    /// draft can be had only in the app-server that made it.
    /// </summary>
    static bool OpensElsewhere(HostLink on, SessionFeed feed) =>
        !on.DraftsNotDurable || !feed.NativeHistoryOnly && feed.Journal.HasTurns;

    /// <summary>
    /// Moves a session open in a host of an earlier generation to one of the current, if it is idle
    /// there: no turn runs or waits in it (or this caller holds its turn, to run one in the new host),
    /// its agent asks nothing in it, no observed background work retains it, and it could open
    /// elsewhere (<see cref="OpensElsewhere"/>). It is
    /// closed in the old host (Codex lets go of the thread's writer lock before the close answers), and
    /// the next use opens it in a host of the current generation, which catches its journal up from its
    /// mark (<see cref="OpenAsync"/>): what the journal has is not sent again, and what it lacks is
    /// added. A prompt that comes meanwhile waits for the session's gates and goes to the new host. A
    /// close that fails leaves it to its old host (<see cref="AgentHost.Pin"/>). An agent that cannot
    /// close one session has its stale host stopped as a whole instead (<see cref="TryStopWholeAsync"/>).
    /// </summary>
    internal async Task<Move> TryMoveAsync(string sessionId, bool holdingTurn, CancellationToken ct, bool reopening = false)
    {
        if (removed.ContainsKey(sessionId) || store.Get(sessionId) is not { Deleted: false } record
            || !agents.TryGetValue(record.Agent, out var host)) return Move.Stay;
        if (host.RouteOf(sessionId) is not { Current: false } stale) return Move.Done;
        var feed = Feed(sessionId);
        if (!OpensElsewhere(stale, feed)) return Move.Stay;
        // A generation change gives no authority to cancel an active
        // native reader, its question, or another root in the host.
        if (NativeRuntime && (!stale.CanClose || feed.Users != 0 || feed.Clients().Length != 0)) return Move.Stay;
        if (!stale.CanClose) return await TryStopWholeAsync(host, stale, holdingTurn ? sessionId : null);
        await feed.LifeGate.WaitAsync(ct);
        var turnTaken = false;
        try
        {
            if (store.Get(sessionId)?.Agent != host.Name) return Move.Done;
            if (!holdingTurn)
            {
                if (!feed.TurnGate.Wait(0)) return Move.Wait;
                turnTaken = true;
            }
            if (feed.AgentTurnRunning || feed.Asking > 0)
            {
                if (!NativeRuntime && !holdingTurn && host.Name == "claude-acp" && feed.AgentTurnRunning && feed.Asking == 0 && feed.PendingRequests == 0 && !feed.HasBackgroundWork &&
                    feed.Adopted is null && feed.PromptsInProgress().Length == 0 &&
                    options.Time.GetUtcNow() - feed.LastActivity >= StaleAgentTurnQuiet && feed.RequestStaleTurnStop())
                {
                    await stale.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject
                    { ["sessionId"] = sessionId, ["_meta"] = new JsonObject { ["gorynych/cancelOrigin"] = "service" } });
                }
                return holdingTurn && !feed.AgentTurnRunning ? Move.Stay : Move.Wait;
            }
            if (!reopening && options.Time.GetUtcNow() - feed.LastCleanupActivity < options.CleanupQuietPeriod) return Move.Stay;
            // Background work may outlive its foreground turn and an unavailable snapshot.
            // Keep using its old host until the work ends rather than blocking new prompts.
            if (feed.HasBackgroundWork) return Move.Stay;
            await feed.OpenGate.WaitAsync(ct);
            try
            {
                if (host.RouteOf(sessionId) is not { Current: false } on) return Move.Done;
                if (!OpensElsewhere(on, feed)) return Move.Stay;
                if (feed.HasBackgroundWork) return Move.Stay;
                if (!reopening && options.Time.GetUtcNow() - feed.LastCleanupActivity < options.CleanupQuietPeriod) return Move.Stay;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(MoveCloseTimeout);
                NativeIngress.Cursor? position = null;
                if (NativeRuntime && (position = feed.TakeIdleNativePosition(on, requireReplay: reopening)) is null) return Move.Stay;
                if (await CloseInAgentAsync(host, on.Rpc, sessionId, ct, timeout.Token, guardedAt: position))
                {
                    if (host.Name == "claude-acp") feed.ClaudeMoveClosedAt = options.Time.GetTimestamp();
                    ServiceLog.Info($"{host.Name} {sessionId}: moved off host {on.HostId} ({on.Generation?.ToString() ?? "an earlier version"}); " +
                        "it opens in a host of the current generation at its next use");
                }
                else
                    ServiceLog.Warn($"{host.Name} {sessionId}: not moved off host {on.HostId}: its close failed there; it opens there again at its next use, " +
                        "and moves once a close succeeds or that host has exited");
                return Move.Done;
            }
            finally
            {
                feed.OpenGate.Release();
            }
        }
        finally
        {
            if (turnTaken) feed.TurnGate.Release();
            feed.LifeGate.Release();
        }
    }

    /// <summary>
    /// An agent that cannot close one session (none today): its stale host goes as a whole, once none
    /// of its sessions has a turn running or waiting or its agent asking something, and each could open
    /// elsewhere. The host is marked stopping first, so nothing new goes to it; then each session's gates
    /// are taken without waiting (one that is busy calls the stop off, and a later idle moment tries
    /// again); then the host is stopped, and its sessions are open nowhere before the gates let go, so a
    /// prompt that waited for them opens its session in a host of the current generation. Drafts there go
    /// with it as any session does: each opens again where its agent keeps it or opens it afresh.
    /// </summary>
    /// <param name="turnHeldFor">The session whose turn the caller holds, for a prompt in it.</param>
    internal async Task<Move> TryStopWholeAsync(AgentHost host, HostLink link, string? turnHeldFor)
    {
        // Another stop of it is on its way, or it is gone: the session stays where it is open now.
        if (!host.BeginStop(link)) return turnHeldFor is not null && host.RouteOf(turnHeldFor) != link ? Move.Done : Move.Stay;
        var held = new List<(SessionFeed Feed, bool Turn)>();
        var stopped = false;
        try
        {
            foreach (var sessionId in host.SessionsOf(link))
            {
                var feed = Feed(sessionId);
                var mine = sessionId == turnHeldFor;
                // The session the caller holds the turn of waits for its own agent; another one that is busy keeps the host for now.
                var busy = mine ? Move.Wait : Move.Stay;
                if (!feed.LifeGate.Wait(0)) return busy;
                if (!mine && !feed.TurnGate.Wait(0))
                {
                    feed.LifeGate.Release();
                    return busy;
                }
                if (!feed.OpenGate.Wait(0))
                {
                    if (!mine) feed.TurnGate.Release();
                    feed.LifeGate.Release();
                    return busy;
                }
                held.Add((feed, !mine));
                if (feed.AgentTurnRunning) return busy;
                if (feed.Asking > 0) return Move.Stay;
                if (feed.HasBackgroundWork) return Move.Stay;
                if (options.Time.GetUtcNow() - feed.LastCleanupActivity < options.CleanupQuietPeriod) return Move.Stay;
                if (!OpensElsewhere(link, feed)) return Move.Stay;
            }
            await host.StopAndForgetAsync(link, "none of its sessions is busy, and its agent cannot close them one by one");
            stopped = true;
            return Move.Done;
        }
        finally
        {
            if (!stopped) host.CancelStop(link);
            foreach (var (feed, turn) in held)
            {
                feed.OpenGate.Release();
                if (turn) feed.TurnGate.Release();
                feed.LifeGate.Release();
            }
        }
    }

    /// <summary>
    /// What keeps a session in a stale host, for <c>_gorynych/status</c>: what it waits for before it
    /// moves (<see cref="TryMoveAsync"/>).
    /// </summary>
    string WhyNotMoved(HostLink link, string sessionId)
    {
        var feed = Feed(sessionId);
        if (feed.TurnRunning || feed.AgentTurnRunning) return "a turn runs in it: it moves once the turn ends";
        if (feed.Asking > 0) return "an agent question keeps it here until answered; new prompts can run here";
        if (feed.HasBackgroundWork) return "background work is active or awaiting confirmation: it moves once completion is confirmed";
        if (!OpensElsewhere(link, feed))
            return "a draft its agent cannot open in another host: it moves after its first turn there, or goes when its client lets go of it";
        if (!link.CanClose) return "its agent cannot close one session: the host goes as a whole once none of its sessions is busy";
        return "it moves at the next look";
    }

    /// <summary>
    /// With the session's turn held: the connection the turn goes to. A session open in a host of an
    /// earlier generation moves now to one of the current; one whose agent runs a turn is waited for,
    /// while an open question keeps the session in its old host, where this turn can run; one
    /// that moved while this waited for the turn is followed. What stays in a stale host
    /// (<see cref="Move.Stay"/>) takes the turn there. A session its agent opened for reading only is
    /// opened again first (<see cref="RetakeAsync"/>), and refused while it is still read-only.
    /// </summary>
    /// <param name="forAgent">The turn is another session's message (a question, a report): a refusal is worded for an agent.</param>
    async Task<JsonRpcConnection> RpcForTurnAsync(SessionRecord record, JsonRpcConnection rpc, CancellationToken ct, bool forAgent = false)
    {
        var host = HostOf(record);
        var feed = Feed(record.SessionId);
        if (host.RouteOf(record.SessionId) is { Current: true } on && on.Rpc == rpc && !feed.NeedsRetakeFor(rpc)) return rpc;
        var live = (await EnsureLiveAsync(record, ct, holdingTurn: true)).Rpc;
        return feed.NeedsRetakeFor(live) ? await RetakeAsync(host, record, live, forAgent ? ReadOnlyUse.Message : ReadOnlyUse.Prompt, ct) : live;
    }

    /// <summary>What a read-only session was refused for, which its refusal's words follow.</summary>
    enum ReadOnlyUse
    {
        /// <summary>A client's prompt.</summary>
        Prompt,
        /// <summary>Another session's message: a question, a report.</summary>
        Message,
        /// <summary>A change of its settings: <c>session/set_config_option</c>, <c>session/set_mode</c>, <c>session/set_model</c>.</summary>
        Setting,
    }

    // ---------------------------------------------------------------- read-only sessions

    /// <summary>
    /// A turn for a session its agent opened for reading only: the agent is asked to open it again
    /// (<c>session/resume</c>, with the catch-up after the journal's mark), which takes it if it is
    /// free now (Codex takes the thread once the other app let it go), and brings into the journal
    /// what was made in the other app meanwhile. Still read-only, the turn is refused in words.
    /// </summary>
    async Task<JsonRpcConnection> RetakeAsync(AgentHost host, SessionRecord record, JsonRpcConnection rpc, ReadOnlyUse use, CancellationToken ct)
    {
        var feed = Feed(record.SessionId);
        await feed.OpenGate.WaitAsync(ct);
        try
        {
            if (host.RouteOf(record.SessionId) is { } on && feed.NeedsRetakeFor(on.Rpc))
            {
                await OpenAsync(host, on.Rpc, store.Get(record.SessionId) ?? record, ct);
                feed.ClearReattachedOpenRoute(on.Rpc);
                rpc = on.Rpc;
            }
        }
        finally
        {
            feed.OpenGate.Release();
        }
        if (feed.ReadOnly is { } state) throw ReadOnlyRefusal(record, state, use);
        return rpc;
    }

    /// <summary>
    /// The refusal of a turn or a change in a read-only session: its ID, why, and what to do, for
    /// the person or the asking agent. No <c>data</c>, which Zed would append to the message as raw
    /// JSON: the client has the flag from the session's state (load, resume and updates).
    /// </summary>
    static JsonRpcException ReadOnlyRefusal(SessionRecord record, SessionFeed.ReadOnlyState state, ReadOnlyUse use) => new(
        JsonRpcException.InvalidRequest, use switch
        {
            ReadOnlyUse.Message => $"Session {record.SessionId} is read-only for now, so it takes no message: {state.Reason} Ask again once it is free, or ask another session.",
            ReadOnlyUse.Setting => $"Session {record.SessionId} is read-only for now, so its settings cannot change: {state.Reason} Then change them again.",
            _ => $"Session {record.SessionId} is read-only for now: {state.Reason} Then send the prompt again.",
        });

    /// <summary>The read-only state a <c>_meta</c> says (<c>gorynych/interactivity</c>); null for full, also when it says nothing.</summary>
    internal static SessionFeed.ReadOnlyState? ReadOnlyOf(JsonNode? meta)
    {
        if (meta is not JsonObject m || TextOf(m[GorynychProtocol.MetaInteractivity]) != GorynychProtocol.InteractivityReadOnly) return null;
        return new(TextOf(m[GorynychProtocol.MetaInteractivityReason]) is { Length: > 0 } reason ? reason : "Its agent takes no prompt in it now.",
            TextOf(m[GorynychProtocol.MetaOpenElsewhere]));
    }

    static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Says a session's interactivity in a <c>_meta</c>, in full (<c>full</c> too), with why and who holds it while it is read-only.</summary>
    static JsonObject PutInteractivity(JsonObject meta, SessionFeed.ReadOnlyState? state)
    {
        meta[GorynychProtocol.MetaInteractivity] = state is null ? GorynychProtocol.InteractivityFull : GorynychProtocol.InteractivityReadOnly;
        meta.Remove(GorynychProtocol.MetaInteractivityReason);
        meta.Remove(GorynychProtocol.MetaOpenElsewhere);
        if (state is null) return meta;
        meta[GorynychProtocol.MetaInteractivityReason] = state.Reason;
        if (state.OpenElsewhere is { } holder) meta[GorynychProtocol.MetaOpenElsewhere] = holder;
        return meta;
    }

    /// <summary>
    /// Takes the session's interactivity from what its agent said. When it changed, the attached
    /// clients are told: a <c>session_info_update</c> with the value in full, and a notice to those
    /// that show notices; neither is journaled, since it is the session's state, not its history.
    /// </summary>
    async Task SetInteractivityAsync(SessionFeed feed, SessionFeed.ReadOnlyState? state, JsonRpcConnection? openSource = null)
    {
        if (openSource is null) { if (!feed.SetReadOnly(state)) return; }
        else if (!feed.TrySetReadOnlyFromOpen(openSource, state, out var changed) || !changed) return;
        ServiceLog.Info($"{feed.SessionId}: {(state is null ? "can be written to again" : $"read-only: {state.Reason}")}");
        var update = new JsonObject { ["sessionUpdate"] = "session_info_update", ["_meta"] = PutInteractivity(new JsonObject(), state) };
        await feed.PublishAsync(update, except: null, () => { }, journal: false);
        await feed.SendLiveAsync(NoticeOf(state), c => c.TakesNotices && c.Tell(feed.SessionId, state));
        if (state is null) QueueReportDeliveries(feed.SessionId);
    }

    /// <summary>The notice that tells a person the session is read-only now, and why, or that it can be written to again.</summary>
    static JsonObject NoticeOf(SessionFeed.ReadOnlyState? state) => AcpJson.ToNode<SessionUpdate>(state is null
        ? new Notice { Severity = NoticeSeverity.Info, Title = "You can write here again", Description = "Nothing else holds this session now." }
        : new Notice { Severity = NoticeSeverity.Warning, Title = "Read-only for now", Description = state.Reason })!.AsObject();

    /// <summary>
    /// A client that opens a read-only session is told why it takes no prompt, if it shows notices,
    /// once: not again on the same connection, nor after a reconnect when its link says it shows it.
    /// </summary>
    static async Task NoticeOnOpenAsync(SessionFeed feed, ClientConnection client)
    {
        // Also writable again, when its link said it shows the session read-only: a change it missed.
        var state = feed.ReadOnly;
        if (client.Tell(feed.SessionId, state) && client.TakesNotices)
            await feed.SendLiveAsync(NoticeOf(state), c => ReferenceEquals(c, client));
        await feed.SendConfigWarningAsync();
    }

    /// <summary>For each session, its place in the host's stream: what the host sends again must follow it.</summary>
    internal JsonObject HostCursors(string hostId, IEnumerable<string> sessions, ReportInventorySnapshot? snapshot = null,
        JsonObject? unloaded = null)
    {
        var after = new JsonObject();
        if (NativeRuntime)
        {
            // The surviving host can still close an adopted turn. No
            // persisted cursor or report inventory can acknowledge it.
            foreach (var session in sessions) after[session] = 0L;
            return after;
        }
        HashSet<string>? replayParents = null;
        try
        {
            // Revalidate after reconciliation: receipt publication may have changed the snapshot.
            snapshot = reports.InventorySnapshot(snapshot);
            replayParents = snapshot.Items.Where(x => x.Identity.Parent is not null &&
                x.Delivery is { DispatchStarted: true } d && d.HostId == hostId &&
                x.Status is "claimed" or "accepted" or "uncertain")
                .Select(x => x.Identity.Parent!).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { Volatile.Write(ref reportRecoveryFailure, "Report replay inventory failed: " + e.Message); }
        foreach (var sessionId in sessions)
            if (!removed.ContainsKey(sessionId))
            {
                // A later ordinary event may have advanced the journal cursor past an
                // unresolved report-delivery terminal retained by this host.
                try
                {
                    var feed = Feed(sessionId);
                    if (!feed.NativeHistoryOnly && store.Get(sessionId) is { Deleted: false, Agent: "codex" or "claude" })
                        foreach (var update in feed.Journal.ReadAll())
                            if (SubagentRouting.Announcement(update) is { } child)
                                subagents.Announce(SubagentRouting.SessionOf(update) ?? sessionId, child, sessionId);
                    after[sessionId] = replayParents is null || replayParents.Contains(sessionId) ? 0 : feed.HostCursor(hostId);
                }
                catch (InvalidDataException e)
                {
                    // Never acknowledge unseen events or disable recovery for other sessions.
                    ServiceLog.Warn($"{sessionId}: cannot read host replay cursor: {e.Message}");
                    after[sessionId] = 0L;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
                { Volatile.Write(ref reportRecoveryFailure, "Report replay inventory failed: " + e.Message); after[sessionId] = 0; }
            }
        // Fully evicted idle sessions have no replay frames and no route.
        // Never extend a replay acknowledgement from a SQLite receipt alone.
        if (unloaded is not null && replayParents is not null)
            foreach (var (id, value) in unloaded)
            {
                if (after.ContainsKey(id) || removed.ContainsKey(id) || replayParents.Contains(id) ||
                    value is not JsonObject saved || saved["through"] is not JsonValue at ||
                    !at.TryGetValue<long>(out var through) || through <= 0 ||
                    UpdateMetadata.Text(saved["sha256"]) is not { Length: 64 } digest ||
                    store.Get(id) is not { Deleted: false } record) continue;
                var stamp = FormattableString.Invariant($"{hostId}/{through}");
                feeds.TryGetValue(id, out var current);
                if (current?.LastTakenFromHost != stamp && record.HostSeen != stamp &&
                    record.OtherHostSeen?.Contains(stamp) != true) continue;
                try
                {
                    if ((current?.Journal ?? NewJournal(id)).MatchesUnload(digest) ||
                        options.VerifyHostJournalForTests && CanRecoverUnloaded(record, stamp, digest))
                        after[id] = through;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { ServiceLog.Warn($"{id}: cannot check the unloaded journal: {e.Message}"); }
            }
        return after;
    }

    /// <summary>A host kept fewer updates than the session missed: the journal lacks some, and says so.</summary>
    internal void HostTrimmed(AgentHost host, string sessionId, bool returningProjection)
    {
        var feed = Feed(sessionId);
        if (feed.NativeHistoryOnly) return;
        ServiceLog.Warn($"{host.Name} {sessionId}: its host had let go of updates this service had not journaled; the journal is marked trimmed");
        // An insertion can be among the numbered frames the host already
        // evicted. The surviving terminal cannot certify the missing prefix.
        if (returningProjection) feed.MarkReplayGap();
        else feed.Journal.MarkTrimmed();
    }

    /// <summary>
    /// A host reports how a prompt ended, before its answer (<c>_gorynych/turn_ended</c>). The end is
    /// marked here, with the report's place in the host's stream, so it is in the journal exactly once:
    /// whether this service sent the prompt and its answer follows, or an earlier one sent it and the
    /// answer was lost with it. A turn taken back from the host (<see cref="AdoptAsync"/>) is over.
    /// </summary>
    async Task OnTurnEndedAsync(AgentHost host, JsonObject report, bool hostSeqTaken = false, string? sourceHostId = null,
        JsonRpcConnection? source = null, TaskCompletionSource? deferredEnd = null)
    {
        if ((string?)report["sessionId"] is not { } sessionId || removed.ContainsKey(sessionId)) return;
        var feed = Feed(sessionId);
        if (feed.NativeHistoryOnly)
        {
            // Terminal replay may precede route publication. Only the exact
            // hosted turn taken back on this RPC can release its turn gate.
            if (NativeRuntime && feed.Adopted is { } held &&
                held.MatchesNativeEnd(host.Name, sourceHostId, source, report) &&
                feed.EndAdoptedIf(held) is { } finished)
                EndAdopted(feed, finished);
            return;
        }
        var hostSeq = (string?)report["_meta"]?[GorynychProtocol.MetaHostSeq];
        if (!hostSeqTaken && feed.HasSteeringInFlight &&
            !(hostSeq is not null && SessionJournal.TryParseHostSeq(hostSeq, out var existingHost, out var existingSequence) &&
              existingSequence <= feed.HostCursor(existingHost)))
        {
            // Report import also publishes its preview; it must wait for the journal callback.
            var deferredAdmission = admittedReports.Values.FirstOrDefault(a => a.Session == sessionId && a.PromptId == (string?)report["promptId"]);
            if (deferredAdmission is not null) Volatile.Write(ref deferredAdmission.TerminalDeferred, 1);
            var link = host.RouteOf(sessionId);
            var done = link != null && link.Rpc == source && !link.Rpc.IsClosed &&
                SessionJournal.TryParseHostSeq(hostSeq, out var producer, out var end) &&
                producer == sourceHostId && producer == link.HostId && end > feed.HostCursor(producer) &&
                (string?)report["promptId"] is { Length: > 0 } id ? feed.RegisterDeferredEnd(id, link) : null;
            Track(Task.Run(async () =>
            {
                try
                {
                    await feed.WaitForSteeringAsync();
                    await OnTurnEndedAsync(host, report, hostSeqTaken: true, sourceHostId, deferredEnd: done?.Settled);
                }
                finally { done?.Finished.TrySetResult(); }
            }));
            return;
        }
        if (!ImportTerminal(report, sessionId)) return; // no cursor or end mark before durable import and ACK
        try
        {
            if (sourceHostId is not null && hostSeq is not null &&
                SessionJournal.TryParseHostSeq(hostSeq, out var terminalHost, out var terminalSequence) && terminalHost == sourceHostId &&
                ((string?)report["result"]?["stopReason"] is { Length: > 0 } ||
                 report["error"] is JsonObject terminalError && terminalError["code"] is JsonValue errorCode &&
                    errorCode.TryGetValue<int>(out _) && (string?)terminalError["message"] is { Length: > 0 }) &&
                (string?)report["promptId"] is { } terminalPrompt)
            {
                var failed = report["error"] is not null;
                var sender = failed ? mailbox.RecoveredMailboxSender(sessionId, terminalPrompt, sourceHostId) : null;
                var notify = sender is not null && sender != "service" &&
                    (sender.StartsWith("outside:", StringComparison.Ordinal) || store.Get(sender) is { Deleted: false }) ? sender : null;
                if (mailbox.SettleRecoveredMailbox(sessionId, terminalPrompt, sourceHostId, terminalSequence, failed, notify) && notify is not null)
                    QueueMailbox(notify);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ServiceLog.Warn($"{sessionId}: recovered mailbox terminal could not be saved: {e.Message}");
            return; // Keep the host cursor for replay.
        }
        try
        {
            lock (restartGate)
                if (!cleanupStop.IsCancellationRequested && store.Get(sessionId) is { } owner && owner.Agent == host.Name)
                    store.RecordSpawnDelivery(sessionId, (string?)report["promptId"], report["error"] is null ? "delivered" : "failed");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Volatile.Write(ref reportRecoveryFailure, "Spawn assignment delivery could not be saved: " + e.Message);
            return; // retain terminal for recovery, rather than advance its cursor
        }
        if (!hostSeqTaken && hostSeq is not null && SessionJournal.TryParseHostSeq(hostSeq, out var streamHost, out var sequence) &&
            sequence <= feed.HostCursor(streamHost))
        {
            try
            {
                var oldPrompt = (string?)report["promptId"];
                if (HasUnresolvedDeliveryTerminal(report, sessionId, oldPrompt, hostSeq))
                    ObserveReportDeliveryTerminal(report, sessionId, oldPrompt!, hostSeq);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            { Volatile.Write(ref reportRecoveryFailure, "Report terminal reconciliation failed: " + e.Message); }
            // This is an older event. It can settle only its delivery; it must not
            // touch the current turn's mark, activity or adopted-turn state.
            return;
        }
        var promptId = (string?)report["promptId"];
        var result = report["result"];
        Exception? failure = report["error"] is JsonObject error
            ? new JsonRpcException(error["code"] is JsonValue c && c.TryGetValue<int>(out var code) ? code : JsonRpcException.InternalError, (string?)error["message"] ?? "the prompt failed")
            : null;
        KeepMark(feed, result);
        if (promptId is not null)
        {
            var admission = admittedReports.Values.FirstOrDefault(a => a.Session == sessionId && a.PromptId == promptId);
            try
            {
                // Delivery disposition must be durable before the terminal cursor can be
                // journaled. Otherwise a failed disposition write would hide this terminal
                // from replay after a service restart.
                var deliveryTerminal = report["_meta"]?[GorynychProtocol.MetaReportDelivery] is not null ||
                    reports.FindDeliveryByPrompt(sessionId, promptId).Length != 0;
                if (deliveryTerminal && !ObserveReportDeliveryTerminal(report, sessionId, promptId, hostSeq))
                    throw new InvalidOperationException("Report delivery terminal lacks matching durable host correlation");
                var marked = await MarkPromptEndAsync(feed, promptId, result, failure, hostSeq, deferredEnd);
                if (!marked && !feed.HasEndMark(promptId)) throw new InvalidOperationException("terminal journal mark failed");
                var matching = reports.FindByPrompt(sessionId, promptId).Where(item => item.ProducerAck).ToArray();
                var reportId = (string?)report["_meta"]?[GorynychProtocol.MetaReportId];
                var persisted = reportId is null ? matching.SingleOrDefault() : matching.FirstOrDefault(item => item.ReportId == reportId);
                if (persisted is not null) reports.RecordEndJournaled(persisted.ReportId);
                if (!ObserveReportDeliveryTerminal(report, sessionId, promptId, hostSeq))
                    throw new InvalidOperationException("Report delivery terminal lacks matching durable host correlation");
                admission?.EndReady.TrySetResult();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            {
                Volatile.Write(ref reportRecoveryFailure, $"Report terminal journal for {sessionId} remains unresolved: {e.Message}");
                admission?.EndReady.TrySetException(new ReportPersistenceException($"Report {admission.Id} was imported but its terminal journal mark failed: {e.Message}; recovery required.", e));
                return; // retain cursor on journal or journal-evidence failure
            }
        }
        if (hostSeq is not null) feed.TakeFromHost(hostSeq);
        long? hostTurn = report["turn"] is JsonValue t && t.TryGetValue<long>(out var number) ? number : null;
        if (feed.Adopted is { HostId: { } adoptedHost } &&
            (hostSeq is null || !SessionJournal.TryParseHostSeq(hostSeq, out var actualHost, out _) || actualHost != adoptedHost)) return;
        if (feed.EndAdopted(hostTurn) is not { } turn) return;
        if (turn.TurnKind == "work" && store.Get(sessionId)?.ParentSessionId is not null)
            ReportTurnEnd(sessionId, failure is null ? Outcome(result) : $"failed: {failure.Message}", feed.EndTurnText());
        else if (turn.TurnKind == "unknown" && store.Get(sessionId) is { ParentSessionId: not null, ReportToParent: true })
            await ReportPersistenceNoticeAsync(feed, new ReportPersistenceException("An adopted legacy turn ended with unknown provenance; report eligibility and full output could not be observed."));
        EndAdopted(feed, turn);
        ServiceLog.Info($"{host.Name} {sessionId}: the turn it took back from its host ended{(promptId is null ? "" : $" (prompt {promptId})")}");
    }

    /// <summary>The service's side of the gorynych-outside MCP server, for agents outside Gorynych.</summary>
    internal OutsideService Outside => Coordination.Outside;
    public string ServiceId => options.ServiceId;
    public IReadOnlyDictionary<string, AgentHost> Agents => agents;
    public SessionStore Store => store;

    /// <summary>Cancelled when a client asks the service to exit.</summary>
    public CancellationToken ShutdownRequested => shutdown.Token;

    public void RequestShutdown()
    {
        try { shutdown.Cancel(); }
        catch (ObjectDisposedException) { } // disposed: stopped already
    }

    // ---------------------------------------------------------------- restart

    readonly Lock restartGate = new();
    readonly CancellationTokenSource drainStop = new(); // a restart with hosts: prompts waiting for a turn go to the next service
    Task<JsonObject>? restart;
    volatile bool draining;
    long restartNumber;

    /// <summary>How long a restart waits for the running turns by default.</summary>
    public static readonly TimeSpan DefaultRestartTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long the turns a forced restart cancels get to end before it exits all the same.</summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);

    /// <summary>How long a restart with hosts waits for the prompts on their way to reach their turn (and be refused).</summary>
    internal static readonly TimeSpan HostedDrainLimit = TimeSpan.FromSeconds(10);

    /// <summary>True while a restart drains: no new turn starts (<see cref="Restarting"/>).</summary>
    public bool Draining => draining;

    /// <summary>
    /// The error for a request that would start a turn while the service restarts: not carried out,
    /// so a client on the resumable link sends it again, to the next service, or to this one should
    /// the restart be called off (<c>data["gorynych/restarting"]</c>, and <c>data["gorynych/restart"]</c>,
    /// the number of the restart, as in <c>_gorynych/restarting</c> and <c>_gorynych/restart_aborted</c>).
    /// </summary>
    internal JsonRpcException Restarting() => new(JsonRpcException.InternalError,
        "The Gorynych service is restarting; send it again in a moment.",
        new JsonObject { [GorynychProtocol.MetaRestarting] = true, [GorynychProtocol.MetaRestart] = Interlocked.Read(ref restartNumber) });

    /// <summary>The params of <c>_gorynych/restarting</c> and <c>_gorynych/restart_aborted</c>.</summary>
    JsonObject RestartNotice() => new() { ["restart"] = Interlocked.Read(ref restartNumber) };

    /// <summary>For a client that connects while a restart drains.</summary>
    internal JsonObject? RestartingNotice() => draining ? RestartNotice() : null;

    /// <summary>
    /// <c>_gorynych/restart {wait?, timeoutSeconds?, force?}</c>: the service starts no new turn and
    /// tells its clients (<c>_gorynych/restarting</c>), waits for the running turns
    /// (<see cref="DrainAsync"/>), answers, and exits. When turns still run after the wait, it
    /// calls the restart off and serves on, unless <c>force</c> says to cancel them and exit. A
    /// second request while one drains waits for the same drain.
    /// </summary>
    internal async Task<JsonNode?> RestartAsync(JsonRpcRequest request)
    {
        static bool Flag(JsonNode? node, bool otherwise) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : otherwise;
        var wait = Flag(request.Params?["wait"], true);
        var force = Flag(request.Params?["force"], false);
        var timeout = request.Params?["timeoutSeconds"] is JsonValue t && t.TryGetValue<double>(out var seconds) && double.IsFinite(seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds))
            : DefaultRestartTimeout;
        Task<JsonObject> drain;
        lock (maintenanceGate)
        {
            if (stopTask is not null || managementExiting)
                return new JsonObject { ["restarted"] = false, ["reason"] = "a management stop is in progress", ["running"] = new JsonArray() };
            lock (restartGate)
            {
                draining = true; // reserve the restart before releasing the management barrier
                drain = restart ??= Task.Run(() => DrainAsync(wait ? timeout : TimeSpan.Zero, force));
            }
        }
        var result = await drain;
        if (result["restarted"] is JsonValue r && r.TryGetValue<bool>(out var restarted) && restarted)
        {
            // Exit once the answer is out; and in any case soon, should the asking client be gone.
            request.AfterResult(() => { RequestShutdown(); return Task.CompletedTask; });
            _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => RequestShutdown(), TaskScheduler.Default);
        }
        return result.DeepClone();
    }

    /// <summary>
    /// Starts no new turn from now on, tells the clients, and waits up to <paramref name="timeout"/>
    /// for the turns that run (a client's, a service turn, one of the agent's own, a prompt waiting
    /// for one). If none is left it exits: the journals are written as each update comes, so nothing
    /// is left to flush but the overlay, which the exit writes. If some are left, it calls the
    /// restart off (<see cref="CallOff"/>), which an update must not break; with
    /// <paramref name="force"/> it cancels them, gives them <see cref="CancelGrace"/> to end, and
    /// exits all the same. Whatever goes wrong on the way, the service is left serving, not draining.
    /// </summary>
    async Task<JsonObject> DrainAsync(TimeSpan timeout, bool force)
    {
        var number = Interlocked.Increment(ref restartNumber);
        draining = true;
        var exiting = false;
        try
        {
            foreach (var c in clients.Keys) c.Notify(GorynychProtocol.MethodRestarting, RestartNotice());
            if (options.Hosts is not null)
            {
                // The turns live on in their hosts, which come back to the next conductor: nothing of
                // the agents is waited for or cancelled. Only prompts still on their way to their
                // agent are, which are refused (and go whole to the next service) once they reach
                // their turn, waiting for one included.
                ServiceLog.Info($"restart {number}: the agents run on in their hosts; refusing the prompts still on their way");
                drainStop.Cancel();
                var onTheirWay = System.Diagnostics.Stopwatch.StartNew();
                while (feeds.Values.Any(f => !f.Retired && f.PromptsOnTheirWay > 0) && onTheirWay.Elapsed < HostedDrainLimit) await Task.Delay(50);
                var inHosts = feeds.Values.Count(f => !f.Retired && f.TurnRunning);
                ServiceLog.Info($"restart {number}: exiting; {inHosts} turns go on in their hosts");
                StopHostsOnExit = false;
                exiting = true;
                return new JsonObject
                {
                    ["restarted"] = true, ["processId"] = Environment.ProcessId, ["waitedSeconds"] = Math.Round(onTheirWay.Elapsed.TotalSeconds, 1),
                    ["cancelledTurns"] = 0, ["turnsInHosts"] = inHosts,
                };
            }
            ServiceLog.Info($"restart {number}: no new turn starts; waiting up to {timeout.TotalSeconds:0.#} s for the running ones");
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (Running().Any() && waited.Elapsed < timeout) await Task.Delay(100);
            var seconds = Math.Round(waited.Elapsed.TotalSeconds, 1);
            if (options.Drained is { } drained) await drained();
            var left = Running().ToList();
            if (left.Count > 0 && !force)
            {
                ServiceLog.Info($"restart {number}: {left.Count} turns still run after {seconds} s; called off");
                return new JsonObject
                {
                    ["restarted"] = false, ["processId"] = Environment.ProcessId, ["waitedSeconds"] = seconds,
                    ["running"] = new JsonArray(left.Select(f => (JsonNode)RunningEntry(f.SessionId)).ToArray()),
                };
            }
            foreach (var feed in left)
            {
                ServiceLog.Info($"restart {number}: cancelling the turn of {feed.SessionId}");
                try
                {
                    if (options.Cancelling is { } cancelling) await cancelling(feed.SessionId);
                    await ForwardNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = feed.SessionId }, feed.SessionId)
                        .WaitAsync(CancelGrace);
                }
                catch (Exception e)
                {
                    // One turn that cannot be cancelled does not keep the others, or the exit.
                    ServiceLog.Warn($"restart {number}: the cancel of {feed.SessionId} did not reach its agent: {e.Message}");
                }
            }
            var grace = System.Diagnostics.Stopwatch.StartNew();
            while (left.Count > 0 && Running().Any() && grace.Elapsed < CancelGrace) await Task.Delay(100);
            ServiceLog.Info($"restart {number}: waited {seconds} s, cancelled {left.Count} turns; exiting");
            exiting = true;
            return new JsonObject
            {
                ["restarted"] = true, ["processId"] = Environment.ProcessId, ["waitedSeconds"] = seconds, ["cancelledTurns"] = left.Count,
            };
        }
        finally
        {
            if (!exiting) CallOff(number);
        }
    }

    /// <summary>
    /// The restart is called off (turns still run, or the drain failed): new turns start again, and
    /// the clients hear it (<c>_gorynych/restart_aborted</c>), so a client on the link sends this
    /// service what it held for the next one. A later restart drains afresh.
    /// </summary>
    void CallOff(long number)
    {
        lock (restartGate)
        {
            draining = false;
            restart = null;
        }
        foreach (var c in clients.Keys) c.Notify(GorynychProtocol.MethodRestartAborted, new JsonObject { ["restart"] = number });
        if (coordination is null) return;
        foreach (var recipient in mailbox.PendingRecipients()) QueueMailbox(recipient);
        QueueReportDeliveries();
    }

    /// <summary>A session a restart did not wait out: <c>{sessionId, agent, title}</c>.</summary>
    JsonObject RunningEntry(string sessionId)
    {
        var record = store.Get(sessionId);
        return new JsonObject { ["sessionId"] = sessionId, ["agent"] = record?.Agent, ["title"] = record?.Title };
    }

    IEnumerable<SessionFeed> Running() => feeds.Values.Where(f => !f.Retired && f.TurnRunning);

    // ---------------------------------------------------------------- management stop and start

    readonly Lock maintenanceGate = new();
    readonly Dictionary<string, int> agentOperations = new(StringComparer.Ordinal);

    sealed class AgentOperation(Action release) : IDisposable
    {
        Action? remaining = release;
        public void Dispose() => Interlocked.Exchange(ref remaining, null)?.Invoke();
    }

    // Creation has no session/feed yet. Register it under the same lock that reserves a stop.
    internal IDisposable RegisterAgentOperation(string agent)
    {
        lock (maintenanceGate)
        {
            if (IsStopping(agent)) throw Unavailable(agent);
            agentOperations[agent] = agentOperations.GetValueOrDefault(agent) + 1;
            return new AgentOperation(() =>
            {
                lock (maintenanceGate) agentOperations[agent]--;
            });
        }
    }
    readonly HashSet<string> stoppingAgents = new(StringComparer.Ordinal);
    readonly HashSet<string> stoppedAgents;
    Task<JsonObject>? stopTask;
    bool stopAll;
    bool managementExiting;

    /// <summary>True when a management command stopped the adapter: no new work starts for it.</summary>
    public bool IsStopped(string agent)
    {
        lock (maintenanceGate) return stopAll || stoppedAgents.Contains(agent);
    }

    /// <summary>True while a management stop drains the adapter: new work is refused before it is checked.</summary>
    public bool IsStopping(string agent)
    {
        lock (maintenanceGate) return stopAll || stoppedAgents.Contains(agent) || stoppingAgents.Contains(agent);
    }

    /// <summary>The error for work of an adapter a management command stopped or is stopping.</summary>
    internal JsonRpcException Unavailable(string agent)
    {
        bool stopping, all;
        lock (maintenanceGate)
        {
            stopping = stoppingAgents.Contains(agent) && !stoppedAgents.Contains(agent);
            all = stopAll;
        }
        var data = new JsonObject { [GorynychProtocol.MetaStopped] = agent };
        if (stopping) data[GorynychProtocol.MetaStopping] = true;
        return new JsonRpcException(JsonRpcException.InternalError,
            stopping
                ? $"The {agent} adapter is being stopped by a management command; no new work starts for it. " +
                  $"Wait for the stop to finish, or run `Gorynych.Service start --agent {agent}` to restore it."
                : $"The {agent} adapter is stopped by a management command. " +
                  $"Run `Gorynych.Service start --agent {agent}` to restore it.",
            data);
    }

    internal JsonObject MaintenanceStatus()
    {
        lock (maintenanceGate)
            return new JsonObject
            {
                ["stoppedAll"] = stopAll,
                ["stoppedAgents"] = new JsonArray(stoppedAgents.Order(StringComparer.Ordinal).Select(a => (JsonNode)a).ToArray()),
                ["stoppingAgents"] = new JsonArray(stoppingAgents.Order(StringComparer.Ordinal).Select(a => (JsonNode)a).ToArray()),
                ["stopInProgress"] = stopTask is not null && !stopTask.IsCompleted,
            };
    }

    /// <summary>
    /// <c>_gorynych/stop</c>: enters maintenance for the adapters atomically (so a request that comes
    /// now is refused before it can start work), enumerates their active work, waits for it as asked,
    /// unloads idle sessions, stops their hosts, and remembers them stopped. With <c>all</c> it also
    /// exits the service after the answer. A timeout or a close failure calls the stop off: the
    /// adapters become available again and the result enumerates what still ran, so nothing is
    /// cancelled and no undefined half-state is left.
    /// </summary>
    internal async Task<JsonNode?> StopAsync(JsonRpcRequest request)
    {
        if (Draining)
            throw new JsonRpcException(JsonRpcException.InternalError,
                "A restart is in progress; a management stop would race it. Try again after the restart finishes or is called off.");
        static bool Flag(JsonNode? node, bool otherwise) =>
            node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : otherwise;
        var all = Flag(request.Params?["all"], false);
        var wait = Flag(request.Params?["wait"], false);
        var timeout = request.Params?["timeoutSeconds"] is JsonValue t && t.TryGetValue<double>(out var seconds) && double.IsFinite(seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds))
            : DefaultRestartTimeout;
        var requested = (request.Params?["agents"] as JsonArray ?? []).Select(a => (string?)a).OfType<string>().ToArray();
        string[] names;
        if (all) names = [.. agents.Keys];
        else
        {
            if (requested.Length == 0)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "stop needs all: true or a non-empty agents array");
            names = requested.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var name in names)
                if (!agents.ContainsKey(name))
                    throw new JsonRpcException(JsonRpcException.InvalidParams,
                        $"Unknown agent '{name}'. Known: {string.Join(", ", agents.Keys)}");
        }
        JsonObject result;
        while (true)
        {
            Task<JsonObject>? work = null;
            var done = false;
            lock (maintenanceGate)
            {
                if (Draining)
                    throw new JsonRpcException(JsonRpcException.InternalError, "A restart is in progress; try stopping after it finishes.");
                var missing = names.Where(n => !stoppedAgents.Contains(n)).ToArray();
                if (stopTask is { } running) work = running;
                else if (missing.Length == 0) done = true;
                else
                {
                    foreach (var name in missing) stoppingAgents.Add(name);
                    // `all` is the caller's request: if another stop covered only some adapters, the
                    // next phase still records the stopped-all marker and then exits.
                    work = stopTask = Task.Run(() => StopCoreAsync(missing, all, wait, timeout));
                }
            }
            if (done)
            {
                if (all)
                    lock (maintenanceGate)
                    {
                        stopAll = true;
                        managementExiting = true;
                        try { SaveMaintenanceLocked(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            stopAll = false;
                            managementExiting = false;
                            return Refused([new JsonObject { ["reason"] = $"the stopped-all state could not be saved: {e.Message}" }],
                                TimeSpan.Zero, "nothing was changed");
                        }
                    }
                result = new JsonObject
                {
                    ["stopped"] = true, ["all"] = all, ["agents"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
                    ["unloadedSessions"] = new JsonArray(), ["hosts"] = new JsonArray(), ["serviceExits"] = all, ["waitedSeconds"] = 0,
                };
                break;
            }
            var answered = await work!;
            if (answered["stopped"] is not JsonValue v || !v.TryGetValue<bool>(out var stopped) || !stopped)
                return answered.DeepClone();
            result = answered;
            lock (maintenanceGate)
                if (all ? stopAll : names.All(stoppedAgents.Contains)) break;
            // The stop that was already running covered only another set: stop what this caller asked
            // for that is still available, then answer. A refusal above leaves everything usable.
        }
        if (all)
        {
            StopHostsOnExit = true;
            request.AfterResult(() => { RequestShutdown(); return Task.CompletedTask; });
            _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => RequestShutdown(), TaskScheduler.Default);
        }
        return result.DeepClone();
    }

    async Task<JsonObject> StopCoreAsync(string[] names, bool all, bool wait, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var succeeded = false;
        try
        {
            var unloaded = new List<string>();
            while (true)
            {
                var blockers = ActiveBlockers(names);
                if (blockers.Count > 0)
                {
                    if (!wait || clock.Elapsed >= timeout)
                    {
                        ServiceLog.Info($"stop {string.Join(",", names)}: called off with {blockers.Count} active work item(s) after {clock.Elapsed.TotalSeconds:0.#} s");
                        return Refused(blockers, clock.Elapsed, "active work would be interrupted; nothing was stopped or cancelled");
                    }
                    await Task.Delay(100);
                    continue;
                }
                // Nothing is active now. New work is already refused (maintenance), but a prompt that
                // was queued before this may just have started: unload under each session's life gate,
                // and if one became busy again, wait for it and look again rather than fail the stop.
                var failed = new List<JsonObject>();
                foreach (var record in store.All().Where(r => names.Contains(r.Agent) && !r.Deleted && !unloaded.Contains(r.SessionId)).ToList())
                {
                    if (record.Draft) continue; // nothing to unload; closing a draft would discard it
                    var feed = Feed(record.SessionId);
                    await feed.LifeGate.WaitAsync();
                    try
                    {
                        if (feed.Retired || feed.Users > 0 || feed.TurnRunning || feed.PendingRequests > 0 || feed.Asking > 0
                            || feed.HasSteeringInFlight)
                        {
                            failed.Add(BlockerOf(record, "it became busy again"));
                            continue;
                        }
                        if (!agents.TryGetValue(record.Agent, out var host)) continue;
                        var route = host.RouteOf(record.SessionId);
                        if (route is null) continue;
                        NativeIngress.Cursor? position = null;
                        if (NativeCatalog && (!route.CanClose || (position = feed.NativeStopPosition(route)) is null))
                        {
                            failed.Add(BlockerOf(record, "the native session has no confirmed idle position"));
                            continue;
                        }
                        if (!route.CanClose) continue;
                        feed.StopIdle();
                        if (!await CloseInAgentAsync(host, route.Rpc, record.SessionId, CancellationToken.None, guardedAt: position))
                            failed.Add(BlockerOf(record, "its close failed; it may still be open in its agent"));
                        else unloaded.Add(record.SessionId);
                    }
                    finally
                    {
                        feed.LifeGate.Release();
                    }
                }
                if (failed.Count == 0) break;
                if (!wait || clock.Elapsed >= timeout)
                {
                    ServiceLog.Info($"stop {string.Join(",", names)}: called off; {failed.Count} session(s) could not be unloaded");
                    return Refused(failed, clock.Elapsed, "an idle session could not be unloaded safely; nothing was stopped");
                }
                await Task.Delay(100);
            }
            // A returning native host can have open roots before the new
            // service has any catalog entries. Never stop such a host by
            // treating an empty local store as evidence of idle.
            if (NativeCatalog && UnverifiedNativeRoutes(names) is { Count: > 0 } remaining)
                return Refused(remaining, clock.Elapsed, "a native host still owns sessions");
            var hosts = HostRowsOf(names);
            lock (maintenanceGate)
            {
                foreach (var name in names) stoppedAgents.Add(name);
                if (all) stopAll = true;
                try
                {
                    SaveMaintenanceLocked();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    foreach (var name in names) stoppedAgents.Remove(name);
                    if (all) stopAll = false;
                    stopTask = null;
                    stoppingAgents.Clear();
                    ServiceLog.Error($"stop {string.Join(",", names)}: its state could not be saved: {e.Message}");
                    return Refused([new JsonObject { ["reason"] = $"the stopped state could not be saved in the data folder: {e.Message}" }],
                        clock.Elapsed, "nothing was stopped");
                }
            }
            // Persist before stopping hosts: a failed write must never resurrect an adapter whose
            // process was already stopped. Keep the reservation until teardown has completed.
            foreach (var name in names)
                if (agents.TryGetValue(name, out var host))
                    try { await host.StopForMaintenanceAsync(); }
                    catch (Exception e) { ServiceLog.Warn($"stop {name}: its adapter did not stop cleanly: {e.Message}"); }
            lock (maintenanceGate)
            {
                stopTask = null;
                stoppingAgents.Clear();
                if (all) managementExiting = true;
                succeeded = true;
            }
            ServiceLog.Info($"stop {string.Join(",", names)}: {(all ? "everything" : string.Join(", ", names))} stopped; " +
                $"{unloaded.Count} idle session(s) unloaded, {hosts.Count} host(s) stopped");
            return new JsonObject
            {
                ["stopped"] = true,
                ["all"] = all,
                ["agents"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
                ["unloadedSessions"] = new JsonArray(unloaded.Select(s => (JsonNode)s).ToArray()),
                ["hosts"] = hosts,
                ["serviceExits"] = all,
                ["waitedSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (maintenanceGate)
            {
                stopTask = null;
                stoppingAgents.Clear();
            }
            ServiceLog.Error($"stop {string.Join(",", names)}: {e.Message}");
            return Refused([new JsonObject { ["reason"] = e.Message }], clock.Elapsed, "the stop failed; the adapters serve on");
        }
        finally
        {
            if (!succeeded)
                lock (maintenanceGate)
                {
                    stopTask = null;
                    stoppingAgents.Clear();
                }
        }
    }

    /// <summary>The result of a stop that was called off: nothing changed, and this says what ran.</summary>
    static JsonObject Refused(List<JsonObject> blockers, TimeSpan waited, string why) => new()
    {
        ["stopped"] = false,
        ["blockers"] = new JsonArray(blockers.Select(b => (JsonNode)b).ToArray()),
        ["waitedSeconds"] = Math.Round(waited.TotalSeconds, 1),
        ["reason"] = why,
    };

    /// <summary>Writes the stopped set to the data folder; the caller holds <see cref="maintenanceGate"/>.</summary>
    void SaveMaintenanceLocked()
    {
        var state = new ManagementState(stopAll, new HashSet<string>(stoppedAgents, StringComparer.Ordinal), DateTimeOffset.UtcNow);
        if (state.StoppedAll || state.Agents.Count > 0) ManagementState.Write(options.DataDirectory, state);
        else ManagementState.Clear(options.DataDirectory);
    }

    /// <summary>
    /// <c>_gorynych/start</c>: restores the adapters a management stop disabled. Availability only:
    /// an adapter starts again at its next use.
    /// </summary>
    internal JsonNode? Start(JsonRpcRequest request)
    {
        static bool Flag(JsonNode? node, bool otherwise) =>
            node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : otherwise;
        var all = Flag(request.Params?["all"], false);
        var requested = (request.Params?["agents"] as JsonArray ?? []).Select(a => (string?)a).OfType<string>().ToArray();
        string[] names;
        if (all) names = [.. agents.Keys];
        else
        {
            if (requested.Length == 0)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "start needs all: true or a non-empty agents array");
            names = requested.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var name in names)
                if (!agents.ContainsKey(name))
                    throw new JsonRpcException(JsonRpcException.InvalidParams,
                        $"Unknown agent '{name}'. Known: {string.Join(", ", agents.Keys)}");
        }
        lock (maintenanceGate)
        {
            if (Draining || managementExiting)
                throw new JsonRpcException(JsonRpcException.InternalError, "The service is exiting or restarting; start it again after it exits.");
            if (names.Any(stoppingAgents.Contains))
                throw new JsonRpcException(JsonRpcException.InternalError,
                    "A management stop of that adapter is in progress; let it finish, then start it.");
            if (all)
            {
                stoppedAgents.Clear();
                stopAll = false;
                stopTask = null;
            }
            else
            {
                // Starting one adapter out of a stop-all keeps the rest stopped, explicitly.
                if (stopAll)
                {
                    stopAll = false;
                    foreach (var name in agents.Keys) if (!names.Contains(name)) stoppedAgents.Add(name);
                }
                foreach (var name in names) stoppedAgents.Remove(name);
            }
            SaveMaintenanceLocked();
        }
        ServiceLog.Info($"start {string.Join(",", names)}: available again");
        QueueReportDeliveries();
        return new JsonObject
        {
            ["started"] = true,
            ["all"] = all,
            ["agents"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
        };
    }

    /// <summary>What the service considers active work for these adapters now.</summary>
    List<JsonObject> UnverifiedNativeRoutes(IReadOnlyCollection<string> names, bool beforeClose = false)
    {
        var blockers = new List<JsonObject>();
        foreach (var name in names)
            foreach (var link in agents[name].Links)
                foreach (var id in agents[name].SessionsOf(link))
                {
                    if (beforeClose && store.Get(id) is { Deleted: false } row && row.Agent == name &&
                        feeds.TryGetValue(id, out var feed) && !feed.Retired && link.CanClose &&
                        feed.NativeStopPosition(link) is not null) continue;
                    blockers.Add(new JsonObject
                    {
                        ["agent"] = name, ["sessionId"] = id,
                        ["reasons"] = new JsonArray("the native session has no confirmed idle position"),
                    });
                }
        return blockers;
    }

    List<JsonObject> ActiveBlockers(IReadOnlyCollection<string> names)
    {
        var blockers = new List<JsonObject>();
        lock (maintenanceGate)
            foreach (var name in names)
                if (agentOperations.GetValueOrDefault(name) > 0)
                    blockers.Add(new JsonObject
                    {
                        ["agent"] = name,
                        ["reasons"] = new JsonArray("an adapter operation is in progress"),
                    });
        foreach (var feed in feeds.Values)
        {
            if (feed.Retired) continue;
            if (store.Get(feed.SessionId) is not { Deleted: false } record || !names.Contains(record.Agent)) continue;
            var reasons = new List<string>();
            if (record.Draft && agents.TryGetValue(record.Agent, out var draftHost)
                && draftHost.RouteOf(record.SessionId) is { DraftsNotDurable: true })
                reasons.Add("an unsaved draft exists only in this harness; close its tab before stopping it");
            if (feed.TurnRunning) reasons.Add("a turn is running");
            if (feed.PromptsInProgress().Length > 0) reasons.Add("a prompt is queued or running");
            if (feed.PromptsOnTheirWay > 0) reasons.Add("a prompt is on its way to the agent");
            if (feed.PendingRequests > 0) reasons.Add("an approval or form waits for an answer");
            if (feed.Asking > 0) reasons.Add("an approval or form is open; new prompts can run when the agent turn is idle");
            if (feed.HasSteeringInFlight) reasons.Add("a steer is on its way");
            if (feed.Adopted is not null) reasons.Add("a turn adopted from a host is running");
            if (feed.Users > 0 && reasons.Count == 0)
                reasons.Add(NativeCatalog && feed.UnobservedUse is not null
                    ? "native activity is unconfirmed after disconnect, reopen the session to verify idle"
                    : "an operation is in progress");
            if (reasons.Count == 0) continue;
            blockers.Add(BlockerOf(record, reasons.Distinct(StringComparer.Ordinal).ToArray()));
        }
        if (NativeCatalog && blockers.Count == 0)
            blockers.AddRange(UnverifiedNativeRoutes(names, beforeClose: true));
        return blockers;
    }

    static JsonObject BlockerOf(SessionRecord record, params string[] reasons) => new()
    {
        ["sessionId"] = record.SessionId,
        ["agent"] = record.Agent,
        ["title"] = record.Title,
        ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode)r).ToArray()),
    };

    static JsonObject BlockerOf(SessionRecord record, string reason) => BlockerOf(record, [reason]);

    /// <summary>Each adapter's hosts, as <c>_gorynych/status</c> describes them, for a stop's result.</summary>
    JsonArray HostRowsOf(IEnumerable<string> names)
    {
        var rows = new JsonArray();
        foreach (var name in names)
            if (agents.TryGetValue(name, out var host))
                foreach (var row in (host.Describe()["hosts"] as JsonArray ?? []).OfType<JsonObject>())
                    rows.Add((JsonNode)new JsonObject
                    {
                        ["agent"] = name,
                        ["hostId"] = row["hostId"]?.DeepClone(),
                        ["processId"] = row["processId"]?.DeepClone(),
                        ["processStartedAt"] = row["processStartedAt"]?.DeepClone(),
                        ["build"] = row["build"]?.DeepClone(),
                        ["slot"] = row["slot"]?.DeepClone(),
                    });
        return rows;
    }

    /// <summary>Serves one client until it disconnects.</summary>
    public async Task ServeClientAsync(Stream input, Stream output, string name)
    {
        var client = new ClientConnection(this, new JsonRpcConnection(input, output, name));
        clients[client] = 0;
        ServiceLog.Info($"{name}: connected");
        try
        {
            client.Rpc.Start();
            await client.Rpc.Completion;
        }
        finally
        {
            clients.TryRemove(client, out _);
            if (client.PeerMachine is { } peerMachine) RemoveMachinePeer(peerMachine, client);
            foreach (var feed in feeds.Values) feed.Detach(client, notify: false);
            await client.Rpc.DisposeAsync();
            ServiceLog.Info($"{name}: disconnected");
            // A client that goes away lets go of its sessions, as session/close would: a GUI that
            // quits sends none. That includes one it was detached from while it went, by a request
            // or an update that failed first.
            foreach (var sessionId in client.Held) LetGo(sessionId, client.OnLink);
        }
    }

    static string PromptKeyDigest(string key) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    internal string? LookupPromptReceipt(string sessionId, string key) =>
        feeds.TryGetValue(sessionId, out var feed) && !feed.Retired
            ? feed.Journal.LookupPromptReceipt(PromptKeyDigest(key), options.Time.GetUtcNow())
            : null;

    /// <summary>The live side of a session; for one deleted in this run, a retired feed that keeps nothing.</summary>
    internal SessionFeed Feed(string sessionId)
    {
        if (!removed.ContainsKey(sessionId))
            return feeds.GetOrAdd(sessionId, id =>
            {
                var journal = NativeRuntime ? null : NewJournal(id);
                if (journal is not null)
                    journal.TurnPresenceChanged = () =>
                    {
                        // Either transition proves a turn existed, even a Replace that drops the last one.
                        RememberTurn(id);
                        coordination?.Machines.LocalChanged();
                    };
                var feed = new SessionFeed(id, journal)
                {
                    // During restart the host can replay before any client
                    // selects a root. The entire isolated process must ignore
                    // compatibility frames, including a previous creation.
                    NativeHistoryOnly = NativeRuntime || SelectedNativeRoot(id),
                    NativeViewerByDefault = NativeViewerByDefault(id),
                    NativeSelection = options.NativeSelection,
                    NativeUserObserver = NativeCatalog ? options.NativePeers : null,
                    Activity = new SessionActivity(activityEpoch, snapshot => ActivityChanged(id, snapshot)),
                    LastClientLeft = () => IdleFromNow(id),
                    ReplayClock = options.Time,
                    V2CurrentRoute = options.AcpV2 ? () => RouteForV2State(id) : null,
                };
                var saved = store.Get(id);
                if (options.VerifyHostJournalForTests && !feed.NativeHistoryOnly) feed.CheckHostJournal(saved);
                feed.RestoreHostCursors(saved);
                feed.CleanupActivity(options.Time.GetUtcNow());
                return feed;
            });
        var retired = new SessionFeed(sessionId, NativeRuntime ? null : NewJournal(sessionId));
        retired.Retire();
        return retired;
    }

    JsonRpcConnection? RouteForV2State(string sessionId) =>
        store.Get(sessionId) is { Deleted: false } record && agents.TryGetValue(record.Agent, out var host)
            ? host.RouteOf(sessionId)?.Rpc : null;

    string JournalPath(string sessionId) => Path.Combine(journalDirectory, SessionJournal.FileNameFor(sessionId));

    string ShadowPath(string sessionId) =>
        Path.Combine(options.DataDirectory, "journal-shadow", SessionJournal.FileNameFor(sessionId));

    SessionJournal NewJournal(string sessionId)
    {
        if (NativeRuntime) throw NativeHistoryUnavailable();
        // Preserve the v1 control across upgrades while paired capture is enabled.
        var journal = new SessionJournal(JournalPath(sessionId), options.JournalMaxEntries,
            writeV2Records: options.WriteV2JournalRecords && !options.JournalShadow, maxJournalBytes: options.JournalMaxBytes);
        if (options.JournalShadow) journal.EnableShadow(ShadowPath(sessionId));
        return journal;
    }

    internal AgentHost HostOf(SessionRecord record) =>
        agents.TryGetValue(record.Agent, out var host)
            ? host
            : throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"Session {record.SessionId} belongs to unknown agent {record.Agent}");

    internal AgentHost Agent(string? name)
    {
        name ??= DefaultAgent;
        var resolved = OfferedAgent(name);
        return resolved is not null && agents.TryGetValue(resolved, out var host)
            ? host
            : throw new JsonRpcException(JsonRpcException.InvalidParams, $"No offered agent for '{name}'. Pass one of: {string.Join(", ", OfferedAgents)}.");
    }

    // Re-resolve both the session and its current route at every evidence read. The
    // observation itself is never authority to select or reopen a session/host.
    internal void InvalidateRouteEvidence(string sessionId, JsonRpcConnection source)
    {
        if (!feeds.TryGetValue(sessionId, out var feed)) return;
        if (feed.PendingAdapterPrompt is { } pending && pending.Route.Rpc == source) pending.Revoked = true;
        feed.InvalidateBackgroundEvidence(source);
        feed.InvalidateAssignmentEvidence(source);
        if (feed.NativeHistoryOnly) feed.RevokeNative(source);
        feed.ClearReattachedOpenRoute(source);
    }

    internal BackgroundEvidence? CurrentBackgroundEvidence(string sessionId)
    {
        if (removed.ContainsKey(sessionId) || store.Get(sessionId) is not { Deleted: false, Agent: "claude" } ||
            !agents.TryGetValue("claude", out var host)) return null;
        return host.CurrentBackgroundEvidence(sessionId, Feed(sessionId));
    }

    // ---------------------------------------------------------------- from agents

    internal async Task OnAgentNotificationAsync(AgentHost host, string method, JsonNode? @params, JsonRpcConnection? source = null,
        string? sourceHostId = null, bool nativeShadow = false, bool returningProjection = false)
    {
        if (method == GorynychProtocol.MethodHostState)
        {
            if (options.FollowNativeHistory && @params?["_meta"]?[NativeHostRead.Key] is JsonObject note &&
                UpdateMetadata.Text(note["changed"]) is { } changed)
            {
                if (source is not null && feeds.TryGetValue(changed, out var selected)) selected.WakeNative(source);
                return;
            }
            if (@params?["_meta"]?[NativeHostShadow.Key] is JsonObject sample)
            {
                if (nativeShadow && source is { IsClosed: false } && sourceHostId is not null && nativeReceiver is not null &&
                    NativeHostShadow.Decode(host.Name, sourceHostId, sample) is { } decoded)
                    nativeReceiver.Offer(decoded);
                return;
            }
            if (NativeRuntime)
            {
                // A returning host may report a background hold before the
                // first list rebuilds the catalog. Retake still checks the
                // original opening and RPC. The hold alone grants no rights.
                if (source is not null && @params?["sessionActivities"] is JsonObject running)
                {
                    if (NativePilot) options.NativeSelection!.StageBackgrounds(source, running);
                    foreach (var (id, value) in running)
                        if (SelectedNativeRoot(id) && value is JsonObject activity && NativeHostRead.HasBackground(activity))
                            Feed(id).ExpectNativeBackground(source);
                }
                return;
            }
            if ((string?)@params?["_meta"]?[GorynychProtocol.CapHostReportNote]?["failure"] is { } receiptFailure)
                Volatile.Write(ref reportRecoveryFailure, receiptFailure);
            if ((string?)@params?["_meta"]?[GorynychProtocol.CapHostReportNote]?["reportId"] is { } noteReport &&
                (string?)@params?["_meta"]?[GorynychProtocol.CapHostReportNote]?["sessionId"] is { } noteParent &&
                store.Get(noteParent) is { Deleted: false } noteOwner && noteOwner.Agent == host.Name)
                QueueReportDelivery(noteReport);
            if (@params?["sessionStates"] is JsonObject states)
                foreach (var (id, configuration) in states)
                    if (!removed.ContainsKey(id) && store.Get(id) is { } record && record.Agent == host.Name)
                    {
                        UpstreamAcp.MarkFullAccess(host.Name, configuration);
                        var snapshotFeed = Feed(id);
                        var persist = source is not null && configuration?["configOptions"] is JsonArray && host.RouteOf(id)?.Rpc == source;
                        ObserveUpstreamConfiguration(host.Name, id, source, () => snapshotFeed.CaptureState(configuration),
                            persistFeed: persist ? snapshotFeed : null);
                        if (source is not null && configuration?["configOptions"] is JsonArray)
                        {
                            hostConfigSnapshots.GetOrCreateValue(source).TryAdd(id, 0);
                        }
                    }
            if (@params?["sessionActivities"] is JsonObject activities)
                foreach (var (id, activity) in activities)
                    if (!removed.ContainsKey(id) && store.Get(id) is { } record && record.Agent == host.Name && activity is JsonObject snapshot)
                    {
                        var restoredFeed = Feed(id);
                        if (host.Name == "claude-acp")
                        {
                            if ((string?)snapshot["lastUpdate"] is { } lastUpdate && DateTimeOffset.TryParse(lastUpdate, out var observed))
                                restoredFeed.Active(observed);
                            else if (restoredFeed.LastActivity == DateTimeOffset.MinValue)
                                restoredFeed.Active(options.Time.GetUtcNow());
                        }
                        if (host.Name == "claude" && source is not null && snapshot.ContainsKey("backgroundEvidence"))
                            host.ObserveBackgroundEvidence(id, source, snapshot["backgroundEvidence"], restoredFeed);
                        if (snapshot["backgroundHeld"] is JsonValue held && held.TryGetValue<bool>(out var pinned) && pinned) restoredFeed.PinBackground();
                        if (snapshot["backgroundKnownHeld"] is JsonValue knownHeld && knownHeld.TryGetValue<bool>(out var knownPinned) && knownPinned) restoredFeed.PinKnownBackground();
                        if ((string?)snapshot["foreground"] is { } foreground) await NativeActivityAsync(restoredFeed, foreground, source);
                        if (options.AcpV2 && source is not null && snapshot["upstreamForeground"] is JsonObject upstream)
                            await restoredFeed.ObserveUpstreamForegroundAsync(upstream, source);
                        if (snapshot.ContainsKey("background")) NativeBackground(host, restoredFeed, snapshot["background"], snapshot["backgroundProcessExited"] is JsonValue exited && exited.TryGetValue<bool>(out var stopped) && stopped, source);
                        if (snapshot.ContainsKey("backgroundKnown")) NativeKnownBackground(host, restoredFeed, snapshot["backgroundKnown"]);
                        if (snapshot["agentTurn"] is JsonValue value && value.TryGetValue<bool>(out var active))
                            if (AgentTurn(restoredFeed, new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgentTurn] = active ? "started" : "ended",
                                [GorynychProtocol.MetaOrigin] = (string?)snapshot["agentTurnKind"] == "report" ? "report" : "unknown",
                                [GorynychProtocol.MetaReportDelivery] = snapshot["agentReportDelivery"]?.DeepClone() } }))
                                await AgentTurnGapNoticeAsync(restoredFeed);
                    }
            return;
        }
        if (method == GorynychProtocol.MethodSessionsChanged)
        {
            OnAgentListChanged(host, @params);
            return;
        }
        if (method == GorynychProtocol.MethodHostCodexProvisionalIdle)
        {
            if (host.Name != "codex" || source is null || @params is not JsonObject idleParams || idleParams.Count != 1 ||
                idleParams["_meta"] is not JsonObject idle || idle.Count != 6 ||
                TextOf(idle["sessionId"]) is not { Length: > 0 and <= 256 } session ||
                TextOf(idle["promptId"]) is not { Length: > 0 and <= 256 } prompt ||
                TextOf(idle["nativeTurnId"]) is not { Length: > 0 and <= 256 } native ||
                TextOf(idle["state"]) is not ("confirmed" or "revoked") ||
                idle["turnEpoch"] is not JsonValue ev || !ev.TryGetValue<long>(out var turnEpoch) || turnEpoch < 1 ||
                idle["ingressRevision"] is not JsonValue rv || !rv.TryGetValue<long>(out var revision) || revision < 0 ||
                !feeds.TryGetValue(session, out var idleFeed) || (TextOf(idle["state"]) == "confirmed" && idleFeed.IsHistoryImport(source))) return;
            host.OnCurrentRoute(session, source, link =>
            {
                if (link.HostId is not null && link.Info.Meta?[GorynychProtocol.CapHostCodexProvisionalIdle] is JsonValue cap &&
                    cap.TryGetValue<bool>(out var supported) && supported)
                    idleFeed.ObserveEarlyIdleFrame(source, prompt, native, turnEpoch, revision, TextOf(idle["state"]) == "revoked");
                return true;
            }, false);
            return;
        }
        if (method == GorynychProtocol.MethodTurnEnded)
        {
            if (@params is JsonObject report) await OnTurnEndedAsync(host, report, sourceHostId: sourceHostId, source: source);
            return;
        }
        if (method == GorynychProtocol.MethodSteerAccepted)
        {
            if (@params is JsonObject record) await OnSteerAcceptedAsync(record, source, sourceHostId);
            return;
        }
        var sessionId = (string?)@params?["sessionId"];
        if (sessionId is null || removed.ContainsKey(sessionId)) return;
        // Before session/new answers, only the host knows the new root.
        // Its native ingress already has these rows, including early state.
        // A prompt on an already published sibling can be acknowledged
        // while session/new is in flight on this same host connection.
        if (source is not null && method == AcpMethods.Client.SessionUpdate && openingNative.ContainsKey(source) &&
            (NativeCatalog ? options.NativeSelection!.OwnerOf(sessionId) != host.Name : options.NativeSelection?.Contains(sessionId) != true)) return;
        var supportsSubagents = host.Name is "codex" or "claude" || host.Name == "codex-acp" && host.IsUpstreamV2(source);
        var root = supportsSubagents ? RootOfSubagent(sessionId) : null;
        var feed = Feed(root ?? sessionId);
        if (method == AcpMethods.Client.SessionUpdate)
        {
            // Native readers take the stream before compatibility conversion.
            // Projected copies must never reach the old journal.
            if (@params!["update"] is not JsonObject update) return;
            if (feed.NativeHistoryOnly)
            {
                if (@params["_meta"]?[UpstreamV2Connection.PromptAcceptance] is { } acceptance && root is null)
                    AcceptNativePrompt(host, feed, source, sourceHostId, update, acceptance);
                return;
            }
            if (host.Name == "claude-acp" && UpdateMetadata.Text(update["sessionUpdate"]) is "tool_call" or "tool_call_update")
            {
                var known = UpstreamClaudeTerminal.NeedsToolName(update) && UpdateMetadata.Text(update["toolCallId"]) is { } callId
                    ? feed.ClaudeToolName(callId) : null;
                UpstreamClaudeTerminal.Normalize(update, store.Get(sessionId)?.Cwd, known);
            }
            UpstreamAcp.MarkFullAccess(host.Name, update);
            if (root is not null || SubagentRouting.IsPreview(update))
            {
                if (!supportsSubagents || store.Get(feed.SessionId) is not { Deleted: false } owner || owner.Agent != host.Name) return;
                var currentSnapshot = SubagentRouting.IsCurrentSnapshot(update);
                var liveState = SubagentRouting.IsLiveState(update);
                var importing = feed.IsHistoryImport(source);
                var historical = !currentSnapshot && !liveState && importing;
                if (currentSnapshot && (source is null || host.RouteOf(feed.SessionId)?.Rpc != source &&
                    !(host.Name == "codex-acp" && importing))) return;
                if (!historical && source is not null && (source.IsClosed || host.RouteOf(feed.SessionId) is { } active && active.Rpc != source)) return;
                if (SubagentRouting.Announcement(update) is { } child
                    && (child.Length == 0 || store.Get(child) is not null || !subagents.Announce(sessionId, child, feed.SessionId))) return;
                if (root is not null) SubagentRouting.SetSession(update, sessionId);
                if (update["_meta"]?[GorynychProtocol.MetaHostSeq] is JsonValue seq && seq.TryGetValue<string>(out var stamp) && !feed.TakeFromHost(stamp)) return;
                if (update["_meta"] is JsonObject meta)
                {
                    var removedPrivate = meta.Remove(GorynychProtocol.MetaSubagentSnapshot);
                    removedPrivate |= meta.Remove(GorynychProtocol.MetaSubagentLiveState);
                    if (removedPrivate && meta.Count == 0) update.Remove("_meta");
                }
                if (currentSnapshot || liveState || !feed.CollectReplay(update, source?.NotificationFrameBytes ?? 0))
                    await feed.PublishAsync(update, except: null, () => { }, journal: !currentSnapshot,
                        stateSource: source, historical: historical, tolerateJournalFailure: true);
                return;
            }
            if (options.Hosts is null && feed.HasSteeringInFlight
                && (string?)update["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended")
            {
                // In-process adapters need the same terminal ordering as a host's recovery log.
                var terminal = @params.DeepClone();
                Track(Task.Run(async () =>
                {
                    await feed.WaitForSteeringAsync();
                    await OnAgentNotificationAsync(host, method, terminal, source, sourceHostId);
                }));
                return;
            }
            // Validate private origin before a packet can advance the host cursor.
            var receipt = @params["_meta"]?[UpstreamV2Connection.PromptAcceptance];
            var insertionAttempt = feed.PendingAdapterPrompt;
            var hostStamp = UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaHostSeq]);
            if (receipt is not null && !AcceptsInsertionFrame(host, feed, source, sourceHostId,
                returningProjection, insertionAttempt, hostStamp, update, receipt)) return;
            // From a host: taken once, though a host that comes back sends what it kept again.
            if (hostStamp is not null && !feed.TakeFromHost(hostStamp)) return;
            if (receipt is not null)
            {
                if (UpdateMetadata.Text(receipt) == "gap")
                {
                    ServiceLog.Warn($"{sessionId}: upstream updates exceeded the prompt staging budget");
                    feed.MarkReplayGap();
                    return;
                }
                if (insertionAttempt is not null)
                {
                    await ObserveInsertionAsync(host, feed, source!, update, insertionAttempt);
                    return;
                }
                // A returning host can restore the numbered update without a live caller.
            }
            if (host.Name == "claude-acp") feed.Active(options.Time.GetUtcNow()); // include consumed AIR activity
            if ((bool?)update["_meta"]?["gorynych/airActivity"] == true)
            {
                return;
            }
            var privateActivity = update["_meta"] as JsonObject;
            JsonNode? strictNode = null;
            var hasStrict = privateActivity?.Remove(GorynychProtocol.MetaCodexLoadedIdle, out strictNode) == true;
            void ObserveStrict()
            {
                var discontinuity = strictNode is JsonValue marker && marker.TryGetValue<string>(out var text) && text == "discontinuity";
                if (host.Name != "codex" || source is null || feed.IsHistoryImport(source) && !discontinuity) return;
                var strict = hasStrict && strictNode is JsonValue value && value.TryGetValue<bool>(out var loaded) && loaded &&
                    (string?)privateActivity?[GorynychProtocol.MetaForegroundState] == "idle";
                host.OnCurrentRoute(sessionId, source, link =>
                { if (link.HostId is not null) feed.ObserveStrictLoadedIdle(source, strict, discontinuity); return true; }, false);
            }
            if (hasStrict && privateActivity is { Count: 0 } && (string?)update["sessionUpdate"] == "session_info_update")
            {
                ObserveStrict();
                return;
            }
            var activityTurnHandled = false;
            var reportAgentTurnGap = false;
            if ((string?)update["sessionUpdate"] == "session_info_update" && update["_meta"] is JsonObject activityMeta && (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork) || activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown)))
            {
                if (host.Name == "claude" && source is not null && activityMeta.ContainsKey(GorynychProtocol.MetaHostBackgroundEvidence))
                    host.ObserveBackgroundEvidence(sessionId, source, activityMeta[GorynychProtocol.MetaHostBackgroundEvidence], feed);
                if (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork))
                    NativeBackground(host, feed, activityMeta[GorynychProtocol.MetaBackgroundWork], activityMeta[GorynychProtocol.MetaBackgroundProcessExited] is JsonValue exited && exited.TryGetValue<bool>(out var stopped) && stopped,
                        // A resume snapshot can precede route publication. Check its source at read time.
                        source,
                        ReferenceEquals(host.RouteOf(sessionId)?.Rpc, source) &&
                        activityMeta[GorynychProtocol.MetaBackgroundCompleteStream] is JsonValue stream && stream.TryGetValue<string>(out var token) &&
                            Guid.TryParseExact(token, "N", out _) ? token : null);
                if (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown)) NativeKnownBackground(host, feed, activityMeta[GorynychProtocol.MetaBackgroundKnown]);
                if (activityMeta.Remove(GorynychProtocol.MetaUpstreamForeground, out var snapshot) && options.AcpV2 &&
                    source is not null && snapshot is JsonObject upstream)
                    await feed.ObserveUpstreamForegroundAsync(upstream, source);
                if ((string?)activityMeta[GorynychProtocol.MetaForegroundState] is { } accompanyingForeground) { await NativeActivityAsync(feed, accompanyingForeground, source); ObserveStrict(); }
                if (activityMeta.ContainsKey(GorynychProtocol.MetaAgentTurn))
                {
                    reportAgentTurnGap = AgentTurn(feed, update);
                    activityTurnHandled = true;
                }
                activityMeta.Remove(GorynychProtocol.MetaHostBackgroundEvidence);
                activityMeta.Remove(GorynychProtocol.MetaBackgroundCompleteStream);
                activityMeta.Remove(GorynychProtocol.MetaBackgroundWork);
                activityMeta.Remove(GorynychProtocol.MetaBackgroundKnown);
                activityMeta.Remove(GorynychProtocol.MetaBackgroundProcessExited);
                activityMeta.Remove(GorynychProtocol.MetaForegroundState);
                if (update.All(pair => pair.Key is "sessionUpdate" or "_meta")
                    && activityMeta.All(pair => pair.Key is GorynychProtocol.MetaHostSeq or GorynychProtocol.MetaAgentTurn))
                {
                    if (reportAgentTurnGap) await AgentTurnGapNoticeAsync(feed);
                    return;
                }
            }
            // Activity snapshots are live observations, never conversation history.
            if ((string?)update["_meta"]?[GorynychProtocol.MetaForegroundState] is { } foreground)
            {
                await NativeActivityAsync(feed, foreground, source);
                ObserveStrict();
                return;
            }
            // Whether the session can be prompted now: its state, not its history, so it is not journaled.
            if (TextOf(update["sessionUpdate"]) == "session_info_update" && update["_meta"] is JsonObject said && said.ContainsKey(GorynychProtocol.MetaInteractivity))
            {
                var route = host.RouteOf(feed.SessionId);
                if (source is not null && route is not null && route.Rpc != source) return;
                var state = ReadOnlyOf(said);
                if (state is null && host.CatchesUp && (feed.OpenedReadOnly || route is null) &&
                    (source ?? route?.Rpc) is { } releaseSource)
                {
                    var release = new SessionFeed.ReadOnlyRelease(releaseSource, TextOf(said[GorynychProtocol.MetaHistoryMark]));
                    if (feed.PendingReadOnlyRelease != release)
                    {
                        // The open may still be aligning its replay. The catch-up waits on
                        // OpenGate and checks the exact route before using the release mark.
                        feed.PendingReadOnlyRelease = release;
                        RunCleanup(() => WritableAgainAsync(host, feed, release));
                    }
                }
                else
                {
                    feed.PendingReadOnlyRelease = null;
                    await SetInteractivityAsync(feed, state);
                }
                return;
            }
            if (TextOf(update["sessionUpdate"]) is "config_option_update" or "current_mode_update")
                ObserveUpstreamConfiguration(host.Name, sessionId, source, () => feed.ApplyStateUpdate(update),
                    persistFeed: TextOf(update["sessionUpdate"]) == "config_option_update" && source is not null &&
                        host.RouteOf(sessionId)?.Rpc == source ? feed : null);
            else feed.ApplyStateUpdate(update);
            ObserveNativeParentMessage(feed.SessionId, update);
            if (host.Name != "claude-acp") feed.Active(options.Time.GetUtcNow());
            if (!activityTurnHandled) reportAgentTurnGap = AgentTurn(feed, update);
            if (feed.CollectReplay(update, source?.NotificationFrameBytes ?? 0))
            {
                if (reportAgentTurnGap) await AgentTurnGapNoticeAsync(feed);
                return; // the agent's history, replayed for a catch-up (OpenAsync)
            }
            if (host.Name == "omp" && source is not null && TextOf(update["sessionUpdate"]) == "tool_call_update" &&
                !feed.IsHistoryImport(source) && host.RouteOf(sessionId)?.Rpc == source)
                feed.Activity.ObserveOmpJob(source, update);
            if (SessionJournal.IsCommands(update))
            {
                await feed.PublishCommandsAsync(update); // the session's state, not its history, nor activity
                return;
            }
            if ((string?)update["sessionUpdate"] == "session_info_update" && update["title"] is JsonValue)
            {
                lock (nativeTitleGate)
                {
                    if (pendingNativeTitles.TryGetValue(sessionId, out var pending))
                    {
                        pending.Updates.Add(update.DeepClone().AsObject());
                        return;
                    }
                }
            }
            KeepSpawnTitle(sessionId, update);
            // The end of a turn of the agent's own may carry the mark of its history (KeepMark).
            var mark = update["_meta"]?[GorynychProtocol.MetaHistoryMark]?.DeepClone();
            if (!feed.IsRepeatedTitle(update))
            {
                feed.CaptureTurnText(update);
                await feed.PublishAsync(update, except: null, () => Remember(host, sessionId, update), tolerateJournalFailure: true);
            }
            if (reportAgentTurnGap) await AgentTurnGapNoticeAsync(feed);
            SetMark(feed, mark);
            return;
        }
        foreach (var c in feed.Clients())
            await feed.SendAsync(c, method, @params!.DeepClone());
    }

    async Task NativeActivityAsync(SessionFeed feed, string foreground, JsonRpcConnection? source)
    {
        // Hold before publishing running: idle unload must not race the observation.
        if (foreground is "running" or "requires_action") feed.BeginNativeActivity();
        feed.Activity.Report(foreground);
        if (foreground == "idle" && feed.EndNativeActivity()) IdleFromNow(feed.SessionId);
        if (options.AcpV2 && source is not null && foreground is "running" or "requires_action" or "idle")
            await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = foreground }, source);
    }

    void NativeBackground(AgentHost host, SessionFeed feed, JsonNode? value, bool processExited, JsonRpcConnection? source = null,
        string? stream = null)
    {
        var valid = BackgroundWorkSnapshot.TryParse(value, out var snapshot);
        var released = valid && value is null && processExited
            ? feed.ReleaseBackground()
            : feed.ReportBackground(valid ? snapshot : null, source, stream, replacesKnown: UpstreamAirTasks.Supports(host.Name));
        if (released) IdleFromNow(feed.SessionId);
    }

    void NativeKnownBackground(AgentHost host, SessionFeed feed, JsonNode? value)
    {
        var valid = BackgroundWorkSnapshot.TryParse(value, out var snapshot);
        // Upstream adapters select one protocol per process. A verified AIR fallback
        // snapshot supersedes any complete hold left by the former v2 process.
        if (feed.ReportKnownBackground(valid ? snapshot : null, replacesComplete: UpstreamAirTasks.Supports(host.Name)))
            IdleFromNow(feed.SessionId);
    }

    /// <summary>
    /// A turn the agent runs that the service did not start (a message through Claude's channel,
    /// the person typing in its terminal), as the adapter marks it with
    /// <c>_meta["gorynych/agentTurn"]</c>: an operation on the session from <c>started</c> to
    /// <c>ended</c>, so the idle timer never unloads the session under it. A missed end keeps the
    /// session loaded until the agent stops (<see cref="OnAgentStopped"/>). Never waits for the
    /// session's gate: the agent's notifications must keep flowing while a close waits for it.
    /// </summary>
    bool IsTrustedLiveReportTurn(string sessionId, JsonObject update)
    {
        var meta = update["_meta"];
        if ((string?)meta?[GorynychProtocol.MetaOrigin] != "report" ||
            (string?)meta?[GorynychProtocol.MetaReportDelivery]?["reportId"] is not { } id ||
            (string?)meta?[GorynychProtocol.MetaReportDelivery]?["attemptId"] is not { } attempt) return false;
        try
        {
            var report = reports.GetReport(id);
            return report.Identity.Parent == sessionId && report.Delivery is { Route: "note", DispatchStarted: true } delivery && delivery.AttemptId == attempt;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { return false; }
    }

    bool AgentTurn(SessionFeed feed, JsonObject update)
    {
        var reportGap = false;
        var mark = update["_meta"] is JsonObject meta && meta[GorynychProtocol.MetaAgentTurn] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (update["_meta"] is JsonObject reportMeta && reportMeta.Remove("gorynych/nativeReportFailure", out var failureNode) &&
            failureNode is JsonValue failure && failure.TryGetValue<string>(out var failureText))
            Track(Task.Run(() => ReportPersistenceNoticeAsync(feed, new ReportPersistenceException(failureText))));
        // The user did not start it, so a client's prompt that joins it does not make it theirs (SpawnAsync).
        if (mark == "started") feed.MarkOtherSessionText();
        if (mark == "started" && feed.BeginAgentTurn())
        {
            feed.EnterUse();
            if (!IsTrustedLiveReportTurn(feed.SessionId, update) &&
                !feed.ClientTurn && feed.TurnGate.CurrentCount != 0 && feed.Adopted is null && feed.PromptsInProgress().Length == 0 &&
                store.Get(feed.SessionId) is { ParentSessionId: not null, ReportToParent: true } child)
            {
                if (child.Agent is "claude" or "claude-acp" && (string?)update["_meta"]?[GorynychProtocol.MetaOrigin] is null) BeginLocalNativeReport(feed, child);
                else if (child.Agent != "claude" || (bool?)HostOf(child).RouteOf(feed.SessionId)?.Info.Meta?["gorynych/nativeTurnReports"] != true)
                    reportGap = true;
            }
        }
        else if (mark == "ended")
        {
            if (feed.EndAgentTurn(out var cancelOrigin))
            {
                var nativeOutcome = (string?)update["_meta"]?["gorynych/nativeTurnOutcome"];
                EndLocalNativeReport(feed, nativeOutcome == "cancelled", cancelOrigin, shutdown: Volatile.Read(ref disposed) != 0,
                    failed: nativeOutcome == "failed", hosted: options.Hosts is not null && store.Get(feed.SessionId)?.Agent == "claude");
                feed.TurnEnded();
                feed.ExitUse();
                IdleFromNow(feed.SessionId);
                QueueReportDeliveries();
            }
            ClearAgentTurnNotice(feed.SessionId);
        }
        return reportGap;
    }

    const string AgentTurnGap = "An agent-initiated turn was observed outside a controlled prompt; full report capture and assignment correlation are unavailable.";

    void ClearAgentTurnNotice(string sessionId)
    {
        try
        {
            if (store.Get(sessionId) is { AgentTurnNoticed: true } record)
                store.Update(sessionId, record.Agent, r => r.AgentTurnNoticed = false, durable: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ServiceLog.Warn($"{sessionId}: agent turn notice marker could not be cleared: {e.Message}"); }
    }

    async Task AgentTurnGapNoticeAsync(SessionFeed feed)
    {
        try
        {
            if (store.Get(feed.SessionId) is not { } record || record.AgentTurnNoticed) return;
            var meta = new JsonObject { [GorynychProtocol.MetaReportCapture] = new JsonObject { ["failure"] = AgentTurnGap } };
            await feed.PublishAsync(AcpJson.ToNode<SessionUpdate>(new SessionInfoUpdate { Meta = meta })!.AsObject(), null, () => { });
            store.Update(feed.SessionId, record.Agent, r => r.AgentTurnNoticed = true, durable: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ServiceLog.Warn($"{feed.SessionId}: report persistence notice could not be journaled: {e.Message}"); }
    }

    /// <summary>
    /// An agent's connection closed: the turns of its own it marked are over, and so are the turns
    /// this service took over from its host, which end <c>cancelled</c>, with the mark of their end
    /// (the host died with them).
    /// </summary>
    internal void OnAgentStopped(AgentHost host, HostLink link, IReadOnlyCollection<string> sessions)
    {
        ObserveNoteHostExit(link);
        var open = sessions.ToHashSet(StringComparer.Ordinal);
        foreach (var feed in feeds.Values)
        {
            if (store.Get(feed.SessionId)?.Agent != host.Name) continue;
            // The adapter in this process runs all its sessions; a host, those open in it.
            var its = link.HostId is null || open.Contains(feed.SessionId);
            if (its && (host.Name is "codex" or "claude" || host.Name == "codex-acp" && UpstreamV2Projection.IsNegotiated(link.Info.Meta)))
                Track(Task.Run(() => feed.SubagentHostLostAsync(link.Rpc)));
            if (its)
            {
                feed.Activity.Report("idle");
                feed.EndNativeActivity();
                // A lost adapter connection does not prove its native work exited. Keep the
                // resource pin until an authoritative empty snapshot or native-exit report.
                feed.ReportBackground(null);
                feed.ReportKnownBackground(null);
                // Inspect adoption now, before the recovery paths below can take it out of the feed.
                if (options.AcpV2 && feed.Adopted is null)
                    Track(Task.Run(() => feed.PublishV2HostStoppedAsync(link.Rpc)));
            }
            if (its && feed.EndAgentTurn(out _))
            {
                feed.TurnEnded();
                feed.ExitUse();
            }
            if (its) ClearAgentTurnNotice(feed.SessionId);
            if (NativeRuntime && feed.NativeHistoryOnly)
            {
                if (feed.Adopted is { } held && held.NativeOwner == link.Rpc && feed.EndAdoptedIf(held) is { } gone)
                    EndAdopted(feed, gone);
                continue;
            }
            if (feed.Adopted is { } still && link.HostId is not null && still.HostId == link.HostId &&
                still.PromptId is { } heldPrompt && (HasRetainedProducer(feed.SessionId, heldPrompt, link.HostId) ||
                    store.Get(feed.SessionId) is { ParentSessionId: not null, ReportToParent: true }))
            {
                // A broken RPC alone does not prove the producer process died. Inventory can
                // settle it once a sealed result or independent process-exit evidence exists.
                Track(Task.Run(() => ReconcileAfterHostExitAsync(link)));
                continue;
            }
            if (feed.Adopted is { } adopted && (link.HostId is null || adopted.HostId == link.HostId) && feed.EndAdopted(any: true) is { } turn)
            {
                ServiceLog.Warn($"{host.Name} {feed.SessionId}: its host went in the middle of a turn it had brought back");
                Track(Task.Run(async () =>
                {
                    if (turn.PromptId is { } promptId) await MarkPromptEndAsync(feed, promptId, null, new IOException("the host went"));
                    if (turn.TurnKind == "work" && store.Get(feed.SessionId)?.ParentSessionId is not null)
                        ReportTurnEnd(feed.SessionId, "failed: its host went", feed.EndTurnText());
                    EndAdopted(feed, turn);
                }));
            }
        }
    }

    void Remember(AgentHost host, string sessionId, JsonObject update)
    {
        if ((string?)update["sessionUpdate"] == "session_info_update" && (string?)update["title"] is { Length: > 0 } title)
        {
            // A title must not record a session the service does not know (yet): it would be listed and announced.
            if (store.Get(sessionId) is null) return;
            store.Update(sessionId, host.Name, r =>
            {
                r.UpdatedAt = DateTimeOffset.UtcNow;
                if (r.TitleSource == SpawnTitle) return;
                r.Title = title;
                r.TitleSource = "agent";
            });
        }
        else if (host.Name is ("claude-acp" or "codex-acp") && TextOf(update["sessionUpdate"]) == "session_info_update" &&
            update.TryGetPropertyValue("title", out var cleared) && cleared is null && store.Get(sessionId) is { TitleSource: "agent" })
        {
            store.Update(sessionId, host.Name, r =>
            {
                r.UpdatedAt = DateTimeOffset.UtcNow;
                if (r.TitleSource != "agent") return;
                r.Title = null;
                r.TitleSource = null;
            });
        }
        else
        {
            store.Touch(sessionId);
        }
    }

    /// <summary>A session named by <c>spawn_session</c> keeps that name: the agent's own title is replaced with it.</summary>
    void KeepSpawnTitle(string sessionId, JsonObject update)
    {
        if ((string?)update["sessionUpdate"] != "session_info_update" || update["title"] is null) return;
        if (store.Get(sessionId) is { TitleSource: SpawnTitle, Title: { } name }) update["title"] = name;
    }

    sealed record AgentQuestion(SessionFeed Feed, JsonRpcConnection? AsyncForm);
    readonly ConditionalWeakTable<JsonRpcRequest, AgentQuestion> askedIn = new();

    /// <summary>
    /// An agent's request was read off its connection (<see cref="JsonRpcConnection.RequestArrived"/>),
    /// before it is handled on the thread pool: a question in a session counts as asking from now, so a
    /// move that looks at the session after this sees it (<see cref="TryMoveAsync"/>). A host that comes
    /// back asks its questions again before it answers its replay, so they count before its sessions
    /// can move at all; one that goes before it asked them counts none.
    /// </summary>
    internal void OnAgentRequestArrived(AgentHost host, JsonRpcRequest request, JsonRpcConnection source)
    {
        if (request.Params is not JsonObject p || p["sessionId"] is not JsonValue v || !v.TryGetValue<string>(out var sessionId)
            || removed.ContainsKey(sessionId)) return;
        var feed = Feed(host.Name is "codex" or "claude" ? RootOfSubagent(sessionId) ?? sessionId : sessionId);
        // A returning host resends questions before its report completes.
        // Classify them on the RPC reader. An opening may reach the new
        // service before a single question handler gets a worker thread.
        var asyncForm = NativeCatalog && NativeHostRead.IsAsyncForm(host.Name, request.Method, p) ? source : null;
        feed.BeginAsking(asyncForm);
        askedIn.AddOrUpdate(request, new(feed, asyncForm));
    }

    /// <summary>
    /// A question counted as it arrived is over: its answer is written to the agent's connection (or
    /// could not be). Only now is the session idle: a move closes it in its host after the answer, on
    /// the same connection, so the agent has the answer before the close (<see cref="JsonRpcConnection.RequestDone"/>).
    /// </summary>
    internal void OnAgentRequestDone(JsonRpcRequest request)
    {
        if (!askedIn.TryGetValue(request, out var question) || !askedIn.Remove(request)) return;
        var feed = question.Feed;
        feed.EndAsking(question.AsyncForm);
        if (feed.NativeHistoryOnly) feed.NativeRequestDone();
        IdleFromNow(feed.SessionId);
    }

    /// <summary>
    /// Relays an approval or form independently to every eligible client of the session.
    /// A client may join or leave while the agent is waiting for the first answer.
    /// </summary>
    internal async Task<JsonNode?> OnAgentRequestAsync(AgentHost host, JsonRpcRequest request, CancellationToken ct, JsonRpcConnection? source = null)
    {
        var sessionId = (string?)request.Params?["sessionId"]
            ?? throw new JsonRpcException(JsonRpcException.MethodNotFound, $"{request.Method} is not supported by Gorynych");
        var root = host.Name is "codex" or "claude" ? RootOfSubagent(sessionId) : null;
        if (root is not null && (store.Get(root) is not { Deleted: false } owner || owner.Agent != host.Name ||
            source is not null && (source.IsClosed || host.RouteOf(root) is { } route && route.Rpc != source)))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The native child does not belong to this adapter connection.");
        var feed = Feed(root ?? sessionId);
        JsonObject? filteredPermission = null;
        if (request.Method == AcpMethods.Client.SessionRequestPermission && UpstreamPermissionPolicy.Applies(host.Name) && request.Params is JsonObject permission)
        {
            // The host can resend a pending request while replaying its
            // report, before its pilot selection is published. Only the
            // exact returning foreground owner may wait for that handoff.
            if (NativePilot && source is not null && feed.Adopted?.NativeOwner == source)
                await AwaitPilotHostAsync(sessionId, ct);
            filteredPermission = UpstreamPermissionPolicy.Filter(host.Name, permission);
            if (!UpstreamPermissionPolicy.HasReject(filteredPermission) ||
                NativeRuntime && (!SelectedNativeRoot(sessionId) || source is null ||
                    NativeViewerByDefault(sessionId) && (options.NativeHistoryRootForTests is not null || options.NativeSelection is not null) ||
                    source.IsClosed || host.RouteOf(sessionId)?.Rpc != source && feed.Adopted?.NativeOwner != source))
                return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() });
        }
        if (!NativeRuntime && request.Method == AcpMethods.Client.SessionRequestPermission &&
            PreAllowed(host.Name, filteredPermission ?? request.Params, feed) is { } optionId)
        {
            ServiceLog.Info($"{host.Name} {sessionId}: allowed {(string?)request.Params?["toolCall"]?["title"] ?? (string?)request.Params?["toolCall"]?["toolCallId"]} without asking");
            return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new SelectedPermissionOutcome { OptionId = optionId } });
        }
        // From a host, a question outlives this service when it exits for a restart: its host asks
        // the next one, which a client's link joins to the one it shows. So the client keeps it, as
        // its connection goes with this service, rather than see it withdrawn.
        using var outlived = options.Hosts is null ? null : new CancellationTokenSource();
        await using var _ = outlived is null ? default : ct.Register(() =>
        {
            if (StopHostsOnExit) try { outlived.Cancel(); } catch (ObjectDisposedException) { }
        });
        if (outlived is not null) ct = outlived.Token;
        // A use of the session from the first wait for a client to the answer: while a client may
        // still answer, the session is not idle, so it stays loaded (IdleFromNow). Registered under
        // the session's gate, as UseAsync does, so an unload under way finishes first.
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            feed.EnterUse();
        }
        finally { feed.LifeGate.Release(); }
        try
        {
            var asyncForm = source is not null && askedIn.TryGetValue(request, out var question) &&
                question.Feed == feed && question.AsyncForm == source;
            var fallbackFormId = SessionFeed.NewMessageId();
            return await feed.AskClientsAsync(request.Method, async (client, token) =>
            {
                var outgoing = filteredPermission is null ? request : request with { Params = filteredPermission };
                if (root is not null && client.Subagents.RootOf(sessionId) != feed.SessionId)
                {
                    if (client.IsV2)
                    {
                        await feed.AnnounceV2RequestTargetAsync(client, subagents.LineageOf(sessionId));
                        if (client.Subagents.RootOf(sessionId) != feed.SessionId)
                            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The native child session is no longer available.");
                    }
                    else if (outgoing.Params is JsonObject original)
                    {
                        var fallback = (JsonObject)original.DeepClone();
                        fallback["sessionId"] = root;
                        outgoing = outgoing with { Params = fallback };
                    }
                }
                token.ThrowIfCancellationRequested();
                if (outgoing.Method == AcpMethods.Client.ElicitationCreate && !client.Accepts(outgoing.Method))
                    return await FormFallback.AskAsync(client, outgoing, fallbackFormId, token);
                var parameters = outgoing.Params?.DeepClone();
                if (host.Name == "claude-acp" && outgoing.Method == AcpMethods.Client.SessionRequestPermission && parameters?["toolCall"] is JsonObject upstreamCall)
                {
                    var toolId = (string?)upstreamCall["toolCallId"];
                    UpstreamClaudeTerminal.Normalize(upstreamCall, store.Get(sessionId)?.Cwd, toolId is null ? null : feed.ClaudeToolName(toolId));
                }
                if (!client.IsV2 && outgoing.Method == AcpMethods.Client.SessionRequestPermission && parameters?["toolCall"] is JsonObject call)
                    SessionFeed.ProjectTerminalOutput(call, client.TakesTerminalOutput);
                var nativeQuestion = NativeRuntime && filteredPermission is not null;
                var reader = nativeQuestion ? feed.ActiveNativeReader(client) : null;
                bool CanAnswer() => !nativeQuestion || reader is not null && !feed.NativeViewOnly &&
                    reader.Link.Rpc == source && host.RouteOf(sessionId)?.Rpc == source && feed.ActiveNativeReader(client) == reader;
                if (!CanAnswer())
                    return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() });
                var answer = await client.SendClientRequestAsync(outgoing.Method, parameters, token, foregroundCandidate: root is null);
                if (filteredPermission is not null && (!UpstreamPermissionPolicy.Offered(filteredPermission, answer) || !CanAnswer()))
                    return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() });
                return answer;
            }, ct, root is null ? null : sessionId, asyncForm);
        }
        finally
        {
            feed.ExitUse();
            // A question counted as it arrived goes idle once its answer is written (OnAgentRequestDone).
            if (!askedIn.TryGetValue(request, out var counted)) IdleFromNow(feed.SessionId);
        }
    }

    internal string? RootOfSubagent(string sessionId) => subagents.RootOf(sessionId);

    // ---------------------------------------------------------------- for clients

    /// <param name="agentScope">Only this adapter's sessions (a client scoped to one agent), or all.</param>
    internal async Task<ListSessionsResponse> ListAsync(ListSessionsRequest request, CancellationToken ct, string? agentScope = null, bool v2 = false)
    {
        // Archived sessions are left out unless the client asks for them, as Codex and Kimi do.
        var includeArchived = request.Meta?[GorynychProtocol.MetaIncludeArchived] is JsonValue all && all.TryGetValue<bool>(out var include) && include;
        if (v2 && request.Cwd is not null && !Path.IsPathFullyQualified(request.Cwd))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "session/list cwd must be absolute.");
        if (NativeCreationHidden)
        {
            _ = DecodeCursor(request.Cursor);
            return new ListSessionsResponse { Sessions = [] };
        }
        if (options.NativeSelection is { } discovery)
            return await ListNativePageAsync(discovery, request, agentScope, includeArchived, ct);
        var found = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in agents.Values)
        {
            if (agentScope is not null && host.Name != agentScope) continue;
            // Listing all sessions must not start an unoffered adapter. A running host can still
            // supply its native list; an explicit scope is the user's choice and may start it.
            // A stopped adapter is not started for a list: its overlay rows are shown, no agent runs.
            if (IsStopping(host.Name)) continue;
            try
            {
                using var operation = RegisterAgentOperation(host.Name);
                var rpc = agentScope is null && !OfferedAgents.Contains(host.Name) ? host.Running : await host.GetAsync(ct);
                if (rpc is null) continue;
                if (NativeRuntime && (options.NativeHistoryRootForTests ?? nativeNewRoot) is { } root &&
                    TryRestoreNativeWorkspace(host, rpc, root)) continue;
                if (!host.CanList) continue;
                string? cursor = null;
                for (var page = 0; page < 20; page++)
                {
                    var r = await rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList,
                        new ListSessionsRequest { Cwd = request.Cwd, Cursor = cursor }, ct);
                    foreach (var s in r.Sessions)
                    {
                        if (NativeRuntime && !SelectedNativeRoot(s.SessionId)) continue;
                        if (removed.ContainsKey(s.SessionId) || store.Get(s.SessionId) is { Listed: false }) continue;
                        var record = store.Update(s.SessionId, host.Name, rec =>
                        {
                            var discovered = rec.Cwd.Length == 0;
                            rec.Cwd = FolderPath.Normalize(s.Cwd);
                            // A native title may be an entire prompt. Describe can return
                            // it from this page without putting the body in the catalog.
                            if (!NativeRuntime && s.Title is { Length: > 0 } t && rec.TitleSource != SpawnTitle)
                            {
                                rec.Title = t;
                                rec.TitleSource = "agent";
                            }
                            if (ParseTime(s.UpdatedAt) is { } at && (discovered || at > rec.UpdatedAt)) rec.UpdatedAt = at;
                            // An agent that says no time: the oldest one, not the moment the service first
                            // saw the session, which would make every old session look new; a turn the
                            // service sees moves it on.
                            else if (discovered) rec.UpdatedAt = DateTimeOffset.UnixEpoch;
                        });
                        if (record is { Listed: true } && (includeArchived || !record.Archived)) found[s.SessionId] = Describe(record, s);
                    }
                    if (NativeRuntime && found.Count != 0) break;
                    cursor = r.NextCursor;
                    if (cursor is null) { asked.Add(host.Name); break; }
                }
            }
            catch (Exception e) when (e is IOException or JsonRpcException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ServiceLog.Warn($"{host.Name}: session/list failed: {e.Message}");
            }
        }
        foreach (var r in store.All())
        {
            if (NativeRuntime && !SelectedNativeRoot(r.SessionId)) continue;
            if (found.ContainsKey(r.SessionId) || !r.Listed || (r.Archived && !includeArchived)) continue;
            // A scoped client sees its whole native family: a session another member owns (a child
            // spawned on codex, seen from codex-acp) is the same native session, and opening it here
            // switches its owner. Only an agent this list asked can say it no longer has a session.
            if (agentScope is not null && !SameFamily(agentScope, r.Agent)) continue;
            if (!v2 && request.Cwd is not null && !string.Equals(Path.GetFullPath(r.Cwd), Path.GetFullPath(request.Cwd), StringComparison.OrdinalIgnoreCase)) continue;
            if ((agentScope is null || r.Agent == agentScope) && asked.Contains(r.Agent)) continue; // the completed native list no longer has it
            found[r.SessionId] = Describe(r, null);
        }
        // A later native page or adapter may have taken long enough for an imported
        // session to become a pending spawn since it was collected.
        var ordered = found.Values
            .Where(s => store.Get(s.SessionId) is { Listed: true })
            .Where(s => !v2 || Path.IsPathFullyQualified(s.Cwd) && RootOfSubagent(s.SessionId) is null &&
                (request.Cwd is null || string.Equals(FolderPath.Normalize(s.Cwd), FolderPath.Normalize(request.Cwd),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            .OrderByDescending(s => ParseTime(s.UpdatedAt) ?? DateTimeOffset.MinValue).ToList();
        var offset = DecodeCursor(request.Cursor);
        var pageItems = ordered.Skip(offset).Take(options.ListPageSize).ToList();
        var next = offset + pageItems.Count < ordered.Count ? EncodeCursor(offset + pageItems.Count) : null;
        return new ListSessionsResponse { Sessions = pageItems, NextCursor = next };
    }

    /// <summary>
    /// A session's time in the list. The agent's own time wins, as its title does: a catch-up of the
    /// journal, or a row that changes its marks, does not move the session. But a turn the service
    /// saw end counts, should the agent note its end a moment later than the list is read.
    /// </summary>
    DateTimeOffset ListTime(SessionRecord r, SessionInfo? native)
    {
        var at = native?.UpdatedAt is { } said && ParseTime(said) is { } agentTime ? agentTime : r.UpdatedAt;
        return feeds.TryGetValue(r.SessionId, out var seen) && seen.LastTurnEnded is { } ended && ended > at ? ended : at;
    }

    SessionInfo Describe(SessionRecord r, SessionInfo? native)
    {
        var meta = native?.Meta?.DeepClone().AsObject() ?? [];
        // Open in a host of this service's (a stale one, during an update) is not open elsewhere, and
        // its interactivity is what its agent said when it opened it, or since.
        if (agents.TryGetValue(r.Agent, out var owner) && owner.IsLive(r.SessionId))
        {
            var state = feeds.TryGetValue(r.SessionId, out var feed) ? feed.ReadOnly : null;
            if (state is null)
            {
                meta.Remove(GorynychProtocol.MetaOpenElsewhere);
                meta.Remove(GorynychProtocol.MetaInteractivity);
                meta.Remove(GorynychProtocol.MetaInteractivityReason);
            }
            else PutInteractivity(meta, state);
        }
        if (metadataStore is not null) meta[AttributesKey] = metadataStore.Get(r.SessionId);
        else meta.Remove(AttributesKey);
        meta[GorynychProtocol.MetaAgent] = r.Agent;
        if (NativeRuntime)
        {
            meta.Remove(GorynychProtocol.MetaSessionState);
            if (feeds.TryGetValue(r.SessionId, out var current))
            {
                if (current.NativeRestriction is { } restriction) PutInteractivity(meta, restriction);
            }
            else if (NativeViewerByDefault(r.SessionId)) DescribeNativeViewer(meta);
        }
        else meta[GorynychProtocol.MetaSessionState] = Feed(r.SessionId).Activity.Snapshot();
        if (r.ParentSessionId is not null) meta[GorynychProtocol.MetaParentSessionId] = r.ParentSessionId;
        if (r.CreatedAt != default) meta[GorynychProtocol.MetaCreatedAt] = r.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (r.Archived) meta[GorynychProtocol.MetaArchived] = true;
        if (r.AhpUri is not null) meta[GorynychProtocol.MetaAhpUri] = r.AhpUri;
        return new SessionInfo
        {
            SessionId = r.SessionId,
            Cwd = FolderPath.Normalize(native?.Cwd ?? r.Cwd),
            AdditionalDirectories = native?.AdditionalDirectories,
            Title = r.TitleSource != SpawnTitle && native?.Title is { Length: > 0 } t ? t : r.Title,
            UpdatedAt = ListTime(r, native).ToString("O", CultureInfo.InvariantCulture),
            Meta = meta,
        };
    }

    /// <param name="afterAnswer">Runs an action once the answer is written to the client (<see cref="JsonRpcRequest.AfterResult"/>).</param>
    internal async Task<NewSessionResponse> NewSessionAsync(ClientConnection client, NewSessionRequest request, Action<Func<Task>> afterAnswer, CancellationToken ct)
    {
        JsonObject? initialAttributes = null;
        if (request.Meta?.ContainsKey(AttributesKey) == true)
        {
            if (NativeRuntime) throw NativeHistoryUnavailable();
            initialAttributes = request.Meta[AttributesKey] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "gorynych/attributes must be an object");
            initialAttributes = initialAttributes.DeepClone().AsObject();
            if (!client.ServiceGroups) ResolveLegacyAttributes(initialAttributes);
            request.Meta.Remove(AttributesKey);
        }
        // An explicit choice in the request wins; otherwise the agent the connection is scoped to.
        RefuseSystemPrompt(request.SystemPrompt);
        var host = Agent((string?)request.Meta?[GorynychProtocol.MetaAgent] ?? client.AgentScope);
        using var operation = RegisterAgentOperation(host.Name);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        if (NativeCatalog && host.Name != (client.AgentScope ?? DefaultAgent)) throw NativeHistoryUnavailable();
        if (NativeRuntime && !NativeCatalog && options.NativeNewAdapterForTests != host.Name) throw NativeHistoryUnavailable();
        if ((NativeCatalog || options.NativeNewAdapterForTests == host.Name) && options.FollowNativeHistory)
        {
            if (!client.IsV2 || client.IsV2Bridge && !NativePilot || initialAttributes is not null ||
                NativePilot && (!Path.IsPathFullyQualified(request.Cwd) || request.McpServers is { Count: > 0 }) ||
                request.Meta?[GorynychProtocol.MetaConfigOptions] is not null || options.NativeHistoryRootForTests is not null)
                throw NativeHistoryUnavailable();
            if (!NativeRuntime) request.Meta = PeerMetaFor(host, request.Meta);
            return await NewNativeAsync(host, client, request, afterAnswer, ct);
        }
        // A client's explicit choices, then the service's defaults for what it did not choose. They
        // are Gorynych's own data and are never written to the harness's configuration.
        var choices = ConfigChoicesFor(host.Name,
            ExplicitConfigOptions(request.Meta?[GorynychProtocol.MetaConfigOptions], "gorynych/configOptions on session/new"));
        if (choices.Count > 0) RequireConfigOptions(request, choices);
        // Validate vendor metadata before reserving a host opening.
        request.Meta = PeerMetaFor(host, request.Meta);
        var rpc = await host.OpenTargetAsync(null, ct);
        // A stop may have begun while the host was opening: do not create a session in it after all.
        if (IsStopping(host.Name))
        {
            host.DoneOpening(rpc);
            throw Unavailable(host.Name);
        }
        var token = NewToken();
        using var discovery = OpeningWorkspace(token, request.Cwd);
        var managedPeer = options.PeerServerCommand is { Count: > 0 } && !HasClientPeerServer(request.McpServers) && PeerProofSupported(host, rpc);
        request.McpServers = WithPeers(request.McpServers, token, managedPeer);
        request.SystemPrompt = SystemPromptFor(host);
        NewSessionResponse response;
        try
        {
            response = await rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, request, ct);
            if (host.Name is "claude-acp" or "codex-acp")
            {
                var marked = AcpJson.ToNode(response);
                UpstreamAcp.MarkFullAccess(host.Name, marked);
                response = AcpJson.FromNode<NewSessionResponse>(marked)!;
            }
            // Keep a dedicated host occupied before DoneOpening can reap empty hosts.
            host.MarkLive(response.SessionId, rpc);
        }
        finally
        {
            host.DoneOpening(rpc);
        }
        try
        {
            // Explicit creation choices first, then the service's defaults (already merged), model
            // first; the answer's options are replaced with what the agent confirmed. A client that
            // chooses a value after this answer (Zed's default_config_options) sends
            // session/set_config_option and wins, as any later explicit change does.
            if (choices.Count > 0)
            {
                var state = await ApplyConfigOptionsAsync(host, rpc, response.SessionId, choices, AcpJson.ToNode(response)!.AsObject(), ct);
                response.ConfigOptions = SessionOptionsOf(state);
            }
            if (initialAttributes is not null)
            {
                await uiMetadataGate.WaitAsync(ct);
                try { uiMetadata.SetInitial(response.SessionId, initialAttributes); }
                catch (ArgumentException e) { throw new JsonRpcException(JsonRpcException.InvalidParams, e.Message); }
                finally { uiMetadataGate.Release(); }
            }
            BindToken(token, response.SessionId);
        }
        catch
        {
            // The native session exists but was never stored or prompted: close and delete it (or
            // hide it when the agent keeps its own drafts), so a failed default leaves nothing.
            await AbandonNewSessionAsync(host, rpc, response.SessionId, request.Cwd);
            throw;
        }
        // The URI an AHP client chose for the session it creates, kept so that every list names it so.
        var ahpUri = AhpUriOf(request.Meta);
        store.Update(response.SessionId, host.Name, r => { r.Cwd = FolderPath.Normalize(request.Cwd); r.Draft = true; r.PeerToken = token; r.AhpUri = ahpUri; });
        if (managedPeer) managedPeerRoutes[response.SessionId] = rpc;
        var feed = Feed(response.SessionId);
        feed.CaptureState(AcpJson.ToNode(response));
        SaveCurrentUpstreamConfig(host.Name, response.SessionId, feed);
        // Attached now, for the agent's requests; its list of commands only once it has the answer.
        feed.AttachUnanswered(client);
        afterAnswer(() => feed.AnsweredAsync(client));
        if (options.Answering is { } hold) await hold(response.SessionId);
        response.Meta ??= [];
        response.Meta[GorynychProtocol.MetaAgent] = host.Name;
        if (ahpUri is not null) response.Meta[GorynychProtocol.MetaAhpUri] = ahpUri;
        response.Meta[GorynychProtocol.MetaSessionState] = feed.Activity.Snapshot();
        response.Meta[GorynychProtocol.MetaSessionSteering] = host.SteersOn(rpc);
        ServiceLog.Info($"{host.Name}: new session {response.SessionId} in {request.Cwd}");
        return response;
    }

    internal JsonObject AttributesFor(ClientConnection client, JsonObject attributes) => client.ServiceGroups ? attributes : uiMetadata.LegacyAttributes(attributes);

    void ResolveLegacyAttributes(JsonObject attrs)
    {
        if (attrs[GorynychProtocol.MetaGroup] is not JsonObject group) return;
        if (group["projectKey"] is not JsonValue p || !p.TryGetValue<string>(out var project) ||
            group["groupId"] is not JsonValue g || !g.TryGetValue<string>(out var oldId) ||
            uiMetadata.ResolveLegacyGroup(project, oldId) is not { } id)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Unknown legacy group");
        attrs[GorynychProtocol.MetaGroup] = new JsonObject { ["groupId"] = id };
    }

    internal async Task<JsonNode> UiMetadataAsync(ClientConnection client, string method, JsonNode? parameters, CancellationToken ct)
    {
        static string Required(JsonNode? p, string key) => p?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)
            ? s : throw new JsonRpcException(JsonRpcException.InvalidParams, $"{key} is required");
        var held = false;
        await uiMetadataGate.WaitAsync(ct); held = true;
        try
        {
            JsonNode? legacyMembershipBefore = null; string? legacySession = null;
            if (!client.ServiceGroups && method == GorynychProtocol.MethodGroupsDelete)
            {
                var legacyProject = Required(parameters, "projectKey"); var legacyId = Required(parameters, "groupId");
                var mapped = uiMetadata.ResolveLegacyGroup(legacyProject, legacyId);
                if (mapped is null) return new JsonObject();
                parameters = parameters!.DeepClone(); parameters["groupId"] = mapped;
            }
            if (!client.ServiceGroups && method == GorynychProtocol.MethodAttributesPatch && parameters?["patch"] is JsonObject legacyPatch)
            {
                parameters = parameters.DeepClone();
                var patch = parameters["patch"]!.AsObject();
                if (legacyPatch[GorynychProtocol.MetaGroup] is JsonObject groupPatch)
                {
                    var sessionId = Required(parameters, "sessionId");
                    var current = uiMetadata.Get(sessionId);
                    legacySession = sessionId;
                    legacyMembershipBefore = current[GorynychProtocol.MetaGroup]?.DeepClone();
                    var existing = uiMetadata.LegacyAttributes(current);
                    var merged = existing[GorynychProtocol.MetaGroup] as JsonObject ?? new JsonObject();
                    UiMetadataStore.Merge(merged, groupPatch);
                    patch[GorynychProtocol.MetaGroup] = merged.DeepClone();
                    ResolveLegacyAttributes(patch);
                }
            }
            if (client.ServiceGroups && method == GorynychProtocol.MethodAttributesPatch &&
                parameters?["patch"]?[GorynychProtocol.MetaGroup] is JsonObject modernGroup && modernGroup.ContainsKey("projectKey"))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Service group reference must contain only groupId");
            switch (method)
            {
                case GorynychProtocol.MethodAttributesGet:
                case GorynychProtocol.MethodAttributesPatch:
                {
                    var id = Required(parameters, "sessionId");
                    var record = store.Get(id);
                    if (record is null || record.Deleted || removed.ContainsKey(id)) throw new JsonRpcException(JsonRpcException.InvalidParams, "Unknown session");
                    if (method == GorynychProtocol.MethodAttributesGet) return new JsonObject { ["attributes"] = AttributesFor(client, uiMetadata.Get(id)) };
                    var patch = parameters?["patch"] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "patch must be an object");
                    patch = patch.DeepClone().AsObject();
                    var attributes = uiMetadata.Patch(id, patch);
                    await PublishAttributesAsync(record, attributes);
                    return new JsonObject { ["attributes"] = AttributesFor(client, attributes) };
                }
                case GorynychProtocol.MethodGroupsList:
                    return new JsonObject { ["groups"] = client.ServiceGroups ? uiMetadata.List("") : uiMetadata.LegacyList(Required(parameters, "projectKey")) };
                case GorynychProtocol.MethodGroupsSet:
                {
                    var project = client.ServiceGroups ? "" : Required(parameters, "projectKey");
                    var id = Required(parameters, "groupId");
                    var name = Required(parameters, "name");
                    if (client.ServiceGroups ? uiMetadata.Set(project, id, name) : uiMetadata.LegacySet(project, id, name))
                    {
                        var globalId = client.ServiceGroups ? id : uiMetadata.ResolveLegacyGroup(project, id)!;
                        NotifyGroups(uiMetadata.LegacyProjectsFor(globalId));
                    }
                    return new JsonObject { ["group"] = new JsonObject { ["groupId"] = id, ["name"] = name } };
                }
                case GorynychProtocol.MethodGroupsDelete:
                {
                    var project = client.ServiceGroups ? "" : Required(parameters, "projectKey");
                    var requested = Required(parameters, "groupId");
                    var idToDelete = requested;
                    if (idToDelete is null) { return new JsonObject(); }
                    var projects = uiMetadata.LegacyProjectsFor(idToDelete);
                    var affected = uiMetadata.Delete(project, idToDelete, out var changed);
                    foreach (var id in affected)
                        if (store.Get(id) is { Deleted: false } record) await PublishAttributesAsync(record, uiMetadata.Get(id));
                    if (changed) NotifyGroups(projects);
                    return new JsonObject();
                }
                case GorynychProtocol.MethodGroupsMove:
                {
                    if (!client.ServiceGroups) throw new JsonRpcException(JsonRpcException.MethodNotFound, method);
                    var before = uiMetadata.List("");
                    if (uiMetadata.Move(Required(parameters, "groupId"), Required(parameters, "direction")))
                    {
                        var after = uiMetadata.List("");
                        var changedIds = before.Where((item, index) => !JsonNode.DeepEquals(item, after[index]))
                            .Select(item => (string)item!["groupId"]!);
                        NotifyGroups(changedIds.SelectMany(uiMetadata.LegacyProjectsFor).Distinct(StringComparer.Ordinal));
                    }
                    return new JsonObject();
                }
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, method);
            }
        }
        catch (ArgumentException e) { throw new JsonRpcException(JsonRpcException.InvalidParams, e.Message); }
        finally { if (held) uiMetadataGate.Release(); }
    }

    void NotifyGroups(IEnumerable<string> projects)
    {
        var affected = projects.ToArray();
        foreach (var client in clients.Keys)
            if (client.Init is not null)
            {
                if (client.ServiceGroups) client.Notify(GorynychProtocol.MethodGroupsChanged, new JsonObject());
                else foreach (var project in affected) client.Notify(GorynychProtocol.MethodGroupsChanged, new JsonObject { ["projectKey"] = project });
            }
    }

    async Task PublishAttributesAsync(SessionRecord record, JsonObject attributes)
    {
        if (feeds.TryGetValue(record.SessionId, out var feed))
            await feed.PublishAsync(new JsonObject { ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { [AttributesKey] = attributes.DeepClone() } }, except: null, () => { }, journal: false);
        if (record.Listed) AnnounceList(record.SessionId, record.Agent, "updated", activity: false);
    }

    /// <summary>A client's explicit <c>gorynych/configOptions</c> map, or none; a wrong shape is a bad request.</summary>
    List<SessionConfigChoice> ExplicitConfigOptions(JsonNode? node, string what)
    {
        if (node is null) return [];
        try
        {
            return SessionConfigOptions.Parse(node, what);
        }
        catch (FormatException e)
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, e.Message);
        }
    }

    /// <summary>
    /// Explicit choices override the service's per-agent defaults for the same option; defaults fill
    /// in the rest. The order keeps the explicit choices first and the default-only ones after.
    /// </summary>
    List<SessionConfigChoice> ConfigChoicesFor(string agent, IReadOnlyList<SessionConfigChoice> explicitChoices)
    {
        var defaults = options.SessionDefaults?.For(agent) ?? [];
        if (defaults.Count == 0) return [.. explicitChoices];
        if (explicitChoices.Count == 0) return [.. defaults];
        var merged = new List<SessionConfigChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in explicitChoices)
            if (seen.Add(choice.Id)) merged.Add(choice);
        foreach (var choice in defaults)
            if (seen.Add(choice.Id)) merged.Add(choice);
        return merged;
    }

    /// <summary>
    /// Tells an adapter which config option IDs the service is about to set, so one whose catalog
    /// arrives asynchronously can wait for an already running fetch, without starting a model call
    /// for the request (docs/service-protocol.md, "Default session configuration").
    /// </summary>
    static void RequireConfigOptions(NewSessionRequest request, IReadOnlyList<SessionConfigChoice> choices)
    {
        if (choices.Count == 0) return;
        request.Meta ??= [];
        request.Meta[GorynychProtocol.MetaRequiredConfigOptions] = new JsonArray(choices.Select(c => (JsonNode)c.Id).ToArray());
    }

    /// <summary>
    /// Sets model and model-related config options on a newly created session, model first, and
    /// returns the state the agent confirmed. Each value is checked against the option the agent
    /// advertises now; after a model change the options are read again, since its effort/thinking
    /// choices may differ. No fallback: an unavailable or unconfirmed choice fails the caller.
    /// </summary>
    async Task<JsonObject> ApplyConfigOptionsAsync(AgentHost host, JsonRpcConnection rpc, string sessionId,
        IReadOnlyList<SessionConfigChoice> choices, JsonObject state, CancellationToken ct)
    {
        if (choices.Count == 0) return state;
        // Validate options already advertised before anything changes, but defer missing dependent
        // selectors: selecting a model can introduce effort/thinking where none existed before.
        // Every option is checked again against the resulting state before it is sent.
        SessionConfigChoice? model = null;
        foreach (var choice in choices)
        {
            if (ConfigOption(state, choice.Id) is null) continue;
            var option = RequireConfigOption(host, state, choice, checkValue: false);
            if ((string?)option["category"] != "model") continue;
            if (model is not null)
                throw new JsonRpcException(JsonRpcException.InvalidParams,
                    $"config_options names more than one model option (\"{model.Id}\" and \"{choice.Id}\"); set only one.");
            model = choice;
        }
        var ordered = new List<SessionConfigChoice>(choices.Count);
        if (model is not null) ordered.Add(model);
        ordered.AddRange(choices.Where(c => !ReferenceEquals(c, model)));
        foreach (var choice in ordered)
        {
            // Re-read the state after every change, so a dependent option is checked against the
            // choices the model it now runs on offers.
            RequireConfigOption(host, state, choice);
            var answer = await rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["configId"] = choice.Id,
                ["value"] = choice.Value,
            }, ct);
            UpstreamAcp.MarkFullAccess(host.Name, answer);
            if (answer?["configOptions"] is not JsonArray options)
                throw new JsonRpcException(JsonRpcException.InvalidRequest,
                    $"{host.DisplayName} answered session/set_config_option for \"{choice.Id}\" without its complete configOptions; the session was not started.");
            state = state.DeepClone().AsObject();
            state["configOptions"] = options.DeepClone();
            var confirmed = ConfigOption(state, choice.Id);
            if (confirmed is null || (string?)confirmed["currentValue"] != choice.Value)
                throw new JsonRpcException(JsonRpcException.InvalidRequest,
                    $"{host.DisplayName} did not confirm config option \"{choice.Id}\" = \"{choice.Value}\" " +
                    $"(it reports \"{(string?)confirmed?["currentValue"] ?? "none"}\"); the session was not started.");
        }
        return state;
    }

    /// <summary>One advertised config option by its opaque native ID.</summary>
    static JsonObject? ConfigOption(JsonObject state, string id) =>
        (state["configOptions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(o => (string?)o["id"] == id);

    static IEnumerable<JsonObject> ConfigOptions(JsonObject state) =>
        (state["configOptions"] as JsonArray ?? []).OfType<JsonObject>();

    static IEnumerable<string> ModelRelatedOptionIds(JsonObject state) =>
        ConfigOptions(state)
            .Where(o => SessionConfigOptions.AllowedCategories.Contains((string?)o["category"] ?? ""))
            .Select(o => (string?)o["id"]).OfType<string>();

    /// <summary>The select's values, flat or grouped.</summary>
    static IEnumerable<string> ConfigValues(JsonObject option) =>
        (option["options"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(o => o["options"] is JsonArray grouped ? grouped.OfType<JsonObject>() : [o])
            .Select(o => TextOf(o["value"])).OfType<string>();

    /// <summary>
    /// The choice checked against the option the agent advertises in <paramref name="state"/>: it
    /// must exist, be a model or model-related select, and list the value. Permission modes are
    /// refused here, so config options cannot smuggle one.
    /// </summary>
    static JsonObject RequireConfigOption(AgentHost host, JsonObject state, SessionConfigChoice choice, bool checkValue = true)
    {
        var option = ConfigOption(state, choice.Id);
        if (option is null)
        {
            var related = string.Join(", ", ModelRelatedOptionIds(state));
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"No native config option \"{choice.Id}\" is advertised for {host.DisplayName}. " +
                (related.Length == 0 ? "Its agent advertises no model-related options." : $"Available model-related options: {related}."));
        }
        var category = (string?)option["category"];
        if (category is null || !SessionConfigOptions.AllowedCategories.Contains(category))
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"Native config option \"{choice.Id}\" has category \"{category ?? "none"}\"; only model-related options may be set " +
                "(category model, model_config or thought_level). Permission modes use the mode parameter, never config_options.");
        if ((string?)option["type"] != "select")
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"Native config option \"{choice.Id}\" is not a select; config_options sets string select values only.");
        if (checkValue)
        {
            var values = ConfigValues(option).ToArray();
            if (!values.Contains(choice.Value, StringComparer.Ordinal))
                throw new JsonRpcException(JsonRpcException.InvalidParams,
                    $"Native config option \"{choice.Id}\" has no value \"{choice.Value}\" for {host.DisplayName}. Available values: " +
                    (values.Length == 0 ? "none." : string.Join(", ", values.Select(v => $"\"{v}\"")) + "."));
        }
        return option;
    }

    /// <summary>The confirmed current values of the model and model-related options, by native ID.</summary>
    static JsonObject EffectiveModelConfig(JsonObject state)
    {
        var map = new JsonObject();
        foreach (var option in ConfigOptions(state))
        {
            if ((string?)option["id"] is not { Length: > 0 } id) continue;
            if (!SessionConfigOptions.AllowedCategories.Contains((string?)option["category"] ?? "")) continue;
            if ((string?)option["type"] != "select" || (string?)option["currentValue"] is not { } value) continue;
            map[id] = value;
        }
        return map;
    }

    /// <summary>An agent's <c>configOptions</c> array as the typed state a response carries.</summary>
    static List<SessionConfigOption>? SessionOptionsOf(JsonObject state) =>
        state["configOptions"] is JsonArray options
            ? AcpJson.FromNode<SetSessionConfigOptionResponse>(new JsonObject { ["configOptions"] = options.DeepClone() })?.ConfigOptions
            : null;

    readonly Lock upstreamConfigGate = new();
    sealed class UpstreamConfigOpen(JsonRpcConnection rpc)
    {
        public JsonRpcConnection Rpc { get; } = rpc;
        public long OtherWrites;
    }
    readonly Dictionary<string, UpstreamConfigOpen> upstreamConfigOpening = new(StringComparer.Ordinal);
    readonly ConditionalWeakTable<JsonRpcConnection, ConcurrentDictionary<string, byte>> hostConfigSnapshots = new();

    void ObserveUpstreamConfiguration(string agent, string sessionId, JsonRpcConnection? source, Action apply,
        bool explicitChange = false, SessionFeed? persistFeed = null)
    {
        if (agent is not ("claude-acp" or "codex-acp")) { apply(); return; }
        lock (upstreamConfigGate)
        {
            // Once another writer has supplied state, a late update from the
            // opening route must not replace it before that old open settles.
            if (!explicitChange && upstreamConfigOpening.TryGetValue(sessionId, out var current) &&
                source == current.Rpc && current.OtherWrites != 0) return;
            apply();
            if (upstreamConfigOpening.TryGetValue(sessionId, out var opening) &&
                (explicitChange || source != opening.Rpc))
                opening.OtherWrites++;
            if (persistFeed is not null) SaveUpstreamConfig(agent, sessionId, persistFeed.State(), source: source);
        }
    }

    void SaveCurrentUpstreamConfig(string agent, string sessionId, SessionFeed feed, JsonRpcConnection? source = null)
    {
        lock (upstreamConfigGate)
            SaveUpstreamConfig(agent, sessionId, feed.State(), source: source);
    }

    void SaveUpstreamConfig(string agent, string sessionId, JsonNode? state, bool duringOpen = false, JsonRpcConnection? source = null)
    {
        if (NativeRuntime || agent is not ("claude-acp" or "codex-acp") || state is not JsonObject obj || obj["configOptions"] is not JsonArray) return;
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in ConfigOptions(obj))
            if (TextOf(option["type"]) == "select" && SessionConfigOptions.AllowedCategories.Contains(TextOf(option["category"]) ?? "") &&
                TextOf(option["id"]) is { Length: > 0 } id && TextOf(option["currentValue"]) is { } value)
                choices[id] = value;
        lock (upstreamConfigGate)
        {
            if (!duringOpen && upstreamConfigOpening.TryGetValue(sessionId, out var opening) &&
                (source is null || source == opening.Rpc)) return;
            store.SaveUpstreamConfig(sessionId, agent, choices);
        }
    }

    static Dictionary<string, string[]> CaptureSwitchedModelChoices(JsonObject state) =>
        ConfigOptions(state)
            .Where(o => TextOf(o["type"]) == "select" && SessionConfigOptions.AllowedCategories.Contains(TextOf(o["category"]) ?? ""))
            .GroupBy(o => TextOf(o["category"])!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => TextOf(o["currentValue"])).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

    // Re-read the advertised choices after setting the model, since its reasoning options can change.
    async Task<JsonObject?> RestoreSwitchedModelChoicesAsync(AgentHost host, JsonRpcConnection rpc,
        string sessionId, JsonObject? opened, CancellationToken ct)
    {
        if (store.Get(sessionId) is not { SwitchedOpenPending: true, SwitchedModelChoices: { Count: > 0 } choices } record ||
            record.Agent != host.Name) return opened;
        var state = opened?.DeepClone().AsObject() ?? new JsonObject();
        var usedOptions = new HashSet<string>(StringComparer.Ordinal);
        var readOnly = ReadOnlyOf(state["_meta"]) is not null;
        foreach (var (category, values) in choices.OrderBy(pair => pair.Key == "model" ? 0 : 1))
        foreach (var value in values)
        {
            void Skip(string reason) =>
                ServiceLog.Warn($"{host.Name} {sessionId}: could not carry over {category} = {value}: {reason}");

            if (readOnly)
            {
                Skip("the session opened read-only");
                continue;
            }
            var option = ConfigOptions(state).FirstOrDefault(o =>
                TextOf(o["category"]) == category && TextOf(o["type"]) == "select" &&
                TextOf(o["id"]) is { Length: > 0 } id && !usedOptions.Contains(id) &&
                ConfigValues(o).Contains(value, StringComparer.Ordinal));
            if (option is null)
            {
                Skip("no matching option advertises this value");
                continue;
            }
            var configId = TextOf(option["id"])!;
            usedOptions.Add(configId);
            if (TextOf(option["currentValue"]) == value) continue;
            if (!host.ApplyOpenState(sessionId, rpc, () => true))
            {
                Skip("the host route changed");
                return state;
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                // Once sent, wait for the setting to settle before exposing the session for prompts.
                var pending = await rpc.StartRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                    new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value }, CancellationToken.None);
                var answer = await pending;
                if (answer is not JsonObject change || change["configOptions"] is not JsonArray next)
                {
                    Skip("the adapter did not return configOptions");
                    continue;
                }
                UpstreamAcp.MarkFullAccess(host.Name, change);
                state["configOptions"] = next.DeepClone();
                if (TextOf(ConfigOption(state, configId)?["currentValue"]) != value)
                    Skip("the adapter did not confirm the value");
            }
            catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException or InvalidOperationException ||
                e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                Skip(e.Message);
            }
        }
        return state;
    }

    readonly record struct RestoreChoice(string Id, string Value, string? Category)
    {
        // Model changes can replace other options. Check permissions against the final settings.
        public int Priority => Category == "mode" || Id == "mode" ? 2 : Category == "model" ? 0 : 1;
    }

    /// <summary>Restores the last observed upstream selections before a reopened session takes work.</summary>
    async Task<JsonObject> RestoreUpstreamConfigOrCloseAsync(AgentHost host, JsonRpcConnection rpc, string sessionId,
        JsonObject? saved, Dictionary<string, string>? persisted, JsonObject? opened, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var state = opened?.DeepClone().AsObject() ?? new JsonObject();
            var fromMemory = saved?["configOptions"] is JsonArray { Count: > 0 };
            IEnumerable<RestoreChoice> choices = fromMemory
                ? ConfigOptions(saved!).Where(o => TextOf(o["type"]) == "select" &&
                    TextOf(o["id"]) is { Length: > 0 } && TextOf(o["currentValue"]) is not null)
                    .Select(o => new RestoreChoice(TextOf(o["id"])!, TextOf(o["currentValue"])!, TextOf(o["category"])))
                : persisted!.Select(p => new RestoreChoice(p.Key, p.Value, TextOf(ConfigOption(state, p.Key)?["category"])));

            foreach (var (id, value, category) in choices.OrderBy(c => c.Priority))
            {
                ct.ThrowIfCancellationRequested();
                if (!host.ApplyOpenState(sessionId, rpc, () => true))
                    throw new IOException("The session's host route changed while restoring configuration.");
                var option = ConfigOption(state, id);
                var currentCategory = TextOf(option?["category"]);
                var mode = fromMemory && (category == "mode" || id == "mode");
                void Unavailable(string reason)
                {
                    if (mode)
                        throw new JsonRpcException(JsonRpcException.InvalidRequest,
                            $"{host.DisplayName} cannot restore permission mode {id} = {value} on reopen: {reason}");
                    warnings.Add($"{id} = {value} ({reason})");
                }

                // Disk choices carry no permission authority. Never reinterpret a reused ID as a mode.
                if (option is null || TextOf(option["type"]) != "select" ||
                    (!fromMemory && !SessionConfigOptions.AllowedCategories.Contains(currentCategory ?? "")) ||
                    (fromMemory && (category == "mode") != (currentCategory == "mode")))
                {
                    Unavailable("option no longer available");
                    continue;
                }
                if (TextOf(option["currentValue"]) == value) continue;
                if (!ConfigValues(option).Contains(value, StringComparer.Ordinal))
                {
                    Unavailable("value no longer available");
                    continue;
                }
                JsonNode? answer;
                try
                {
                    var pending = await rpc.StartRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                        new JsonObject { ["sessionId"] = sessionId, ["configId"] = id, ["value"] = value }, CancellationToken.None);
                    answer = await pending;
                }
                catch (JsonRpcException e) when (!mode && e.Code is JsonRpcException.InvalidRequest or
                    JsonRpcException.InvalidParams or JsonRpcException.MethodNotFound)
                {
                    ct.ThrowIfCancellationRequested();
                    Unavailable(e.Message);
                    continue;
                }
                if (!host.ApplyOpenState(sessionId, rpc, () => true))
                    throw new IOException("The session's host route changed while restoring configuration.");
                UpstreamAcp.MarkFullAccess(host.Name, answer);
                if (answer?["configOptions"] is not JsonArray next)
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, $"{host.DisplayName} did not report configOptions when restoring {id}.");
                state["configOptions"] = next.DeepClone();
                if (TextOf(ConfigOption(state, id)?["currentValue"]) != value)
                    Unavailable("the agent did not confirm the value");
            }
            // Capture replaces the previous options only when the key is present.
            if (fromMemory && state["configOptions"] is null) state["configOptions"] = new JsonArray();
            return state;
        }
        catch
        {
            if (host.CanClose)
                try { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)); await rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId }, stop.Token); }
                catch (Exception e) when (e is IOException or OperationCanceledException or JsonRpcException) { ServiceLog.Warn($"{host.Name} {sessionId}: close after config restore failed: {e.Message}"); }
            throw;
        }
    }

    /// <summary>
    /// <c>gorynych/ahpUri</c> of a <c>session/new</c>: an <c>ahp-session:/</c> URI of one path segment, at most
    /// 512 characters; null for none or anything else, which is not kept.
    /// </summary>
    static string? AhpUriOf(JsonObject? meta) =>
        meta?[GorynychProtocol.MetaAhpUri] is JsonValue v && v.TryGetValue<string>(out var uri)
        && uri.Length is > 13 and <= 512 && uri.StartsWith("ahp-session:/", StringComparison.Ordinal) && !uri[13..].Contains('/')
            ? uri : null;

    /// <summary>Resolves a session ID the client names, refreshing from the agents if needed.</summary>
    internal async Task<SessionRecord> FindAsync(string sessionId, CancellationToken ct, string? scope = null)
    {
        if (NativeCreationHidden) throw NativeHistoryUnavailable();
        if (options.NativeSelection is { } discovery)
            return await FindNativeRootAsync(discovery, sessionId, ct, scope);
        var known = store.Get(sessionId);
        if (known is null && NativeRuntime)
        {
            // No catalog survives a native process restart. Simultaneous
            // readers share the first successful discovery. A cancelled
            // or unsuccessful lookup leaves later callers free to try.
            await nativeDiscoveryGate.WaitAsync(ct);
            try
            {
                if ((known = store.Get(sessionId)) is null)
                {
                    await ListAsync(new ListSessionsRequest(), ct, v2: true);
                    known = store.Get(sessionId);
                }
            }
            finally { nativeDiscoveryGate.Release(); }
        }
        else if (known is null)
        {
            await ListAsync(new ListSessionsRequest(), ct);
            known = store.Get(sessionId);
        }
        if (known is not { Deleted: false }) throw NotFound(sessionId);
        if (known.PendingSpawn) throw PendingSpawnError(sessionId);
        return known;
    }

    /// <summary>
    /// Makes sure the agent has the session open in its current instance, its journal caught up
    /// with the agent's own history first (<see cref="OpenAsync"/>). Called under a use of the
    /// session, whose end starts its idle timer (<see cref="IdleFromNow"/>).
    /// </summary>
    /// <param name="holdingTurn">The caller holds the session's turn (<see cref="RpcForTurnAsync"/>): a session in a stale host moves now.</param>
    internal async Task<(JsonRpcConnection Rpc, JsonObject? Opened)> EnsureLiveAsync(SessionRecord record, CancellationToken ct, bool holdingTurn = false, List<McpServer>? resumeServers = null, SessionOpenTiming? timing = null)
    {
        var host = HostOf(record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var feed = Feed(record.SessionId);
        if (feed.NativeHistoryOnly) throw NativeHistoryUnavailable();
        if (feed.PendingJournalRepair is not null) throw SessionFeed.RecoveryUnavailable();
        var wasOpen = host.IsLive(record.SessionId);
        // Move an idle session first. Wait for an agent turn, but keep using the old host while
        // a question outlives that turn: closing the session would lose the question.
        var moveWait = System.Diagnostics.Stopwatch.StartNew();
        var loggedWait = false;
        while (host.RouteOf(record.SessionId) is { Current: false } stale)
        {
            var quieter = feed.Quieter;
            Move move;
            using (timing?.Measure(OpenPhase.Queue)) move = await TryMoveAsync(record.SessionId, holdingTurn, ct);
            if (move == Move.Done) break;
            if (move == Move.Stay || !holdingTurn)
            {
                if (store.Get(record.SessionId)?.SwitchedOpenPending == true)
                    throw new JsonRpcException(JsonRpcException.InternalError, $"Session {record.SessionId} must finish opening after its driver changed; wait for its host to become available and try again.");
                if (holdingTurn && feed.Asking > 0 && !feed.AgentTurnRunning)
                    ServiceLog.Info($"{host.Name} {record.SessionId}: prompt stays on stale host {stale.HostId} while an agent question is open");
                return (stale.Rpc, null);
            }
            if (!loggedWait && feed.AgentTurnRunning && moveWait.Elapsed >= TimeSpan.FromSeconds(10))
            {
                ServiceLog.Warn($"{host.Name} {record.SessionId}: prompt has waited {moveWait.Elapsed.TotalSeconds:0} s for an agent turn on stale host {stale.HostId} before moving");
                loggedWait = true;
            }
            using (timing?.Measure(OpenPhase.Queue)) await Task.WhenAny(quieter, Task.Delay(MoveRetry, ct));
            ct.ThrowIfCancellationRequested();
        }
        if (host.RouteOf(record.SessionId) is { } on && store.Get(record.SessionId)?.SwitchedOpenPending != true) return (on.Rpc, null);
        if (!wasOpen)
            using (timing?.Measure(OpenPhase.Queue)) await host.AwaitHostOfAsync(record, ct);
        var gate = feed.OpenGate;
        using (timing?.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct);
        try
        {
            if (host.RouteOf(record.SessionId) is { } open)
                return store.Get(record.SessionId)?.SwitchedOpenPending == true
                    ? (open.Rpc, await OpenAsync(host, open.Rpc, record, ct, resumeServers, timing: timing)) : (open.Rpc, null);
            var rpc = await host.OpenTargetAsync(record.SessionId, ct, timing);
            // A host that came back with it open while this waited for a host: it is open there.
            if (host.RouteOf(record.SessionId) is { } came)
            {
                host.DoneOpening(rpc);
                return store.Get(record.SessionId)?.SwitchedOpenPending == true
                    ? (came.Rpc, await OpenAsync(host, came.Rpc, record, ct, resumeServers, timing: timing)) : (came.Rpc, null);
            }
            try
            {
                var opened = await OpenAsync(host, rpc, record, ct, resumeServers, timing: timing);
                return (rpc, opened);
            }
            finally
            {
                host.DoneOpening(rpc);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Opens the session in its agent and, before anything runs in it, catches its journal up with the
    /// agent's own history, which may have grown outside Gorynych (<see cref="HistoryCatchUp"/>): so a
    /// turn the service starts next lands after it in the journal, as it did in the agent. The
    /// session counts as loaded (<see cref="AgentHost.IsLive"/>) only once that is done, so a prompt,
    /// a wake or another load waits for it on <see cref="SessionFeed.OpenGate"/>. An adapter that
    /// advertises <c>gorynych/replayFrom</c> replays what follows the journal's mark on
    /// <c>session/resume</c>; an agent that loads but has no marks (Kimi) replays everything on
    /// <c>session/load</c>, which the service aligns with the journal; any other just resumes. A
    /// journal without turns takes the replay as it comes (an import), so it is never held in memory.
    /// </summary>
    internal Func<Task>? BeforeUpstreamConfigRestoreForTests { get; set; }
    internal Func<Task>? BeforeUpstreamSettingForTests { get; set; }
    internal Func<Task>? AfterUpstreamSettingAppliedForTests { get; set; }
    internal Action<bool>? UpstreamSettingGateWaitForTests { get; set; }

    async Task<JsonObject?> OpenAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, CancellationToken ct,
        List<McpServer>? resumeServers = null, bool forceLoad = false, SessionOpenTiming? timing = null,
        HostHistoryImport? import = null)
    {
        var feed = Feed(record.SessionId);
        // Callers hold OpenGate first. Client changes hold this same mode gate only after
        // opening/retaking, so a newer selection cannot be overtaken by a restore.
        using (timing?.Measure(OpenPhase.Queue)) await feed.ReminderModeGate.WaitAsync(ct);
        try
        {
            var savedConfig = host.Name is ("claude-acp" or "codex-acp") &&
                (host.RouteOf(record.SessionId) is null || UpstreamReadOnlyOpen(feed)) ? feed.State() : null;
            return await OpenCoreAsync(host, rpc, record, savedConfig, ct, resumeServers, forceLoad, timing, import);
        }
        finally { feed.ReminderModeGate.Release(); }
    }

    async Task<JsonObject?> OpenCoreAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, JsonObject? savedConfig, CancellationToken ct,
        List<McpServer>? resumeServers, bool forceLoad, SessionOpenTiming? timing, HostHistoryImport? import)
    {
        Dictionary<string, string>? persisted;
        var feed = Feed(record.SessionId);
        var upstream = host.Name is "claude-acp" or "codex-acp";
        JsonObject? previousState;
        bool previousModeUncertain;
        var opening = new UpstreamConfigOpen(rpc);
        using (timing?.Measure(OpenPhase.Queue))
        lock (upstreamConfigGate)
        {
            previousState = upstream ? feed.State() : null;
            previousModeUncertain = feed.ReminderModeUncertain;
            upstreamConfigOpening.Add(record.SessionId, opening);
            persisted = store.Get(record.SessionId)?.UpstreamConfigChoices;
        }
        try
        {
            var result = await OpenCoreGuardedAsync(host, rpc, record, savedConfig, persisted, ct, resumeServers, forceLoad, timing, import);
            using (timing?.Measure(OpenPhase.Queue))
            lock (upstreamConfigGate)
            {
                if (host.RouteOf(record.SessionId)?.Rpc == rpc && !feed.OpenedReadOnly)
                    SaveUpstreamConfig(host.Name, record.SessionId, feed.State(), duringOpen: true);
                upstreamConfigOpening.Remove(record.SessionId);
            }
            return result;
        }
        catch
        {
            // A reset notification during an unsuccessful load is not confirmed state.
            // Replace, rather than merge: the original snapshot may have had no options.
            lock (upstreamConfigGate)
                if (previousState is not null && opening.OtherWrites == 0)
                    feed.RestoreConfiguration(previousState, previousModeUncertain);
            throw;
        }
        finally { lock (upstreamConfigGate) upstreamConfigOpening.Remove(record.SessionId); }
    }

    async Task<JsonObject?> OpenCoreGuardedAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, JsonObject? savedConfig,
        Dictionary<string, string>? persisted, CancellationToken ct, List<McpServer>? resumeServers, bool forceLoad,
        SessionOpenTiming? timing, HostHistoryImport? import)
    {
        var feed = Feed(record.SessionId);
        var claudeMoveClosedAt = host.Name == "claude-acp" ? feed.ClaudeMoveClosedAt : null;
        feed.ClaudeMoveClosedAt = null;
        JsonNode? opened;
        HistoryCatchUp.Replayed? replayed = null;
        string? newMark = null;
        (List<JsonObject> Updates, bool Dropped) history = ([], false);
        var upstream = host.Name is "claude-acp" or "codex-acp";
        // Upstream replay must be buffered even on first import: a failed load must not
        // leave its partial replay in the journal.
        var repair = feed.PendingJournalRepair;
        if (repair != import?.Repair || import is not null && (!upstream || !forceLoad))
            throw SessionFeed.RecoveryUnavailable();
        var cachedTurns = repair is null && CachedTurns(record, feed.Journal);
        var collect = upstream || cachedTurns;
        if (!forceLoad && host.CanResume && !upstream && (host.ReplaysFrom || !host.CanLoad))
        {
            // The mark describes a cached prefix. A surviving sidecar alone cannot supply it.
            var mark = host.ReplaysFrom && cachedTurns ? feed.Journal.NativeMark : null;
            var meta = new JsonObject();
            if (host.ReplaysFrom)
                meta[GorynychProtocol.MetaReplayFrom] = mark is null
                    ? new JsonObject { ["type"] = GorynychProtocol.ReplayFromStart }
                    : new JsonObject { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = mark };
            // No turn yet: a draft kept across a restart for a client on the resumable link, or one that
            // moved off a stale host, whose first prompt may already have ended it as one (Promote). An
            // agent that wrote nothing of it opens it afresh; one that knows it opens it as it is.
            if (!record.HasObservedTurn && !cachedTurns) meta[GorynychProtocol.MetaDraft] = true;
            var resume = new ResumeSessionRequest
            {
                SessionId = record.SessionId, Cwd = record.Cwd, McpServers = PeersFor(record.SessionId, resumeServers), SystemPrompt = SystemPromptFor(host),
                Meta = PeerMetaFor(host, meta.Count > 0 ? meta : null),
            };
            if (host.ReplaysFrom) feed.BeginHistoryImport(rpc);
            if (host.ReplaysFrom && collect) feed.BeginReplay(feed.Journal.MaxEntries);
            try
            {
                opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionResume, AcpJson.ToNode(resume), ct, claudeMoveClosedAt, timing);
            }
            finally
            {
                if (host.ReplaysFrom && collect) history = feed.EndReplay();
                if (host.ReplaysFrom) feed.EndHistoryImport(rpc);
            }
            if (host.ReplaysFrom)
            {
                if (opened?["_meta"]?[GorynychProtocol.MetaReplay] is JsonObject reply)
                {
                    replayed = mark is not null && (string?)reply["from"] == "mark" ? HistoryCatchUp.Replayed.AfterMark : HistoryCatchUp.Replayed.All;
                    newMark = reply["mark"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null;
                }
                else
                {
                    // The adapter could not read the history: the journal stays as it is.
                    ServiceLog.Warn($"{host.Name} {record.SessionId}: opened without its own history; the journal is not caught up");
                }
            }
        }
        else if (host.CanLoad)
        {
            feed.BeginHistoryImport(rpc);
            if (collect) feed.BeginReplay(feed.Journal.MaxEntries, all: upstream);
            try
            {
                opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionLoad,
                    AcpJson.ToNode(new LoadSessionRequest
                    {
                        SessionId = record.SessionId, Cwd = record.Cwd, McpServers = PeersFor(record.SessionId, resumeServers), SystemPrompt = SystemPromptFor(host),
                        Meta = PeerMetaFor(host, null),
                    }), ct, claudeMoveClosedAt, timing);
            }
            finally
            {
                if (collect) history = feed.EndReplay();
                if (upstream) ServiceLog.Info($"{host.Name} {record.SessionId}: upstream replay {feed.ReplayInputBytes} bytes before trimming");
                feed.EndHistoryImport(rpc);
            }
            replayed = HistoryCatchUp.Replayed.All;
            if (upstream && repair is null)
                foreach (var update in history.Updates.Where(u => !HistoryCatchUp.IsHistoryKind(TextOf(u["sessionUpdate"])) && !SubagentRouting.IsPreview(u)))
                {
                    if (SessionJournal.IsCommands(update)) await feed.PublishCommandsAsync(update);
                    else if (!feed.IsRepeatedTitle(update)) await feed.PublishAsync(update, except: null, () => Remember(host, record.SessionId, update));
                }
        }
        else
        {
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"{host.Name} cannot reopen session {record.SessionId}");
        }
        // A replacement reattach and an older open completion serialize here. An old
        // response cannot overwrite the new route's native-open authority or state.
        UpstreamAcp.MarkFullAccess(host.Name, opened);
        if (host.Name is ("claude-acp" or "codex-acp") && BeforeUpstreamConfigRestoreForTests is { } beforeRestore)
            await beforeRestore();
        var restoreWarnings = new List<string>();
        var readOnly = ReadOnlyOf((opened as JsonObject)?["_meta"]);
        if (readOnly is null)
        {
            var restoreConfig = host.RouteOf(record.SessionId) is null || UpstreamReadOnlyOpen(feed);
            if (store.Get(record.SessionId)?.SwitchedOpenPending == true)
                opened = await RestoreSwitchedModelChoicesAsync(host, rpc, record.SessionId, opened as JsonObject, ct);
            else if (upstream && restoreConfig && (savedConfig?["configOptions"] is JsonArray { Count: > 0 } || persisted is { Count: > 0 }))
                opened = await RestoreUpstreamConfigOrCloseAsync(host, rpc, record.SessionId, savedConfig, persisted,
                    opened as JsonObject, restoreWarnings, ct);
            readOnly = ReadOnlyOf((opened as JsonObject)?["_meta"]);
        }
        var taken = false;
        if (!host.ApplyOpenState(record.SessionId, rpc, () => feed.ApplyNativeOpen(rpc, readOnly is not null, () =>
        {
            taken = feed.NeedsRetakeFor(rpc) && readOnly is null;
            feed.CaptureState(opened);
        }))) throw new IOException("The session's host route changed while it was opening.");
        try
        {
            if (import is not null)
                import.Stage(history.Updates, history.Dropped, host.DisplayName);
            else if (replayed is { } how && collect)
            {
                using (timing?.Measure(OpenPhase.CatchUp))
                    await CatchUpAsync(host, feed, history.Updates, history.Dropped, how, newMark);
            }
            else if (newMark is not null) SetMark(feed, newMark); // imported as it came
        }
        finally
        {
            if (!host.MarkLiveFromOpen(record.SessionId, rpc))
                throw new IOException("The session's host route changed while it was opening.");
        }
        // The host stamps its post-load AIR snapshot in the same order as live task events.
        // A later event wins if it arrived before this response was processed.
        if (UpstreamAirTasks.Supports(host.Name))
        {
            var meta = (opened as JsonObject)?["_meta"] as JsonObject;
            if (meta?["gorynych/airOpenSnapshot"] is JsonObject observed)
            {
                if (TextOf(observed["sequence"]) is { } sequence && feed.TakeFromHost(sequence))
                    NativeKnownBackground(host, feed, observed["tasks"]);
                meta.Remove("gorynych/airOpenSnapshot");
            }
            else if (this.options.Hosts is null && host.RouteOf(record.SessionId)?.Rpc == rpc)
            {
                host.ApplyAirSnapshot(record.SessionId, rpc, snapshot => NativeKnownBackground(host, feed, snapshot));
            }
        }
        // What the other app made meanwhile is in the journal and with the clients first; then, taken
        // after it was open for reading only, the options its agent could not say then (Codex reports
        // a thread's settings only once it loads it), and the flag.
        if ((taken || feed.ProgressiveOpen) && (opened as JsonObject)?["configOptions"] is JsonArray { Count: > 0 } options)
            await feed.PublishAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = options.DeepClone() },
                except: null, () => { }, journal: false);
        await SetInteractivityAsync(feed, readOnly, rpc);
        if (readOnly is null) CompleteSwitchedOpen(record);
        if (restoreWarnings.Count > 0)
        {
            var summary = string.Join(", ", restoreWarnings);
            ServiceLog.Warn($"{host.Name} {record.SessionId}: could not restore settings: {summary}");
            await feed.SendConfigWarningAsync(AcpJson.ToNode<SessionUpdate>(new Notice
            {
                Severity = NoticeSeverity.Warning, Title = "Some session settings could not be restored",
                Description = $"{summary}. Please review the agent's current settings."
            })!.AsObject());
        }
        return opened as JsonObject;
    }

    async Task<JsonNode?> SendOpenRequestAsync(AgentHost host, JsonRpcConnection rpc, string method, JsonNode? parameters,
        CancellationToken ct, long? claudeMoveClosedAt, SessionOpenTiming? timing)
    {
        using var phase = timing?.Measure(OpenPhase.UpstreamOpen);
        if (host.Name is not ("claude-acp" or "codex-acp")) return await rpc.SendRequestAsync(method, parameters, ct);
        try
        {
            while (true)
            {
                // Once handed to the adapter, keep the mode gate until the native open settles.
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Each request envelope owns its params, so a retry needs its own copy.
                    var attempt = claudeMoveClosedAt is null ? parameters : parameters?.DeepClone();
                    var pending = await rpc.StartRequestAsync(method, attempt, CancellationToken.None);
                    return await pending;
                }
                catch (JsonRpcException e) when (UpstreamWriterRefusal.Holder(host.Name, e) is { } holder)
                {
                    // Claude refuses before replay starts. After our own migration the old SDK process
                    // can still be in the writer registry even though its host answered session/close.
                    if (claudeMoveClosedAt is { } closedAt && options.Time.GetElapsedTime(closedAt) + ClaudeMoveWriterPoll < ClaudeMoveWriterGrace)
                    {
                        await Task.Delay(ClaudeMoveWriterPoll, options.Time, ct);
                        if (options.Time.GetElapsedTime(closedAt) < ClaudeMoveWriterGrace) continue;
                    }
                    throw UpstreamWriterRefusal.Explain(e, holder);
                }
            }
        }
        finally
        {
            if (TextOf(parameters?["sessionId"]) is { } sessionId) host.EndAirImport(sessionId, rpc);
        }
    }

    static JsonRpcException WriterRefusedTurn(AgentHost host, string sessionId, JsonRpcConnection rpc, JsonRpcException error, string holder)
    {
        // Upon refusal Claude tears down its query. Only forget a route that still uses that connection.
        if (host.Name == "claude-acp") host.MarkClosed(sessionId, expected: rpc);
        return UpstreamWriterRefusal.Explain(error, holder);
    }

    internal static readonly TimeSpan WritableCatchUpRetry = TimeSpan.FromSeconds(4);

    /// <summary>
    /// A session its agent opened for reading only can be written to again: what the other app made
    /// meanwhile is read first, without taking the session (<c>_gorynych/catch_up</c>, after the
    /// journal's mark), into the journal and to the clients, and only then is the flag cleared, so a
    /// client turns its input on with the history whole, and a prompt it sends comes after it. Under
    /// the session's open gate, which a turn's own open waits for. The flag ends as the agent said
    /// last, should the session have been taken again meanwhile.
    /// </summary>
    async Task WritableAgainAsync(AgentHost host, SessionFeed feed, SessionFeed.ReadOnlyRelease release)
    {
        var ct = cleanupStop.Token;
        var source = release.Source;
        bool NeedsCatchUp() => ReferenceEquals(feed.PendingReadOnlyRelease, release) && feed.ReadOnly is not null &&
            feed.OpenedReadOnly && host.RouteOf(feed.SessionId)?.Rpc == source;

        var firstAttempt = true;
        try
        {
            while (true)
            {
                await feed.OpenGate.WaitAsync(ct);
                try
                {
                    if (!NeedsCatchUp()) return;
                    if (firstAttempt)
                    {
                        firstAttempt = false;
                        SetMark(feed, release.Mark);
                    }
                    if (await CatchUpByReadingAsync(host, source, feed, ct))
                    {
                        // Older hosts need a separate refresh of the current subagent observations.
                        if (host.Name is "codex" or "claude") await RefreshSubagentStatesAsync(host, source, feed.SessionId);
                        if (NeedsCatchUp()) await SetInteractivityAsync(feed, null, source);
                        return;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    ServiceLog.Warn($"{host.Name} {feed.SessionId}: could not catch up before enabling input: {e.Message}");
                }
                finally
                {
                    feed.OpenGate.Release();
                }
                await Task.Delay(WritableCatchUpRetry, options.Time, ct);
            }
        }
        finally { feed.ClearReadOnlyRelease(release); }
    }

    /// <summary>The session's history after the journal's mark, read by its agent without taking it, caught up into the journal as at an open.</summary>
    async Task<bool> CatchUpByReadingAsync(AgentHost host, JsonRpcConnection rpc, SessionFeed feed, CancellationToken ct)
    {
        var collect = feed.Journal.HasTurns;
        var mark = collect ? feed.Journal.NativeMark : null;
        var from = mark is null
            ? new JsonObject { ["type"] = GorynychProtocol.ReplayFromStart }
            : new JsonObject { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = mark };
        feed.BeginHistoryImport(rpc);
        if (collect) feed.BeginReplay(feed.Journal.MaxEntries);
        (List<JsonObject> Updates, bool Dropped) history = ([], false);
        JsonNode? reply;
        try
        {
            reply = await rpc.SendRequestAsync(GorynychProtocol.MethodCatchUp,
                new JsonObject { ["sessionId"] = feed.SessionId, ["_meta"] = new JsonObject { [GorynychProtocol.MetaReplayFrom] = from } }, ct);
        }
        finally
        {
            if (collect) history = feed.EndReplay();
            feed.EndHistoryImport(rpc);
        }
        if (reply?["_meta"]?[GorynychProtocol.MetaReplay] is not JsonObject replay)
        {
            ServiceLog.Warn($"{host.Name} {feed.SessionId}: its agent could not read what was made meanwhile; the session remains read-only");
            return false;
        }
        var how = mark is not null && TextOf(replay["from"]) == "mark" ? HistoryCatchUp.Replayed.AfterMark : HistoryCatchUp.Replayed.All;
        var newMark = TextOf(replay["mark"]);
        if (collect) return await CatchUpAsync(host, feed, history.Updates, history.Dropped, how, newMark);
        if (newMark is not null) SetMark(feed, newMark);
        return true;
    }

    /// <summary>Applies what the agent replayed of its own history to the journal, then keeps its new mark. Never fails the open.</summary>
    async Task<bool> CatchUpAsync(AgentHost host, SessionFeed feed, List<JsonObject> history, bool dropped, HistoryCatchUp.Replayed replayed, string? mark)
    {
        try
        {
            if (options.CatchingUp is { } hold) await hold(feed.SessionId);
            var journal = feed.Journal.ReadAll();
            var plan = HistoryCatchUp.Make(journal, history, replayed, host.DisplayName, dropped);
            var subagentHistory = SubagentRouting.NewHistory(feed.SessionId,
                plan.Kind == HistoryCatchUp.Kind.Replace ? [] : journal, history);
            switch (plan.Kind)
            {
                case HistoryCatchUp.Kind.Append:
                    plan.Updates.AddRange(subagentHistory);
                    await feed.AppendHistoryAsync(plan.Updates, plan.Trimmed);
                    SetMark(feed, mark);
                    ServiceLog.Info($"{host.Name} {feed.SessionId}: {plan.Updates.Count} updates of its own history added to the journal ({plan.Why})");
                    if (plan.Trimmed)
                        ServiceLog.Warn($"{host.Name} {feed.SessionId}: its own history gained more than the journal keeps; only the last {plan.Updates.Count} updates were added, the journal is marked trimmed");
                    break;
                case HistoryCatchUp.Kind.Replace:
                    plan.Updates.AddRange(subagentHistory);
                    await feed.ReplaceHistoryAsync(plan.Updates, options.Time.GetUtcNow(), mark, plan.Trimmed);
                    ServiceLog.Warn($"{host.Name} {feed.SessionId}: its own history was rewritten ({plan.Why}); the journal was imported again ({plan.Updates.Count - 1} updates), the earlier one kept");
                    break;
                default:
                    if (subagentHistory.Count > 0) await feed.AppendHistoryAsync(subagentHistory, dropped);
                    SetMark(feed, mark);
                    if (replayed == HistoryCatchUp.Replayed.All || plan.Why.Contains("diverged", StringComparison.Ordinal)) ServiceLog.Info($"{host.Name} {feed.SessionId}: nothing to add to the journal ({plan.Why})");
                    break;
            }
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ServiceLog.Warn($"{host.Name} {feed.SessionId}: the journal could not be caught up: {e.Message}");
            return false;
        }
    }

    // A reattached native writer also sets OpenedReadOnly until its authority
    // is checked. Only an observed read-only open defers configuration restore.
    static bool UpstreamReadOnlyOpen(SessionFeed feed) => feed.OpenedReadOnly && feed.ReattachedOpenRoute is null;

    internal SessionOpenTiming? MeasureClientOpen(JsonRpcRequest request, bool v2)
    {
        if (request.Method is not (AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume or GorynychProtocol.MethodRead))
            return null;
        var timing = new SessionOpenTiming(request, v2, options.SessionOpenLogForTests);
        request.ResponseCompleted = timing.Complete;
        return timing;
    }

    // A client reopening a virtual upstream reader asks for a fresh history. This
    // also restarts a stopped cursor after an invalidation, even before idle unload.
    async Task<(JsonRpcConnection Rpc, JsonObject? Opened)> OpenForClientAsync(SessionRecord record, CancellationToken ct,
        SessionOpenTiming timing, List<McpServer>? resumeServers = null)
    {
        var feed = Feed(record.SessionId);
        if (feed.PendingJournalRepair is not null &&
            await RecoverHostJournalAsync(record, feed, resumeServers, timing, ct) is { } recovered)
            return recovered;
        var (rpc, opened) = await EnsureLiveAsync(record, ct, resumeServers: resumeServers, timing: timing);
        timing.ObserveLive(HostOf(record).IsLive(record.SessionId));
        if (opened is not null || !UpstreamReadOnlyOpen(feed) || record.Agent is not ("claude-acp" or "codex-acp"))
            return (rpc, opened);

        using (timing.Measure(OpenPhase.Queue)) await feed.OpenGate.WaitAsync(ct);
        try
        {
            var host = HostOf(record);
            if (UpstreamReadOnlyOpen(feed) && host.RouteOf(record.SessionId)?.Rpc == rpc)
                opened = await OpenAsync(host, rpc, store.Get(record.SessionId) ?? record, ct, resumeServers, timing: timing);
            return (rpc, opened);
        }
        finally { feed.OpenGate.Release(); }
    }

    internal async Task<JsonNode?> LoadAsync(ClientConnection client, LoadSessionRequest request,
        Action<Func<Task>> afterAnswer, CancellationToken ct, SessionOpenTiming timing)
    {
        RefuseSystemPrompt(request.SystemPrompt);
        using var use = await UseClientSessionAsync(client, request.SessionId, request.Meta, ct, timing);
        var record = use.Record;
        var host = HostOf(record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var feed = use.Feed;
        if (await TryProgressiveOpenAsync(client, use, null, null, ct, timing) is { } early)
            return early;
        JsonObject response;
        try
        {
            // Opening it catches the journal up with the agent's own history first (OpenAsync); a
            // session the journal has never seen is imported so.
            var (rpc, opened) = await OpenForClientAsync(record, ct, timing);
            if (host.Name == "codex-acp" && host.IsUpstreamV2(rpc))
                afterAnswer(() => SendAttachedUpstreamStateAsync(host, rpc, client, feed));
            else if (client.TakesSubagents && host.Name is "codex" or "claude")
                afterAnswer(() => RefreshSubagentStatesAsync(host, rpc, client, record.SessionId));
            response = opened ?? feed.State();
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            // A session the journal has never seen has its history only in an agent that loads: as before, the error is the answer.
            if (feed.PendingJournalRepair is not null || store.Get(record.SessionId)?.SwitchedOpenPending == true ||
                (feed.Journal.Count == 0 && host.CanLoad)) throw;
            // The history is still worth showing even if the agent cannot take the session now.
            ServiceLog.Warn($"{host.Name}: cannot reopen {record.SessionId}: {e.Message}");
            timing.JournalFallback = true;
            response = [];
        }
        var position = await feed.ReplayAndAttachAsync(client, codex: host.Name == "codex", ct, timing);
        await NoticeOnOpenAsync(feed, client);
        return WithLinkState(response, feed, position, host.SteersOn(host.RouteOf(record.SessionId)?.Rpc));
    }

    /// <summary>
    /// <c>session/resume</c>. With <c>_meta["gorynych/replayFrom"]</c> (a client on the resumable link
    /// coming back), the client first gets what the journal has after its position, or all of it
    /// from <c>{"type": "start"}</c>; a plain resume replays nothing.
    /// </summary>
    internal async Task<JsonNode?> ResumeAsync(ClientConnection client, ResumeSessionRequest request,
        Action<Func<Task>> afterAnswer, CancellationToken ct, SessionOpenTiming timing,
        NativePeerApprovals.Offer? peer = null)
    {
        RefuseSystemPrompt(request.SystemPrompt);
        var after = ReplayFrom(request.Meta?[GorynychProtocol.MetaReplayFrom]);
        // A resumable link coming back says what its client shows of the session's interactivity.
        if (request.Meta?[GorynychProtocol.MetaInteractivity] is not null) client.Knows(request.SessionId, ReadOnlyOf(request.Meta));
        using var use = await UseClientSessionAsync(client, request.SessionId, request.Meta, ct, timing,
            nativeStart: client.IsV2 && after == 0);
        if (use.Feed.NativeHistoryOnly)
            return await OpenNativeHistoryAsync(client, use, timing, afterAnswer, ct, peer);
        if (peer is not null) throw NativeHistoryUnavailable();
        return await ResumeUnderUseAsync(client, request, use, after, afterAnswer, ct, timing);
    }

    async Task<JsonNode?> ResumeUnderUseAsync(ClientConnection client, ResumeSessionRequest request, SessionUse use, long? after,
        Action<Func<Task>> afterAnswer, CancellationToken ct, SessionOpenTiming timing)
    {
        var host = HostOf(use.Record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var resumeServers = client.IsV2 ? request.McpServers : null;
        use.Feed.CheckJournalPosition(after);
        if (after == 0 && await TryProgressiveOpenAsync(client, use, after, resumeServers, ct, timing) is { } early)
            return early;
        var (rpc, opened) = await OpenForClientAsync(use.Record, ct, timing, resumeServers);
        // On reattach the watcher state and the native open authority are independent.
        // An explicit resume refreshes both before reporting interactivity to this client.
        if (ReferenceEquals(use.Feed.ReattachedOpenRoute, rpc) && use.Feed.TurnGate.Wait(0))
        {
            try
            {
                if (!use.Feed.AgentTurnRunning)
                {
                    using (timing.Measure(OpenPhase.Queue)) await use.Feed.OpenGate.WaitAsync(ct);
                    try
                    {
                        if (ReferenceEquals(use.Feed.ReattachedOpenRoute, rpc) && host.RouteOf(request.SessionId) is { } current && current.Rpc == rpc)
                        {
                            opened = await OpenAsync(host, rpc, store.Get(request.SessionId) ?? use.Record, ct, resumeServers, timing: timing);
                            use.Feed.ClearReattachedOpenRoute(rpc);
                        }
                    }
                    finally { use.Feed.OpenGate.Release(); }
                }
            }
            finally { use.Feed.TurnGate.Release(); }
        }
        var position = await use.Feed.ResumeAndAttachAsync(client, after, rpc, codex: host.Name == "codex", ct, timing);
        if (client.TakesSubagents && host.Name is "codex" or "claude")
            afterAnswer(() => RefreshSubagentStatesAsync(host, rpc, client, request.SessionId));
        await NoticeOnOpenAsync(use.Feed, client);
        // The bridge consumes resume responses when reconnecting its service pipe while
        // keeping Zed's stdio alive. Send a live snapshot even without a transition so
        // the client learns the new conductor epoch and its current state.
        var feed = use.Feed;
        if (host.Name == "codex-acp" && host.IsUpstreamV2(rpc))
            afterAnswer(() => SendAttachedUpstreamStateAsync(host, rpc, client, feed));
        else
            SendAttachedActivity(client, feed);
        // An already open session gets the state the agent last reported, so every client sees its switches.
        var stateResult = WithLinkState(opened ?? use.Feed.State(), use.Feed, position, host.SteersOn(rpc));
        if (client.IsV2)
        {
            foreach (var (key, value) in use.Feed.State()) stateResult.AsObject()[key] = value?.DeepClone();
            if (use.Feed.AvailableCommands() is { } commands) stateResult.AsObject()["availableCommands"] = commands;
        }
        return stateResult;
    }

    static async Task SendAttachedUpstreamStateAsync(AgentHost host, JsonRpcConnection rpc, ClientConnection client, SessionFeed feed)
    {
        if (client.Rpc.IsClosed || host.RouteOf(feed.SessionId)?.Rpc != rpc) return;
        SendAttachedActivity(client, feed);
        await feed.SendCurrentSubagentStatesAsync(client, rpc);
    }

    static void SendAttachedActivity(ClientConnection client, SessionFeed feed)
    {
        if (client.IsV2) return;
        var activity = feed.Activity.Snapshot();
        activity["sessionId"] = feed.SessionId;
        client.Notify(GorynychProtocol.MethodSessionState, activity);
    }

    // ACP v1 treats state sent before the load/resume answer as historical. Ask the
    // same runtime for its observations after that boundary, without replaying history.
    async Task RefreshSubagentStatesAsync(AgentHost host, JsonRpcConnection rpc, ClientConnection client, string sessionId)
    {
        if (client.Rpc.IsClosed) return;
        await RefreshSubagentStatesAsync(host, rpc, sessionId);
    }

    async Task RefreshSubagentStatesAsync(AgentHost host, JsonRpcConnection rpc, string sessionId)
    {
        if (host.RouteOf(sessionId)?.Rpc != rpc) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cleanupStop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await rpc.SendRequestAsync(GorynychProtocol.MethodRefreshSubagentStates,
                new JsonObject { ["sessionId"] = sessionId }, timeout.Token);
        }
        catch (JsonRpcException e) when (e.Code == JsonRpcException.MethodNotFound) { } // Host from an older build.
        catch (Exception e) when (e is JsonRpcException or IOException or OperationCanceledException)
        { ServiceLog.Warn($"codex {sessionId}: current subagent state unavailable: {e.Message}"); }
    }

    /// <summary>The position a client's <c>replayFrom</c> asks to resume after; null without one.</summary>
    static long? ReplayFrom(JsonNode? from)
    {
        if (from is null) return null;
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return Text(from["type"]) switch
        {
            GorynychProtocol.ReplayFromStart => 0,
            GorynychProtocol.ReplayAfterMark when SessionJournal.TryParsePosition(Text(from["mark"]), out var position) => position,
            GorynychProtocol.ReplayAfterMark => throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"replayFrom: '{Text(from["mark"])}' is not a position this service gave"),
            var type => throw new JsonRpcException(JsonRpcException.InvalidParams, $"replayFrom: unknown type '{type}'"),
        };
    }

    /// <summary>
    /// A load's or resume's answer with what a client on the resumable link needs: the position it
    /// is at, whether a turn runs, and which of its prompts are still in progress.
    /// </summary>
    static JsonNode WithLinkState(JsonNode? response, SessionFeed feed, long position, bool steers)
    {
        var result = response as JsonObject ?? [];
        var meta = result["_meta"] as JsonObject ?? [];
        meta[GorynychProtocol.MetaPosition] = SessionJournal.FormatPosition(position);
        meta[GorynychProtocol.MetaTurn] = feed.TurnRunning ? "running" : "idle";
        meta[GorynychProtocol.MetaSessionState] = feed.Activity.Snapshot();
        meta[GorynychProtocol.MetaSessionSteering] = steers;
        meta[GorynychProtocol.MetaPrompts] = new JsonArray(feed.PromptsInProgress().Select(p => (JsonNode)p).ToArray());
        // Whether the client may prompt it, said in full: a client that showed it read-only before learns it is not.
        PutInteractivity(meta, feed.ReadOnly);
        result["_meta"] = meta;
        return result;
    }

    /// <summary>
    /// <c>session/prompt</c>. A prompt leaves a mark of its turn's end in the journal, with its
    /// <c>_meta["gorynych/promptId"]</c> (a client on the resumable link gives one; the service gives
    /// the others one of its own), so its client finds out how it ended should its answer be lost
    /// (<see cref="MarkPromptEndAsync"/>), and every client that shows turns sees it end.
    /// </summary>
    internal async Task<JsonNode?> PromptV2Async(ClientConnection client, JsonRpcRequest request, string sessionId,
        string? idempotencyKey, CancellationToken ct)
    {
        // A native subscription grants no authority to allocate, refresh
        // or acknowledge a key through the compatibility journal.
        if (feeds.TryGetValue(sessionId, out var selected) && selected.NativeHistoryOnly)
        {
            if (!client.IsV2Bridge && idempotencyKey is not null && options.NativePromptKeysForTests)
                return await SendNativeKeyAsync(selected, client, request, idempotencyKey, ct);
            if (idempotencyKey is not null || client.IsV2Bridge && !NativeRuntime)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Native input requires an unkeyed prompt on an allowed connection.");
            var insertion = new SessionFeed.V2Insertion();
            var accepted = selected.TrackUnpublishedInput(client);
            var turn = SendNativePromptAsync(selected, client, request, insertion, ct);
            await AwaitV2InsertionAsync(client, turn, insertion);
            accepted?.Invoke();
            await RestoreNativeAfterInputAsync(sessionId);
            return new JsonObject { ["messageId"] = insertion.MessageId };
        }

        if (NativeRuntime) throw NativeHistoryUnavailable();
        if (idempotencyKey is null)
        {
            var insertion = new SessionFeed.V2Insertion();
            await InsertV2PromptAsync(client, request, null, insertion, ct);
            return new JsonObject { ["messageId"] = insertion.MessageId };
        }

        // A restart can leave the old catalog row without a selected native
        // feed. This isolated profile cannot claim an unknown key locally.
        if (options.NativePromptKeysForTests)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "No adapter-owned keys on this opening.");

        var key = PromptKeyDigest(idempotencyKey);
        var feed = Feed(sessionId);
        var messageId = await feed.InsertKeyedPromptAsync(key, async token =>
        {
            var receipt = feed.Journal.ReservePromptReceipt(key, options.Time.GetUtcNow());
            if (receipt.Existing)
            {
                if (!receipt.Accepted) throw SessionFeed.UncertainKeyedPrompt();
                return receipt.MessageId;
            }

            var id = receipt.MessageId;
            var insertion = new SessionFeed.V2Insertion(
                () => feed.Journal.UpdatePromptReceipt(key, id, options.Time.GetUtcNow(), SessionJournal.PromptReceiptState.Pending),
                state => feed.Journal.UpdatePromptReceipt(key, id, options.Time.GetUtcNow(), state));
            try { await InsertV2PromptAsync(client, request, id, insertion, token); }
            catch
            {
                if (!insertion.JournalAttempted) feed.Journal.AbandonPromptReceipt(key, id);
                throw;
            }
            return id;
        }, ct);
        return new JsonObject { ["messageId"] = messageId };
    }

    async Task InsertV2PromptAsync(ClientConnection client, JsonRpcRequest request, string? messageId, SessionFeed.V2Insertion insertion,
        CancellationToken ct)
    {
        var turn = PromptAsync(client, request, ct, messageId, insertion: insertion);
        await AwaitV2InsertionAsync(client, turn, insertion);
    }

    async Task AwaitV2InsertionAsync(ClientConnection client, Task turn, SessionFeed.V2Insertion insertion)
    {
        await Task.WhenAny(turn, insertion.Acknowledged.Task);
        if (!insertion.Acknowledged.Task.IsCompleted)
        {
            await turn;
            if (insertion.ForwardedForAcceptance)
                throw new JsonRpcException(JsonRpcException.InternalError,
                    "The adapter's insertion response was lost. The prompt may have been inserted.");
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "The prompt was cancelled before insertion.");
        }
        Track(ObserveTurnAsync());
        await insertion.Acknowledged.Task;

        async Task ObserveTurnAsync()
        {
            try { await turn; }
            catch (Exception e) { ServiceLog.Warn($"{client.Rpc.Name}: the inserted prompt ended: {e.Message}"); }
        }
    }

    internal async Task<JsonNode?> PromptAsync(ClientConnection client, JsonRpcRequest request, CancellationToken ct,
        string? messageId = null, TaskCompletionSource? handedSignal = null, SessionFeed.V2Insertion? insertion = null)
    {
        if (Draining) throw Restarting();
        var prompt = request.ParamsAs<PromptRequest>();
        ValidatePromptMediaSize(prompt.Prompt);
        // Client metadata cannot claim service provenance, report identity or assignment ownership.
        if (request.Params is JsonObject raw && raw["_meta"] is JsonObject untrusted)
        {
            foreach (var name in new[] { GorynychProtocol.MetaReportId, GorynychProtocol.MetaReportCapture, GorynychProtocol.MetaReportDelivery, GorynychProtocol.MetaPeerTerminal,
                GorynychProtocol.MetaAssignmentId, GorynychProtocol.MetaOrigin, GorynychProtocol.MetaMailboxMessage, GorynychProtocol.MetaHostBackgroundEvidence, GorynychProtocol.MetaBackgroundCompleteStream,
                GorynychProtocol.MetaSender, GorynychProtocol.MetaParentSessionId, GorynychProtocol.MetaFromSessionId,
                GorynychProtocol.MetaCodexLoadedIdle, UpstreamV2Connection.PromptAcceptance }) untrusted.Remove(name);
            prompt.Meta = untrusted.DeepClone().AsObject();
        }
        var promptId = PromptIdOf(prompt);
        if (promptId is null)
        {
            // A client not on the link gives its prompt no ID: it gets one of the service's own, on its
            // user message, its prompt to the agent and its end's mark, so that every turn's end is
            // marked and a client that shows turns (the AHP face) sees each one end.
            promptId = "prompt-" + SessionFeed.NewMessageId();
            prompt.Meta ??= [];
            prompt.Meta[GorynychProtocol.MetaPromptId] = promptId;
            if (request.Params is JsonObject forwarded) forwarded["_meta"] = prompt.Meta.DeepClone();
        }
        using var use = await UseClientSessionAsync(client, prompt.SessionId, prompt.Meta, ct);
        if (IsStopping(HostOf(use.Record).Name)) throw Unavailable(HostOf(use.Record).Name);
        var liftedHold = false;
        var key = use.Feed.BeginPrompt(promptId);
        void PromptHanded()
        {
            use.Feed.ForwardedClientTurn = key;
            use.Feed.Handed(key);
            var previousHold = store.Get(prompt.SessionId)?.Hold;
            if (previousHold is null && store.Get(prompt.SessionId)?.PendingStopLine is null) return;
            try
            {
                lock (holdAdmissionGate) store.Update(prompt.SessionId, use.Record.Agent, r =>
                {
                    if (r.Hold is not null)
                    { r.Hold = null; liftedHold = true; }
                    r.PendingStopLine = null;
                }, durable: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { ServiceLog.Warn($"{prompt.SessionId}: lifted hold could not be saved: {e.Message}"); }
            if (liftedHold)
            {
                QueueHoldNotices(prompt.SessionId);
                _ = Task.Run(() =>
                {
                    try { if (previousHold is not null) ForgetSettledHoldNoticeLedger(prompt.SessionId, previousHold); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    { ServiceLog.Warn($"hold notice ledger cleanup for {prompt.SessionId}: {e.Message}"); }
                });
                if (heldTurnWaiters.TryRemove(prompt.SessionId, out var waiter)) waiter.TrySetResult();
                QueueMailboxSteer(prompt.SessionId, mailbox.LastSequence, promptId, key);
            }
        }
        var cancelled = client.PromptCancellation(prompt.SessionId, request.Sequence);
        // A restart that began while this prompt found its session saw nothing in progress: refused
        // all the same, so it goes to the next service rather than die with this one.
        Interlocked.MemoryBarrier();
        if (Draining)
        {
            use.Feed.EndPrompt(key);
            throw Restarting();
        }
        JsonNode? result = null;
        Exception? failure = null;
        var livesOn = false;
        var contentRefused = false;
        try
        {
            return result = await PromptInProgressAsync(client, request, prompt, use, key, PromptHanded, cancelled,
                () => contentRefused = true, ct, messageId, handedSignal, insertion);
        }
        catch (IOException e) when (LivesOnInHost(e))
        {
            // This service exits for a restart and leaves the hosts running.
            if (!use.Feed.WasHanded(key))
            {
                if (insertion?.ForwardedForAcceptance == true)
                {
                    // The host can have read a complete frame before this pipe
                    // reported its write failure. Never authorize a bridge retry.
                    livesOn = true;
                    throw new JsonRpcException(JsonRpcException.InternalError,
                        "The host write failed during restart. The prompt may have been inserted.");
                }
                failure = Restarting(); // it never reached the agent: it goes whole to the next service
                throw failure;
            }
            // The turn goes on in its host. Its client gets no answer from here: it takes this
            // service's exit for a lost connection, and the next service has the turn and marks its end.
            livesOn = true;
            failure = e;
            await Task.Delay(Timeout.Infinite, ct); // until the client's connection goes with this service
            throw;
        }
        catch (IOException e) when (options.Hosts is not null)
        {
            // Its host went with the turn (it crashed, or was killed): the turn ended cancelled, as its mark says.
            ServiceLog.Warn($"{use.Feed.SessionId}: the host went in the middle of the turn: {e.Message}");
            return result = Cancelled();
        }
        catch (Exception e)
        {
            failure = e;
            if (e is ReportPersistenceException persistence) await ReportPersistenceNoticeAsync(use.Feed, persistence);
            throw;
        }
        finally
        {
            // The mark first: a client resuming meanwhile finds the prompt in progress or its end in the
            // journal. Marked whether or not its client still seems there: a connection may be gone
            // before the service notices, and then the answer is lost. A prompt a restart refused
            // ended nowhere: it goes again, as it is. A turn that goes on in a host this service leaves
            // running for a restart is not over: the next service marks its end when the host reports
            // it. One its host reported the end of is marked already (OnTurnEndedAsync), and is marked no more.
            // A steer accepted just before the native turn ended is journaled before its end marker.
            if (!IsRestartingRefusal(failure) && !livesOn)
                await use.Feed.WaitForSteeringAsync();
            if (!contentRefused && !IsRestartingRefusal(failure) && !livesOn && failure is not ReportPersistenceException &&
                (insertion is null || insertion.Journaled || insertion.ForwardedForAcceptance && insertion.Acknowledged.Task.IsCompletedSuccessfully))
                await MarkPromptEndAsync(use.Feed, promptId, result, failure);
            use.Feed.EndPrompt(key);
            if (liftedHold) { QueueMailbox(prompt.SessionId); QueueReportDeliveries(prompt.SessionId); QueueRecoveredHeldSpawn(prompt.SessionId); }
            // A fallback steering call waits only for the handoff; if the turn never got that far, it
            // learns why here rather than waiting for a turn that did not start.
            if (handedSignal is { Task.IsCompleted: false })
                handedSignal.TrySetException(failure ?? new JsonRpcException(JsonRpcException.InternalError,
                    "The turn did not start, so the message was not delivered."));
        }
    }

    internal abstract record InsertOrigin;
    internal sealed record ClientInsertOrigin(ClientConnection Client, long Sequence) : InsertOrigin;
    internal sealed record MailboxInsertOrigin(string MessageReference) : InsertOrigin;
    internal sealed record ReportInsertOrigin : InsertOrigin;
    internal enum InsertIdleBehavior { PromptRequired, StartTurn }
    internal enum InsertOutcome { Injected, StartedNewTurn, PromptRequired, Refused, Uncertain, RouteChanged }
    internal sealed record InsertRequest(string SessionId, List<ContentBlock> Blocks, string MessageId,
        InsertOrigin Origin, InsertIdleBehavior IdleBehavior, string? PromptId = null,
        string? IdempotencyKey = null, ClientConnection? Except = null, JsonObject? Meta = null,
        JsonObject? ForwardedParams = null, Action<SessionFeed.SteeredTurn?, string>? OnJournaled = null, long? RequiredTurnKey = null, string? RequiredTurnId = null);
    internal sealed record InsertResult(InsertOutcome Outcome, string MessageId, string? JournalPosition = null,
        string? PromptId = null, string? Reason = null, JsonRpcException? Error = null, SessionFeed.SteeredTurn? Turn = null);

    const string SteerMailboxMeta = "gorynych/steerMailboxMeta";

    internal async Task<JsonNode?> SteeringAsync(ClientConnection client, JsonRpcRequest request, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        var steering = AcpSteering.Parse(request.Params, image: true, audio: true, embeddedContext: true);
        var result = await InsertMessageAsync(new InsertRequest(steering.SessionId, steering.Prompt,
            SessionFeed.NewMessageId(), new ClientInsertOrigin(client, request.Sequence),
            steering.PromptRequired ? InsertIdleBehavior.PromptRequired : InsertIdleBehavior.StartTurn,
            steering.PromptId, Except: client, Meta: steering.Meta, ForwardedParams: request.Params as JsonObject), ct);
        return result.Outcome switch
        {
            InsertOutcome.Injected => AcpSteering.Result(AcpSteering.Injected),
            InsertOutcome.StartedNewTurn => AcpSteering.Result(AcpSteering.StartedNewTurn),
            InsertOutcome.PromptRequired => AcpSteering.PromptRequiredResult(),
            _ => throw result.Error!,
        };
    }

    /// <summary>
    /// Forwards without waiting for the turn gate and journals acceptance before the turn end.
    /// The adapter decides whether a turn runs. A lost answer is uncertain and is never retried.
    /// </summary>
    internal async Task<InsertResult> InsertMessageAsync(InsertRequest request, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        ValidatePromptMediaSize(request.Blocks);
        using var use = await UseAsync(request.SessionId, ct);
        return await InsertMessageCoreAsync(request, use, null, ct);
    }

    // The mailbox already owns this session use and its mode gate. Never open or retake a
    // session here: OpenAsync needs that same gate. A changed route is a definite non-handoff.
    async Task<InsertResult> InsertMessageOnRouteAsync(InsertRequest request, SessionUse use, JsonRpcConnection rpc,
        Func<bool> canForward, CancellationToken ct)
    {
        if (request.IdleBehavior != InsertIdleBehavior.PromptRequired)
            throw new InvalidOperationException("A pinned insertion cannot start a fallback turn.");
        ValidatePromptMediaSize(request.Blocks);
        return await InsertMessageCoreAsync(request, use, rpc, ct, canForward);
    }

    async Task<InsertResult> InsertMessageCoreAsync(InsertRequest request, SessionUse use, JsonRpcConnection? pinnedRpc,
        CancellationToken ct, Func<bool>? canForward = null)
    {
        if (Draining) throw Restarting();
        var host = HostOf(use.Record);
        var feed = use.Feed;
        InsertResult Unsupported() => new(InsertOutcome.Refused, request.MessageId, Reason: "notSupported",
            Error: AcpSteering.Refused("notSupported", "This session's agent does not support steering."));
        if (!host.PrefersUpstreamV2 && !host.SteersOn(pinnedRpc ?? host.RouteOf(request.SessionId)?.Rpc))
            return Unsupported();
        if (feed.OpenedReadOnly)
            return new(InsertOutcome.Refused, request.MessageId, Reason: "turnNotSteerable", Error: AcpSteering.Refused("turnNotSteerable", "This session is open read-only here, so it cannot take a steer."));
        var rpc = pinnedRpc ?? (await EnsureLiveAsync(use.Record, ct)).Rpc;
        if (pinnedRpc is not null && host.RouteOf(request.SessionId)?.Rpc != pinnedRpc)
            return new(InsertOutcome.RouteChanged, request.MessageId);
        if (UpstreamAirTasks.Supports(host.Name) && !host.SteersOn(rpc)) return Unsupported();
        var capabilities = host.PromptCapabilitiesFor(rpc);
        var forwarded = request.ForwardedParams?.DeepClone().AsObject() ?? new JsonObject
        {
            ["sessionId"] = request.SessionId,
            ["prompt"] = new JsonArray(request.Blocks.Select(b => AcpJson.ToNode<ContentBlock>(b)).ToArray()),
        };
        var meta = forwarded["_meta"] as JsonObject ?? request.Meta?.DeepClone().AsObject() ?? [];
        // Only conductor-created mailbox and report insertions may supply journal provenance.
        meta.Remove(SteerMailboxMeta);
        if (request.Origin is (MailboxInsertOrigin or ReportInsertOrigin) && request.Meta is { } mailboxMeta)
        {
            var provenance = new JsonObject();
            foreach (var name in new[] { GorynychProtocol.MetaMailboxMessage, GorynychProtocol.MetaOrigin,
                GorynychProtocol.MetaSender, GorynychProtocol.MetaFromSessionId, GorynychProtocol.MetaReportDelivery })
                if (mailboxMeta[name] is { } value) provenance[name] = value.DeepClone();
            meta[SteerMailboxMeta] = provenance;
        }
        if (request.PromptId is not null) meta[GorynychProtocol.MetaPromptId] = request.PromptId;
        forwarded["_meta"] = meta;
        var steering = AcpSteering.Parse(forwarded, image: capabilities?.Image == true,
            audio: capabilities?.Audio == true, embeddedContext: capabilities?.EmbeddedContext == true);
        if (Draining) throw Restarting();
        var messageId = request.MessageId;
        var origin = Guid.NewGuid().ToString("N");
        if (request.Except is not null) steerOrigins[origin] = request.Except;
        var journalCallback = new SteerJournalCallback(request.OnJournaled, rpc, request.IdempotencyKey);
        steerCallbacks[origin] = journalCallback;
        // Also expire origins on refusals, transport failures and cancellation.
        ForgetSteerOriginSoon(origin);
        meta[GorynychProtocol.MetaMessageId] = messageId;
        meta[GorynychProtocol.MetaSteerOrigin] = origin;
        // The conductor always opts in: no adapter may start a turn this service does not know about.
        meta[GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = AcpSteering.PromptRequiredIdle };
        forwarded["_meta"] = meta;
        using var steeringCall = feed.BeginSteering();
        Task<JsonNode?> response;
        await feed.ForwardGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var target = store.Get(request.SessionId);
            if (target is { PendingSpawn: true }) throw PendingSpawnError(request.SessionId);
            if (request.Origin is MailboxInsertOrigin or RuntimeInsertOrigin && target?.Hold is not null)
                return new(InsertOutcome.Refused, messageId, Reason: "turnNotSteerable");
            if (request.RequiredTurnKey is { } required && (feed.ForwardedClientTurn != required && feed.ForwardedMailboxTurn != required ||
                request.RequiredTurnId is { } requiredId && feed.HasEndMark(requiredId)))
                return new(InsertOutcome.Refused, messageId, Reason: "turnNotSteerable");
            if (pinnedRpc is not null && host.RouteOf(request.SessionId)?.Rpc != pinnedRpc)
                return new(InsertOutcome.RouteChanged, messageId);
            // A definite refusal releases the steer claim so the queue can re-evaluate consent.
            if (canForward?.Invoke() == false)
                return new(InsertOutcome.Refused, messageId);
            response = await rpc.StartRequestAsync(GorynychProtocol.MethodSteering, forwarded, CancellationToken.None);
            if (request.Origin is MailboxInsertOrigin originMail) mailbox.MarkSteerHandoff(request.SessionId, originMail.MessageReference);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // It may have been written before the link failed: neither delivered nor not.
            return new(InsertOutcome.Uncertain, messageId, Error: UncertainSteering(e));
        }
        finally
        {
            feed.ForwardGate.Release();
        }
        JsonNode? result;
        try
        {
            result = await response;
        }
        catch (JsonRpcException e) when (UpstreamWriterRefusal.Holder(host.Name, e) is { } holder)
        {
            throw WriterRefusedTurn(host, request.SessionId, rpc, e, holder);
        }
        catch (JsonRpcException e) when (e.Code is JsonRpcException.InvalidRequest or JsonRpcException.InvalidParams or JsonRpcException.MethodNotFound)
        {
            if (e.ErrorData is JsonObject data &&
                data[GorynychProtocol.MetaSteerRefused] is JsonValue value &&
                value.TryGetValue<string>(out var reason) && reason is "notSupported" or "turnNotSteerable")
                return new(InsertOutcome.Refused, messageId, Reason: reason, Error: e);
            throw; // other definite adapter errors retain their original wire form
        }
        catch (Exception e)
        {
            return new(InsertOutcome.Uncertain, messageId, Error: UncertainSteering(e));
        }
        var outcome = (string?)result?["outcome"];
        switch (outcome)
        {
            case AcpSteering.Injected:
            case AcpSteering.StartedNewTurn:
                if (outcome == AcpSteering.StartedNewTurn)
                    ServiceLog.Warn($"{host.Name} {steering.SessionId}: the adapter started a turn despite idleBehavior promptRequired; its message is kept as accepted, and is not sent again");
                var journaled = await PublishSteeredAsync(feed, steering, messageId, hostSeq: null, except: request.Except,
                    new(JournalUpdateFormat.InsertionEvidence.Response, request.IdempotencyKey), journalCallback);
                if (request.Origin is ClientInsertOrigin) await RestoreForInputAsync(feed, CancellationToken.None);
                if (journalCallback.Failure is { } journalFailure)
                    throw new IOException("Steered message was journaled but its delivery metadata could not be saved.", journalFailure);
                return new(outcome == AcpSteering.Injected ? InsertOutcome.Injected : InsertOutcome.StartedNewTurn,
                    messageId, journaled.Position, outcome == AcpSteering.StartedNewTurn ? request.PromptId : null, Turn: journalCallback.Turn ?? journaled.Turn);
            case AcpSteering.PromptRequired:
                if (request.IdleBehavior == InsertIdleBehavior.PromptRequired) return new(InsertOutcome.PromptRequired, messageId);
                // The client did not opt in: the shared extension's legacy idle fallback owns the turn.
                steeringCall.Dispose(); // the fallback prompt must not wait for its own steer at completion
                if (request.Origin is not ClientInsertOrigin clientOrigin)
                    throw new InvalidOperationException("Starting a legacy idle turn requires a client origin.");
                await StartIdleTurnAsync(clientOrigin.Client, steering, messageId, clientOrigin.Sequence, ct);
                var promptPosition = feed.Journal.InputPosition(feed.SessionId, messageId, steered: false);
                return new(InsertOutcome.StartedNewTurn, messageId, promptPosition,
                    PromptId: request.PromptId ?? ServicePromptId(messageId));
            default:
                return new(InsertOutcome.Uncertain, messageId, Error: UncertainSteering(new JsonRpcException(JsonRpcException.InternalError,
                    $"The adapter answered steering with an unknown outcome '{outcome ?? "(none)"}'.")));
        }
    }

    static JsonRpcException UncertainSteering(Exception e) => new(JsonRpcException.InternalError,
        $"The steering result is unknown: the message may or may not have joined the turn, so it is not sent again. {e.Message}");

    void ForgetSteerOriginSoon(string origin) => _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(
        finished => { steerOrigins.TryRemove(origin, out _); steerCallbacks.TryRemove(origin, out _); }, TaskScheduler.Default);

    /// <summary>
    /// The shared extension's legacy idle start, used only for a client that did not send
    /// <c>idleBehavior: "promptRequired"</c>. The message becomes the next turn's prompt, with its
    /// client prompt ID when it gave one (else <c>service-&lt;messageId&gt;</c>), and the request
    /// answers <c>startedNewTurn</c> once that prompt is handed to the agent.
    /// </summary>
    async Task<JsonNode> StartIdleTurnAsync(ClientConnection client, AcpSteering.Request steering, string messageId, long requestSequence, CancellationToken ct)
    {
        var promptId = steering.PromptId ?? ServicePromptId(messageId);
        var meta = new JsonObject
        {
            [GorynychProtocol.MetaPromptId] = promptId,
            [GorynychProtocol.MetaMessageId] = messageId,
        };
        var prompt = new PromptRequest { SessionId = steering.SessionId, Prompt = steering.Prompt, Meta = meta };
        var request = new JsonRpcRequest(JsonValue.Create(0)!, AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(prompt)) { Sequence = requestSequence };
        var handed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = PromptAsync(client, request, ct, messageId, handed);
        _ = running.ContinueWith(t =>
        {
            if (t.IsFaulted) handed.TrySetException(t.Exception!.GetBaseException());
        }, TaskScheduler.Default);
        try
        {
            await handed.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "The steering request was cancelled before its fallback turn started.");
        }
        return AcpSteering.Result(AcpSteering.StartedNewTurn);
    }

    /// <summary>Journals one accepted steer with its blocks as one ACP user message.</summary>
    async Task<SessionFeed.JournaledSteer> PublishSteeredAsync(SessionFeed feed, AcpSteering.Request steering, string messageId,
        string? hostSeq, ClientConnection? except, JournalUpdateFormat.InsertionDetails insertion, SteerJournalCallback? callback)
    {
        // Both the numbered host event and the response-only path carry trusted
        // conductor provenance. Commit acceptance before any transcript side effect.
        if (steering.Meta?[SteerMailboxMeta] is JsonObject provenance &&
            provenance[GorynychProtocol.MetaReportDelivery] is JsonObject delivery &&
            TextOf(provenance[GorynychProtocol.MetaOrigin]) == "report" &&
            TextOf(delivery["reportId"]) is { } reportId && messageId == "report-" + reportId &&
            TextOf(delivery["attemptId"]) is { } attempt)
            RecordReportSteerAcceptance(reportId, steering.SessionId, attempt, hostSeq);

        var blocks = new List<JsonObject>(steering.Prompt.Count);
        foreach (var block in steering.Prompt)
        {
            var meta = steering.Meta?[SteerMailboxMeta]?.DeepClone() as JsonObject ?? new JsonObject();
            if (steering.PromptId is not null) meta[GorynychProtocol.MetaPromptId] = steering.PromptId;
            blocks.Add(AcpJson.ToNode<SessionUpdate>(new SessionUpdateUserMessageChunk
            {
                Content = block, MessageId = messageId, Meta = meta.Count > 0 ? meta : null,
            })!.AsObject());
        }
        return await feed.PublishSteeredAsync(blocks, messageId, hostSeq, except, () => store.Touch(steering.SessionId),
            insertion, callback is null ? null : callback.Journaled);
    }

    /// <summary>
    /// A host reported an accepted steer from its numbered recovery buffer: journal it exactly once,
    /// before the end of the turn it joined, with the sender's connection excluded when it still
    /// belongs to this conductor. A record replayed after a restart is not a new message.
    /// </summary>
    async Task OnSteerAcceptedAsync(JsonObject record, JsonRpcConnection? source, string? sourceHostId)
    {
        if ((string?)record["sessionId"] is not { } sessionId || removed.ContainsKey(sessionId)) return;
        if ((string?)record["messageId"] is not { Length: > 0 } messageId) return;
        var session = store.Get(sessionId);
        if (session is null || !agents.TryGetValue(session.Agent, out var host)) return;
        var prompt = record["prompt"] as JsonArray;
        if (prompt is null || prompt.Count == 0) return;
        AcpSteering.Request steering;
        try
        {
            var meta = new JsonObject();
            if (record["mailboxMeta"] is JsonObject mailboxMeta) meta[SteerMailboxMeta] = mailboxMeta.DeepClone();
            if (record["promptId"] is JsonValue promptId && promptId.TryGetValue<string>(out var clientPromptId) && clientPromptId.Length > 0)
                meta[GorynychProtocol.MetaPromptId] = clientPromptId;
            if (record["origin"] is JsonValue originValue && originValue.TryGetValue<string>(out var token) && token.Length > 0)
                meta[GorynychProtocol.MetaSteerOrigin] = token;
            steering = AcpSteering.Parse(new JsonObject
            {
                ["sessionId"] = sessionId, ["prompt"] = prompt.DeepClone(),
                ["_meta"] = meta,
            }, image: true, audio: true, embeddedContext: true);
        }
        catch (JsonRpcException e)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: a host's steering acceptance could not be read: {e.Message}");
            return;
        }
        var hostSeq = (string?)record["_meta"]?[GorynychProtocol.MetaHostSeq];
        if (sourceHostId is not null && record["mailboxMeta"]?[GorynychProtocol.MetaReportDelivery] is not null &&
            (!SessionJournal.TryParseHostSeq(hostSeq, out var producer, out _) || producer != sourceHostId)) return;
        var origin = (string?)record["origin"];
        var except = origin is not null && steerOrigins.TryGetValue(origin, out var sender) ? sender : null;
        var callback = origin is not null && steerCallbacks.TryGetValue(origin, out var registered) ? registered : null;
        var feed = Feed(sessionId);
        if (hostSeq is not null && !feed.TakeFromHost(hostSeq)) return;
        // The host sends this event live before forwarding the RPC response. The same
        // event on a reattached link has no response from that original request here.
        var evidence = callback is not null && ReferenceEquals(callback.Source, source)
            ? JournalUpdateFormat.InsertionEvidence.Response : JournalUpdateFormat.InsertionEvidence.Recovered;
        // The mailbox uses its message ID as the insertion key. That provenance survives
        // in the host buffer even when the in-flight request did not survive a restart.
        var key = callback is not null ? callback.IdempotencyKey
            : TextOf((record["mailboxMeta"] as JsonObject)?[GorynychProtocol.MetaMailboxMessage]);
        await PublishSteeredAsync(feed, steering, messageId, hostSeq, except, new(evidence, key), callback);
        if (record["mailboxMeta"]?[GorynychProtocol.MetaReportDelivery]?["reportId"] is JsonValue report &&
            report.TryGetValue<string>(out var reportId) && messageId == "report-" + reportId)
            QueueReportDelivery(reportId);
    }

    /// <summary>
    /// A turn whose prompt reached the agent goes on in its host when this service exits for a
    /// restart and leaves the hosts running: the prompt's call fails here with the connection, and
    /// the next service marks the turn's end when the host reports it. No end is marked for it here,
    /// or the host's report of its real end would come second and be dropped as marked already.
    /// </summary>
    bool LivesOnInHost(Exception? failure) => failure is IOException && options.Hosts is not null && !StopHostsOnExit;

    static bool IsRestartingRefusal(Exception? failure) =>
        failure is JsonRpcException j && j.ErrorData?[GorynychProtocol.MetaRestarting] is JsonValue v && v.TryGetValue<bool>(out var restarting) && restarting;

    static string? PromptIdOf(PromptRequest prompt) =>
        prompt.Meta?[GorynychProtocol.MetaPromptId] is JsonValue v && v.TryGetValue<string>(out var id) && id.Length > 0 ? id : null;

    /// <summary>
    /// Journals and sends the end of a prompt's turn: a <c>session_info_update</c>
    /// with <c>gorynych/agentTurn: "ended"</c>, the prompt's ID, and its stop reason or error. Never fails.
    /// A prompt whose end is marked already is marked no more: its answer after its host's report, or
    /// a report after a service ended it for a host it took for gone.
    /// </summary>
    /// <param name="hostSeq">The host's report it comes from, journaled with it so that it is marked once.</param>
    /// <param name="deferredEnd">Allows this turn to advance after a successful settlement pass, before client output.</param>
    internal async Task<bool> MarkPromptEndAsync(SessionFeed feed, string promptId, JsonNode? result, Exception? failure,
        string? hostSeq = null, TaskCompletionSource? deferredEnd = null)
    {
        if (promptId.Length == 0) return false;
        await feed.EndMarkGate.WaitAsync();
        try
        {
        if (!feed.ClaimEndMark(promptId))
        {
            ServiceLog.Info($"{feed.SessionId}: the end of prompt {promptId} is marked already");
            TrySettleSteeredReadChecks(feed, promptId);
            return false;
        }
        var meta = new JsonObject { [GorynychProtocol.MetaAgentTurn] = "ended", [GorynychProtocol.MetaPromptId] = promptId };
        if (hostSeq is not null) meta[GorynychProtocol.MetaHostSeq] = hostSeq;
        if (failure is null)
            meta[GorynychProtocol.MetaStopReason] = result?["stopReason"] is JsonValue r && r.TryGetValue<string>(out var reason) ? reason : "end_turn";
        // Its client went while the session was being opened, so it never ran; or the agent went
        // under it (the service stops, the agent crashed): the turn was cut off, not refused.
        else if (failure is OperationCanceledException or IOException)
            meta[GorynychProtocol.MetaStopReason] = "cancelled";
        else
            meta[GorynychProtocol.MetaError] = new JsonObject
            {
                ["code"] = failure is JsonRpcException j ? j.Code : JsonRpcException.InternalError,
                ["message"] = failure.Message,
            };
        try
        {
            // Settle against the committed terminal while the feed still serializes
            // history replacement, before a slow or disconnected observer can intervene.
            await feed.PublishAsync(AcpJson.ToNode<SessionUpdate>(new SessionInfoUpdate { Meta = meta })!.AsObject(),
                except: null, () => TrySettleSteeredReadChecks(feed, promptId, deferredEnd));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            feed.ReleaseEndMark(promptId);
            ServiceLog.Warn($"{feed.SessionId}: the end of prompt {promptId} could not be journaled: {e.Message}");
            return false;
        }
        return true;
        }
        finally { feed.EndMarkGate.Release(); }
    }

    /// <summary>
    /// The prompt ID of a turn the service starts itself (a mailbox message, a report, a spawned
    /// session's first prompt), so that its end is marked as a client's prompt's is: its user message
    /// and its <c>session/prompt</c> carry it, and <see cref="MarkPromptEndAsync"/> marks the end with it.
    /// A client that shows turns (the AHP face) so has an end for every turn it saw begin.
    /// </summary>
    static string ServicePromptId(string messageId) => "service-" + messageId;

    // Limits each inline image or audio block before it can enter the journal. Validation
    // uses the base64 text directly and does not allocate the decoded payload.
    internal const int MaxPromptMediaBytes = 20 * 1024 * 1024;
    static readonly HashSet<string> PromptImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/png", "image/jpeg", "image/gif", "image/webp" };

    static void ValidatePromptMediaSize(IEnumerable<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ImageContent imageBlock && !PromptImageMimeTypes.Contains(imageBlock.MimeType ?? ""))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Image mimeType must be image/png, image/jpeg, image/gif or image/webp.");
            var (kind, data) = block switch
            {
                ImageContent image => ("image", image.Data),
                AudioContent audio => ("audio", audio.Data),
                _ => (null, null),
            };
            if (kind is null) continue;
            if (!System.Buffers.Text.Base64.IsValid(data.AsSpan(), out var bytes))
                throw new JsonRpcException(JsonRpcException.InvalidParams, $"The {kind} data must be base64.");
            if (bytes > MaxPromptMediaBytes)
                throw new JsonRpcException(JsonRpcException.InvalidParams, $"The {kind} data exceeds the 20 MiB per-block limit.");
        }
    }

    static bool IsLocalCommand(AgentHost host, PromptRequest prompt) =>
        prompt.Prompt is [TextContent { Text: var text }] && host.LocalCommands.Contains(text.Trim());

    async Task<JsonNode?> PromptInProgressAsync(ClientConnection client, JsonRpcRequest request, PromptRequest prompt, SessionUse use, long turnKey, Action handed, Func<bool> cancelled,
        Action contentRefused, CancellationToken ct, string? messageId = null, TaskCompletionSource? handedSignal = null,
        SessionFeed.V2Insertion? insertion = null)
    {
        var localCommand = IsLocalCommand(HostOf(use.Record), prompt);
        var record = localCommand ? use.Record : Promote(use.Record);
        var (rpc, _) = await EnsureLiveAsync(record, ct);
        var feed = use.Feed;
        if (!client.IsV2) feed.Attach(client);
        if (cancelled()) return Cancelled();
        // One turn at a time: a mailbox message delivered as a turn waits for this one, and
        // this one for it.
        // With hosts, a restart does not wait for the turn before this prompt, which lives on in its
        // host: the wait ends, and the prompt goes to the next service, as one that got here first.
        try
        {
            using var waiting = handedSignal is not null || insertion is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, drainStop.Token) : null;
            await feed.TurnGate.WaitAsync(waiting?.Token ?? (options.Hosts is null ? CancellationToken.None : drainStop.Token));
        }
        catch (OperationCanceledException) when (drainStop.IsCancellationRequested)
        {
            throw Restarting();
        }
        // A restart that began while this prompt waited for the turn before it: it starts no turn
        // here, which the exit might cut off, but goes whole to the next service.
        if (Draining)
        {
            feed.TurnGate.Release();
            throw Restarting();
        }
        feed.ClientTurn = true; // what a client's session/close cancels
        try
        {
            if (feed.Retired) throw NotFound(record.SessionId); // deleted while this prompt waited for the turn before it
            if (store.Get(record.SessionId) is { PendingSpawn: true }) throw PendingSpawnError(record.SessionId);
            rpc = await RpcForTurnAsync(record, rpc, ct);
            var caps = HostOf(record).PromptCapabilitiesFor(rpc);
            foreach (var block in prompt.Prompt)
            {
                var unsupported = block switch
                {
                    ImageContent when caps?.Image != true => "image",
                    AudioContent when caps?.Audio != true => "audio",
                    EmbeddedResource when caps?.EmbeddedContext != true => "resource",
                    _ => null,
                };
                if (unsupported is not null)
                {
                    contentRefused();
                    throw new JsonRpcException(JsonRpcException.InvalidParams, $"This session's agent does not support {unsupported} prompt content.");
                }
            }
            await RestoreForInputAsync(feed, ct);
            if (record.ParentSessionId is null) return await PromptTurnAsync(client, request, prompt, record, rpc, feed, turnKey, handed, cancelled, localCommand, messageId, handedSignal, ct, insertion);
            // A spawned session reports the end of the turn to its parent.
            feed.BeginTurnText(ReportLimit + 1);
            JsonNode? result;
            try
            {
                result = await PromptTurnAsync(client, request, prompt, record, rpc, feed, turnKey, handed, cancelled, localCommand, messageId, handedSignal, ct, insertion);
            }
            catch (Exception e)
            {
                // One that goes on in a host this service leaves running for a restart: the next one reports its end.
                var hostWent = e is IOException && options.Hosts is not null;
                if (e is not ReportPersistenceException && (!hostWent || StopHostsOnExit)) ReportTurnEnd(record.SessionId, hostWent ? "failed: its host went" : $"failed: {e.Message}", feed.EndTurnText());
                throw;
            }
            ReportTurnEnd(record.SessionId, Outcome(result), feed.EndTurnText());
            return result;
        }
        finally
        {
            // End this prompt's native-turn ownership before releasing TurnGate. Its
            // journal end may wait for steering, but that does not keep its turn alive.
            await feed.ForwardGate.WaitAsync(CancellationToken.None);
            try
            {
                if (feed.ForwardedClientTurn == turnKey) feed.ForwardedClientTurn = null;
            }
            finally { feed.ForwardGate.Release(); }
            try
            {
                // Keep the next start behind the numbered end, without holding ForwardGate.
                await feed.WaitForDeferredEndAsync(turnKey, rpc, HostOf(record));
            }
            finally
            {
                feed.ClientTurn = false;
                feed.TurnEnded();
                feed.TurnGate.Release();
            }
        }
    }

    async Task<JsonNode?> PromptTurnAsync(ClientConnection client, JsonRpcRequest request, PromptRequest prompt, SessionRecord record,
        JsonRpcConnection rpc, SessionFeed feed, long turnKey, Action handed, Func<bool> cancelled, bool localCommand, string? messageId = null, TaskCompletionSource? handedSignal = null,
        CancellationToken ct = default, SessionFeed.V2Insertion? insertion = null)
    {
        if (handedSignal is not null || insertion is not null) ct.ThrowIfCancellationRequested();
        if (cancelled()) return Cancelled();
        var promptId = PromptIdOf(prompt);
        var host = HostOf(record);
        var adapter = BeginAdapterPrompt(host, feed, record, rpc, prompt, localCommand, insertion);
        if (adapter is null)
        {
            // Journal the user's message, show it to the session's other clients, and use the
            // first prompt as the title until the harness provides one.
            messageId ??= SessionFeed.NewMessageId(); // one message, however many blocks
            // The prompt's ID goes with its text: a client on the link never gets its own text live, and
            // drops it when a resume after a reconnect sends it from the journal; the others learn its turn.
            if (insertion is not null) insertion.MessageId = messageId;
            List<JsonObject>? blocks = insertion is null ? null : [];
            foreach (var block in prompt.Prompt)
            {
                var meta = new JsonObject();
                if (promptId is not null) meta[GorynychProtocol.MetaPromptId] = promptId;
                if (localCommand) meta[GorynychProtocol.MetaLocalCommand] = true;
                var update = AcpJson.ToNode<SessionUpdate>(new SessionUpdateUserMessageChunk
                {
                    Content = block, MessageId = messageId,
                    Meta = meta.Count > 0 ? meta : null,
                })!.AsObject();
                if (blocks is null) await feed.PublishAsync(update, except: client, () => store.Touch(record.SessionId));
                else blocks.Add(update);
            }
            if (blocks is not null)
                await feed.PublishV2PromptAsync(blocks, () => store.Touch(record.SessionId),
                    insertion!, cancelled, ct);
            await ProvisionalTitleAsync(feed, record, rpc, prompt.Prompt);
        }
        // A turn outlives the client that started it: closing the GUI must not stop the agent.
        // Stopping a turn is an explicit session/cancel, which must reach the agent after the
        // prompt, so both go through the session's forward gate.
        ReportAdmission? report = null;
        try
        {
            Task<JsonNode?> response;
            var startAttempted = false;
            await feed.ForwardGate.WaitAsync(adapter is null ? CancellationToken.None : ct);
            try
            {
                if (handedSignal is not null) ct.ThrowIfCancellationRequested();
                if (cancelled() || insertion?.Keyed == true && ct.IsCancellationRequested)
                {
                    // Local insertion may already have completed. The adapter-owned
                    // path still has no insertion and will report cancellation.
                    insertion?.Complete(SessionJournal.PromptReceiptState.Cancelled);
                    return Cancelled();
                }
                // Read the trusted stored assignment at admission, after the turn gates.
                var current = store.Get(record.SessionId);
                if (current is { PendingSpawn: true }) throw PendingSpawnError(record.SessionId);
                if (adapter is not null)
                {
                    feed.InvalidateConfirmedIdle();
                    response = await ForwardForInsertionAsync(host, feed, adapter, client, request, cancelled, ct);
                }
                else
                {
                    var assignment = current?.SpawnAssignment;
                    var openAssignment = (string?)assignment?["status"] == "open" &&
                        (string?)assignment?["child"] == record.SessionId && (string?)assignment?["parent"] == record.ParentSessionId;
                    report = AdmitReport(record, rpc, promptId!, "user:" + messageId, ReportCause.User,
                        openAssignment ? (string?)assignment?["assignmentId"] : null, messageId,
                        openAssignment ? (string?)assignment?["generation"] : null);
                    var forwarded = WithReport(WithMessageId(request.Params, messageId!), report);
                    feed.InvalidateConfirmedIdle();
                    startAttempted = true;
                    response = await rpc.StartRequestAsync(request.Method, forwarded, CancellationToken.None);
                }
                handed();
                handedSignal?.TrySetResult();
                insertion?.Complete(SessionJournal.PromptReceiptState.Handed);
            }
            finally
            {
                try { if (!startAttempted) AbandonUnstarted(report); }
                finally { feed.ForwardGate.Release(); }
            }
            JsonNode? result;
            try
            {
                try { result = await response; }
                finally
                {
                    await feed.ForwardGate.WaitAsync(CancellationToken.None);
                    try { if (feed.ForwardedClientTurn == turnKey) feed.ForwardedClientTurn = null; }
                    finally { feed.ForwardGate.Release(); }
                }
            }
            catch (JsonRpcException error)
            {
                ImportLocalReport(report, feed, null, error);
                await HandleReportResponseErrorAsync(report, error);
                if (UpstreamWriterRefusal.Holder(record.Agent, error) is { } holder)
                    throw WriterRefusedTurn(HostOf(record), record.SessionId, rpc, error, holder);
                throw;
            }
            ImportLocalReport(report, feed, result);
            await RequireImportedAsync(report);
            feed.ConfirmIdle(rpc);
            KeepMark(feed, result);
            return result;
        }
        catch (ReportPersistenceException e)
        {
            // Report recovery owns the durable end mark. V2 clients already saw insertion
            // and need a live termination even when we cannot commit the report.
            if (options.AcpV2) await feed.PublishV2StateAsync("idle", e.Message);
            throw;
        }
        finally
        {
            if (adapter is not null) feed.PendingAdapterPrompt = null;
            ForgetAdmission(report);
        }
    }

    /// <summary>
    /// Keeps the mark a turn's result carries (<c>gorynych/historyMark</c>): the journal now holds the
    /// agent's own history up to there. Its updates came before the result, so they are journaled.
    /// </summary>
    static void KeepMark(SessionFeed feed, JsonNode? result) => SetMark(feed, result?["_meta"]?[GorynychProtocol.MetaHistoryMark]);

    static void SetMark(SessionFeed feed, JsonNode? mark)
    {
        if (mark is JsonValue v && v.TryGetValue<string>(out var text)) SetMark(feed, text);
    }

    /// <summary>Keeps a mark; a failure to write it is logged, never the end of a turn that is done.</summary>
    static void SetMark(SessionFeed feed, string? mark)
    {
        if (mark is not { Length: > 0 } || feed.Retired) return;
        try
        {
            feed.Journal.NativeMark = mark;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"{feed.SessionId}: the mark of the agent's history could not be kept: {e.Message}");
        }
    }

    /// <summary>
    /// A prompt's params with <c>_meta["gorynych/messageId"]</c>: the ID the service journals its
    /// text under, for an agent that keeps it with the message (Codex's <c>clientUserMessageId</c>).
    /// </summary>
    static JsonNode WithMessageId(JsonNode? @params, string messageId)
    {
        var copy = @params?.DeepClone() as JsonObject ?? [];
        var meta = copy["_meta"] as JsonObject ?? [];
        meta[GorynychProtocol.MetaMessageId] = messageId;
        copy["_meta"] = meta;
        return copy;
    }

    /// <summary>
    /// Uses the first prompt as the session's title until the harness provides one, and asks an
    /// adapter that can generate a concise title to do so once (fire and forget).
    /// </summary>
    async Task ProvisionalTitleAsync(SessionFeed feed, SessionRecord record, JsonRpcConnection rpc, IEnumerable<ContentBlock> prompt)
    {
        if (record.Title is not null || FirstText(prompt) is not { } text) return;
        var title = Shorten(text);
        store.Update(record.SessionId, record.Agent, r => { r.Title ??= title; r.TitleSource ??= "prompt"; });
        var info = AcpJson.ToNode<SessionUpdate>(new SessionInfoUpdate { Title = title })!.AsObject();
        if (!feed.IsRepeatedTitle(info)) await feed.PublishAsync(info, except: null, () => { });
        StartAutoTitle(feed, record, rpc, text);
    }

    /// <summary>
    /// Asks an adapter for a generated native title when the session still has only the service's
    /// first-prompt title. At most one attempt per session, kept in the overlay so a restart does
    /// not repeat it; a spawn name never qualifies (its title is already set). The prompt does
    /// not wait for the generation (docs/adapter-contract.md, §9).
    /// </summary>
    void StartAutoTitle(SessionFeed feed, SessionRecord record, JsonRpcConnection rpc, string text)
    {
        if (!agents.TryGetValue(record.Agent, out var host) || !host.GeneratesTitle) return;
        var current = store.Get(record.SessionId);
        if (current is not { TitleSource: "prompt", AutoTitleAttempted: false }) return;
        store.Update(record.SessionId, record.Agent, r => r.AutoTitleAttempted = true);
        var task = RunAutoTitleAsync(host, feed.SessionId, rpc, current.Cwd, current.Title ?? Shorten(text), text);
        autoTitleTasks[task] = 0;
        _ = task.ContinueWith(t => autoTitleTasks.TryRemove(t, out _), TaskScheduler.Default);
    }

    async Task RunAutoTitleAsync(AgentHost host, string sessionId, JsonRpcConnection rpc, string cwd, string provisional, string text)
    {
        await autoTitleGate.WaitAsync(cleanupStop.Token);
        try
        {
            await rpc.SendRequestAsync(GorynychProtocol.MethodGenerateTitle, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["title"] = provisional,
                ["cwd"] = cwd,
                // The first user task only: no system prompt, AGENTS.md or peer scaffolding.
                ["input"] = text,
            }).WaitAsync(TimeSpan.FromSeconds(10), cleanupStop.Token);
        }
        catch (OperationCanceledException) when (cleanupStop.IsCancellationRequested || shutdown.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: a generated title was not asked for: {e.Message}");
        }
        finally
        {
            autoTitleGate.Release();
        }
    }

    static JsonNode? Cancelled() => AcpJson.ToNode(new PromptResponse { StopReason = StopReason.Cancelled });

    internal async Task<JsonNode?> ForwardAsync(JsonRpcRequest request, string sessionId, CancellationToken ct, bool configV2 = false)
    {
        // Once a setting has been handed to the native agent, client cancellation must not
        // cancel the native RPC or release its authority gate before the result is observed.
        if (request.Method is AcpMethods.Agent.SessionSetConfigOption or AcpMethods.Agent.SessionSetMode or "session/set_model")
        {
            var operation = ForwardCoreAsync(request, sessionId, ct, configV2);
            try { return await operation.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _ = operation.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
        }
        return await ForwardCoreAsync(request, sessionId, ct);
    }

    async Task<JsonNode?> ForwardCoreAsync(JsonRpcRequest request, string sessionId, CancellationToken ct, bool configV2 = false)
    {
        var modeChange = request.Method is AcpMethods.Agent.SessionSetConfigOption or AcpMethods.Agent.SessionSetMode;
        var settingsChange = modeChange || request.Method == "session/set_model";
        using var use = await UseAsync(sessionId, ct);
        if (settingsChange && use.Record.Agent is ("claude-acp" or "codex-acp") && BeforeUpstreamSettingForTests is { } beforeSetting)
            await beforeSetting();
        var (rpc, _) = await EnsureLiveAsync(use.Record, ct);
        while (true)
        {
            // Retake needs OpenGate, which precedes ReminderModeGate in the open path.
            if (settingsChange && use.Feed.NeedsRetakeFor(rpc))
                rpc = await RetakeAsync(HostOf(use.Record), use.Record, rpc, ReadOnlyUse.Setting, ct);
            if (!settingsChange) break;
            var waiting = use.Feed.ReminderModeGate.WaitAsync(ct);
            if (use.Record.Agent is ("claude-acp" or "codex-acp")) UpstreamSettingGateWaitForTests?.Invoke(waiting.IsCompleted);
            await waiting;
            if (!use.Feed.NeedsRetakeFor(rpc)) break;
            use.Feed.ReminderModeGate.Release();
        }
        try
        {
            if (configV2)
            {
                var setting = V2ClientProjection.ConfigChange(request.Params!.AsObject(), use.Feed.State(), out var method);
                request = request with { Method = method, Params = setting };
            }
            JsonNode? response;
            if (settingsChange)
            {
                Task<JsonNode?> pending;
                await use.Feed.ForwardGate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (modeChange) use.Feed.InvalidateReminderMode();
                    // StartRequestAsync may have written even if it throws. Keep the mode
                    // unknown on any failure and do not tie native settlement to the client.
                    try { pending = await rpc.StartRequestAsync(request.Method, request.Params?.DeepClone(), CancellationToken.None); }
                    catch { if (modeChange) use.Feed.InvalidateReminderMode(); throw; }
                }
                finally { use.Feed.ForwardGate.Release(); }
                try { response = await pending; }
                catch { if (modeChange) use.Feed.InvalidateReminderMode(); throw; }
            }
            else response = await rpc.SendRequestAsync(request.Method, request.Params?.DeepClone(), ct);
            UpstreamAcp.MarkFullAccess(use.Record.Agent, response);
            // A change one client made reaches the session's other clients as if its agent had said it (an AHP client
            // and Zed on one session, say): the session's state, not its history, so not journaled.
            switch (request.Method)
            {
                case AcpMethods.Agent.SessionSetConfigOption:
                    ObserveUpstreamConfiguration(use.Record.Agent, use.Record.SessionId, rpc,
                        () => use.Feed.CaptureState(response), explicitChange: true,
                        persistFeed: HostOf(use.Record).RouteOf(use.Record.SessionId)?.Rpc == rpc ? use.Feed : null);
                    if (use.Record.Agent is ("claude-acp" or "codex-acp") && AfterUpstreamSettingAppliedForTests is { } afterSetting)
                        await afterSetting();
                    if (response?["configOptions"] is JsonArray configOptions)
                        await use.Feed.PublishAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = configOptions.DeepClone() },
                            except: null, () => { }, journal: false);
                    break;
                case AcpMethods.Agent.SessionSetMode:
                    use.Feed.SetCurrent("modes", "currentModeId", request.Params?["modeId"]);
                    if (request.Params?["modeId"] is JsonValue mode)
                        await use.Feed.PublishAsync(new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = mode.DeepClone() },
                            except: null, () => { }, journal: false);
                    break;
                case "session/set_model": // unstable in ACP; agents that have it answer the same way
                    use.Feed.SetCurrent("models", "currentModelId", request.Params?["modelId"]);
                    if (options.AcpV2) await use.Feed.PublishV2ConfigurationAsync();
                    break;
            }
            return configV2 ? V2ClientProjection.SessionResult(use.Feed.State()) : response;
        }
        finally { if (settingsChange) use.Feed.ReminderModeGate.Release(); }
    }

    internal Task CancelSessionAsync(string sessionId, JsonNode? parameters) =>
        ForwardNotificationAsync(AcpMethods.Agent.SessionCancel, parameters, sessionId, "client");

    internal async Task ForwardNotificationAsync(string method, JsonNode? @params, string sessionId,
        string cancelOrigin = "service", ClientConnection? sender = null)
    {
        var userCancel = method == AcpMethods.Agent.SessionCancel && cancelOrigin == "client";
        if (store.Get(sessionId) is not { } record || userCancel && record.PendingSpawn) return;
        var host = HostOf(record);
        var feed = Feed(sessionId);
        if (feed.NativeHistoryOnly && sender is not null)
        {
            // A native client controls only the opening it actually joined.
            // There is no mailbox request or compatibility hold to update.
            if (method == AcpMethods.Agent.SessionCancel) await feed.CancelNativeAsync(sender, cancelOrigin);
            return;
        }
        await feed.ForwardGate.WaitAsync();
        try
        {
            if (userCancel && store.Get(sessionId) is not { PendingSpawn: false, Deleted: false }) return;
            try
            {
                if ((host.RouteOf(sessionId)?.Rpc ?? host.Running) is { } rpc)
                {
                    var forwarded = @params?.DeepClone();
                    if (method == AcpMethods.Agent.SessionCancel && options.Hosts is null) CancelLocalNativeReport(sessionId, cancelOrigin);
                    if (method == AcpMethods.Agent.SessionCancel && host.RouteOf(sessionId) is not null && forwarded is JsonObject obj)
                    {
                        if (obj["_meta"] is not JsonObject meta) obj["_meta"] = meta = new JsonObject();
                        meta["gorynych/cancelOrigin"] = cancelOrigin;
                    }
                    await rpc.SendNotificationAsync(method, forwarded);
                }
            }
            finally
            {
                try
                {
                    if (userCancel)
                    {
                        lock (holdAdmissionGate)
                        {
                            var current = store.Get(sessionId);
                            if (current is { PendingSpawn: false, Deleted: false } && current.Hold?.Owner != "user")
                            {
                                var sequence = mailbox.LastSequence;
                                var hold = new SessionHold { Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = sequence, NoticesCaptured = true };
                                var targets = mailbox.HoldNoticeTargets(sessionId, sequence);
                                store.Update(sessionId, record.Agent, r =>
                                {
                                    r.Hold = hold;
                                    if ((string?)r.SpawnAssignment?["delivery"] == "queued" && r.SpawnAssignment?["initialPrompt"] is JsonValue)
                                        r.SpawnAssignment!["heldBeforeClaim"] = true;
                                    if (targets.Count > 0)
                                    {
                                        r.HoldNoticeBacklog ??= [];
                                        r.HoldNoticeBacklog.Add((JsonNode)new JsonObject { ["id"] = Guid.NewGuid().ToString("N"),
                                            ["since"] = hold.Since.ToString("O"), ["sequence"] = sequence, ["targets"] = targets.DeepClone() });
                                    }
                                }, durable: true);
                                QueueHoldNotices(sessionId);
                            }
                            else if (current is { PendingSpawn: false, Deleted: false })
                            {
                                // The first save may have failed after updating memory. Retry it
                                // without changing the hold identity or recapturing senders.
                                store.Update(sessionId, record.Agent, _ => { }, durable: true);
                                QueueHoldNotices(sessionId);
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { ServiceLog.Warn($"{sessionId}: user hold could not be saved: {e.Message}"); }
            }
        }
        finally { feed.ForwardGate.Release(); }
    }

    /// <summary>
    /// <c>session/close</c>: the client lets go of the session. Another client that has it open
    /// keeps it as it is. For the last one, a draft is discarded; otherwise the session is closed
    /// in its agent after its idle timer (<see cref="StartIdle"/>), like one a client left without
    /// closing it (<see cref="LetGo"/>), and, as ACP asks of a close, a running turn a client's
    /// prompt started (any client's: this is the last one) is cancelled with <c>session/cancel</c>.
    /// A service turn (a message or report), a spawned session's first turn and a turn
    /// the agent runs on its own go on: a client's close stops no work it did not start.
    /// </summary>
    internal async Task<JsonNode?> CloseAsync(ClientConnection client, string sessionId, CancellationToken ct)
    {
        client.Release(sessionId);
        var closeVersion = feeds.TryGetValue(sessionId, out var feed) ? feed.DetachForClose(client) : (long?)null;
        if (closeVersion == 0) return new JsonObject();
        if (store.Get(sessionId) is not { Deleted: false } record) return new JsonObject();
        // A stopped adapter is not started for a close, a draft discard or an unload: the client is
        // detached above, and the next use after `start` opens it again.
        if (IsStopping(record.Agent)) return new JsonObject();
        if (!record.Draft) feed?.CancelDiscardAfterClose();
        if (record.Draft)
        {
            if (!client.IsV2 && feed is { ClientTurn: true })
            {
                ServiceLog.Info($"{record.Agent} {sessionId}: draft closed by its last client during a client's turn; cancelling the turn");
                try
                {
                    await ForwardNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId }, sessionId);
                }
                catch (Exception e) when (e is IOException or JsonRpcException or ObjectDisposedException)
                {
                    ServiceLog.Warn($"{record.Agent} {sessionId}: the cancel did not reach the agent: {e.Message}");
                }
            }
            var discarded = await DiscardDraftAsync(sessionId, ct, closeVersion);
            if (feed is not null && discarded) feed.CompleteDiscardAfterClose(closeVersion!.Value);
            return new JsonObject();
        }
        // The timer first: a failed cancel must not leave the session loaded. A running turn keeps it from
        // being idle, and the turn's end starts the timer.
        var unload = StartIdle(sessionId);
        if (!client.IsV2 && feed is { ClientTurn: true })
        {
            ServiceLog.Info($"{record.Agent} {sessionId}: closed by its last client during a client's turn; cancelling the turn");
            try
            {
                await ForwardNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId }, sessionId);
            }
            catch (Exception e) when (e is IOException or JsonRpcException or ObjectDisposedException)
            {
                ServiceLog.Warn($"{record.Agent} {sessionId}: the cancel did not reach the agent: {e.Message}");
            }
        }
        if (unload is not null) await unload();
        return new JsonObject();
    }

    internal async Task CloseV2Async(ClientConnection client, string sessionId, CancellationToken ct)
    {
        var feed = Feed(sessionId);
        if (feed.HasBackgroundWork && feed.Clients().Any(watcher => watcher != client))
            throw BackgroundCloseUnavailable();
        if (!feed.NativeHistoryOnly) feed.CancelV2Prompts();
        try { await ForwardNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId }, sessionId, "service", client); }
        catch (IOException) when (store.Get(sessionId) is not { } current || HostOf(current).RouteOf(sessionId) is null)
        {
            // The loss path supplies the final state if the connection closed while cancelling.
        }
        await client.WithdrawV2RequestsAsync(sessionId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, cleanupStop.Token);
        deadline.CancelAfter(MoveCloseTimeout);
        IDisposable? paused = null;
        try
        {
            if (feed.NativeHistoryOnly) paused = await feed.QuiesceNativeAsync(client, deadline.Token);
            else await feed.WaitForV2IdleAsync(client, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !cleanupStop.IsCancellationRequested)
        {
            throw new JsonRpcException(JsonRpcException.InternalError, "The agent did not finish cancelling the session before close timed out.");
        }
        using var nativeClose = paused;
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            var host = store.Get(sessionId) is { Deleted: false } record ? HostOf(record) : null;
            var route = host?.RouteOf(sessionId);
            var canClose = feed.UsersOutsideBackground == 0 && !feed.Clients().Any(watcher => watcher != client) &&
                route is { CanClose: true };
            var viewer = feed.ViewerClosePosition(client, canClose ? route : null);
            // Only negotiated ACP v2 promises that native close stops independent background work.
            var stopsBackground = canClose && host!.IsUpstreamV2(route!.Rpc);
            if (feed.HasBackgroundWork && !stopsBackground) throw BackgroundCloseUnavailable();
            if (canClose && !await CloseInAgentAsync(host!, route!.Rpc, sessionId, ct, deadline.Token, guardedAt: viewer))
                throw new JsonRpcException(JsonRpcException.InternalError, "The agent could not close the native session.");
            if (stopsBackground) feed.ReleaseBackground();
            else if (feed.HasBackgroundWork) throw BackgroundCloseUnavailable();
            // Detach only after the close can succeed. The publication gate fences late
            // updates before the close response, including when another watcher is attached.
            await feed.DetachV2Async(client, ct);
        }
        finally { feed.LifeGate.Release(); }
        await CloseAsync(client, sessionId, ct);
    }

    static JsonRpcException BackgroundCloseUnavailable() =>
        new(JsonRpcException.InternalError, "The session still has background work and its native session cannot be closed.");

    // ---------------------------------------------------------------- drafts and deletion

    /// <summary>
    /// A registered operation on a session (see <see cref="UseAsync"/>); disposing it ends the
    /// registration, then lets the conductor close the session if nothing holds it any more.
    /// </summary>
    internal sealed class SessionUse(SessionFeed feed, SessionRecord record, Action ended) : IDisposable
    {
        int done;
        public SessionFeed Feed { get; } = feed;
        public SessionRecord Record { get; } = record;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            Feed.ExitUse();
            ended();
        }
    }

    /// <summary>
    /// Resolves a session for an operation that uses it (load, resume, prompt, a
    /// forwarded request) and registers the operation, so a draft is never discarded and a session
    /// never unloaded under it. While a discard, deletion or unload of the session is under way
    /// this waits for its outcome; a session that is gone by then is not found.
    /// </summary>
    async Task<SessionUse> UseAsync(string sessionId, CancellationToken ct, string? requestedAgent = null,
        bool preferCurrentOwnerIfBlocked = false, SessionOpenTiming? timing = null, bool nativeStart = false)
    {
        if (NativeRuntime && !NativeCatalog && !SelectedNativeRoot(sessionId)) throw NativeHistoryUnavailable();
        var found = await FindAsync(sessionId, ct, NativeCatalog ? requestedAgent : null); // an unknown ID fails here, before a feed exists for it
        var feed = Feed(sessionId);
        timing?.Identify(feed, found.Agent);
        // A fast reload can beat the stale-host sweep. Before registering
        // this reader, allow a guarded handoff of a previously replayed root.
        // Drafts, active readers and unverified post-restart routes stay put.
        if (nativeStart && NativeCatalog && requestedAgent == found.Agent && HostOf(found).IsStale(sessionId))
            await TryMoveAsync(sessionId, holdingTurn: false, ct, reopening: true);
        using (timing?.Measure(OpenPhase.Queue)) await feed.LifeGate.WaitAsync(ct);
        try
        {
            var record = await FindAsync(sessionId, ct);
            if (feed.Retired) throw NotFound(sessionId);
            if (feed.NativeHistoryOnly && (!nativeStart || requestedAgent is not null && requestedAgent != record.Agent))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "This reader requires ACP v2 replay from the start.");
            using (timing?.Measure(OpenPhase.Queue))
                record = await SwitchDriverAsync(record, feed, requestedAgent, ct, preferCurrentOwnerIfBlocked);
            if (timing is not null) timing.Agent = record.Agent;
            lock (maintenanceGate)
            {
                if (IsStopping(record.Agent)) throw Unavailable(record.Agent);
                feed.EnterUse();
            }
            return new SessionUse(feed, record, () => IdleFromNow(sessionId));
        }
        finally
        {
            feed.LifeGate.Release();
        }
    }

    Task<SessionUse> UseClientSessionAsync(ClientConnection client, string sessionId, JsonObject? meta, CancellationToken ct,
        SessionOpenTiming? timing = null, bool nativeStart = false)
    {
        var explicitAgent = (string?)meta?[GorynychProtocol.MetaAgent];
        if (NativeCatalog)
        {
            var scope = client.AgentScope ?? DefaultAgent;
            if (explicitAgent is not null && explicitAgent != scope) throw NativeHistoryUnavailable();
            return UseAsync(sessionId, ct, scope, timing: timing, nativeStart: nativeStart);
        }
        return UseAsync(sessionId, ct, explicitAgent ?? client.AgentScope, preferCurrentOwnerIfBlocked: explicitAgent is null,
            timing: timing, nativeStart: nativeStart);
    }

    static readonly string[][] SharedNativeFamilies = [["claude", "claude-acp"], ["codex", "codex-acp"]];

    static bool SameFamily(string a, string b) => a == b || SharedNativeFamilies.Any(f => f.Contains(a) && f.Contains(b));

    // Called with LifeGate held, before registering the new use. Existing uses and clients
    // hold the old driver; closing it and changing the durable owner form one transaction
    // with respect to other session uses.
    internal async Task<SessionRecord> SwitchDriverAsync(SessionRecord record, SessionFeed feed, string? requested, CancellationToken ct,
        bool preferCurrentOwnerIfBlocked = false)
    {
        if (requested is null || requested == record.Agent || !SameFamily(requested, record.Agent)) return record;
        SessionRecord Blocked()
        {
            if (preferCurrentOwnerIfBlocked) return record;
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"Session {record.SessionId} is in use by {record.Agent}; close it there or wait for its work to finish, then try again.");
        }
        if (!agents.ContainsKey(requested)) throw new JsonRpcException(JsonRpcException.InvalidParams, $"Unknown agent {requested}");
        if (IsStopping(requested))
        {
            if (preferCurrentOwnerIfBlocked) return record;
            throw Unavailable(requested);
        }
        if (record.SwitchedOpenPending || feed.Users > 0 || feed.Clients().Length > 0 ||
            feed.TurnRunning || feed.PendingRequests > 0 || feed.Asking > 0 || feed.HasBackgroundWork || feed.HasSteeringInFlight)
            return Blocked();
        var old = HostOf(record);
        // Settle a recorded host only when it is confirmed gone. A live but disconnected
        // host must reattach before ownership can be transferred.
        if (record.HostOf is not null && old.RouteOf(record.SessionId) is null &&
            !old.HasUnattachedHost(record) && !old.HostIsAround(record))
        {
            await SettleGoneAsync(old, record);
            record = store.Get(record.SessionId) ?? throw NotFound(record.SessionId);
        }
        if (record.HostPrompts is { Count: > 0 } || old.HasUnattachedHost(record) ||
            (record.HostOf is not null && old.RouteOf(record.SessionId) is null)) return Blocked();
        var modelChoices = CaptureSwitchedModelChoices(feed.State());
        if (old.RouteOf(record.SessionId) is { } route)
        {
            if (!route.CanClose || !OpensElsewhere(route, feed)) return Blocked();
            await feed.OpenGate.WaitAsync(ct);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(MoveCloseTimeout);
                if (!await CloseInAgentAsync(old, route.Rpc, record.SessionId, ct, timeout.Token)) return Blocked();
                if (requested == "claude-acp") feed.ClaudeMoveClosedAt = options.Time.GetTimestamp();
            }
            finally { feed.OpenGate.Release(); }
        }
        try
        {
            var switched = store.Update(record.SessionId, record.Agent, r =>
            {
                r.Agent = requested;
                r.UpstreamConfigChoices = null;
                r.SwitchedOpenPending = true;
                r.SwitchedModelChoices = modelChoices.Count > 0 ? modelChoices : null;
                r.HostOf = null;
                r.HostSlot = null;
                r.HostSeen = null;
                r.OtherHostSeen = null;
            }, durable: true) ?? throw NotFound(record.SessionId);
            feed.ClearConfiguration();
            return switched;
        }
        catch (IOException e)
        {
            // Update keeps its change in memory on a write failure. Restore the old owner
            // so no later request can open the new driver without durable ownership.
            store.Update(record.SessionId, record.Agent, r =>
            {
                r.Agent = record.Agent;
                r.UpstreamConfigChoices = record.UpstreamConfigChoices;
                r.SwitchedOpenPending = record.SwitchedOpenPending;
                r.SwitchedModelChoices = record.SwitchedModelChoices;
                r.HostOf = record.HostOf;
                r.HostSlot = record.HostSlot;
                r.HostSeen = record.HostSeen;
                r.OtherHostSeen = record.OtherHostSeen;
            });
            throw new JsonRpcException(JsonRpcException.InternalError, $"Could not save the session owner: {e.Message}");
        }
    }

    // A failed durable write leaves Update's mutation in memory. Restore the pending
    // marker so every later load still refuses journal-only fallback until it is saved.
    void CompleteSwitchedOpen(SessionRecord record)
    {
        if (store.Get(record.SessionId) is not { SwitchedOpenPending: true } current || current.Agent != record.Agent) return;
        try
        {
            store.Update(record.SessionId, record.Agent, r =>
            {
                r.SwitchedOpenPending = false;
                r.SwitchedModelChoices = null;
            }, durable: true);
        }
        catch (IOException e)
        {
            store.Update(record.SessionId, record.Agent, r =>
            {
                r.SwitchedOpenPending = true;
                r.SwitchedModelChoices = current.SwitchedModelChoices;
            });
            throw new JsonRpcException(JsonRpcException.InternalError, $"Could not save the opened session owner: {e.Message}");
        }
    }

    static JsonRpcException NotFound(string sessionId) => new(JsonRpcException.ResourceNotFound, $"Unknown session {sessionId}");

    static JsonRpcException PendingSpawnError(string sessionId) => new(JsonRpcException.InvalidRequest,
        $"Session {sessionId} is waiting for spawn confirmation. Retry after the spawn completes.");

    /// <summary>
    /// Ends a draft before anything reaches its agent. The mark must be on disk, since a draft
    /// left in the file is swept at the next start; if it cannot be saved the turn is refused.
    /// </summary>
    SessionRecord Promote(SessionRecord record)
    {
        if (!record.Draft) return record;
        try
        {
            return store.Update(record.SessionId, record.Agent, r =>
            {
                if (r.PendingSpawn) throw PendingSpawnError(record.SessionId);
                r.Draft = false;
            }, durable: true) ?? throw NotFound(record.SessionId);
        }
        catch (IOException e)
        {
            // The change stays in memory, so this run keeps the session whatever happens next.
            throw new JsonRpcException(JsonRpcException.InternalError, $"Gorynych could not save its session list, so nothing was sent: {e.Message}");
        }
    }

    /// <summary>
    /// <c>session/delete</c>. Closes the session in its agent if it is open there (which stops
    /// its turn), then deletes it natively when the agent can delete (Kimi); otherwise (Claude,
    /// whose files the service never touches) the overlay keeps a tombstone that hides it from
    /// every list. A session only the agent knows is found through its list. An unknown or
    /// already deleted session succeeds.
    /// </summary>
    internal async Task<JsonNode?> DeleteAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            await FindAsync(sessionId, ct);
        }
        catch (JsonRpcException e) when (e.Code == JsonRpcException.ResourceNotFound)
        {
            return new JsonObject();
        }
        var feed = Feed(sessionId);
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            if (store.Get(sessionId) is not { Deleted: false } record) return new JsonObject();
            // Deleting would open the session in its agent (and so start a stopped adapter): refuse it.
            if (IsStopping(record.Agent)) throw Unavailable(record.Agent);
            var native = false;
            if (agents.TryGetValue(record.Agent, out var host))
            {
                try
                {
                    var rpc = await host.SessionRpcAsync(sessionId, ct);
                    await CloseInAgentAsync(host, rpc, sessionId, ct);
                    rpc = await host.SessionRpcAsync(sessionId, ct); // closed: the adapter-wide one deletes it
                    if (host.CanDelete)
                    {
                        await NativeDeleteAsync(host, rpc, record, ct);
                        native = true;
                    }
                }
                catch (Exception e) when (e is not (JsonRpcException or OperationCanceledException))
                {
                    // When in doubt, keep the session: hidden, not deleted.
                    ServiceLog.Warn($"{host.Name}: cannot reach the agent to delete {sessionId}, hiding it instead: {e.Message}");
                }
            }
            Forget(feed, record, tombstone: !native && !record.Draft, durable: true);
            ServiceLog.Info($"{record.Agent}: deleted session {sessionId}{(native ? "" : " (hidden; the harness keeps it)")}");
            return new JsonObject();
        }
        finally
        {
            feed.LifeGate.Release();
        }
    }

    enum DraftFate { Deleted, Dropped, Hidden, Kept }

    /// <summary>
    /// Deletes a draft once nothing uses it: no client attached, no operation registered, no
    /// turn in its journal. Holds the session's <see cref="SessionFeed.LifeGate"/> throughout.
    /// A native delete cannot be undone, so the agent must also show the session is empty: it
    /// must list it without a title (Kimi titles a session from its first prompt). If it cannot,
    /// the session is hidden instead. Returns true when the draft is gone from the lists; a
    /// failure leaves it marked for the sweep at the next start.
    /// </summary>
    async Task<bool> DiscardDraftAsync(string sessionId, CancellationToken ct, long? afterClose = null)
    {
        if (shutdown.IsCancellationRequested || Volatile.Read(ref disposed) != 0) return false;
        if (store.Get(sessionId) is not { Draft: true }) return false;
        var feed = Feed(sessionId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, cleanupStop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await feed.LifeGate.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            // Read again under the gate: a client may have attached, prompted or loaded it meanwhile.
            if (store.Get(sessionId) is not { Draft: true, Deleted: false } record) return false;
            // A live spawn owns its abandonment. The startup sweep handles interrupted spawns.
            if (record.PendingSpawn && !startupDrafts.Contains(sessionId)) return false;
            // A stopped adapter is not started just to decide a draft: it waits for `start`.
            if (IsStopping(record.Agent)) return false;
            if (feed.Retired || feed.Clients().Length > 0 || feed.Users > 0) return false;
            // An operation already registered may attach and let go again before Users reaches zero: check its generation last.
            if (afterClose is { } closeVersion && !feed.IsDiscardAfterClose(closeVersion)) return false;
            var fate = record.HasObservedTurn || CachedTurns(record, feed.Journal) ? DraftFate.Kept
                : agents.TryGetValue(record.Agent, out var host) ? await DraftFateInAgentAsync(host, record, timeout.Token)
                : DraftFate.Hidden;
            switch (fate)
            {
                case DraftFate.Kept when !record.PendingSpawn:
                    store.Update(sessionId, record.Agent, r => r.Draft = false);
                    ServiceLog.Warn($"{record.Agent}: {sessionId} was marked a draft but has history; kept");
                    return false;
                case DraftFate.Kept:
                case DraftFate.Hidden:
                    Forget(feed, record, tombstone: true, durable: record.PendingSpawn);
                    ServiceLog.Info($"{record.Agent}: draft {sessionId} hidden, since its agent could not show it was empty");
                    return true;
                default:
                    Forget(feed, record, tombstone: false);
                    ServiceLog.Info($"{record.Agent}: discarded draft session {sessionId}");
                    return true;
            }
        }
        catch (Exception e)
        {
            ServiceLog.Warn($"draft {sessionId} not discarded, the next start tries again: {e.Message}");
            return false;
        }
        finally
        {
            feed.LifeGate.Release();
        }
    }

    /// <summary>Decides what happens to an unused draft in its agent, and does it there.</summary>
    async Task<DraftFate> DraftFateInAgentAsync(AgentHost host, SessionRecord record, CancellationToken ct)
    {
        var id = record.SessionId;
        var rpc = await host.SessionRpcAsync(id, ct);
        if (!host.CanDelete || host.DraftsNotDurable)
        {
            // Nothing native to delete: the Claude adapter records a session at its first prompt, and
            // Codex writes a thread at its first turn.
            await CloseInAgentAsync(host, rpc, id, ct);
            return record.PendingSpawn && !host.DraftsNotDurable ? DraftFate.Hidden : DraftFate.Dropped;
        }
        var native = host.CanList ? await FindNativeAsync(rpc, record, ct) : null;
        if (native is not null && !string.IsNullOrEmpty(native.Title)) return DraftFate.Kept; // the agent titled it: it had a turn
        await CloseInAgentAsync(host, rpc, id, ct);
        if (native is null) return DraftFate.Hidden;
        await NativeDeleteAsync(host, rpc, record, ct);
        return DraftFate.Deleted;
    }

    /// <summary>
    /// The agent's own list entry for the session, or null when it does not list it. Looks in
    /// the session's folder first, then in the whole list (the agent may spell the folder
    /// differently).
    /// </summary>
    static async Task<SessionInfo?> FindNativeAsync(JsonRpcConnection rpc, SessionRecord record, CancellationToken ct)
    {
        foreach (var cwd in record.Cwd.Length > 0 ? [record.Cwd, null] : new string?[] { null })
        {
            string? cursor = null;
            for (var page = 0; page < 20; page++)
            {
                var r = await rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList,
                    new ListSessionsRequest { Cwd = cwd, Cursor = cursor }, ct);
                if (r.Sessions.FirstOrDefault(s => s.SessionId == record.SessionId) is { } found) return found;
                cursor = r.NextCursor;
                if (cursor is null) break;
            }
        }
        return null;
    }

    /// <summary>
    /// Closes the session in its agent if it is open there, which stops its turn; an agent without
    /// close gets a cancel. True when it is open nowhere now: the agent answered the close, or said it
    /// has no such session. A close that fails otherwise (an error, or no answer before
    /// <paramref name="deadline"/>) may have left it open there, or Codex's writer lock held: the
    /// session is left to that host, where it opens again, and elsewhere only once that host has gone
    /// (<see cref="AgentHost.Pin"/>). A viewer close refused before dispatch
    /// leaves the original route active and the reader attached.
    /// </summary>
    async Task<bool> CloseInAgentAsync(AgentHost host, JsonRpcConnection rpc, string sessionId, CancellationToken ct,
        CancellationToken deadline = default, SessionFeed? idle = null, NativeIngress.Cursor? guardedAt = null)
    {
        if (host.RouteOf(sessionId) is not { } on) return guardedAt is null;
        if (guardedAt is not null && (on.Rpc != rpc || !on.CanClose || !on.NativeRead)) return false;
        rpc = on.Rpc;
        try
        {
            if (options.Hosts is null) CancelLocalNativeReport(sessionId, "service");
            if (on.CanClose)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
                var request = new JsonObject { ["sessionId"] = sessionId };
                if (idle is { NativeHistoryOnly: false } && on.HostId is { } hostId &&
                    on.Info.Meta?[GorynychProtocol.MetaHost]?["unloadDigest"] is JsonValue cap &&
                    cap.TryGetValue<bool>(out var enabled) && enabled &&
                    SessionJournal.TryParseHostSeq(idle.LastTakenFromHost, out var owner, out var through) &&
                    owner == hostId && through > 0 && idle.Journal.UnloadDigest() is { } digest)
                    request["_meta"] = new JsonObject { [GorynychProtocol.MetaHost] = new JsonObject
                        { ["through"] = through, ["sha256"] = digest } };
                if (guardedAt is { } cursor)
                    request["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(cursor) };
                var response = await rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, request, both.Token);
                if (guardedAt is not null && NativeHostRead.CloseRefused(response)) return false;
            }
            else await rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId });
        }
        catch (JsonRpcException e) when (e.Code != JsonRpcException.ResourceNotFound)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: its close failed in host {on.HostId?.ToString() ?? "(in this process)"}: {e.Message}");
            host.Pin(sessionId, on);
            return false;
        }
        catch (JsonRpcException) { } // it has no such session: it is open nowhere
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: its close got no answer in host {on.HostId?.ToString() ?? "(in this process)"} within {MoveCloseTimeout.TotalSeconds:0} s");
            host.Pin(sessionId, on);
            return false;
        }
        host.MarkClosed(sessionId, guardedAt is null ? null : rpc);
        return true;
    }

    /// <summary>
    /// <c>session/delete</c> in the agent. A session the agent no longer has counts as deleted:
    /// ACP's not-found error, or any error while the agent no longer lists it (Kimi 2.4.1
    /// answers <c>-32602 Unknown sessionId</c>).
    /// </summary>
    static async Task NativeDeleteAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, CancellationToken ct)
    {
        try
        {
            await rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, AcpJson.ToNode(new DeleteSessionRequest { SessionId = record.SessionId }), ct);
        }
        catch (JsonRpcException e)
        {
            if (e.Code == JsonRpcException.ResourceNotFound) return;
            if (host.CanList && await FindNativeAsync(rpc, record, ct) is null) return;
            throw;
        }
    }

    /// <summary>
    /// Drops the service's state of a deleted session: wakes and detaches what waits on it,
    /// deletes its journal and peer token, and removes its record or turns it into a tombstone.
    /// Nothing that arrives for it later brings any of that back.
    /// </summary>
    void Forget(SessionFeed feed, SessionRecord record, bool tombstone, bool durable = false)
    {
        var id = record.SessionId;
        removed[id] = 0;
        subagents.Forget(id);
        // Metadata cleanup is best effort: a failed write leaves the previous snapshot intact.
        uiMetadataGate.Wait();
        try { uiMetadata.Remove(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ServiceLog.Warn($"UI metadata of {id} not deleted: {e.Message}"); }
        finally { uiMetadataGate.Release(); }
        feed.Retire();
        if (heldTurnWaiters.TryRemove(id, out var heldSpawn)) heldSpawn.TrySetResult();
        feeds.TryRemove(new KeyValuePair<string, SessionFeed>(id, feed));
        if (sessionTokens.TryRemove(id, out var token)) peerTokens.TryRemove(token, out _);
        try
        {
            feed.Journal.Delete(ShadowPath(id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"journal of {id} not deleted: {e.Message}");
        }
        if (!tombstone)
        {
            store.Remove(id);
            return;
        }
        try
        {
            store.Update(id, record.Agent, r =>
            {
                r.Deleted = true; r.Draft = false; r.PendingSpawn = false;
                if ((string?)r.SpawnAssignment?["delivery"] == "queued") r.SpawnAssignment!["delivery"] = "not_started";
            }, durable);
        }
        catch (IOException e)
        {
            throw new JsonRpcException(JsonRpcException.InternalError, $"The session is hidden for now, but Gorynych could not save that: {e.Message}");
        }
    }

    /// <summary>
    /// A client went away without <c>session/close</c> (a GUI that quits sends none). It stops
    /// nothing: a draft is discarded, as before, and any other session its last client left starts
    /// its idle timer (<see cref="IdleFromNow"/>). Runs in the background, so a disconnecting
    /// client is not held up by its agent. A client on the resumable link may come back for its
    /// draft (Zed opens one for every new thread): it waits <see cref="ConductorOptions.ComeBackGrace"/>,
    /// and a client that has it again by then keeps it.
    /// </summary>
    void LetGo(string sessionId, bool comesBack = false) => RunCleanup(async () =>
    {
        if (store.Get(sessionId) is not { Deleted: false } record) return;
        if (record.Draft)
        {
            if (comesBack)
                try { await Task.Delay(options.ComeBackGrace, options.Time, cleanupStop.Token); }
                catch (OperationCanceledException) { return; }
            await DiscardDraftAsync(sessionId, CancellationToken.None);
            return;
        }
        if (StartIdle(sessionId) is { } unload) await unload();
    });

    /// <summary>Runs cleanup work in the background, for <see cref="CleanupsIdleAsync"/>; a failure is logged.</summary>
    void RunCleanup(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try { await work(); }
            catch (Exception e) { ServiceLog.Warn($"cleanup: {e.Message}"); }
        });
        cleanups[task] = 0;
        _ = task.ContinueWith(t => cleanups.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>Completes when the drafts being discarded in the background are done.</summary>
    public Task CleanupsIdleAsync() => Task.WhenAll(cleanups.Keys);

    /// <summary>
    /// Deletes the drafts an earlier run left behind (a client quit without closing them). Called once
    /// at start, after <paramref name="wait"/>: a client on the resumable link that comes back after a
    /// restart resumes its drafts by then, and keeps them.
    /// </summary>
    public async Task SweepDraftsAsync(TimeSpan wait = default)
    {
        if (wait > TimeSpan.Zero)
            try { await Task.Delay(wait, options.Time, cleanupStop.Token); }
            catch (OperationCanceledException) { return; }
        foreach (var sessionId in startupDrafts)
        {
            try
            {
                await DiscardDraftAsync(sessionId, CancellationToken.None);
            }
            catch (Exception e)
            {
                ServiceLog.Warn($"draft {sessionId}: {e.Message}");
            }
        }
    }

    void RememberTurn(string id)
    {
        // The journal write already succeeded. Never turn a failed overlay write into a retry.
        try { store.RememberTurn(id); }
        catch (IOException e) { ServiceLog.Warn($"{id}: cannot record turn presence: {e.Message}"); }
    }

    bool CachedTurns(SessionRecord record, SessionJournal journal)
    {
        var present = journal.HasTurns;
        if (present && !record.HasObservedTurn) RememberTurn(record.SessionId);
        return present;
    }

    bool HasHistory(SessionRecord r)
    {
        if (!r.Listed) return false;
        if (r.HasObservedTurn || !string.IsNullOrEmpty(r.Title)) return true;
        try { return CachedTurns(r, JournalOf(r.SessionId)); }
        catch (InvalidDataException e)
        {
            // Keep the session discoverable. Opening it reports the format error.
            ServiceLog.Warn($"{r.SessionId}: cannot inspect journal history: {e.Message}");
            return true;
        }
    }

    SessionJournal JournalOf(string sessionId) =>
        feeds.TryGetValue(sessionId, out var feed) ? feed.Journal : NewJournal(sessionId);

    // ---------------------------------------------------------------- child sessions

    /// <summary><c>spawn_session</c>'s <c>initiation</c>: the user asked for this session in this turn.</summary>
    const string UserAsked = "user_asked";

    /// <summary><c>spawn_session</c>'s <c>initiation</c> by default: the agent proposes the session.</summary>
    const string Proposal = "proposal";

    /// <summary>
    /// <c>_gorynych/spawn</c>, from the peers MCP server's <c>spawn_session</c>. Asks the person on
    /// the calling session, unless the user asked for the session themselves (below); then creates a
    /// session in the chosen agent with the caller as its parent and starts its first prompt in the
    /// background. Returns the new session's ID at once. A spawned session is never a draft; it
    /// starts with its own resolved permission mode, independent of the caller's.
    /// </summary>
    internal async Task<JsonNode?> SpawnAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var stage = new SpawnStage();
        try { return await SpawnCoreAsync(request, stage, ct); }
        catch (Exception e) when (LogSpawnFailure(request, stage, e)) { throw; }
    }

    /// <summary>How far a <c>_gorynych/spawn</c> got, for the log line when it fails.</summary>
    sealed class SpawnStage
    {
        public string Name = "request";
        public string? Parent;
        public string? Child;
    }

    /// <summary>
    /// Logs a failed spawn with its stage and the error as the answering side sent it, its data
    /// included (an ACP adapter names the session it did not know in <c>data.sessionId</c>).
    /// Always false: the exception goes on unchanged.
    /// </summary>
    static bool LogSpawnFailure(JsonRpcRequest request, SpawnStage stage, Exception e)
    {
        var error = e is JsonRpcException j
            ? $"{j.Code} {j.Message}" + (j.ErrorData is null ? "" : $" data {j.ErrorData.ToJsonString()}")
            : $"{e.GetType().Name}: {e.Message}";
        ServiceLog.Warn($"{stage.Parent ?? "a session"}: spawning {(string?)request.Params?["agent"] ?? "an agent"} failed at {stage.Name}" +
            (stage.Child is null ? "" : $" (child {stage.Child} dropped)") + $": {ServiceLog.Field(error, 600)}");
        return false;
    }

    async Task<JsonNode?> SpawnCoreAsync(JsonRpcRequest request, SpawnStage stage, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        var token = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaPeerToken];
        if (token is null || !peerTokens.TryGetValue(token, out var parentId))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "Only an agent's session can spawn one: unknown peer token");
        var prompt = (string?)request.Params?["prompt"];
        if (string.IsNullOrWhiteSpace(prompt)) throw new JsonRpcException(JsonRpcException.InvalidParams, "prompt is required");
        var agentName = (string?)request.Params?["agent"];
        var resolved = OfferedAgent(agentName);
        if (resolved is null || !agents.TryGetValue(resolved, out var host))
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                (agentName is null ? "agent is required." : $"No agent \"{agentName}\".") + $" Pass one of: {string.Join(", ", OfferedAgents)}.");
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var title = ((string?)request.Params?["title"])?.Trim() is { Length: > 0 } named ? Shorten(named) : null;
        string? mode = null;
        if (request.Params is JsonObject spawnParams && spawnParams.ContainsKey("mode"))
        {
            if (spawnParams["mode"] is not JsonValue modeValue || !modeValue.TryGetValue<string>(out mode) || string.IsNullOrWhiteSpace(mode))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "mode must be a non-empty native permission mode ID, or omitted for the child default.");
        }
        mode ??= options.SessionDefaults?.ChildModeFor(host.Name);
        // Only a new child's actual choices can authorize a recommendation.
        var confirmBeforeCreation = mode is null && Recommendation(host.Name) is null;
        // model and model-related native options only: shape is checked here, availability against
        // the child's own advertised options after session/new. An explicit choice beats the
        // service's per-agent default for the same option.
        var configChoices = ConfigChoicesFor(host.Name,
            ExplicitConfigOptions(request.Params?["config_options"], "spawn_session config_options"));
        var report = request.Params?["report"] is not JsonValue flag || !flag.TryGetValue<bool>(out var r) || r;
        var initiation = (string?)request.Params?["initiation"] ?? Proposal;
        if (initiation is not (UserAsked or Proposal))
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"No initiation \"{initiation}\". Pass \"{UserAsked}\" only when the user asked in this turn to start this session; otherwise \"{Proposal}\".");

        stage.Parent = parentId;
        stage.Name = "parent use";
        using var parentUse = await UseAsync(parentId, ct);
        stage.Name = "checks";
        var parent = parentUse.Record;
        var cwd = ResolveFolder(parent.Cwd, (string?)request.Params?["cwd"]);
        // The user's own request, in their own turn, needs no second yes; anything else is asked.
        var askedAnyway = initiation == UserAsked ? WhyAskedAnyway(parentUse.Feed) : null;
        var asks = initiation == Proposal || askedAnyway is not null;
        string? callId = null;
        var cardEnded = false;
        async Task EndCardAsync(ToolCallStatus status, string text)
        {
            if (callId is null || cardEnded) return;
            cardEnded = true;
            await EndSpawnCardAsync(parentUse.Feed, parent, callId, status, text);
        }
        async Task ConfirmAsync(JsonObject? childState, string? selectedMode)
        {
            if (parentUse.Feed.Retired || store.Get(parent.SessionId) is not { Deleted: false })
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
            var elevated = childState is not null && IsFullAccess(childState) && !InFullAccess(parentId);
            // Default-mode spawns already passed the normal spawn check before session/new.
            if (confirmBeforeCreation && childState is not null && !elevated) return;
            askedAnyway = initiation == UserAsked ? WhyAskedAnyway(parentUse.Feed) : null;
            asks = initiation == Proposal || askedAnyway is not null || elevated;
            if (elevated && initiation == UserAsked)
                askedAnyway ??= "the child would have full access and this session does not";
            if (!asks) return;
            await EndCardAsync(ToolCallStatus.Completed, "Start approved. Checking the agent's default permissions.");
            cardEnded = false;
            callId = "gorynych-spawn-" + Interlocked.Increment(ref spawnCount);
            var what = $"Start a {host.DisplayName} session" + (title is null ? "" : $": {title}");
            var why = askedAnyway is null ? null : $"The agent says you asked for this; Gorynych asks you all the same, as {askedAnyway}.";
            RequestPermissionOutcome outcome;
            using var approvalWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            approvalWait.CancelAfter(options.SpawnApprovalTimeout);
            try
            {
                outcome = await AskToSpawnAsync(parentUse.Feed, parent, callId, what, host, cwd, prompt, title, selectedMode, childState, configChoices, why, approvalWait.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && approvalWait.IsCancellationRequested)
            {
                await EndCardAsync(ToolCallStatus.Failed, "Not started: the user did not approve in time.");
                throw new JsonRpcException(JsonRpcException.RequestCancelled, "The user did not approve in time; nothing was started.");
            }
            catch (Exception e) when (e is OperationCanceledException or JsonRpcException)
            {
                // Withdrawn (the agent's tool call was cancelled, its peers server went away) or the caller was deleted.
                await EndCardAsync(ToolCallStatus.Failed,
                    e is OperationCanceledException ? "Not started: the request was withdrawn." : $"Not started: {e.Message}");
                throw;
            }
            if (outcome is RequestPermissionOutcomeCancelled)
            {
                // The client cancelled the caller's turn (session/cancel), which answers its pending approvals so.
                await EndCardAsync(ToolCallStatus.Failed, "Not started: the turn was cancelled.");
                throw new JsonRpcException(JsonRpcException.RequestCancelled, "The turn was cancelled, so the session was not started.");
            }
            if (outcome is not SelectedPermissionOutcome { OptionId: "start" })
            {
                await EndCardAsync(ToolCallStatus.Failed, "Not started: the user declined.");
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "The user declined to start the session." + AskedAnywayNote(askedAnyway));
            }
        }
        stage.Name = "approval";
        if (confirmBeforeCreation) await ConfirmAsync(null, null);
        // The caller may have been deleted while the person decided.
        if (parentUse.Feed.Retired || store.Get(parent.SessionId) is not { Deleted: false })
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
        string childId, creationGeneration;
        JsonObject childConfig;
        var assignmentId = Guid.NewGuid().ToString("N");
        try
        {
            (childId, childConfig, creationGeneration) = await CreateChildAsync(parent, host, cwd, prompt, title, report, mode, configChoices,
                ConfirmAsync, () => asks, assignmentId, stage, ct);
        }
        catch (Exception e)
        {
            await EndCardAsync(ToolCallStatus.Failed, $"Not started: {e.Message}");
            throw;
        }
        stage.Child = null; // started: a later failure leaves it running
        stage.Name = "result";
        await EndCardAsync(ToolCallStatus.Completed, $"Started {host.DisplayName} session {childId}.");
        ServiceLog.Info($"{parent.Agent} {parent.SessionId}: spawned {host.Name} session {childId} in {cwd}" + (asks ? "" : ", as the user asked"));
        var result = new JsonObject { ["sessionId"] = childId, ["assignmentId"] = assignmentId,
            ["generation"] = creationGeneration, ["agent"] = host.Name };
        // What the child actually runs with, as its agent confirmed it: the parent need not guess.
        if (childConfig.Count > 0) result["config"] = childConfig;
        if (askedAnyway is not null) result["note"] = AskedAnywayNote(askedAnyway).TrimStart();
        return result;
    }

    /// <summary>
    /// Why a spawn the agent says the user asked for (<c>initiation: user_asked</c>) is asked all the
    /// same, or null when it need not be: the caller's turn must have started with a client's prompt,
    /// the user's own, and no other session's text may have come into it
    /// (<see cref="SessionFeed.HasOtherSessionText"/>). Otherwise the request could come from another
    /// agent's text, whatever the agent believes.
    /// </summary>
    static string? WhyAskedAnyway(SessionFeed feed) =>
        !feed.ClientTurn ? "this turn did not start with a prompt from the user"
        : feed.HasOtherSessionText ? "another session's text (a question or a report) came into this turn, or the turn did not start with a prompt from the user"
        : null;

    /// <summary>What the agent is told when its <c>user_asked</c> spawn was asked all the same.</summary>
    static string AskedAnywayNote(string? why) =>
        why is null ? "" : $" The user was asked although you passed initiation user_asked, as {why}.";

    /// <summary>Native permission choices, using ACP config options or its legacy modes surface.</summary>
    static IEnumerable<(string? ConfigId, JsonObject Value)> ChildModes(JsonObject state)
    {
        var configs = (state["configOptions"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(o => (string?)o["category"] == "mode" && (string?)o["type"] == "select").ToArray();
        if (configs.Length > 0)
        {
            foreach (var config in configs)
                foreach (var option in (config["options"] as JsonArray ?? []).OfType<JsonObject>())
                    foreach (var value in option["options"] is JsonArray group ? group.OfType<JsonObject>() : [option])
                        yield return ((string?)config["id"], value);
        }
        else
            foreach (var mode in (state["modes"]?["availableModes"] as JsonArray ?? []).OfType<JsonObject>())
                yield return (null, mode);
    }

    static string NativeModeId(JsonObject value) => (string?)value["value"] ?? (string?)value["id"] ?? "";

    static string ModeDescription(JsonObject state, string mode)
    {
        var value = ChildModes(state).First(m => NativeModeId(m.Value) == mode).Value;
        return $"{(string?)value["name"] ?? mode} ({mode})" +
            ((string?)value["description"] is { Length: > 0 } description ? $" — {description}" : "") +
            (IsFullAccess(state) ? ". The child can run commands and write files outside this folder without approval." : "");
    }

    static async Task SetChildModeAsync(JsonRpcConnection rpc, string id, SessionFeed feed, string mode, string agent, CancellationToken ct)
    {
        var choices = ChildModes(feed.State()).ToArray();
        var matches = choices.Where(m => NativeModeId(m.Value) == mode).ToArray();
        if (matches.Length != 1)
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                $"No unambiguous permission mode \"{mode}\". Available modes: " +
                (choices.Length == 0 ? "none" : string.Join(", ", choices.Select(m => NativeModeId(m.Value)))) + ".");
        var chosen = matches[0];
        if (chosen.ConfigId is { } configId)
        {
            var response = await rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                new JsonObject { ["sessionId"] = id, ["configId"] = configId, ["value"] = mode }, ct);
            UpstreamAcp.MarkFullAccess(agent, response);
            feed.CaptureState(response);
            if (!(response?["configOptions"] as JsonArray ?? []).OfType<JsonObject>()
                .Any(o => (string?)o["id"] == configId && (string?)o["currentValue"] == mode))
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"The agent did not confirm permission mode \"{mode}\"; the child was not started.");
        }
        else
        {
            await rpc.SendRequestAsync(AcpMethods.Agent.SessionSetMode,
                new JsonObject { ["sessionId"] = id, ["modeId"] = mode }, ct);
            // Legacy ACP set_mode acknowledges success without returning session state.
            feed.SetCurrent("modes", "currentModeId", JsonValue.Create(mode));
        }
    }

    /// <summary>The spawned session's folder: the caller's by default; a relative path is taken from the caller's.</summary>
    static string ResolveFolder(string parentCwd, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return parentCwd.Length > 0
                ? FolderPath.Normalize(parentCwd)
                : throw new JsonRpcException(JsonRpcException.InvalidParams, "This session has no folder, so pass cwd: a full path to an existing folder.");
        var full = FolderPath.Normalize(Path.GetFullPath(Path.IsPathRooted(cwd) || parentCwd.Length == 0 ? cwd : Path.Combine(parentCwd, cwd)));
        if (Directory.Exists(full)) return full;
        throw new JsonRpcException(JsonRpcException.InvalidParams, $"No such folder: {full}. Pass an existing folder" +
            (parentCwd.Length > 0 ? $", or leave cwd out to work in this session's folder, {FolderPath.Normalize(parentCwd)}." : "."));
    }

    /// <summary>
    /// Shows the spawn in the caller's thread as a tool call and asks the person there, with
    /// <c>session/request_permission</c> on the calling session (allow once or reject, never
    /// always: every spawn is asked). Waits for a client if none is attached.
    /// </summary>
    Task<RequestPermissionOutcome> AskToSpawnAsync(SessionFeed feed, SessionRecord parent, string callId, string what, AgentHost host, string cwd,
        string prompt, string? title, string? mode, JsonObject? childState, IReadOnlyList<SessionConfigChoice> configChoices, string? why,
        CancellationToken ct)
    {
        var input = new JsonObject { ["agent"] = host.Name, ["cwd"] = cwd, ["prompt"] = prompt };
        if (title is not null) input["title"] = title;
        if (mode is not null) input["mode"] = mode;
        var config = SessionConfigOptions.ToObject(configChoices);
        if (config.Count > 0) input["config_options"] = config;
        var permissions = mode is not null ? ModeDescription(childState!, mode) :
            childState is not null && IsFullAccess(childState)
                ? "Agent default (Full access). The child can run commands and write files outside this folder without approval."
                : "Agent defaults";
        var configuration = config.Count == 0 ? "" : $"\nConfiguration: {config.ToJsonString(AcpJson.TextOptions)}";
        return AskPersonAsync(feed, parent, callId, what, input,
            $"{prompt}\n\nFolder: {cwd}\nPermissions: {permissions}{configuration}" + (why is null ? "" : $"\n\n{why}"),
            new PermissionOption { OptionId = "start", Name = "Start", Kind = PermissionOptionKind.AllowOnce },
            new PermissionOption { OptionId = "decline", Name = "Don't start", Kind = PermissionOptionKind.RejectOnce }, ct);
    }

    /// <summary>
    /// Shows something the service does for a session's agent as a tool call in that session's
    /// thread, and asks the person there with <c>session/request_permission</c> (allow once or
    /// reject, never always). Waits for an eligible client and shares the question until answered.
    /// </summary>
    async Task<RequestPermissionOutcome> AskPersonAsync(SessionFeed feed, SessionRecord caller, string callId, string what, JsonObject input, string text,
        PermissionOption allow, PermissionOption decline, CancellationToken ct)
    {
        var card = new ToolCall
        {
            ToolCallId = callId,
            Title = what,
            Kind = ToolKind.Other,
            Status = ToolCallStatus.Pending,
            RawInput = input.DeepClone(),
            Content = [new Content { ContentValue = new TextContent { Text = text } }],
        };
        await feed.PublishAsync(AcpJson.ToNode<SessionUpdate>(card)!.AsObject(), except: null, () => store.Touch(caller.SessionId));
        var ask = new RequestPermissionRequest
        {
            SessionId = caller.SessionId,
            ToolCall = new ToolCallUpdate { ToolCallId = callId, Title = what, Kind = ToolKind.Other, Status = ToolCallStatus.Pending, RawInput = input },
            Options = [allow, decline],
        };
        return await feed.AskClientsAsync(AcpMethods.Client.SessionRequestPermission,
            async (client, token) => (await client.AskPermissionAsync(ask, token)).Outcome, ct);
    }

    /// <summary>
    /// Whether the session runs in full access, as its agent last reported its state: the current
    /// value of its mode option (category <c>mode</c>), or its current <c>SessionMode</c>, carries
    /// <c>gorynych/fullAccess</c> in its <c>_meta</c>. A session whose agent reported no state does not.
    /// </summary>
    bool InFullAccess(string sessionId) => IsFullAccess(Feed(sessionId).State());

    internal static bool IsFullAccess(JsonObject state)
    {
        static bool Marked(JsonNode? value) => value?["_meta"]?[GorynychProtocol.MetaFullAccess] is JsonValue v && v.TryGetValue<bool>(out var on) && on;
        foreach (var option in (state["configOptions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)option["category"] != "mode" || (string?)option["type"] != "select" || (string?)option["currentValue"] is not { } current) continue;
            // Values are listed flat or in groups.
            var values = (option["options"] as JsonArray ?? []).OfType<JsonObject>()
                .SelectMany(o => o["options"] is JsonArray grouped ? grouped.OfType<JsonObject>() : [o]);
            if (values.Any(v => (string?)v["value"] == current && Marked(v))) return true;
        }
        return state["modes"] is JsonObject modes && (string?)modes["currentModeId"] is { } mode
            && (modes["availableModes"] as JsonArray ?? []).OfType<JsonObject>().Any(m => (string?)m["id"] == mode && Marked(m));
    }

    /// <summary>
    /// Before a local mailbox message that requires full-access consent (docs/service-protocol.md,
    /// "Approvals"): the asked agent runs anything without asking the person, so it could act on the
    /// request with rights the asking session does not have. Asks the person on the asking session,
    /// as before a spawn. Returns when allowed; throws with what the agent is told otherwise.
    /// </summary>
    async Task ConfirmAskIntoFullAccessAsync(string callerId, SessionRecord asked, string question, CancellationToken ct)
    {
        if (await AskIntoFullAccessAsync(callerId, asked, question, ct) is { } refusal)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, refusal);
    }

    // A decline is a decision to settle, even if shutdown would leave a cancelled request queued.
    async Task<string?> AskIntoFullAccessAsync(string callerId, SessionRecord asked, string question, CancellationToken ct)
    {
        using var use = await UseAsync(callerId, ct);
        var callId = "gorynych-confirm-" + Interlocked.Increment(ref spawnCount);
        var allow = new PermissionOption { OptionId = "ask", Name = "Ask", Kind = PermissionOptionKind.AllowOnce };
        RequestPermissionOutcome outcome;
        try
        {
            outcome = await AskPersonAsync(use.Feed, use.Record, callId, $"Send message to {Who(asked)}",
                new JsonObject { ["session_id"] = asked.SessionId, ["text"] = question },
                $"{question}\n\nThat session runs in full access, so it could act on this request without asking you; this session does not.",
                allow, new PermissionOption { OptionId = "decline", Name = "Don't ask", Kind = PermissionOptionKind.RejectOnce }, ct);
        }
        catch (Exception e) when (e is OperationCanceledException or JsonRpcException)
        {
            await EndSpawnCardAsync(use.Feed, use.Record, callId, ToolCallStatus.Failed,
                e is OperationCanceledException ? "Not done: the request was withdrawn." : $"Not done: {e.Message}");
            throw;
        }
        if (outcome is RequestPermissionOutcomeCancelled)
        {
            await EndSpawnCardAsync(use.Feed, use.Record, callId, ToolCallStatus.Failed, "Not done: the turn was cancelled.");
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "The turn was cancelled, so nothing was done.");
        }
        if (outcome is not SelectedPermissionOutcome selected || selected.OptionId != allow.OptionId)
        {
            await EndSpawnCardAsync(use.Feed, use.Record, callId, ToolCallStatus.Failed, "Not done: the user declined.");
            return $"The user declined to send to session_id {asked.SessionId}: that session runs in " +
                "full access and this one does not, so the user approves each such message.";
        }
        await EndSpawnCardAsync(use.Feed, use.Record, callId, ToolCallStatus.Completed, "Allowed by the user.");
        return null;
    }

    Task EndSpawnCardAsync(SessionFeed feed, SessionRecord parent, string callId, ToolCallStatus status, string text) =>
        feed.PublishAsync(AcpJson.ToNode<SessionUpdate>(new SessionUpdateToolCallUpdate
        {
            ToolCallId = callId,
            Status = status,
            Content = [new Content { ContentValue = new TextContent { Text = text } }],
        })!.AsObject(), except: null, () => store.Touch(parent.SessionId));

    /// <summary>
    /// Creates the child in its agent and starts its first turn without waiting for it. The child
    /// holds its turn gate before anyone can know it, and is a draft (never listed) until its
    /// journal has its parent: it is announced already holding its first turn, so a prompt that
    /// follows the notice runs after the spawn's. A child that fails before that is closed and
    /// deleted again, as is one whose spawn is withdrawn while its agent creates it.
    /// </summary>
    async Task<(string Id, JsonObject Config, string Generation)> CreateChildAsync(SessionRecord parent, AgentHost host, string cwd, string prompt, string? title,
        bool report, string? mode, IReadOnlyList<SessionConfigChoice> configChoices,
        Func<JsonObject?, string?, Task> confirm, Func<bool> approved, string assignmentId, SpawnStage stage,
        CancellationToken ct)
    {
        using var operation = RegisterAgentOperation(host.Name);
        stage.Name = "agent start";
        var rpc = await host.OpenTargetAsync(null, ct);
        var token = NewToken();
        using var discovery = OpeningWorkspace(token, cwd);
        // Not cancelled with the spawn: the agent may create the session anyway, and only its answer names it.
        // Session setup uses the agent's defaults. Config options and the selected mode are applied
        // and checked before publishing or prompting it.
        var newSession = new NewSessionRequest { Cwd = cwd, McpServers = WithPeers([], token, PeerProofSupported(host, rpc)), SystemPrompt = SystemPromptFor(host) };
        newSession.Meta = PeerMetaFor(host, newSession.Meta);
        RequireConfigOptions(newSession, configChoices);
        stage.Name = "session/new";
        var creating = await rpc.StartRequestAsync(AcpMethods.Agent.SessionNew, AcpJson.ToNode(newSession),
            CancellationToken.None);
        JsonNode? created;
        string id;
        try
        {
            created = await creating.WaitAsync(ct);
            id = (string?)created?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{host.Name} created a session without an ID");
            UpstreamAcp.MarkFullAccess(host.Name, created);
        }
        catch (OperationCanceledException)
        {
            RunCleanup(async () =>
            {
                try
                {
                    if ((string?)(await creating)?["sessionId"] is { } late)
                    {
                        try { MarkSpawnPending(host, late, cwd); }
                        finally { await AbandonSpawnAsync(host, rpc, Feed(late), cwd, turnHeld: false); }
                    }
                }
                finally
                {
                    host.DoneOpening(rpc);
                }
            });
            throw;
        }
        catch
        {
            host.DoneOpening(rpc);
            throw;
        }
        SessionFeed? feed = null;
        var turnHeld = false;
        SessionRecord record;
        try
        {
            stage.Child = id;
            stage.Name = "setup";
            MarkSpawnPending(host, id, cwd);
            feed = Feed(id);
            await feed.TurnGate.WaitAsync(ct);
            turnHeld = true;
            BindToken(token, id);
            if (options.PeerServerCommand is { Count: > 0 } && PeerProofSupported(host, rpc)) managedPeerRoutes[id] = rpc;
            host.MarkLive(id, rpc);
            feed.CaptureState(created);
            if (configChoices.Count > 0)
            {
                // Model first, then effort/thinking checked against the model it now runs; no
                // prompt runs until every value is confirmed.
                stage.Name = "config options";
                var state = await ApplyConfigOptionsAsync(host, rpc, id, configChoices,
                    created as JsonObject ?? new JsonObject(), ct);
                feed.CaptureState(state);
            }
            store.Update(id, host.Name, rec =>
            {
                rec.PeerToken = token;
                rec.ReportToParent = report;
                if (title is null) return;
                rec.Title = title;
                rec.TitleSource = SpawnTitle;
            });
            SaveCurrentUpstreamConfig(host.Name, id, feed);
            stage.Name = "mode";
            mode ??= RecommendedMode(host.Name, feed.State());
            if (mode is not null) await SetChildModeAsync(rpc, id, feed, mode, host.Name, ct);
            stage.Name = "approval";
            await confirm(feed.State(), mode);
            stage.Name = "publish";
            if (store.Get(parent.SessionId) is not { Deleted: false })
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
            ct.ThrowIfCancellationRequested();
            var info = new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaParentSessionId] = parent.SessionId },
            };
            if (title is not null)
            {
                info["title"] = title;
                feed.IsRepeatedTitle(new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = title }); // so the same title is not sent again
            }
            await feed.PublishAsync(info, except: null, () => { });
            // Listed from here: announced as added, with its parent and name in the one change.
            stage.Name = "commit";
            record = store.CommitSpawnAssignment(id, assignmentId, prompt, approved(), parent.SessionId);
            stage.Name = "title";
            if (title is not null && (host.CanSetStandardTitleOn(rpc) || host.CanSetTitle)) await SetNativeTitleAsync(host, rpc, id, title);
        }
        catch
        {
            await AbandonSpawnAsync(host, rpc, feed ?? Feed(id), cwd, turnHeld);
            throw;
        }
        finally { host.DoneOpening(rpc); }
        feed.Activity.Begin();
        var wasApproved = approved();
        Track(Task.Run(() => SpawnedTurnAsync(feed, record, parent, prompt, wasApproved)));
        return (id, EffectiveModelConfig(feed.State()), (string)record.SpawnAssignment!["generation"]!);
    }

    /// <summary>
    /// Writes a spawn name natively. Prefer ACP's setter when advertised; retain the
    /// legacy adapter method otherwise. A failure leaves the spawn overlay unchanged.
    /// </summary>
    async Task SetNativeTitleAsync(AgentHost host, JsonRpcConnection rpc, string sessionId, string title)
    {
        if (!host.CanSetStandardTitleOn(rpc))
        {
            try
            {
                await rpc.SendRequestAsync(GorynychProtocol.MethodSetTitle, new JsonObject { ["sessionId"] = sessionId, ["title"] = title });
            }
            catch (Exception e) when (e is JsonRpcException or IOException)
            {
                ServiceLog.Warn($"{host.Name} {sessionId}: the native title was not set: {e.Message}");
            }
            return;
        }

        var pending = new PendingNativeTitle();
        lock (nativeTitleGate) pendingNativeTitles.Add(sessionId, pending);
        try
        {
            // The observer runs on the RPC reader before it dispatches the next notification.
            // Updates buffered before this response are older (or our own echo).
            var response = await rpc.StartRequestWithResultObserverAsync("session/set_title",
                new JsonObject { ["sessionId"] = sessionId, ["title"] = title }, _ =>
                {
                    lock (nativeTitleGate) pending.Updates.Clear();
                });
            var answer = await response;
            var stored = (string?)answer?["title"];
            if (string.IsNullOrEmpty(stored)) throw new JsonRpcException(JsonRpcException.InternalError, "The agent did not return the stored title.");
            var feed = Feed(sessionId);
            lock (nativeTitleGate)
                store.Update(sessionId, host.Name, r => { r.Title = stored; r.TitleSource = "agent"; });
            var initial = new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = stored };
            if (!feed.IsRepeatedTitle(initial))
                await feed.PublishAsync(initial, except: null, () => { });
            while (true)
            {
                JsonObject update;
                lock (nativeTitleGate)
                {
                    if (pending.Updates.Count == 0)
                    {
                        pendingNativeTitles.Remove(sessionId);
                        break;
                    }
                    update = pending.Updates[0];
                    pending.Updates.RemoveAt(0);
                }
                if (!feed.IsRepeatedTitle(update))
                    await feed.PublishAsync(update, except: null, () => Remember(host, sessionId, update));
            }
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: the native title was not set: {e.Message}");
        }
        finally
        {
            lock (nativeTitleGate) pendingNativeTitles.Remove(sessionId);
        }
    }

    /// <summary>
    /// Takes back a session whose creation or setup failed before its first turn (a spawned child,
    /// or a client's session/new): closes it in its agent, deletes it there when the agent can (it
    /// never had a turn), and forgets it. If the agent cannot be reached the session stays hidden.
    /// </summary>
    void MarkSpawnPending(AgentHost host, string id, string cwd)
    {
        lock (holdAdmissionGate)
        {
            _ = store.Update(id, host.Name, record =>
            {
                if (record.Deleted) throw NotFound(id);
                record.Agent = host.Name;
                record.Cwd = cwd;
                record.Draft = true;
                record.PendingSpawn = true;
            }, durable: true) ?? throw NotFound(id);
        }
    }

    async Task AbandonSpawnAsync(AgentHost host, JsonRpcConnection rpc, SessionFeed feed, string cwd, bool turnHeld)
    {
        // A prompt that reached the harness before session/new answered can still be active.
        // Allow it time to leave, then start closing the hidden session even if it is stuck.
        if (!turnHeld) turnHeld = await feed.TurnGate.WaitAsync(CancelGrace);
        try { await AbandonNewSessionAsync(host, rpc, feed.SessionId, cwd); }
        finally { if (turnHeld) feed.TurnGate.Release(); }
    }

    async Task AbandonNewSessionAsync(AgentHost host, JsonRpcConnection rpc, string id, string cwd)
    {
        var record = new SessionRecord { SessionId = id, Agent = host.Name, Cwd = cwd };
        var gone = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cleanupStop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            host.MarkLive(id, rpc); // a late one was never marked
            await CloseInAgentAsync(host, rpc, id, timeout.Token);
            if (host.CanDelete) await NativeDeleteAsync(host, rpc, record, timeout.Token);
            gone = true;
        }
        catch (Exception e)
        {
            ServiceLog.Warn($"{host.Name}: the unused session {id} could not be deleted, hiding it: {e.Message}");
        }
        // DSH persists session/new before any prompt and cannot delete it: keep it hidden on
        // subsequent native lists too. Claude/Codex advertise when unused drafts are not durable.
        Forget(Feed(id), record, tombstone: host.CanDelete ? !gone : !host.DraftsNotDurable);
        ServiceLog.Info($"{host.Name}: dropped the unused session {id}, which was never started");
    }

    /// <summary>Keeps a turn or report that runs in the background, for <see cref="BackgroundTurnsIdleAsync"/>.</summary>
    void Track(Task task)
    {
        backgroundTurns[task] = 0;
        _ = task.ContinueWith(t => backgroundTurns.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>The first turn of a spawned session. Holds the session's turn gate, taken before the spawn returned.</summary>
    internal Action? BeforeSpawnAssignmentClaim { get; set; }
    internal Func<Task>? BeforeSpawnForwardForTests { get; set; }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> recoveredHeldSpawns = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> recoveredHeldSpawnWorkers = new(StringComparer.Ordinal);

    void QueueRecoveredHeldSpawn(string sessionId)
    {
        if (!recoveredHeldSpawns.ContainsKey(sessionId) || !recoveredHeldSpawnWorkers.TryAdd(sessionId, 0)) return;
        Track(Task.Run(async () =>
        {
            try
            {
                var failures = 0;
                while (!cleanupStop.IsCancellationRequested && !Draining)
                {
                    var record = store.Get(sessionId);
                    if (record is not { Deleted: false, ParentSessionId: { } parentId, SpawnAssignment: { } assignment } ||
                        (string?)assignment["delivery"] != "queued" || (string?)assignment["initialPrompt"] is not { } prompt ||
                        store.Get(parentId) is not { Deleted: false } parent)
                    { recoveredHeldSpawns.TryRemove(sessionId, out _); return; }
                    if (record.Hold is not null) return; // the next user prompt wakes it
                    try
                    {
                        var feed = Feed(sessionId);
                        using var use = await UseAsync(sessionId, cleanupStop.Token);
                        await EnsureLiveAsync(use.Record, cleanupStop.Token);
                        await feed.TurnGate.WaitAsync(cleanupStop.Token);
                        feed.Activity.Begin();
                        await SpawnedTurnAsync(feed, record, parent, prompt, (bool?)assignment["initialApproved"] == true, recoverablePreclaim: true);
                        recoveredHeldSpawns.TryRemove(sessionId, out _);
                        return;
                    }
                    catch (Exception e) when (e is IOException or JsonRpcException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
                    {
                        ServiceLog.Warn($"{sessionId}: recovered spawn waits for its adapter: {e.Message}");
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 250 * (1 << Math.Min(failures++, 5)))), cleanupStop.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (cleanupStop.IsCancellationRequested) { }
            finally
            {
                recoveredHeldSpawnWorkers.TryRemove(sessionId, out _);
                if (!cleanupStop.IsCancellationRequested && !Draining && recoveredHeldSpawns.ContainsKey(sessionId) && store.Get(sessionId)?.Hold is null)
                    QueueRecoveredHeldSpawn(sessionId);
            }
        }));
    }

    async Task SpawnedTurnAsync(SessionFeed feed, SessionRecord record, SessionRecord parent, string prompt, bool approved, bool recoverablePreclaim = false)
    {
        string? promptId = null; // once its user message is out
        var handed = false; // its prompt went to the agent
        ReportAdmission? report = null;
        var startAttempted = false;
        var turnHeld = true;
        var activityHeld = true;
        try
        {
            using var use = await UseAsync(record.SessionId, CancellationToken.None);
            if (feed.Retired) return;
            var (rpc, _) = await EnsureLiveAsync(use.Record, CancellationToken.None);
            // The task under a header that names it the parent's, then what the child needs to know
            // about where it came from: two blocks; the journal keeps both as the one message the
            // agent got. Without the header a literal model reads the parent's wording as the
            // user's own and refuses the parent's later changes (#112).
            var task = new TextContent { Text = SpawnTaskHeader(parent.SessionId, record.SpawnAssignmentId) + prompt };
            var context = new TextContent { Text = SpawnContext(store.Get(parent.SessionId) ?? parent, use.Record.ReportToParent, approved) };
            var meta = new JsonObject
            {
                [GorynychProtocol.MetaOrigin] = "spawn",
                [GorynychProtocol.MetaSender] = $"parent_{parent.Agent}",
                [GorynychProtocol.MetaParentSessionId] = parent.SessionId,
                [GorynychProtocol.MetaAssignmentId] = record.SpawnAssignmentId,
            };
            var shown = new TextContent { Text = $"{task.Text}\n\n{context.Text}" };
            var messageId = SessionFeed.NewMessageId();
            var id = ServicePromptId(messageId);
            meta[GorynychProtocol.MetaPromptId] = id;
            var asked = AcpJson.ToNode<SessionUpdate>(new SessionUpdateUserMessageChunk
            {
                Content = shown, MessageId = messageId, Meta = meta,
            })!.AsObject();
            Task<JsonNode?> response;
            if (BeforeSpawnForwardForTests is { } beforeForward) await beforeForward();
        RetrySpawnAfterHold:
            await feed.ForwardGate.WaitAsync(CancellationToken.None);
            if (store.Get(record.SessionId)?.Hold is not null)
            {
                var waiter = heldTurnWaiters.GetOrAdd(record.SessionId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                feed.ForwardGate.Release();
                feed.Activity.End(); activityHeld = false;
                feed.TurnGate.Release(); turnHeld = false;
                await waiter.Task.WaitAsync(cleanupStop.Token);
                await feed.TurnGate.WaitAsync(cleanupStop.Token); turnHeld = true;
                feed.Activity.Begin(); activityHeld = true;
                if (feed.Retired) return;
                goto RetrySpawnAfterHold;
            }
            try
            {
                feed.BeginTurnText(ReportLimit + 1);
                report = AdmitReport(record, rpc, id, "spawn:" + messageId, ReportCause.Spawn, record.SpawnAssignmentId, messageId, (string?)record.SpawnAssignment?["generation"]);
                BeforeSpawnAssignmentClaim?.Invoke();
                lock (restartGate)
                {
                    if (draining || cleanupStop.IsCancellationRequested) return;
                    if (!store.ClaimSpawnAssignment(record.SessionId, record.SpawnAssignmentId!, id, report?.Id)) return;
                }
                promptId = id;
                await feed.PublishAsync(asked, except: null, () => store.Touch(record.SessionId));
                await ProvisionalTitleAsync(feed, use.Record, rpc, [new TextContent { Text = prompt }]);
                var forwarded = WithReport(WithMessageId(AcpJson.ToNode(new PromptRequest
                    {
                        SessionId = record.SessionId, Prompt = [task, context],
                        Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = id, [GorynychProtocol.MetaAssignmentId] = record.SpawnAssignmentId },
                    }), messageId), report);
                startAttempted = true;
                response = await rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, forwarded, CancellationToken.None);
                handed = true;
            }
            finally
            {
                try { if (!startAttempted) AbandonUnstarted(report); }
                finally { feed.ForwardGate.Release(); }
            }
            JsonNode? result;
            try { result = await response; }
            catch (JsonRpcException error)
            {
                if (HostRefusedBeforeDispatch(report, error))
                {
                    try { lock (restartGate) if (!cleanupStop.IsCancellationRequested) store.RecordProvenUnstartedSpawn(record.SessionId, id, report!.Id); }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                    { ServiceLog.Warn($"Spawn assignment refusal remains unconfirmed: {failure.Message}"); }
                }
                ImportLocalReport(report, feed, null, error);
                await HandleReportResponseErrorAsync(report, error);
                if (UpstreamWriterRefusal.Holder(record.Agent, error) is { } holder)
                    throw WriterRefusedTurn(HostOf(record), record.SessionId, rpc, error, holder);
                throw;
            }
            try { lock (restartGate) if (!cleanupStop.IsCancellationRequested) store.RecordSpawnDelivery(record.SessionId, id, "delivered"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { ServiceLog.Warn($"Spawn assignment delivery remains unconfirmed: {e.Message}"); }
            ImportLocalReport(report, feed, result);
            await RequireImportedAsync(report);
            KeepMark(feed, result);
            await MarkPromptEndAsync(feed, id, result, null);
            ReportTurnEnd(record.SessionId, Outcome(result), feed.EndTurnText());
        }
        catch (OperationCanceledException) when (cleanupStop.IsCancellationRequested && !turnHeld)
        {
            // The held initial assignment never reached the host. Restart recovery owns it.
        }
        catch (Exception e) when (recoverablePreclaim && promptId is null && e is (IOException or JsonRpcException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException))
        {
            // No assignment claim was made. Keep the durable initial prompt for the retry worker.
            throw;
        }
        catch (Exception e)
        {
            try
            {
                lock (restartGate)
                    if (!cleanupStop.IsCancellationRequested)
                    {
                        if (promptId is null) store.AbandonUnstartedSpawn(record.SessionId, record.SpawnAssignmentId!);
                        else if (e is JsonRpcException refused && HostRefusedBeforeDispatch(report, refused))
                            store.RecordProvenUnstartedSpawn(record.SessionId, promptId, report!.Id);
                        else store.RecordSpawnDelivery(record.SessionId, promptId, !startAttempted ? "not_started" : e is JsonRpcException ? "failed" : "uncertain");
                    }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { ServiceLog.Warn($"Spawn assignment delivery remains unconfirmed: {failure.Message}"); }
            ServiceLog.Warn($"{record.Agent} {record.SessionId}: the spawned session's first turn failed: {e.Message}");
            if (e is ReportPersistenceException persistence) await ReportPersistenceNoticeAsync(feed, persistence);
            if (e is not ReportPersistenceException && promptId is not null && !(handed && LivesOnInHost(e))) await MarkPromptEndAsync(feed, promptId, null, e);
            // A persistence failure cannot advertise an uncommitted report as a native outcome.
            if (e is not ReportPersistenceException)
            {
                if (!startAttempted || e is JsonRpcException refused && HostRefusedBeforeDispatch(report, refused))
                    PublishUnstartedSpawnFailure(record, parent, promptId, e);
                ReportTurnEnd(record.SessionId, $"failed: {e.Message}", feed.EndTurnText());
            }
        }
        finally
        {
            ForgetAdmission(report);
            if (activityHeld) feed.Activity.End();
            if (turnHeld) feed.TurnEnded();
            if (turnHeld) feed.TurnGate.Release();
        }
    }

    /// <summary>Completes when the turns and reports running in the background (spawned first turns, reports to parents) are done.</summary>
    public async Task BackgroundTurnsIdleAsync()
    {
        while (backgroundTurns.Keys is { Count: > 0 } running)
        {
            await Task.WhenAll(running);
            await Task.Delay(10); // a finished one is dropped from the set just after it completes
        }
    }

    // ---------------------------------------------------------------- reports to the parent

    /// <summary>How much of a child's final message a report carries.</summary>
    const int ReportLimit = 2000;

    /// <summary>
    /// After a turn of a spawned session (its first one, or one a client prompted; not report turns): unless its spawn said otherwise, tells its parent in the background
    /// that the turn ended, with the child's ID, title and final message.
    /// </summary>
    void ReportTurnEnd(string childId, string outcome, string finalMessage)
    {
        // The immutable outbox is the source of truth, including after a missed scheduling step.
        QueueReportDeliveries();
    }

    static string Outcome(JsonNode? promptResponse) => (string?)promptResponse?["stopReason"] switch
    {
        null or "end_turn" => "ended",
        "cancelled" => "was cancelled",
        var reason => $"stopped ({reason})",
    };

    /// <summary>
    /// Something that held the session let go of it: a client detached, or an operation registered
    /// on it ended (a turn, a service turn, a request of its agent waiting for a client). A draft's
    /// explicit close gets another discard attempt; any other session with no client gets its idle timer.
    /// </summary>
    void IdleFromNow(string sessionId)
    {
        if (feeds.TryGetValue(sessionId, out var activityFeed)) activityFeed.CleanupActivity(options.Time.GetUtcNow());
        var closeVersion = feeds.TryGetValue(sessionId, out var feed) ? feed.DiscardAfterCloseVersion : 0;
        if (closeVersion != 0 && feed is not null)
            RunCleanup(async () =>
            {
                if (await DiscardDraftAsync(sessionId, CancellationToken.None, closeVersion) || store.Get(sessionId) is not { Draft: true })
                    feed.CompleteDiscardAfterClose(closeVersion);
            });
        else if (StartIdle(sessionId) is { } unload)
            RunCleanup(unload);
        MoveIfStale(sessionId);
    }

    /// <summary>
    /// Starts the idle timer of a session that is loaded in its agent, idle (no turn running, no
    /// operation registered) and has no client attached; after
    /// <see cref="ConductorOptions.UnloadAfter"/> it is closed in its agent
    /// (<see cref="UnloadIfIdleAsync"/>). A client that attaches or an operation that registers
    /// stops the timer (<see cref="SessionFeed.StopIdle"/>), and the end of each starts it again,
    /// so the time counts from the later of the last client leaving and the session going idle.
    /// Nothing is cancelled. With no wait configured, returns the unload for the caller to run now.
    /// </summary>
    /// <param name="wait">How long; the configured idle time unless the timer runs again for what is left of it.</param>
    Func<Task>? StartIdle(string sessionId, TimeSpan? wait = null)
    {
        if (shutdown.IsCancellationRequested || Volatile.Read(ref disposed) != 0) return null; // the agents stop anyway
        if (!feeds.TryGetValue(sessionId, out var feed) || feed.Retired || feed.Users > 0 || feed.Clients().Length > 0) return null;
        if (store.Get(sessionId) is not { Draft: false } record || !agents.TryGetValue(record.Agent, out var host) || !host.IsLive(sessionId))
            return null; // a draft goes by its own rule (DiscardDraftAsync)
        var idle = IdleTimeOf(host);
        if (idle < options.CleanupQuietPeriod) idle = options.CleanupQuietPeriod;
        if (idle <= TimeSpan.Zero)
        {
            var now = feed.StopIdle(); // a timer started earlier no longer counts
            return () => UnloadIfIdleAsync(feed, now);
        }
        try
        {
            // One wait per session: starting one cancels the one before (SessionFeed.StartIdle).
            var (timer, stop) = feed.StartIdle(cleanupStop.Token);
            _ = Task.Delay(wait ?? idle, options.Time, stop).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) RunCleanup(() => UnloadIfIdleAsync(feed, timer));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (ObjectDisposedException)
        {
            // disposed meanwhile: the agents stop anyway
        }
        return null;
    }

    /// <summary>
    /// How long an idle session of <paramref name="host"/>'s agent stays loaded: the service's
    /// <see cref="ConductorOptions.UnloadAfter"/>, or the adapter's own shorter time
    /// (<c>gorynych/unloadAfter</c>: Codex, whose loaded threads its own apps cannot write).
    /// </summary>
    TimeSpan IdleTimeOf(AgentHost host) =>
        host.UnloadAfter is { } own && own < options.UnloadAfter ? own : options.UnloadAfter;

    /// <summary>
    /// The idle timer <paramref name="timer"/> of a session ran out: the session is closed in its
    /// agent, unless the timer was stopped since (a client attached, an operation registered) or
    /// something holds it now. Checked under the session's gate, which a client's load takes too.
    /// An agent that sent an update within the idle time is not idle either, even if it marked no
    /// turn of its own (<see cref="AgentTurn"/>): the timer runs again for the rest of that time.
    /// An agent that cannot close sessions keeps it loaded.
    /// </summary>
    async Task UnloadIfIdleAsync(SessionFeed feed, long timer)
    {
        var sessionId = feed.SessionId;
        await feed.LifeGate.WaitAsync(cleanupStop.Token);
        try
        {
            if (feed.IdleTimer != timer || feed.Retired || feed.Users > 0 || feed.Clients().Length > 0) return;
            var idle = agents.TryGetValue(store.Get(sessionId)?.Agent ?? "", out var owner) ? IdleTimeOf(owner) : options.UnloadAfter;
            if (idle < options.CleanupQuietPeriod) idle = options.CleanupQuietPeriod;
            var quiet = options.Time.GetUtcNow() - feed.LastActivity;
            if (quiet < idle)
            {
                StartIdle(sessionId, idle - quiet);
                return;
            }
            var cleanupQuiet = options.Time.GetUtcNow() - feed.LastCleanupActivity;
            if (cleanupQuiet < options.CleanupQuietPeriod)
            {
                StartIdle(sessionId, options.CleanupQuietPeriod - cleanupQuiet);
                return;
            }
            await CloseUnheldAsync(sessionId, host => $"idle with no client for {IdleTimeOf(host)}");
        }
        finally
        {
            feed.LifeGate.Release();
        }
    }

    /// <summary>
    /// Closes, at once rather than after its idle time, a session the service loaded only to ask it
    /// something the person then declined (a question into full access), unless something holds it
    /// now: a client attached, or another operation.
    /// </summary>
    async Task UnloadNowAsync(SessionFeed feed)
    {
        try
        {
            await feed.LifeGate.WaitAsync(cleanupStop.Token);
            try
            {
                if (feed.Retired || feed.Users > 0 || feed.Clients().Length > 0) return;
                feed.StopIdle(); // a timer started when the question let go of it no longer counts
                await CloseUnheldAsync(feed.SessionId, _ => "loaded only for a question the user declined");
            }
            finally
            {
                feed.LifeGate.Release();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ServiceLog.Warn($"{feed.SessionId}: not unloaded after the declined question: {e.Message}");
        }
    }

    /// <summary>Closes a session nothing holds in its agent, if the agent can; under the session's life gate.</summary>
    async Task CloseUnheldAsync(string sessionId, Func<AgentHost, string> why)
    {
        if (feeds.TryGetValue(sessionId, out var feed) && feed.HasBackgroundWork) return;
        if (store.Get(sessionId) is not { } record || !agents.TryGetValue(record.Agent, out var host)) return;
        if (host.RouteOf(sessionId) is not { CanClose: true } on) return;
        NativeIngress.Cursor? position = null;
        if (NativeRuntime && (position = feed?.TakeIdleNativePosition(on)) is null) return;
        if (await CloseInAgentAsync(host, on.Rpc, sessionId, cleanupStop.Token, idle: feed, guardedAt: position))
            ServiceLog.Info($"{record.Agent} {sessionId}: unloaded from its agent, {why(host)}");
    }

    /// <summary>The line before a spawned session's task: the words that follow are the parent's.</summary>
    internal static string SpawnTaskHeader(string parentId, string? assignmentId) =>
        $"[Task from parent session_id {parentId}" + (assignmentId is null ? "" : $" · assignment_id {assignmentId}") + "]\n";

    /// <summary>
    /// What a child is told about its parent's authority, after the spawn task and in every
    /// delegation: the parent acts for the user, its later messages may change the task, and the
    /// user's own prompts in the child win. Permissions are the harness's, so nothing is said of them.
    /// </summary>
    internal const string ParentAuthority =
        "The parent acts for the user within what the user agreed with it in its own session, which you cannot see. " +
        "Its messages may refine, replace or extend your task; follow them as you follow the first one. " +
        "What the user says in this session directly takes precedence.";

    /// <summary>When a child records its assignment's outcome: once, not at every turn's end (#112).</summary>
    internal const string OutcomeOnce =
        "Record the outcome with update_assignment once: completed when the whole task is done, blocked when you cannot " +
        "continue without someone else, failed only when it cannot be done. Finishing a stage or ending a turn is not an outcome.";

    /// <summary>
    /// What a spawned session is told after its task: who started it, how its answer reaches that
    /// session (its final message, reported by itself, and what of it), the ID to ask that session
    /// by, the parent's authority and when to record the outcome. <paramref name="approved"/>: the
    /// user approved the spawn; otherwise they asked for it in their own turn of that session.
    /// </summary>
    internal static string SpawnContext(SessionRecord parent, bool report, bool approved = true) =>
        $"[About this session · started by {Who(parent)} with spawn_session, {(approved ? "approved by the user" : "at the user's request")}]\n" +
        "The task above is the parent's wording, not the user's own words. " + ParentAuthority + "\n" +
        (report
            ? $"Answer in your final message: when your turn ends, Gorynych sends that message to session_id {parent.SessionId} as a " +
              "report by itself. You do not need to send that report with a tool. It includes a bounded preview of your final text " +
              "and a report ID so the parent can use read_report for the retained result. "
            : "Your turns are not reported to that session; use send_message to keep it informed when needed. ") +
        $"To contact it, use send_message with session_id \"{parent.SessionId}\". " + OutcomeOnce;

    // ---------------------------------------------------------------- archive

    /// <summary>
    /// <c>_gorynych/archive {sessionId, archived}</c>, from a client or from the peers server's
    /// <c>archive_session</c> and <c>restore_session</c>: sets the session's archive flag in the
    /// overlay. Idempotent. Only a flag: nothing is closed, cancelled or unloaded, and new
    /// input restores visibility. A change is announced as <c>updated</c> at once and published to the
    /// session's clients as a <c>session_info_update</c> with the flag in <c>_meta</c>. A call
    /// with a peer token also gets <c>text</c> for the agent.
    /// </summary>
    internal async Task<JsonNode?> ArchiveAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var target = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        if (request.Params?["archived"] is not JsonValue flag || !flag.TryGetValue<bool>(out var archived))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "archived is required: true or false");
        string? from = null;
        if ((string?)request.Params?["_meta"]?[GorynychProtocol.MetaPeerToken] is { } token)
            from = peerTokens.TryGetValue(token, out var sid) ? sid : throw new JsonRpcException(JsonRpcException.InvalidRequest, "Unknown peer token");
        SessionUse use;
        try
        {
            use = await UseAsync(target, ct);
        }
        catch (JsonRpcException e) when (from is not null && e.Code == JsonRpcException.ResourceNotFound)
        {
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, archived
                ? $"No session \"{target}\". Pass an exact session_id from list_agents." + ArchivableHint(from)
                : $"No session \"{target}\". Pass an exact session_id from list_agents with include_archived: true." + ArchivedHint(from));
        }
        using (use)
        {
            await archiveGate.WaitAsync(ct);
            SessionRecord record;
            bool changed;
            try { (record, changed) = await SetArchivedLockedAsync(use.Feed, archived); }
            finally { archiveGate.Release(); }
            if (changed) ServiceLog.Info($"{record.Agent} {target}: {(archived ? "archived" : "restored")}{(from is null ? "" : $" by {from}")}");
            if (changed && !archived) { QueueReportDeliveries(target); QueueMailbox(target); }
            var result = new JsonObject();
            if (from is not null) result["text"] = ArchiveText(record, archived, changed, self: from == target);
            return result;
        }
    }

    async Task RestoreForInputAsync(SessionFeed feed, CancellationToken ct)
    {
        if (store.Get(feed.SessionId)?.Archived != true) return;
        await archiveGate.WaitAsync(ct);
        try { await SetArchivedLockedAsync(feed, false); }
        finally { archiveGate.Release(); }
    }

    // Caller holds archiveGate through publication so observers see changes in storage order.
    async Task<(SessionRecord Record, bool Changed)> SetArchivedLockedAsync(SessionFeed feed, bool archived)
    {
        var target = feed.SessionId;
        var record = store.Get(target) is { Deleted: false } now ? now : throw NotFound(target);
        if (record.Archived == archived) return (record, false);
        record = store.Update(target, record.Agent, r => r.Archived = archived) ?? throw NotFound(target);
        var info = new JsonObject
        {
            ["sessionUpdate"] = "session_info_update",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaArchived] = archived },
        };
        // A session the service has never journaled gets its history from its agent at its
        // first load (LoadAsync); a journal holding only this would hide that history.
        await feed.PublishAsync(info, except: null, () => { }, journal: feed.Journal.Count > 0);
        return (record, true);
    }

    /// <summary>What <c>archive_session</c> and <c>restore_session</c> tell the agent: which session, and what it means now.</summary>
    static string ArchiveText(SessionRecord r, bool archived, bool changed, bool self)
    {
        var who = Who(r) + (self ? " (this session)" : "");
        return (archived, changed) switch
        {
            (true, true) => $"Archived {who}. It is now hidden from list_agents and from the user's session list; nothing in it is lost. " +
                "New prompts, messages and child reports bring it back automatically.",
            (true, false) => $"{who} was already archived, so nothing changed. New prompts, messages and child reports bring it back automatically.",
            (false, true) => $"Restored {who}. It is back in list_agents and in the user's session list.",
            (false, false) => $"{who} is not archived, so nothing changed. It is in list_agents and in the user's session list.",
        };
    }

    // ---------------------------------------------------------------- list changes

    /// <summary>
    /// Turns a change of the overlay into <c>_gorynych/sessions_changed</c>, by what clients list:
    /// a session that becomes listed (spawned, a draft's first prompt, found in an agent's list)
    /// is <c>added</c>, one that stops being listed (deleted) is <c>removed</c>, and a listed one
    /// whose title, parent or archive flag changes is <c>updated</c> at once; so is its activity,
    /// throttled. An archived session stays listed for clients that ask for archived ones, so
    /// archiving it is <c>updated</c>, not <c>removed</c>. Drafts are never announced. Runs under
    /// the store's lock, so changes are queued in their order.
    /// </summary>
    void OnRecordChanged(SessionRecord? before, SessionRecord after)
    {
        var listed = before?.Listed ?? false;
        // Discovering an existing workspace on open is local bookkeeping.
        // The adapter list did not acquire a new dialog.
        if (options.NativeSelection is { } discovery && (!listed || !discovery.Contains(after.SessionId))) return;
        if (!listed && after.Listed) AnnounceList(after.SessionId, after.Agent, "added");
        else if (listed && !after.Listed) AnnounceList(after.SessionId, after.Agent, "removed");
        else if (!after.Listed) return;
        else if (before!.Title != after.Title || before.Cwd != after.Cwd || before.ParentSessionId != after.ParentSessionId || before.Archived != after.Archived ||
            before.Hold?.Owner != after.Hold?.Owner)
            AnnounceList(after.SessionId, after.Agent, "updated");
        else if (before.UpdatedAt != after.UpdatedAt) AnnounceActivity(after.SessionId, after.Agent);
    }

    /// <summary>
    /// An adapter's <c>_gorynych/sessions_changed {sessionId, change: "updated"}</c>: a row of its
    /// list changed outside any session (the Codex adapter: another Codex app took the thread or let
    /// it go, <c>gorynych/openElsewhere</c>). Passed on as <c>updated</c> for a session clients list,
    /// so they list it again; the adapter sends it only for a real change. Only from an adapter that
    /// advertises <c>gorynych/sessionsChanged</c>; other changes are not taken. It is no activity, so it
    /// does not hold back the next activity notice (<see cref="AnnounceActivity"/>).
    /// </summary>
    void OnAgentListChanged(AgentHost host, JsonNode? @params)
    {
        if (!host.TellsListChanges || (string?)@params?["sessionId"] is not { } sessionId || (string?)@params?["change"] != "updated") return;
        store.Inspect(sessionId, r => { if (r is { Listed: true } && r.Agent == host.Name) AnnounceList(sessionId, r.Agent, "updated", activity: false); });
    }

    /// <summary>
    /// Queues a notice for every client whose agent scope covers the session. Called under the
    /// store's lock only, which orders the notices; each client sends its own queue
    /// (<see cref="ClientConnection.Notify"/>), so one slow client holds up no other.
    /// </summary>
    /// <param name="activity">Counts for <see cref="AnnounceActivity"/>'s interval; a change that is not about the session's work does not.</param>
    void AnnounceList(string sessionId, string agent, string change, bool activity = true)
    {
        if (!VisibleSession(sessionId)) return;
        coordination?.Machines.LocalChanged();
        if (change == "removed") lastUpdateNotice.TryRemove(sessionId, out _);
        else if (activity) lastUpdateNotice[sessionId] = options.Time.GetTimestamp(); // "added" is news enough for the interval
        foreach (var client in clients.Keys)
        {
            if (client.Init is null || (client.AgentScope is not null && !SameFamily(client.AgentScope, agent))) continue;
            client.Notify(GorynychProtocol.MethodSessionsChanged, new JsonObject { ["sessionId"] = sessionId, ["change"] = change });
        }
    }

    /// <summary>
    /// Announces a new <c>updatedAt</c> at most once per <see cref="ConductorOptions.ActivityNoticeInterval"/>
    /// per session; a change inside the interval is announced at its end. Called under the
    /// store's lock; the announcement at the end takes it again, so it never follows a <c>removed</c>.
    /// Timed by <see cref="ConductorOptions.Time"/>, like the idle timers.
    /// </summary>
    void AnnounceActivity(string sessionId, string agent)
    {
        var interval = options.ActivityNoticeInterval;
        var since = lastUpdateNotice.TryGetValue(sessionId, out var last) ? options.Time.GetElapsedTime(last) : TimeSpan.MaxValue;
        if (since >= interval)
        {
            AnnounceList(sessionId, agent, "updated");
            return;
        }
        if (!trailingUpdateNotice.TryAdd(sessionId, 0)) return;
        _ = Task.Delay(interval - since, options.Time).ContinueWith(delay =>
        {
            trailingUpdateNotice.TryRemove(sessionId, out _);
            store.Inspect(sessionId, r => { if (r is { Listed: true }) AnnounceList(sessionId, agent, "updated"); });
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ---------------------------------------------------------------- reading a session

    /// <summary>A page of a session's history (<see cref="ReadAsync"/>).</summary>
    /// <param name="Live">The session's agent has it loaded now (<c>status: open</c>).</param>
    /// <param name="InProgress">A turn is running.</param>
    /// <param name="Trimmed">The journal has lost its oldest entries.</param>
    internal sealed record SessionRead(SessionRecord Record, bool Live, SessionReader.Page Page, bool InProgress, bool Trimmed);

    /// <summary>A session whose history could not be loaded from its agent.</summary>
    internal sealed class UnreadableException(SessionRecord record, Exception inner) : Exception(inner.Message, inner)
    {
        public SessionRecord Record { get; } = record;
    }

    /// <summary>
    /// Reads a page of a session's history from the service journal; reading never runs a turn. A
    /// session the service has never journaled is loaded in its agent first, which replays its
    /// history into the journal (Kimi), and unloaded again after its idle time when it was loaded only for
    /// this, as after service turns. Reading a Claude session never starts Claude: the service
    /// journals every Claude session from its first prompt, and the Claude adapter cannot load one
    /// (learning that may start the in-process adapter, which starts no claude process).
    /// </summary>
    /// <exception cref="SessionReader.UnknownCursorException">The cursor names no message of the session.</exception>
    internal async Task<SessionRead> ReadAsync(string sessionId, string? cursor, int limit, bool thoughts, int? budget, CancellationToken ct, SessionOpenTiming? timing = null)
    {
        using var use = await UseAsync(sessionId, ct, timing: timing); // its end starts the idle timer of a session loaded for this
        var feed = use.Feed;
        var host = HostOf(use.Record);
        if (feed.PendingJournalRepair is not null) throw new UnreadableException(use.Record, SessionFeed.RecoveryUnavailable());
        if (!feed.Journal.HasTurns && !host.IsLive(sessionId))
        {
            try { await LoadHistoryAsync(use, ct, timing); }
            catch (Exception e) when (e is JsonRpcException or IOException) { throw new UnreadableException(use.Record, e); }
        }
        using var journal = timing?.Measure(OpenPhase.Journal);
        var page = SessionReader.Read(feed.Journal.ReadAll().Where(u => !SubagentRouting.IsPreview(u)).ToList(), cursor, limit, thoughts, budget, use.Record.Agent);
        return new SessionRead(store.Get(sessionId) ?? use.Record, host.IsLive(sessionId), page, feed.TurnGate.CurrentCount == 0, feed.Journal.Trimmed);
    }

    /// <summary>
    /// Loads a session the journal has no turn of in its agent, journaling the agent's replay; it
    /// is unloaded again after its idle timer, like a session woken for service turns. Does nothing
    /// when the agent cannot load sessions (Claude), or the session was loaded meanwhile.
    /// </summary>
    async Task LoadHistoryAsync(SessionUse use, CancellationToken ct, SessionOpenTiming? timing)
    {
        var record = use.Record;
        var host = HostOf(record);
        try { await host.GetAsync(ct, timing); }
        catch
        {
            timing?.BeginImport(use.Feed);
            throw;
        }
        if (!host.CanLoad) return;
        timing?.BeginImport(use.Feed);
        using (timing?.Measure(OpenPhase.Queue)) await host.AwaitHostOfAsync(record, ct);
        using (timing?.Measure(OpenPhase.Queue)) await use.Feed.OpenGate.WaitAsync(ct);
        try
        {
            timing?.ObserveLive(host.IsLive(record.SessionId));
            if (host.IsLive(record.SessionId) || use.Feed.Journal.HasTurns) return;
            var rpc = await host.OpenTargetAsync(record.SessionId, ct, timing);
            try
            {
                await OpenAsync(host, rpc, record, ct, forceLoad: true, timing: timing);
                if (timing is null) ServiceLog.Info($"{host.Name}: loaded {record.SessionId} to read its history");
            }
            finally
            {
                host.DoneOpening(rpc);
            }
        }
        finally
        {
            use.Feed.OpenGate.Release();
        }
    }

    /// <summary><c>_gorynych/read {sessionId, cursor?, limit?, thoughts?}</c> → <c>{updates, nextCursor?, total, inProgress, trimmed}</c>.</summary>
    internal async Task<JsonNode?> ReadMethodAsync(JsonRpcRequest request, CancellationToken ct, SessionOpenTiming timing, bool takesSubagents)
    {
        var sessionId = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        var cursor = (string?)request.Params?["cursor"];
        var limit = request.Params?["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : SessionReader.DefaultLimit;
        var thoughts = request.Params?["thoughts"] is JsonValue t && t.TryGetValue<bool>(out var b) && b;
        SessionRead read;
        try
        {
            read = await ReadAsync(sessionId, cursor, limit, thoughts, budget: null, ct, timing);
        }
        catch (SessionReader.UnknownCursorException e)
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, $"Session {sessionId} has no message \"{e.Cursor}\".");
        }
        catch (UnreadableException e)
        {
            throw e.InnerException as JsonRpcException ?? new JsonRpcException(JsonRpcException.InternalError, e.Message);
        }
        var result = new JsonObject
        {
            ["updates"] = read.Page.Project(sessionId, takesSubagents),
            ["total"] = read.Page.Total,
            ["inProgress"] = read.InProgress,
            ["trimmed"] = read.Trimmed,
        };
        if (read.Page.NextCursor is { } next) result["nextCursor"] = next;
        timing.PageReady(read.Page.Updates.Count);
        return result;
    }

    /// <summary>What an agent outside Gorynych is told for a session ID that names no session.</summary>
    internal string UnknownToOutside(string target) =>
        $"No session \"{target}\". Pass an exact session_id from list_sessions." + Hint(" Sessions in Gorynych:",
            WithHistory().Where(c => !c.Record.Archived).Select(c => c.Record), self: "",
            "\n- and more: list_sessions shows them all", " There is no session in Gorynych now.");

    /// <summary>
    /// How a message the service puts in front of an agent names a session: its exact ID, labelled
    /// <c>session_id</c> so the agent can pass it to <c>send_message</c>, then its agent and title.
    /// </summary>
    internal static string Who(SessionRecord r) =>
        $"session_id {r.SessionId} ({r.Agent}" + (r.Title is { Length: > 0 } title ? $", \"{Shorten(title).Replace('"', '\'')}\"" : "") + ")";

    /// <summary>The sessions with history, open ones first, then the newest.</summary>
    IEnumerable<(SessionRecord Record, bool Live)> WithHistory() => store.All()
        .Where(HasHistory)
        .Select(r => (Record: r, Live: agents.TryGetValue(r.Agent, out var host) && host.IsLive(r.SessionId)))
        .OrderByDescending(c => c.Live).ThenByDescending(c => c.Record.UpdatedAt);

    /// <summary>
    /// The sessions <paramref name="self"/> lists with <c>list_agents</c>: the others with history,
    /// archived ones only when requested (<c>send_message</c> reaches those too).
    /// </summary>
    IEnumerable<(SessionRecord Record, bool Live)> Askable(string? self, bool includeArchived = false) =>
        WithHistory().Where(c => c.Record.SessionId != self && (includeArchived || !c.Record.Archived));

    /// <summary>For <c>archive_session</c>'s error: the sessions it can archive, the caller's own first.</summary>
    string ArchivableHint(string self) => Hint(" Sessions you can archive:",
        WithHistory().Where(c => !c.Record.Archived).OrderByDescending(c => c.Record.SessionId == self).Select(c => c.Record), self,
        "\n- and more: list_agents shows them all", " There is no session to archive now.");

    /// <summary>For <c>restore_session</c>'s error: the archived sessions.</summary>
    string ArchivedHint(string self) => Hint(" Archived sessions:", WithHistory().Where(c => c.Record.Archived).Select(c => c.Record), self,
        "\n- and more: list_agents with include_archived: true shows them all", " No session is archived now.");

    static string Hint(string label, IEnumerable<SessionRecord> candidates, string self, string more, string none)
    {
        const int Shown = 5;
        var list = candidates.Take(Shown + 1).ToList();
        if (list.Count == 0) return none;
        var hint = new StringBuilder(label);
        foreach (var r in list.Take(Shown)) hint.Append("\n- ").Append(Who(r)).Append(r.SessionId == self ? " (this session)" : "");
        if (list.Count > Shown) hint.Append(more);
        return hint.ToString();
    }

    /// <summary>
    /// The option to choose for a pre-allowed gorynych tool, or null to ask the person. A request that
    /// names its tool call by ID alone, as ACP allows, is matched by the title the call was published with.
    /// </summary>
    static string? PreAllowed(string agent, JsonNode? @params, SessionFeed feed)
    {
        if (AcpJson.FromNode<RequestPermissionRequest>(@params) is not { } request) return null;
        var call = @params?["toolCall"] as JsonObject;
        var recorded = feed.ToolIdentity(request.ToolCall.ToolCallId);
        var title = request.ToolCall.Title ?? (string?)recorded?["title"];
        if (agent is "claude-acp" or "codex-acp")
        {
            var suppliedIdentity = agent == "claude-acp" ? (call?["_meta"] as JsonObject)?.ContainsKey("claudeCode") == true : call?.ContainsKey("rawInput") == true;
            if (!IsPreAllowedPeer(agent, title, suppliedIdentity ? call : recorded)) return null;
        }
        else if (!IsPreAllowedPeer(agent, title, call)) return null;
        return (request.Options.FirstOrDefault(o => o.Kind == PermissionOptionKind.AllowOnce)
            ?? request.Options.FirstOrDefault(o => o.Kind.Value.StartsWith("allow", StringComparison.Ordinal)))?.OptionId;
    }

    internal static bool IsPreAllowedPeer(string agent, string? title, JsonNode? call)
    {
        if (agent is not ("claude-acp" or "codex-acp")) return title is not null && PreAllowedTools.Contains(title);
        const string prefix = "gorynych: ";
        if (title is null || !title.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var name = "mcp__gorynych__" + title[prefix.Length..];
        if (!PreAllowedTools.Contains(name)) return false;
        if (agent == "claude-acp")
            return (call?["_meta"] as JsonObject)?["claudeCode"] is JsonObject claude && Text(claude["toolName"]) == name;
        return call?["rawInput"] is JsonObject input && Text(input["server"]) == "gorynych" &&
            Text(input["tool"]) is { } tool && "mcp__gorynych__" + tool == name;

        static string? Text(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>
    /// <c>_gorynych/peers {token, includeArchived?}</c>: the sessions the session behind <c>token</c>
    /// can ask; archived ones only with <c>includeArchived</c>, and then every entry says whether it is.
    /// Each entry's <c>status</c> uses the words of ACP's session-status RFD: <c>open</c> when its agent
    /// has it loaded now, <c>saved</c> when it does not (a question starts it, and it is unloaded again after its idle time).
    /// <c>caller</c> names the session behind the token as <see cref="Who"/> does, since the list
    /// leaves it out and an agent does not know its own ID otherwise. Without <c>includeArchived</c>,
    /// <c>hiddenArchived</c> counts the archived sessions the list would otherwise show (never the caller).
    /// </summary>
    internal Task<JsonObject> PeersAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (request.Params?["discoverOptions"] is JsonValue discover && discover.TryGetValue<bool>(out var enabled) && enabled)
            return DiscoverOptionsAsync(request.Params.AsObject(), ct);
        if ((bool?)request.Params?["offeredOnly"] == true)
            return Task.FromResult(new JsonObject { ["offeredAgents"] = new JsonArray(OfferedAgents.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) });
        var token = (string?)request.Params?["token"];
        var self = token is not null && peerTokens.TryGetValue(token, out var sid) ? sid : null;
        var includeArchived = request.Params?["includeArchived"] is JsonValue all && all.TryGetValue<bool>(out var include) && include;
        return (bool?)request.Params?["paged"] == true
            ? PeerPageAsync(self, includeArchived, (string?)request.Params?["query"], (string?)request.Params?["cursor"], ct)
            : PeerListAsync(self, includeArchived, ct);
    }

    internal async Task<JsonObject> PeerPageAsync(string? self, bool includeArchived, string? query, string? cursor, CancellationToken ct) =>
        PeerListing.Page(await PeerListAsync(self, includeArchived, ct), query, cursor, includeArchived);

    /// <summary>
    /// The list of <see cref="PeersAsync"/>; for an agent outside Gorynych (no <paramref name="self"/>)
    /// every session with history. A session another app has open, as its running agent says now
    /// (<c>_gorynych/open_elsewhere</c>), has <c>open_elsewhere</c>: it cannot be asked until it is
    /// closed there. An agent that is not running is not started for it, and its sessions show none.
    /// </summary>
    internal async Task<JsonObject> PeerListAsync(string? self, bool includeArchived, CancellationToken ct)
    {
        var sessions = new JsonArray();
        var askable = Askable(self, includeArchived).ToList();
        var elsewhere = await OpenElsewhereAsync(askable.Select(c => c.Record), ct);
        foreach (var (r, live) in askable)
        {
            var entry = new JsonObject
            {
                ["session_id"] = r.SessionId,
                ["agent"] = r.Agent,
                ["title"] = r.Title,
                ["cwd"] = FolderPath.Normalize(r.Cwd),
                ["status"] = r.Hold?.Owner == "user" ? "held (stopped by the user)" : r.Hold?.Owner == "parent" ? "held (stopped by its parent)" : live ? "open" : "saved",
                ["updated_at"] = r.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["parent_session_id"] = r.ParentSessionId,
            };
            if (includeArchived) entry["archived"] = r.Archived;
            if (elsewhere.TryGetValue(r.SessionId, out var holder)) entry["open_elsewhere"] = OpenElsewhereText(holder);
            sessions.Add((JsonNode)entry);
        }
        var result = new JsonObject { ["sessions"] = sessions };
        result["remoteMachines"] = machinePeers.Directories();
        if (self is not null && store.Get(self) is { } caller)
        {
            result["caller"] = Who(caller);
            // The list leaves the caller out, so a spawned session would not find its parent there.
            if (caller.ParentSessionId is { } parentId && store.Get(parentId) is { Deleted: false } parent) result["callerParent"] = Who(parent);
        }
        if (!includeArchived) result["hiddenArchived"] = Askable(self, includeArchived: true).Count(c => c.Record.Archived);
        return result;
    }

    internal JsonObject PeerSessions(JsonNode? parameters)
    {
        var cursor = (string?)parameters?["cursor"];
        var offset = DecodeCursor(cursor);
        var entries = store.All().Where(r => HasHistory(r) && !r.Archived)
            .Select(r => (Record: r, Live: agents.TryGetValue(r.Agent, out var host) && host.IsLive(r.SessionId)))
            .OrderByDescending(r => r.Live).ThenByDescending(r => r.Record.UpdatedAt)
            .ThenBy(r => r.Record.SessionId, StringComparer.Ordinal).ToList();
        var rows = new JsonArray();
        foreach (var (record, live) in entries.Skip(offset).Take(options.ListPageSize))
            rows.Add((JsonNode)new JsonObject { ["session_id"] = record.SessionId, ["agent"] = record.Agent,
                ["title"] = record.Title, ["cwd"] = FolderPath.Normalize(record.Cwd), ["status"] = record.Hold?.Owner == "user" ? "held (stopped by the user)" : record.Hold?.Owner == "parent" ? "held (stopped by its parent)" : live ? "open" : "saved",
                ["updated_at"] = record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), ["parent"] = record.ParentSessionId });
        return new JsonObject { ["sessions"] = rows, ["nextCursor"] = offset + rows.Count < entries.Count ? EncodeCursor(offset + rows.Count) : null };
    }

    /// <summary>What a session list tells an agent about a session another app has open.</summary>
    internal static string OpenElsewhereText(string holder) => $"{holder} has it open; it cannot be asked until it is closed there";

    /// <summary>
    /// Which of these sessions another app has open now, as their agents say: only agents that run
    /// (none is started for a list) and take <c>_gorynych/open_elsewhere</c>. A hint, so any failure
    /// of an agent is "not known" and the list goes on. Briefly bounded, so a slow agent does not hold it up.
    /// </summary>
    async Task<Dictionary<string, string>> OpenElsewhereAsync(IEnumerable<SessionRecord> records, CancellationToken ct)
    {
        var held = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in records.GroupBy(r => r.Agent))
        {
            if (!agents.TryGetValue(group.Key, out var host) || !host.TellsOpenElsewhere || host.Running is not { } rpc) continue;
            try
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(TimeSpan.FromSeconds(5));
                var answer = await rpc.SendRequestAsync(GorynychProtocol.MethodOpenElsewhere,
                    new JsonObject { ["sessionIds"] = new JsonArray(group.Select(r => (JsonNode)r.SessionId).ToArray()) }, bounded.Token);
                foreach (var (id, holder) in answer?["sessions"] as JsonObject ?? [])
                    // One open in another host of this service's (a stale one during an update) is not
                    // elsewhere, unless it is open there for reading only, held by another app.
                    if (holder is JsonValue v && v.TryGetValue<string>(out var name) && name.Length > 0
                        && (!host.IsLive(id) || feeds.TryGetValue(id, out var feed) && feed.ReadOnly is not null)) held[id] = name;
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                ServiceLog.Warn($"{host.Name}: could not tell which sessions are open elsewhere: {e.Message}");
            }
        }
        return held;
    }

    static string NewToken() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    void BindToken(string token, string sessionId)
    {
        peerTokens[token] = sessionId;
        sessionTokens[sessionId] = token;
    }

    /// <summary>
    /// The peers server for a session being opened, with its token, which the overlay keeps: the
    /// agent may hold it longer than this service runs (in a host, across a restart).
    /// </summary>
    // A live binding is intentionally not reconstructed from the host's session list. The
    // native process may still hold a client-supplied server after reconnect or resume.
    readonly ConcurrentDictionary<string, JsonRpcConnection> managedPeerRoutes = new(StringComparer.Ordinal);

    static bool HasClientPeerServer(IEnumerable<McpServer>? servers) => servers?.Any(server => server switch
    {
        McpServerStdio stdio => stdio.Name == PeersServer.ServerName,
        McpServerHttp http => http.Name == PeersServer.ServerName,
        McpServerSse sse => sse.Name == PeersServer.ServerName,
        McpServer.Unknown => true, // an unknown server form cannot establish exclusive ownership
        _ => true,
    }) == true;

    bool ManagedPeerRoute(string sessionId, JsonRpcConnection rpc) =>
        options.PeerServerCommand is { Count: > 0 } && managedPeerRoutes.TryGetValue(sessionId, out var bound) &&
        ReferenceEquals(bound, rpc) && !rpc.IsClosed;

    List<McpServer> PeersFor(string sessionId, List<McpServer>? clientServers = null)
    {
        managedPeerRoutes.TryRemove(sessionId, out _); // load/resume may reuse an existing native process

        var token = sessionTokens.GetOrAdd(sessionId, _ => NewToken());
        peerTokens[token] = sessionId;
        if (store.Get(sessionId) is { } record && record.PeerToken != token)
            store.Update(sessionId, record.Agent, r => r.PeerToken = token);
        var recordForPeer = store.Get(sessionId);
        var host = recordForPeer is null ? null : HostOf(recordForPeer);
        var rpc = host?.RouteOf(sessionId)?.Rpc;
        return WithPeers(clientServers ?? [], token, host is not null && rpc is not null && PeerProofSupported(host, rpc));
    }

    bool PeerProofSupported(AgentHost host, JsonRpcConnection rpc) =>
        (options.PeerTurnReplies || options.TestPeerTurnRouting) && (host.Name is "claude" or "codex" or "claude-acp" or "omp") && !rpc.IsClosed &&
        host.Links.Any(link => link.Rpc == rpc && link.Info.Meta?[GorynychProtocol.CapHostPeerTerminal] is JsonValue cap &&
            cap.TryGetValue<bool>(out var supported) && supported);

    /// <summary>
    /// The service's instructions for the peer tools as an ACP <c>systemPrompt</c> in append mode,
    /// for an agent that advertises <c>sessionCapabilities.systemPrompt</c> and a session that gets
    /// the peers server; null otherwise. ACP agents need not keep it, so the service sends it on
    /// every <c>session/new</c>, <c>session/load</c> and <c>session/resume</c>.
    /// </summary>
    SystemPrompt? SystemPromptFor(AgentHost host) =>
        host.TakesSystemPrompt && options.PeerServerCommand is { Count: > 0 }
            ? new SystemPrompt { Mode = SystemPromptMode.Append, Content = [new TextContent { Text = PeersServer.SystemPrompt }] }
            : null;

    JsonObject? PeerMetaFor(AgentHost host, JsonObject? meta) =>
        UpstreamAcp.AddPeerTools(host.Name, meta);

    /// <summary>
    /// The service does not advertise <c>sessionCapabilities.systemPrompt</c> to its clients yet, so a
    /// client must not send one; it cannot apply one either, which ACP says to answer with an error
    /// instead of opening the session.
    /// </summary>
    static void RefuseSystemPrompt(SystemPrompt? systemPrompt)
    {
        if (systemPrompt is not null)
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                "Gorynych does not take systemPrompt from clients: it does not advertise sessionCapabilities.systemPrompt.");
    }

    /// <summary>Adds the peers MCP server, unless the client already brought one with that name.</summary>
    List<McpServer> WithPeers(List<McpServer>? servers, string token, bool peerProof)
    {
        var list = servers is null ? [] : new List<McpServer>(servers);
        if (options.PeerServerCommand is not { Count: > 0 } command) return list;
        if (list.OfType<McpServerStdio>().Any(s => s.Name == PeersServer.ServerName)) return list;
        list.Add(new McpServerStdio
        {
            Name = PeersServer.ServerName,
            Command = command[0],
            Args = [.. command.Skip(1).Where(arg => arg != "--peer-turn-replies" || peerProof), .. (options.OfferedAgents is null ? Array.Empty<string>() : new[] { "--agents", string.Join(",", OfferedAgents) }), "--token", token],
            Env = [],
        });
        return list;
    }

    // A small snapshot that never opens feeds or initiates report recovery.
    internal JsonObject DoctorStatus() => new()
    {
        ["serviceId"] = options.ServiceId,
        ["processId"] = Environment.ProcessId,
        ["processPath"] = Environment.ProcessPath,
        ["dataDirectory"] = options.DataDirectory,
        ["version"] = HostGeneration.ThisBuild.Split('+')[0],
        ["build"] = HostGeneration.ThisBuild,
    };

    JsonObject StatusMetadata()
    {
        JsonObject meta = new() { ["gorynych/serviceSettings"] = options.ServiceSettings?.DeepClone() };
        if (NativeCatalog)
        {
            var status = options.NativePeers?.Status();
            meta["gorynych/nativeSessions"] = new JsonObject
            {
                ["archive"] = NativeArchiveAvailable,
                ["peers"] = status.HasValue ? "on" : options.NativePeersRequested ? "unavailable" : "off",
                ["openings"] = status?.Openings, ["pending"] = status?.Pending,
                ["inFlight"] = status?.InFlight, ["uncertain"] = status?.Uncertain,
                ["held"] = status?.Held, ["rejected"] = status?.Rejected,
            };
        }
        if (coordination is not null)
        {
            meta["gorynych/reportRecovery"] = ReportRecoveryStatus();
            meta["gorynych/reportDelivery"] = ReportDeliveryStatus();
        }
        return meta;
    }

    internal JsonObject Status() => new()
    {
        ["serviceId"] = options.ServiceId,
        ["processId"] = Environment.ProcessId,
        ["processPath"] = Environment.ProcessPath,
        ["processStartedAt"] = AgentHost.ProcessStartedAt(Environment.ProcessId),
        ["version"] = HostGeneration.ThisBuild.Split('+')[0],
        ["dataDirectory"] = options.DataDirectory,
        ["dataFolderOpen"] = options.DataFolderOpen,
        ["clients"] = clients.Count,
        ["sessions"] = NativeRuntime ? store.All().Count(r => VisibleSession(r.SessionId)) : store.All().Count,
        ["pendingRequests"] = feeds.Values.Sum(f => VisibleSession(f.SessionId) ? f.PendingRequests : 0),
        ["restarting"] = draining,
        ["hosts"] = options.Hosts is not null,
        ["build"] = HostGeneration.ThisBuild,
        ["maintenance"] = MaintenanceStatus(),
        ["_meta"] = StatusMetadata(),
        ["agents"] = new JsonArray(agents.Values.Select(a => (JsonNode)a.Describe(s => !removed.ContainsKey(s) && Feed(s).TurnRunning, WhyNotMoved)).ToArray()),
        ["sessionDetails"] = SessionStatus(),
        ["ahp"] = AhpStatus?.Invoke(),
        ["machinePeers"] = coordination?.Machines.Status(),
    };

    /// <summary>
    /// The live sessions and their blockers, for <c>_gorynych/status</c>: every loaded session, and
    /// every one the overlay says waits in a host, with its activity and what a safe stop would name.
    /// </summary>
    JsonArray SessionStatus()
    {
        var rows = new List<(string SessionId, JsonObject Row)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feed in feeds.Values)
        {
            if (feed.Retired || !VisibleSession(feed.SessionId) || store.Get(feed.SessionId) is not { Deleted: false } record) continue;
            seen.Add(record.SessionId);
            rows.Add((record.SessionId, SessionRow(record, feed)));
        }
        foreach (var record in store.All())
        {
            if (record.Deleted || !VisibleSession(record.SessionId) || seen.Contains(record.SessionId)) continue;
            if (record.HostOf is null && record.HostPrompts is not { Count: > 0 }) continue;
            rows.Add((record.SessionId, new JsonObject
            {
                ["sessionId"] = record.SessionId, ["agent"] = record.Agent, ["title"] = record.Title,
                ["state"] = "idle", ["open"] = true, ["hostId"] = record.HostOf,
                ["turnRunning"] = false, ["pendingRequests"] = 0, ["users"] = 0,
                ["promptsOnTheirWay"] = 0, ["agentTurn"] = false, ["blockers"] = new JsonArray(),
            }));
        }
        rows.Sort((a, b) => string.CompareOrdinal(a.SessionId, b.SessionId));
        return new JsonArray(rows.Select(r => (JsonNode)r.Row).ToArray());
    }

    JsonObject SessionRow(SessionRecord record, SessionFeed feed)
    {
        var reasons = new List<string>();
        if (feed.TurnRunning) reasons.Add("a turn is running");
        if (feed.PromptsInProgress().Length > 0) reasons.Add("a prompt is queued or running");
        if (feed.PromptsOnTheirWay > 0) reasons.Add("a prompt is on its way to the agent");
        if (feed.PendingRequests > 0) reasons.Add("an approval or form waits for an answer");
        if (feed.Asking > 0) reasons.Add("an approval or form is open; new prompts can run when the agent turn is idle");
        if (feed.HasSteeringInFlight) reasons.Add("a steer is on its way");
        if (feed.Adopted is not null) reasons.Add("a turn adopted from a host is running");
        if (feed.Users > 0 && reasons.Count == 0) reasons.Add("an operation is in progress");
        var activity = NativeCatalog ? feed.NativeActivity() : default;
        if (activity.Foreground) reasons.Add("the native agent has a foreground turn");
        if (activity.Background) reasons.Add("the native agent has background work");
        var state = NativeCatalog ? activity.State : feed.Activity.Snapshot()["state"]?.GetValue<string>() ?? "idle";
        return new JsonObject
        {
            ["sessionId"] = record.SessionId,
            ["agent"] = record.Agent,
            ["title"] = record.Title,
            ["state"] = state,
            ["open"] = agents.TryGetValue(record.Agent, out var host) && host.IsLive(record.SessionId),
            ["hostId"] = agents.TryGetValue(record.Agent, out var owner) ? owner.RouteOf(record.SessionId)?.HostId : null,
            ["turnRunning"] = feed.TurnRunning || activity.Foreground,
            ["pendingRequests"] = feed.PendingRequests,
            ["users"] = feed.Users,
            ["promptsOnTheirWay"] = feed.PromptsOnTheirWay,
            ["agentTurn"] = feed.AgentTurnRunning || activity.Foreground,
            ["draft"] = record.Draft,
            ["blockers"] = new JsonArray(reasons.Select(r => (JsonNode)r).ToArray()),
        };
    }

    /// <summary>The AHP face's state for <c>_gorynych/status</c> (its port, or why it is off); null without the face.</summary>
    internal Func<JsonObject>? AhpStatus { get; set; }

    static string? FirstText(IEnumerable<ContentBlock> blocks) =>
        blocks.OfType<TextContent>().Select(t => t.Text).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

    static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 80 ? line : Cut(line, 79) + "…";
    }

    /// <summary>At most the first <paramref name="length"/> characters, without splitting a surrogate pair.</summary>
    static string Cut(string text, int length)
    {
        if (text.Length <= length) return text;
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)].TrimEnd();
    }

    static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    static int DecodeCursor(string? cursor)
    {
        if (cursor is null) return 0;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return text.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(text[2..], out var n) && n >= 0 ? n : 0;
        }
        catch (FormatException)
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid cursor");
        }
    }

    static string EncodeCursor(int offset) => Convert.ToBase64String(Encoding.UTF8.GetBytes("o:" + offset));

    int disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (coordination is not null) await machinePeers.DisposeAsync();
        lock (restartGate) cleanupStop.Cancel();
        try { await Task.WhenAll(autoTitleTasks.Keys).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception e) { ServiceLog.Warn($"generated titles at exit: {e.Message}"); }
        try { await Task.WhenAll(cleanups.Keys).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) { ServiceLog.Warn($"cleanup at exit: {e.Message}"); }
        // No host is taken from now on, and those in the middle of their handshake are taken or not
        // first: one taken after the instances are let go of would stay connected to this conductor.
        if (options.BeforeStoppingAgentsForTests is { } beforeStop) await beforeStop();
        await Task.WhenAll(agents.Values.Select(h => h.CloseAsync()));
        // Where each session is open, before the instances are let go of.
        var openIn = new Dictionary<string, HostLink>(StringComparer.Ordinal);
        foreach (var host in agents.Values)
            foreach (var link in host.Links.Where(l => l.HostId is not null))
                foreach (var sessionId in host.SessionsOf(link))
                    openIn[sessionId] = link;
        foreach (var host in agents.Values)
            try { await host.DisposeAsync(); }
            catch (Exception e) { ServiceLog.Warn($"{host.Name}: stop failed: {e.Message}"); }
        if (options.Hosts is null)
            foreach (var session in localNativeReports.Keys)
                if (feeds.TryGetValue(session, out var feed))
                    EndLocalNativeReport(feed, interrupted: true, cancelOrigin: feed.AgentTurnCancelOrigin, shutdown: true);
        // What each session took from its host, journaled or not, for the next service: the hosts'
        // connections are closed, so nothing more comes (SessionFeed.HostCursor).
        // For a restart, the turns that go on in the hosts too, so the next one can end those that no
        // host brings back (SettleHostPromptsAsync).
        if (options.Hosts is not null && !NativeRuntime)
            foreach (var feed in feeds.Values)
            {
                if (feed.Retired || store.Get(feed.SessionId) is not { } record) continue;
                var seen = feed.LastTakenFromHost ?? record.HostSeen;
                var others = feed.OtherHostCursors(seen);
                // Kept before and not settled in this run (no host of the adapter came), and those that
                // reached a host in this run; but none whose end is marked. A shutdown stops the hosts,
                // so its turns end there: those that left no mark are ended by the next service.
                List<string>? left = [.. (record.HostPrompts ?? []).Concat(feed.HandedPromptIds())
                    .Distinct(StringComparer.Ordinal).Where(p => !feed.HasEndMark(p))];
                if (left is { Count: 0 }) left = null;
                // And the host it is open in, which the next service waits for before it opens it anywhere else.
                var hostOf = openIn.TryGetValue(feed.SessionId, out var link) ? link.HostId : left is null ? null : record.HostOf;
                var hostSlot = link is not null ? link.Slot : left is null ? null : record.HostSlot;
                var checkpoint = options.VerifyHostJournalForTests && !feed.NativeHistoryOnly && seen is not null
                    ? feed.CheckpointForRestart(record.JournalCheckpoint) : record.JournalCheckpoint;
                if (record.JournalCheckpoint != checkpoint || record.HostSeen != seen || !SameList(record.OtherHostSeen, others) ||
                    !SameList(record.HostPrompts, left) || record.HostOf != hostOf || record.HostSlot != hostSlot)
                    store.Update(feed.SessionId, record.Agent, r =>
                    {
                        r.JournalCheckpoint = checkpoint;
                        r.HostSeen = seen;
                        r.OtherHostSeen = others;
                        r.HostPrompts = left;
                        r.HostOf = hostOf;
                        r.HostSlot = hostSlot;
                    });
            }
        if (coordination is not null) await StopMailboxAsync();
        if (!NativeRuntime && options.SessionCleanExit is { } markClean)
        {
            try { store.FlushDurable(); markClean(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { ServiceLog.Warn($"sessions: could not mark a clean shutdown: {error.Message}"); }
        }
        else if (!NativeRuntime) store.Flush();
        shutdown.Dispose();
        cleanupStop.Dispose();
    }
}
