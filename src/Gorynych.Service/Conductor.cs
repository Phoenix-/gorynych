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

namespace Gorynych.Service;

public sealed class ConductorOptions
{
    internal JsonObject? ServiceSettings { get; init; }
    public required string DataDirectory { get; init; }
    public required string ServiceId { get; init; }
    internal string MachineName { get; init; } = Environment.MachineName;
    internal TimeSpan MachineRetryWindow { get; init; } = TimeSpan.FromSeconds(30);
    internal Func<Task>? MachineAcceptedForTests { get; init; }
    internal Action<string>? MachineResultLogForTests { get; init; }
    internal Func<Task>? BeforeStoppingAgentsForTests { get; init; }
    public string? DefaultAgent { get; init; }
    public IReadOnlyCollection<string>? OfferedAgents { get; init; }
    internal (string Project, string Group, string Instance)? CompletionConfiguration { get; init; }
    internal bool CompletionAuto { get; init; }
    internal bool TestPeerTurnRouting { get; init; }
    internal bool PeerTurnReplies { get; init; }
    internal Func<bool>? DeferPeerAdmissionForTests { get; init; }
    internal TimeSpan CompletionAutoSweepInterval { get; init; } = TimeSpan.FromSeconds(15);
    internal (string Project, string Group, string Instance)? CompletionObservationConfiguration { get; init; }
    internal string? TestCompletionLedgerPath { get; init; }
    internal TimeSpan? TestCompletionObservationTimeout { get; init; }

    /// <summary>
    /// Per-agent choices for new sessions, from <c>session-defaults.json</c> in the data folder.
    /// They are applied after <c>session/new</c> and before a spawn's first prompt, never when an
    /// existing session is loaded or resumed. Null means none.
    /// </summary>
    internal SessionDefaults? SessionDefaults { get; init; }
    public int JournalMaxEntries { get; init; } = 5000;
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
    /// While an agent outside Gorynych waits for an answer, how often it gets a progress
    /// notification at the latest, so its host does not take the call for idle.
    /// </summary>
    public TimeSpan OutsideProgressInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After a restart, how long an asker that comes back for an answer (<c>gorynych/reclaim</c>), or a
    /// reply to a question an earlier service asked, waits for the host answering it to come back:
    /// hosts dial the next service within a second or two of its start.
    /// </summary>
    public TimeSpan ReclaimWait { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long an answer no asker came back for is kept (<c>gorynych/reclaim</c>).</summary>
    public TimeSpan ReclaimKeep { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often the answers kept past <see cref="ReclaimKeep"/> are looked for and dropped.</summary>
    public TimeSpan ReclaimSweep { get; init; } = TimeSpan.FromMinutes(1);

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
    readonly Dictionary<string, AgentHost> agents = new(StringComparer.Ordinal);
    readonly SessionStore store;
    readonly UiMetadataStore uiMetadata;
    readonly (string Project, string Group, string Instance)? completionScope;
    readonly (string Project, string Group, string Instance)? completionObservationScope;
    internal bool CompletionScopeIsCurrent
    {
        get
        {
            if (completionScope is not { } scope) return false;
            try { return uiMetadata.GroupForInstance(scope.Instance) is not null; }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.Text.Json.JsonException) { return false; }
        }
    }
    internal UiMetadataStore UiMetadata => uiMetadata;
    readonly SemaphoreSlim uiMetadataGate = new(1, 1);
    const string AttributesKey = GorynychProtocol.MetaAttributes;
    readonly string journalDirectory;
    readonly ConcurrentDictionary<string, SessionFeed> feeds = new(StringComparer.Ordinal);
    readonly SubagentRouting subagents = new();
    internal bool AcpV2Enabled => options.AcpV2;
    internal long PromptCancelEpoch(string sessionId) =>
        feeds.TryGetValue(sessionId, out var feed) ? feed.PromptCancelEpoch : 0;

    internal void CancelV2Prompts(string sessionId)
    {
        if (feeds.TryGetValue(sessionId, out var feed)) feed.CancelV2Prompts();
    }
    readonly ConcurrentDictionary<ClientConnection, byte> clients = new();
    readonly MachinePeers machinePeers;
    internal string MachineName => options.MachineName;
    internal string? AddMachinePeer(string name, ClientConnection connection) => machinePeers.Accept(name, connection);
    internal void RemoveMachinePeer(string name, ClientConnection connection) => machinePeers.Disconnected(name, connection);
    internal void PeerConnected(string name, JsonRpcConnection rpc) => machinePeers.BindIncoming(name, rpc);
    internal void PeerDirectoryChanged(string name, JsonRpcConnection rpc) => machinePeers.DirectoryChanged(name, rpc);
    readonly string activityEpoch = Guid.NewGuid().ToString("N");

    void ActivityChanged(string sessionId, JsonObject snapshot)
    {
        if (removed.ContainsKey(sessionId) || store.Get(sessionId) is not { } record) return;
        machinePeers?.LocalChanged();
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
    readonly ConcurrentDictionary<string, PendingOpinion> pendingOpinions = new(StringComparer.Ordinal); // message_id -> request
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
    // askId -> a question an asker named: one this service asks (Own), or one an earlier service asked that a host answers or answered
    readonly ConcurrentDictionary<string, Reclaim> reclaims = new(StringComparer.Ordinal);
    readonly System.Diagnostics.Stopwatch sinceStart = System.Diagnostics.Stopwatch.StartNew();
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

    long opinionCount;
    readonly string runTag = GorynychProtocol.NewRunTag(); // in message IDs: m<tag>-<n>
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
        Directory.CreateDirectory(options.DataDirectory);
        journalDirectory = Path.Combine(options.DataDirectory, "journal");
        Directory.CreateDirectory(journalDirectory);
        store = new SessionStore(Path.Combine(options.DataDirectory, "sessions.json"));
        store.ReconcileSpawnAssignments();
        foreach (var r in store.All().Where(r => (r.Hold is not null || (bool?)r.SpawnAssignment?["heldBeforeClaim"] == true) && (string?)r.SpawnAssignment?["delivery"] == "queued" && r.SpawnAssignment?["initialPrompt"] is JsonValue))
            recoveredHeldSpawns.TryAdd(r.SessionId, 0);
        uiMetadata = new UiMetadataStore(Path.Combine(options.DataDirectory, "ui-metadata.json"));
        if (options.CompletionConfiguration is { } configured &&
            !string.IsNullOrWhiteSpace(configured.Project) && configured.Project.Length <= 512 &&
            !string.IsNullOrWhiteSpace(configured.Group) && configured.Group.Length <= 256 &&
            Guid.TryParseExact(configured.Instance, "N", out _) && configured.Instance == configured.Instance.ToLowerInvariant())
            completionScope = configured;
        if (options.CompletionObservationConfiguration is { } observed &&
            !string.IsNullOrWhiteSpace(observed.Project) && observed.Project.Length <= 512 &&
            !string.IsNullOrWhiteSpace(observed.Group) && observed.Group.Length <= 256 &&
            Guid.TryParseExact(observed.Instance, "N", out _) && observed.Instance == observed.Instance.ToLowerInvariant())
            completionObservationScope = observed;
        if (options.CompletionConfiguration is not null && !CompletionScopeIsCurrent)
            ServiceLog.Warn("completion reminder: configured group instance is unavailable; disabled");
        reminderPolicy = ReplyReminderPolicy.Load(Path.Combine(options.DataDirectory, "reply-reminders.json"), out reminderPolicyStatus);
        startupDrafts = store.All().Where(r => r.Draft).Select(r => r.SessionId).ToList();
        foreach (var a in adapters) agents[a.Name] = new AgentHost(a, this);
        OfferedAgents = options.OfferedAgents is null ? agents.Keys.ToArray() : agents.Keys.Where(options.OfferedAgents.Contains).ToArray();
        if (OfferedAgents.Count == 0 || (options.OfferedAgents is not null && options.OfferedAgents.Any(a => !agents.ContainsKey(a))))
            throw new ArgumentException("offered agents must name available adapters");
        if (options.DefaultAgent is not null && !OfferedAgents.Contains(options.DefaultAgent))
            throw new ArgumentException("default agent must be offered");
        DefaultAgent = options.DefaultAgent ?? OfferedAgents.First();
        store.Changed = OnRecordChanged;
        store.Removed = r => { if (r.Listed) AnnounceList(r.SessionId, r.Agent, "removed"); };
        store.Active = AnnounceActivity;
        Outside = new OutsideService(this, options.OutsideProgressInterval);
        stoppedAgents = new HashSet<string>(options.StoppedAgents.Where(agents.ContainsKey), StringComparer.Ordinal);
        // A session's peer token outlives this run: the agent's peers server (in a host) keeps it.
        foreach (var r in store.All())
            if (r.PeerToken is { Length: > 0 } token && !r.Deleted)
            {
                peerTokens[token] = r.SessionId;
                sessionTokens[r.SessionId] = token;
            }
        reports = new ReportStore(Path.Combine(options.DataDirectory, "reports"));
        InitializeMailbox();
        machinePeers = new MachinePeers(options.MachineName, PeerConfiguration.Read(PeerConfiguration.PathIn(options.DataDirectory)), PeerSessions, ReceiveMachineMessageAsync);
        machinePeers.Start();
        ReconcileSpawnParentNotices();
        StartReminderSweep();
        StartCompletionAutoSweep();
        Track(Task.Run(() => { QueueReportDeliveries(); return ReconcileReportInventoryAsync(); }));
        foreach (var session in recoveredHeldSpawns.Keys)
            if (store.Get(session)?.Hold is null) QueueRecoveredHeldSpawn(session);
    }

    public string DefaultAgent { get; }
    internal IReadOnlyList<string> OfferedAgents { get; }

    internal string? OfferedAgent(string? name) => name is null ? null : OfferedAgents.Contains(name) ? name :
        agents.ContainsKey(name) ? OfferedAgents.Where(a => SameFamily(a, name)).SingleOrDefault() : null;

    /// <summary>Starts the adapter hosts; null when the adapters run in this process.</summary>
    internal IHostLauncher? Hosts => options.Hosts;

    internal Func<string, Task>? TakingHost => options.TakingHost;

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
                try { await rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { }
                await rpc.DisposeAsync();
                return;
            }
            var greeting = new HostHello(hostId!, slot, build is null ? null : new HostGeneration(build, hostOptions), pid);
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
        if ((string?)report["_meta"]?[GorynychProtocol.CapHostReportNote]?["failure"] is { } receiptFailure)
            Volatile.Write(ref reportRecoveryFailure, receiptFailure);
        // The questions it is answering for an earlier service: their askers come back for the answers.
        foreach (var ask in (report["asks"] as JsonArray ?? []).OfType<JsonObject>())
            if ((string?)ask["askId"] is { } askId && (string?)ask["sessionId"] is { } asked && !removed.ContainsKey(asked) && !IsOwn(askId))
                AdoptAsk(host, askId, asked, (string?)ask["opinion"], (string?)ask["from"]);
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
            if (kind == "unknown" && promptId is not null)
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
            if (!feed.Adopt(new SessionFeed.AdoptedTurn(key, promptId, host.Name, hostTurn, link.HostId, kind, reportId)))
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
    internal Task SettleGoneAsync(AgentHost host, SessionRecord record) => SettlePromptsAsync(host, record, [], keepHost: false);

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

    /// <summary>How often a turn that waits for its session to move tries again, besides when its agent's turn or question ends.</summary>
    internal static TimeSpan MoveRetry { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Whether the session could open in another instance of its agent: it had a turn, or its agent
    /// keeps a draft (Kimi, DSH) or opens one afresh under its ID (the Claude adapter, <c>gorynych/draft</c>).
    /// Codex keeps nothing of a thread before its first turn (<c>gorynych/draftsNotDurable</c>): its
    /// draft can be had only in the app-server that made it.
    /// </summary>
    static bool OpensElsewhere(HostLink on, SessionFeed feed) => !on.DraftsNotDurable || feed.Journal.HasTurns;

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
    internal async Task<Move> TryMoveAsync(string sessionId, bool holdingTurn, CancellationToken ct)
    {
        if (removed.ContainsKey(sessionId) || store.Get(sessionId) is not { Deleted: false } record
            || !agents.TryGetValue(record.Agent, out var host)) return Move.Stay;
        if (host.RouteOf(sessionId) is not { Current: false } stale) return Move.Done;
        if (await HoldCompletionForCleanupAsync(sessionId, ct)) return Move.Stay;
        var feed = Feed(sessionId);
        if (!OpensElsewhere(stale, feed)) return Move.Stay;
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
            if (feed.AgentTurnRunning || feed.Asking > 0) return Move.Wait;
            if (options.Time.GetUtcNow() - feed.LastCleanupActivity < options.CleanupQuietPeriod) return Move.Stay;
            // Background work may outlive its foreground turn and an unavailable snapshot.
            // Keep using its old host until the work ends rather than blocking new prompts.
            if (feed.HasBackgroundWork) return Move.Stay;
            await feed.OpenGate.WaitAsync(ct);
            try
            {
                if (host.RouteOf(sessionId) is not { Current: false } on) return Move.Done;
                if (!OpensElsewhere(on, feed)) return Move.Stay;
                if (feed.HasBackgroundWork) return Move.Stay;
                if (options.Time.GetUtcNow() - feed.LastCleanupActivity < options.CleanupQuietPeriod) return Move.Stay;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(MoveCloseTimeout);
                if (await CloseInAgentAsync(host, on.Rpc, sessionId, ct, timeout.Token))
                    ServiceLog.Info($"{host.Name} {sessionId}: moved off host {on.HostId} ({on.Generation?.ToString() ?? "an earlier version"}); " +
                        "it opens in a host of the current generation at its next use");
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
        // Check all sessions before marking the host stopping; no session gate is held across status RPC.
        foreach (var session in host.SessionsOf(link))
            if (await HoldCompletionForCleanupAsync(session, cleanupStop.Token)) return Move.Stay;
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
                if (feed.AgentTurnRunning || feed.Asking > 0) return busy;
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
        if (feed.Asking > 0) return "its agent asks something in it: it moves once that is answered";
        if (feed.HasBackgroundWork) return "background work is active or awaiting confirmation: it moves once completion is confirmed";
        if (!OpensElsewhere(link, feed))
            return "a draft its agent cannot open in another host: it moves after its first turn there, or goes when its client lets go of it";
        if (!link.CanClose) return "its agent cannot close one session: the host goes as a whole once none of its sessions is busy";
        return "it moves at the next look";
    }

    /// <summary>
    /// With the session's turn held: the connection the turn goes to. A session open in a host of an
    /// earlier generation moves now to one of the current, so a stale host takes no new turn and
    /// empties; one whose agent runs a turn of its own or asks something is waited for, then moves; one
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
    static SessionFeed.ReadOnlyState? ReadOnlyOf(JsonNode? meta)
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
    static Task NoticeOnOpenAsync(SessionFeed feed, ClientConnection client)
    {
        // Also writable again, when its link said it shows the session read-only: a change it missed.
        var state = feed.ReadOnly;
        return client.Tell(feed.SessionId, state) && client.TakesNotices ? feed.SendLiveAsync(NoticeOf(state), c => ReferenceEquals(c, client)) : Task.CompletedTask;
    }

    /// <summary>For each session, its place in the host's stream: what the host sends again must follow it.</summary>
    internal JsonObject HostCursors(string hostId, IEnumerable<string> sessions, ReportInventorySnapshot? snapshot = null)
    {
        var after = new JsonObject();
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
                    if (store.Get(sessionId) is { Deleted: false, Agent: "codex" or "claude" })
                        foreach (var update in feed.Journal.ReadAll())
                            if (SubagentRouting.Announcement(update) is { } child)
                                subagents.Announce(SubagentRouting.SessionOf(update) ?? sessionId, child, sessionId);
                    after[sessionId] = replayParents is null || replayParents.Contains(sessionId) ? 0 : feed.HostCursor(hostId);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
                { Volatile.Write(ref reportRecoveryFailure, "Report replay inventory failed: " + e.Message); after[sessionId] = 0; }
            }
        return after;
    }

    /// <summary>A host kept fewer updates than the session missed: the journal lacks some, and says so.</summary>
    internal void HostTrimmed(AgentHost host, string sessionId)
    {
        ServiceLog.Warn($"{host.Name} {sessionId}: its host had let go of updates this service had not journaled; the journal is marked trimmed");
        Feed(sessionId).Journal.MarkTrimmed();
    }

    /// <summary>
    /// A host reports how a prompt ended, before its answer (<c>_gorynych/turn_ended</c>). The end is
    /// marked here, with the report's place in the host's stream, so it is in the journal exactly once:
    /// whether this service sent the prompt and its answer follows, or an earlier one sent it and the
    /// answer was lost with it. A turn taken back from the host (<see cref="AdoptAsync"/>) is over.
    /// </summary>
    async Task OnTurnEndedAsync(AgentHost host, JsonObject report, bool hostSeqTaken = false)
    {
        if ((string?)report["sessionId"] is not { } sessionId || removed.ContainsKey(sessionId)) return;
        var feed = Feed(sessionId);
        var hostSeq = (string?)report["_meta"]?[GorynychProtocol.MetaHostSeq];
        if (!hostSeqTaken && feed.HasSteeringInFlight &&
            !(hostSeq is not null && SessionJournal.TryParseHostSeq(hostSeq, out var existingHost, out var existingSequence) &&
              existingSequence <= feed.HostCursor(existingHost)))
        {
            // Report import also publishes its preview; it must wait for the journal callback.
            var deferredAdmission = admittedReports.Values.FirstOrDefault(a => a.Session == sessionId && a.PromptId == (string?)report["promptId"]);
            if (deferredAdmission is not null) Volatile.Write(ref deferredAdmission.TerminalDeferred, 1);
            Track(Task.Run(async () => { await feed.WaitForSteeringAsync(); await OnTurnEndedAsync(host, report, hostSeqTaken: true); }));
            return;
        }
        if (!ImportTerminal(report, sessionId)) return; // no cursor or end mark before durable import and ACK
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
        if ((string?)report["askId"] is { } askId && !IsOwn(askId)) EndAskTurn(askId, feed, (string?)report["opinion"], (string?)report["from"], failure);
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
                var marked = await MarkPromptEndAsync(feed, promptId, result, failure, hostSeq);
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
    internal OutsideService Outside { get; }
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
                        if (route is not { CanClose: true }) continue;
                        feed.StopIdle();
                        if (!await CloseInAgentAsync(host, route.Rpc, record.SessionId, CancellationToken.None))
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
            if (feed.Asking > 0) reasons.Add("an approval or form waits for an answer (the agent is asking)");
            if (feed.HasSteeringInFlight) reasons.Add("a steer is on its way");
            if (feed.CurrentOpinion is { } opinion) reasons.Add($"it is answering opinion request {opinion}");
            if (feed.Adopted is not null) reasons.Add("a turn adopted from a host is running");
            if (feed.Users > 0 && reasons.Count == 0) reasons.Add("an operation is in progress");
            if (reasons.Count == 0) continue;
            blockers.Add(BlockerOf(record, reasons.Distinct(StringComparer.Ordinal).ToArray()));
        }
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

    /// <summary>The live side of a session; for one deleted in this run, a retired feed that keeps nothing.</summary>
    internal SessionFeed Feed(string sessionId)
    {
        if (!removed.ContainsKey(sessionId))
            return feeds.GetOrAdd(sessionId, id =>
            {
                var journal = NewJournal(id);
                journal.TurnPresenceChanged = () => machinePeers?.LocalChanged();
                var feed = new SessionFeed(id, journal)
                {
                    Activity = new SessionActivity(activityEpoch, snapshot => ActivityChanged(id, snapshot)),
                    LastClientLeft = () => IdleFromNow(id),
                    KeptHostSeen = store.Get(id)?.HostSeen,
                    V2CurrentRoute = options.AcpV2 ? () => RouteForV2State(id) : null,
                };
                feed.CleanupActivity(options.Time.GetUtcNow());
                return feed;
            });
        var retired = new SessionFeed(sessionId, NewJournal(sessionId));
        retired.Retire();
        return retired;
    }

    JsonRpcConnection? RouteForV2State(string sessionId) =>
        store.Get(sessionId) is { Deleted: false } record && agents.TryGetValue(record.Agent, out var host)
            ? host.RouteOf(sessionId)?.Rpc : null;

    string JournalPath(string sessionId) => Path.Combine(journalDirectory, SessionJournal.FileNameFor(sessionId));

    SessionJournal NewJournal(string sessionId) =>
        new(JournalPath(sessionId), options.JournalMaxEntries, writeV2Records: options.WriteV2JournalRecords);

    internal AgentHost HostOf(SessionRecord record) =>
        agents.TryGetValue(record.Agent, out var host)
            ? host
            : throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"Session {record.SessionId} belongs to unknown agent {record.Agent}");

    internal AgentHost Agent(string? name)
    {
        name ??= DefaultAgent;
        return agents.TryGetValue(name, out var host)
            ? host
            : throw new JsonRpcException(JsonRpcException.InvalidParams, $"Unknown agent '{name}'. Known: {string.Join(", ", agents.Keys)}");
    }

    // Re-resolve both the session and its current route at every evidence read. The
    // observation itself is never authority to select or reopen a session/host.
    internal void InvalidateBackgroundEvidence(string sessionId, JsonRpcConnection source)
    {
        if (feeds.TryGetValue(sessionId, out var feed)) { feed.InvalidateBackgroundEvidence(source); feed.InvalidateAssignmentEvidence(source); feed.ClearReattachedOpenRoute(source); }
    }

    internal BackgroundEvidence? CurrentBackgroundEvidence(string sessionId)
    {
        if (removed.ContainsKey(sessionId) || store.Get(sessionId) is not { Deleted: false, Agent: "claude" } ||
            !agents.TryGetValue("claude", out var host)) return null;
        return host.CurrentBackgroundEvidence(sessionId, Feed(sessionId));
    }

    // ---------------------------------------------------------------- from agents

    internal async Task OnAgentNotificationAsync(AgentHost host, string method, JsonNode? @params, JsonRpcConnection? source = null)
    {
        if (method == GorynychProtocol.MethodHostState)
        {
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
                        if (host.Name == "claude" && source is not null && snapshot.ContainsKey("backgroundEvidence"))
                            host.ObserveBackgroundEvidence(id, source, snapshot["backgroundEvidence"], restoredFeed);
                        if (snapshot["backgroundHeld"] is JsonValue held && held.TryGetValue<bool>(out var pinned) && pinned) restoredFeed.PinBackground();
                        if (snapshot["backgroundKnownHeld"] is JsonValue knownHeld && knownHeld.TryGetValue<bool>(out var knownPinned) && knownPinned) restoredFeed.PinKnownBackground();
                        if ((string?)snapshot["foreground"] is { } foreground) await NativeActivityAsync(restoredFeed, foreground, source);
                        if (options.AcpV2 && source is not null && snapshot["upstreamForeground"] is JsonObject upstream)
                            await restoredFeed.ObserveUpstreamForegroundAsync(upstream, source);
                        if (snapshot.ContainsKey("background")) NativeBackground(host, restoredFeed, snapshot["background"], snapshot["backgroundProcessExited"] is JsonValue exited && exited.TryGetValue<bool>(out var stopped) && stopped);
                        if (snapshot.ContainsKey("backgroundKnown")) NativeKnownBackground(host, restoredFeed, snapshot["backgroundKnown"]);
                        if (snapshot["agentTurn"] is JsonValue value && value.TryGetValue<bool>(out var active))
                            AgentTurn(restoredFeed, new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgentTurn] = active ? "started" : "ended",
                                [GorynychProtocol.MetaOrigin] = (string?)snapshot["agentTurnKind"] == "report" ? "report" : "unknown",
                                [GorynychProtocol.MetaReportDelivery] = snapshot["agentReportDelivery"]?.DeepClone() } });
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
            if (@params is JsonObject report) await OnTurnEndedAsync(host, report);
            return;
        }
        if (method == GorynychProtocol.MethodSteerAccepted)
        {
            if (@params is JsonObject record) await OnSteerAcceptedAsync(record, source);
            return;
        }
        if (method == GorynychProtocol.MethodAskAnswered)
        {
            if (@params is JsonObject report) OnAskAnswered(report);
            return;
        }
        var sessionId = (string?)@params?["sessionId"];
        if (sessionId is null || removed.ContainsKey(sessionId)) return;
        var supportsSubagents = host.Name is "codex" or "claude" || host.Name == "codex-acp" && host.IsUpstreamV2(source);
        var root = supportsSubagents ? RootOfSubagent(sessionId) : null;
        var feed = Feed(root ?? sessionId);
        if (method == AcpMethods.Client.SessionUpdate)
        {
            if (@params!["update"] is not JsonObject update) return;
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
                if (currentSnapshot || liveState || !feed.CollectReplay(update))
                    await feed.PublishAsync(update, except: null, () => { }, journal: !currentSnapshot,
                        stateSource: source, historical: historical);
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
                    await OnAgentNotificationAsync(host, method, terminal, source);
                }));
                return;
            }
            // From a host: taken once, though a host that comes back sends what it kept again.
            if (update["_meta"]?[GorynychProtocol.MetaHostSeq] is JsonValue s && s.TryGetValue<string>(out var hostSeq) && !feed.TakeFromHost(hostSeq)) return;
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
            if ((string?)update["sessionUpdate"] == "session_info_update" && update["_meta"] is JsonObject activityMeta && (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork) || activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown)))
            {
                if (host.Name == "claude" && source is not null && activityMeta.ContainsKey(GorynychProtocol.MetaHostBackgroundEvidence))
                    host.ObserveBackgroundEvidence(sessionId, source, activityMeta[GorynychProtocol.MetaHostBackgroundEvidence], feed);
                if (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundWork))
                    NativeBackground(host, feed, activityMeta[GorynychProtocol.MetaBackgroundWork], activityMeta[GorynychProtocol.MetaBackgroundProcessExited] is JsonValue exited && exited.TryGetValue<bool>(out var stopped) && stopped,
                        ReferenceEquals(host.RouteOf(sessionId)?.Rpc, source) ? source : null,
                        activityMeta[GorynychProtocol.MetaBackgroundCompleteStream] is JsonValue stream && stream.TryGetValue<string>(out var token) &&
                            Guid.TryParseExact(token, "N", out _) ? token : null);
                if (activityMeta.ContainsKey(GorynychProtocol.MetaBackgroundKnown)) NativeKnownBackground(host, feed, activityMeta[GorynychProtocol.MetaBackgroundKnown]);
                if (activityMeta.Remove(GorynychProtocol.MetaUpstreamForeground, out var snapshot) && options.AcpV2 &&
                    source is not null && snapshot is JsonObject upstream)
                    await feed.ObserveUpstreamForegroundAsync(upstream, source);
                if ((string?)activityMeta[GorynychProtocol.MetaForegroundState] is { } accompanyingForeground) { await NativeActivityAsync(feed, accompanyingForeground, source); ObserveStrict(); }
                if (activityMeta.ContainsKey(GorynychProtocol.MetaAgentTurn))
                {
                    AgentTurn(feed, update);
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
                var state = ReadOnlyOf(said);
                feed.ReportedReadOnly = state;
                // Writable again: what the other app made meanwhile first, read off this handler, which
                // the agent's replay must get through (WritableAgainAsync).
                if (state is null && feed.OpenedReadOnly && host.CatchesUp) RunCleanup(() => WritableAgainAsync(host, feed));
                else await SetInteractivityAsync(feed, state);
                return;
            }
            if (TextOf(update["sessionUpdate"]) is "config_option_update" or "current_mode_update")
                ObserveUpstreamConfiguration(host.Name, sessionId, source, () => feed.ApplyStateUpdate(update),
                    persistFeed: TextOf(update["sessionUpdate"]) == "config_option_update" && source is not null &&
                        host.RouteOf(sessionId)?.Rpc == source ? feed : null);
            else feed.ApplyStateUpdate(update);
            ObserveNativeParentMessage(feed.SessionId, update);
            feed.Active(options.Time.GetUtcNow()); // an agent that sends something is not idle (UnloadIfIdleAsync)
            if (!activityTurnHandled) AgentTurn(feed, update);
            if (feed.CollectReplay(update)) return; // the agent's history, replayed for a catch-up (OpenAsync)
            if (SessionJournal.IsCommands(update))
            {
                await feed.PublishCommandsAsync(update); // the session's state, not its history, nor activity
                return;
            }
            KeepSpawnTitle(sessionId, update);
            // The end of a turn of the agent's own may carry the mark of its history (KeepMark).
            var mark = update["_meta"]?[GorynychProtocol.MetaHistoryMark]?.DeepClone();
            if (!feed.IsRepeatedTitle(update))
            {
                feed.TagOpinionTurn(update);
                await feed.PublishAsync(update, except: null, () => Remember(host, sessionId, update));
            }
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

    void AgentTurn(SessionFeed feed, JsonObject update)
    {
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
                    Track(Task.Run(() => ReportPersistenceNoticeAsync(feed, new ReportPersistenceException(
                        "An agent-initiated turn was observed outside a controlled prompt; full report capture and assignment correlation are unavailable."))));
            }
        }
        else if (mark == "ended" && feed.EndAgentTurn())
        {
            var nativeOutcome = (string?)update["_meta"]?["gorynych/nativeTurnOutcome"];
            EndLocalNativeReport(feed, nativeOutcome == "cancelled", shutdown: Volatile.Read(ref disposed) != 0,
                failed: nativeOutcome == "failed", hosted: options.Hosts is not null && store.Get(feed.SessionId)?.Agent == "claude");
            feed.TurnEnded();
            feed.ExitUse();
            IdleFromNow(feed.SessionId);
            QueueReportDeliveries();
        }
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
            if (its && feed.EndAgentTurn())
            {
                feed.TurnEnded();
                feed.ExitUse();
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

    readonly ConditionalWeakTable<JsonRpcRequest, SessionFeed> askedIn = new(); // the questions counted as they arrived, until they are over

    /// <summary>
    /// An agent's request was read off its connection (<see cref="JsonRpcConnection.RequestArrived"/>),
    /// before it is handled on the thread pool: a question in a session counts as asking from now, so a
    /// move that looks at the session after this sees it (<see cref="TryMoveAsync"/>). A host that comes
    /// back asks its questions again before it answers its replay, so they count before its sessions
    /// can move at all; one that goes before it asked them counts none.
    /// </summary>
    internal void OnAgentRequestArrived(AgentHost host, JsonRpcRequest request)
    {
        if (request.Params is not JsonObject p || p["sessionId"] is not JsonValue v || !v.TryGetValue<string>(out var sessionId)
            || removed.ContainsKey(sessionId)) return;
        var feed = Feed(host.Name is "codex" or "claude" ? RootOfSubagent(sessionId) ?? sessionId : sessionId);
        feed.BeginAsking();
        askedIn.AddOrUpdate(request, feed);
    }

    /// <summary>
    /// A question counted as it arrived is over: its answer is written to the agent's connection (or
    /// could not be). Only now is the session idle: a move closes it in its host after the answer, on
    /// the same connection, so the agent has the answer before the close (<see cref="JsonRpcConnection.RequestDone"/>).
    /// </summary>
    internal void OnAgentRequestDone(JsonRpcRequest request)
    {
        if (!askedIn.TryGetValue(request, out var feed) || !askedIn.Remove(request)) return;
        feed.EndAsking();
        IdleFromNow(feed.SessionId);
    }

    /// <summary>
    /// Relays a request from an agent (an approval, an elicitation) to a client attached to
    /// its session. With no client attached it waits for one; if the client goes away before
    /// answering, the request goes to the next one.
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
            filteredPermission = UpstreamPermissionPolicy.Filter(host.Name, permission);
            if (!UpstreamPermissionPolicy.HasReject(filteredPermission))
                return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() });
        }
        if (request.Method == AcpMethods.Client.SessionRequestPermission && PreAllowed(host.Name, filteredPermission ?? request.Params, feed) is { } optionId)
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
            string? fallbackFormId = null;
            while (true)
            {
                var client = await feed.WaitForClientAsync(
                    c => c.Accepts(request.Method) && (root is null || c.Subagents.RootOf(sessionId) == root), ct);
                try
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
                    if (outgoing.Method == AcpMethods.Client.ElicitationCreate && !client.Accepts(outgoing.Method))
                        return await FormFallback.AskAsync(client, outgoing, fallbackFormId ??= SessionFeed.NewMessageId(), ct);
                    var parameters = outgoing.Params?.DeepClone();
                    if (!client.IsV2 && outgoing.Method == AcpMethods.Client.SessionRequestPermission && parameters?["toolCall"] is JsonObject call)
                        SessionFeed.ProjectTerminalOutput(call, client.TakesTerminalOutput);
                    var answer = await client.SendClientRequestAsync(outgoing.Method, parameters, ct, foregroundCandidate: root is null);
                    if (filteredPermission is not null && !UpstreamPermissionPolicy.Offered(filteredPermission, answer))
                        return AcpJson.ToNode(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() });
                    return answer;
                }
                catch (Exception e) when (e is IOException or TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    feed.Detach(client);
                }
            }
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
                if (!host.CanList) continue;
                string? cursor = null;
                for (var page = 0; page < 20; page++)
                {
                    var r = await rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList,
                        new ListSessionsRequest { Cwd = request.Cwd, Cursor = cursor }, ct);
                    foreach (var s in r.Sessions)
                    {
                        if (removed.ContainsKey(s.SessionId) || store.Get(s.SessionId) is { Draft: true } or { Deleted: true }) continue;
                        var record = store.Update(s.SessionId, host.Name, rec =>
                        {
                            var discovered = rec.Cwd.Length == 0;
                            rec.Cwd = FolderPath.Normalize(s.Cwd);
                            if (s.Title is { Length: > 0 } t && rec.TitleSource != SpawnTitle) { rec.Title = t; rec.TitleSource = "agent"; }
                            if (ParseTime(s.UpdatedAt) is { } at && (discovered || at > rec.UpdatedAt)) rec.UpdatedAt = at;
                            // An agent that says no time: the oldest one, not the moment the service first
                            // saw the session, which would make every old session look new; a turn the
                            // service sees moves it on.
                            else if (discovered) rec.UpdatedAt = DateTimeOffset.UnixEpoch;
                        });
                        if (record is not null && (includeArchived || !record.Archived)) found[s.SessionId] = Describe(record, s);
                    }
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
            if (found.ContainsKey(r.SessionId) || r.Draft || r.Deleted || (r.Archived && !includeArchived)) continue;
            // A scoped client sees its whole native family: a session another member owns (a child
            // spawned on codex, seen from codex-acp) is the same native session, and opening it here
            // switches its owner. Only an agent this list asked can say it no longer has a session.
            if (agentScope is not null && !SameFamily(agentScope, r.Agent)) continue;
            if (!v2 && request.Cwd is not null && !string.Equals(Path.GetFullPath(r.Cwd), Path.GetFullPath(request.Cwd), StringComparison.OrdinalIgnoreCase)) continue;
            if ((agentScope is null || r.Agent == agentScope) && asked.Contains(r.Agent)) continue; // the completed native list no longer has it
            found[r.SessionId] = Describe(r, null);
        }
        var ordered = found.Values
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
        meta[AttributesKey] = uiMetadata.Get(r.SessionId);
        meta[GorynychProtocol.MetaAgent] = r.Agent;
        meta[GorynychProtocol.MetaSessionState] = Feed(r.SessionId).Activity.Snapshot();
        if (r.ParentSessionId is not null) meta[GorynychProtocol.MetaParentSessionId] = r.ParentSessionId;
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
        if (uiMetadata.MigrationError is { } migrationError && method is GorynychProtocol.MethodGroupsList or GorynychProtocol.MethodGroupsSet or GorynychProtocol.MethodGroupsDelete or GorynychProtocol.MethodGroupsMove or GorynychProtocol.MethodAttributesPatch)
            throw new JsonRpcException(JsonRpcException.InternalError, migrationError);
        static string Required(JsonNode? p, string key) => p?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)
            ? s : throw new JsonRpcException(JsonRpcException.InvalidParams, $"{key} is required");
        var held = false; var fenced = false; var applied = false;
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
            var targetGroup = method == GorynychProtocol.MethodGroupsDelete ? (string?)parameters?["groupId"] :
                method == GorynychProtocol.MethodAttributesPatch ? (string?)parameters?["patch"]?[GorynychProtocol.MetaGroup]?["groupId"] : null;
            var targetInstance = targetGroup is null ? null : uiMetadata.InstanceForGroup(targetGroup);
            var pending = BeginCompletionMembershipMutation(method, parameters, out fenced);
            string? verdict = null;
            if (fenced && pending is not null)
            {
                uiMetadataGate.Release(); held = false;
                if (BeforeCompletionPolicyAbortForTests is { } barrier) await barrier().WaitAsync(ct);
                verdict = await AbortCompletionPolicyAsync(pending.Owner, pending.AssignmentId, pending.Assignee,
                    pending.Generation, pending.AttemptId, ct);
                await uiMetadataGate.WaitAsync(ct); held = true;
            }
            if (fenced) ConfirmCompletionMembershipMutation(pending, verdict);
            if (legacySession is not null && !JsonNode.DeepEquals(legacyMembershipBefore, uiMetadata.Get(legacySession)[GorynychProtocol.MetaGroup]))
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "Membership changed during mutation; retry");
            if (targetGroup is not null && uiMetadata.InstanceForGroup(targetGroup) != targetInstance)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "Group changed during mutation; retry");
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
                    applied = true; return new JsonObject { ["attributes"] = AttributesFor(client, attributes) };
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
                    if (idToDelete is null) { applied = true; return new JsonObject(); }
                    var projects = uiMetadata.LegacyProjectsFor(idToDelete);
                    var affected = uiMetadata.Delete(project, idToDelete, out var changed);
                    foreach (var id in affected)
                        if (store.Get(id) is { Deleted: false } record) await PublishAttributesAsync(record, uiMetadata.Get(id));
                    if (changed) NotifyGroups(projects);
                    applied = true; return new JsonObject();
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
        finally { if (held) uiMetadataGate.Release(); if (fenced) EndCompletionMembershipMutation(applied); }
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
        if (agent is not ("claude-acp" or "codex-acp") || state is not JsonObject obj || obj["configOptions"] is not JsonArray) return;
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

    async Task<JsonObject?> RestorePersistedUpstreamConfigAsync(AgentHost host, JsonRpcConnection rpc, string sessionId,
        Dictionary<string, string> choices, JsonObject? opened, CancellationToken ct)
    {
        var state = opened?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var (id, value) in choices.OrderBy(pair => TextOf(ConfigOption(state, pair.Key)?["category"]) == "model" ? 0 : 1))
        {
            void Skip(string reason) => ServiceLog.Warn($"{host.Name} {sessionId}: could not restore {id} = {value}: {reason}");
            var option = ConfigOption(state, id);
            if (ReadOnlyOf(state["_meta"]) is not null) { Skip("the session opened read-only"); continue; }
            if (option is null || TextOf(option["type"]) != "select" ||
                !SessionConfigOptions.AllowedCategories.Contains(TextOf(option["category"]) ?? "") ||
                !ConfigValues(option).Contains(value, StringComparer.Ordinal)) { Skip("the option or value is no longer offered"); continue; }
            if (TextOf(option["currentValue"]) == value) continue;
            if (!host.ApplyOpenState(sessionId, rpc, () => true)) { Skip("the host route changed"); return state; }
            try
            {
                ct.ThrowIfCancellationRequested();
                var pending = await rpc.StartRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                    new JsonObject { ["sessionId"] = sessionId, ["configId"] = id, ["value"] = value }, CancellationToken.None);
                var answer = await pending;
                if (answer is not JsonObject change || change["configOptions"] is not JsonArray next) { Skip("the adapter did not return configOptions"); continue; }
                UpstreamAcp.MarkFullAccess(host.Name, change);
                state["configOptions"] = next.DeepClone();
                if (TextOf(ConfigOption(state, id)?["currentValue"]) != value) Skip("the adapter did not confirm the value");
            }
            catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException or InvalidOperationException ||
                e is OperationCanceledException && !ct.IsCancellationRequested) { Skip(e.Message); }
        }
        return state;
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

    /// <summary>Restores the last observed upstream selections before a reopened session takes work.</summary>
    async Task<JsonObject?> RestoreUpstreamConfigAsync(AgentHost host, JsonRpcConnection rpc, string sessionId,
        JsonObject saved, JsonObject? opened, CancellationToken ct)
    {
        if (host.Name is not ("claude-acp" or "codex-acp") || saved["configOptions"] is not JsonArray oldOptions) return opened;
        var choices = oldOptions.OfType<JsonObject>()
            .Where(o => (string?)o["type"] == "select" && (string?)o["id"] is { Length: > 0 } && (string?)o["currentValue"] is not null)
            .OrderBy(o => (string?)o["category"] == "model" ? 0 : 1)
            .Select(o => new SessionConfigChoice((string)o["id"]!, (string)o["currentValue"]!)).ToArray();
        if (choices.Length == 0) return opened;
        if (opened?["configOptions"] is not JsonArray)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"{host.DisplayName} did not report configOptions on reopen; saved choices could not be restored.");
        var state = opened.DeepClone().AsObject();
        foreach (var choice in choices)
        {
            if (!host.ApplyOpenState(sessionId, rpc, () => true))
                throw new IOException("The session's host route changed while restoring configuration.");
            var current = ConfigOption(state, choice.Id);
            if ((string?)current?["currentValue"] == choice.Value) continue;
            if (current is null || (string?)current["type"] != "select" || !ConfigValues(current).Contains(choice.Value, StringComparer.Ordinal))
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"{host.DisplayName} cannot restore config option {choice.Id} = {choice.Value} on reopen.");
            ct.ThrowIfCancellationRequested();
            var pending = await rpc.StartRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                new JsonObject { ["sessionId"] = sessionId, ["configId"] = choice.Id, ["value"] = choice.Value }, CancellationToken.None);
            var answer = await pending;
            if (!host.ApplyOpenState(sessionId, rpc, () => true))
                throw new IOException("The session's host route changed while restoring configuration.");
            UpstreamAcp.MarkFullAccess(host.Name, answer);
            if (answer?["configOptions"] is not JsonArray next)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"{host.DisplayName} did not report configOptions when restoring {choice.Id}.");
            state["configOptions"] = next.DeepClone();
            if ((string?)ConfigOption(state, choice.Id)?["currentValue"] != choice.Value)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"{host.DisplayName} did not confirm the restored value of {choice.Id}.");
        }
        return state;
    }

    async Task<JsonObject?> RestoreUpstreamConfigOrCloseAsync(AgentHost host, JsonRpcConnection rpc, string sessionId,
        JsonObject saved, JsonObject? opened, CancellationToken ct)
    {
        try { return await RestoreUpstreamConfigAsync(host, rpc, sessionId, saved, opened, ct); }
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
    internal async Task<SessionRecord> FindAsync(string sessionId, CancellationToken ct)
    {
        var known = store.Get(sessionId);
        if (known is { Deleted: false }) return known;
        if (known is null) await ListAsync(new ListSessionsRequest(), ct);
        return store.Get(sessionId) is { Deleted: false } found
            ? found
            : throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"Unknown session {sessionId}");
    }

    /// <summary>
    /// Makes sure the agent has the session open in its current instance, its journal caught up
    /// with the agent's own history first (<see cref="OpenAsync"/>). Called under a use of the
    /// session, whose end starts its idle timer (<see cref="IdleFromNow"/>).
    /// </summary>
    /// <param name="holdingTurn">The caller holds the session's turn (<see cref="RpcForTurnAsync"/>): a session in a stale host moves now.</param>
    internal async Task<(JsonRpcConnection Rpc, JsonObject? Opened)> EnsureLiveAsync(SessionRecord record, CancellationToken ct, bool holdingTurn = false, List<McpServer>? resumeServers = null)
    {
        var host = HostOf(record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var feed = Feed(record.SessionId);
        var wasOpen = host.IsLive(record.SessionId);
        // In a stale host: moved first when it is idle, so the new host takes the turn. A turn about to
        // start waits for the agent's own turn and its questions there, and then moves.
        while (host.RouteOf(record.SessionId) is { Current: false } stale)
        {
            var quieter = feed.Quieter;
            var move = await TryMoveAsync(record.SessionId, holdingTurn, ct);
            if (move == Move.Done) break;
            if (move == Move.Stay || !holdingTurn)
            {
                if (store.Get(record.SessionId)?.SwitchedOpenPending == true)
                    throw new JsonRpcException(JsonRpcException.InternalError, $"Session {record.SessionId} must finish opening after its driver changed; wait for its host to become available and try again.");
                return (stale.Rpc, null);
            }
            await Task.WhenAny(quieter, Task.Delay(MoveRetry, ct));
            ct.ThrowIfCancellationRequested();
        }
        if (host.RouteOf(record.SessionId) is { } on && store.Get(record.SessionId)?.SwitchedOpenPending != true) return (on.Rpc, null);
        if (!wasOpen) await host.AwaitHostOfAsync(record, ct);
        var gate = feed.OpenGate;
        await gate.WaitAsync(ct);
        try
        {
            if (host.RouteOf(record.SessionId) is { } open)
                return store.Get(record.SessionId)?.SwitchedOpenPending == true
                    ? (open.Rpc, await OpenAsync(host, open.Rpc, record, ct, resumeServers)) : (open.Rpc, null);
            var rpc = await host.OpenTargetAsync(record.SessionId, ct);
            // A host that came back with it open while this waited for a host: it is open there.
            if (host.RouteOf(record.SessionId) is { } came)
            {
                host.DoneOpening(rpc);
                return store.Get(record.SessionId)?.SwitchedOpenPending == true
                    ? (came.Rpc, await OpenAsync(host, came.Rpc, record, ct, resumeServers)) : (came.Rpc, null);
            }
            try
            {
                var opened = await OpenAsync(host, rpc, record, ct, resumeServers);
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

    async Task<JsonObject?> OpenAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, CancellationToken ct, List<McpServer>? resumeServers = null)
    {
        var feed = Feed(record.SessionId);
        // Callers hold OpenGate first. Client changes hold this same mode gate only after
        // opening/retaking, so a newer selection cannot be overtaken by a restore.
        await feed.ReminderModeGate.WaitAsync(ct);
        try
        {
            var savedConfig = host.Name is ("claude-acp" or "codex-acp") && host.RouteOf(record.SessionId) is null ? feed.State() : null;
            return await OpenCoreAsync(host, rpc, record, savedConfig, ct, resumeServers);
        }
        finally { feed.ReminderModeGate.Release(); }
    }

    async Task<JsonObject?> OpenCoreAsync(AgentHost host, JsonRpcConnection rpc, SessionRecord record, JsonObject? savedConfig, CancellationToken ct,
        List<McpServer>? resumeServers = null)
    {
        Dictionary<string, string>? persisted;
        var feed = Feed(record.SessionId);
        var upstream = host.Name is "claude-acp" or "codex-acp";
        JsonObject? previousState;
        bool previousModeUncertain;
        var opening = new UpstreamConfigOpen(rpc);
        lock (upstreamConfigGate)
        {
            previousState = upstream ? feed.State() : null;
            previousModeUncertain = feed.ReminderModeUncertain;
            upstreamConfigOpening.Add(record.SessionId, opening);
            persisted = store.Get(record.SessionId)?.UpstreamConfigChoices;
        }
        try
        {
            var result = await OpenCoreGuardedAsync(host, rpc, record, savedConfig, persisted, ct, resumeServers);
            lock (upstreamConfigGate)
            {
                if (host.RouteOf(record.SessionId)?.Rpc == rpc)
                    SaveUpstreamConfig(host.Name, record.SessionId, Feed(record.SessionId).State(), duringOpen: true);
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
        Dictionary<string, string>? persisted, CancellationToken ct, List<McpServer>? resumeServers)
    {
        var feed = Feed(record.SessionId);
        JsonNode? opened;
        HistoryCatchUp.Replayed? replayed = null;
        string? newMark = null;
        (List<JsonObject> Updates, bool Dropped) history = ([], false);
        var upstream = host.Name is "claude-acp" or "codex-acp";
        // Upstream replay must be buffered even on first import: a failed load must not
        // leave its partial replay in the journal.
        var collect = upstream || feed.Journal.HasTurns;
        if (host.CanResume && !upstream && (host.ReplaysFrom || !host.CanLoad))
        {
            var mark = host.ReplaysFrom ? feed.Journal.NativeMark : null;
            var meta = new JsonObject();
            if (host.ReplaysFrom)
                meta[GorynychProtocol.MetaReplayFrom] = mark is null
                    ? new JsonObject { ["type"] = GorynychProtocol.ReplayFromStart }
                    : new JsonObject { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = mark };
            // No turn yet: a draft kept across a restart for a client on the resumable link, or one that
            // moved off a stale host, whose first prompt may already have ended it as one (Promote). An
            // agent that wrote nothing of it opens it afresh; one that knows it opens it as it is.
            if (record.Draft || !feed.Journal.HasTurns) meta[GorynychProtocol.MetaDraft] = true;
            var resume = new ResumeSessionRequest
            {
                SessionId = record.SessionId, Cwd = record.Cwd, McpServers = PeersFor(record.SessionId, resumeServers), SystemPrompt = SystemPromptFor(host),
                Meta = PeerMetaFor(host, meta.Count > 0 ? meta : null),
            };
            if (host.ReplaysFrom) feed.BeginHistoryImport(rpc);
            if (host.ReplaysFrom && collect) feed.BeginReplay(feed.Journal.MaxEntries);
            try
            {
                opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionResume, AcpJson.ToNode(resume), ct);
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
                    }), ct);
            }
            finally
            {
                if (collect) history = feed.EndReplay();
                feed.EndHistoryImport(rpc);
            }
            replayed = HistoryCatchUp.Replayed.All;
            if (upstream)
                foreach (var update in history.Updates.Where(u => !SessionJournal.IsTurnKind(TextOf(u["sessionUpdate"])) && !SubagentRouting.IsPreview(u)))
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
        if (store.Get(record.SessionId)?.SwitchedOpenPending == true)
            opened = await RestoreSwitchedModelChoicesAsync(host, rpc, record.SessionId, opened as JsonObject, ct);
        else if (savedConfig?["configOptions"] is JsonArray { Count: > 0 } && host.RouteOf(record.SessionId) is null)
            opened = await RestoreUpstreamConfigOrCloseAsync(host, rpc, record.SessionId, savedConfig, opened as JsonObject, ct);
        else if (upstream && persisted is { Count: > 0 } && host.RouteOf(record.SessionId) is null)
            opened = await RestorePersistedUpstreamConfigAsync(host, rpc, record.SessionId, persisted, opened as JsonObject, ct);
        var readOnly = ReadOnlyOf((opened as JsonObject)?["_meta"]);
        var taken = false;
        if (!host.ApplyOpenState(record.SessionId, rpc, () => feed.ApplyNativeOpen(rpc, readOnly is not null, () =>
        {
            taken = feed.NeedsRetakeFor(rpc) && readOnly is null;
            feed.CaptureState(opened);
            feed.ReportedReadOnly = readOnly;
        }))) throw new IOException("The session's host route changed while it was opening.");
        try
        {
            if (replayed is { } how && collect)
            {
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
        if (taken && (opened as JsonObject)?["configOptions"] is JsonArray { Count: > 0 } options)
            await feed.PublishAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = options.DeepClone() },
                except: null, () => { }, journal: false);
        await SetInteractivityAsync(feed, readOnly, rpc);
        CompleteSwitchedOpen(record);
        return opened as JsonObject;
    }

    static async Task<JsonNode?> SendOpenRequestAsync(AgentHost host, JsonRpcConnection rpc, string method, JsonNode? parameters, CancellationToken ct)
    {
        if (host.Name is not ("claude-acp" or "codex-acp")) return await rpc.SendRequestAsync(method, parameters, ct);
        // Once handed to the adapter, keep the mode gate until the native open settles.
        ct.ThrowIfCancellationRequested();
        try
        {
            var pending = await rpc.StartRequestAsync(method, parameters, CancellationToken.None);
            return await pending;
        }
        finally
        {
            if (TextOf(parameters?["sessionId"]) is { } sessionId) host.EndAirImport(sessionId, rpc);
        }
    }

    /// <summary>
    /// A session its agent opened for reading only can be written to again: what the other app made
    /// meanwhile is read first, without taking the session (<c>_gorynych/catch_up</c>, after the
    /// journal's mark), into the journal and to the clients, and only then is the flag cleared, so a
    /// client turns its input on with the history whole, and a prompt it sends comes after it. Under
    /// the session's open gate, which a turn's own open waits for. The flag ends as the agent said
    /// last, should the session have been taken again meanwhile.
    /// </summary>
    async Task WritableAgainAsync(AgentHost host, SessionFeed feed)
    {
        await feed.OpenGate.WaitAsync(cleanupStop.Token);
        try
        {
            if (feed.ReportedReadOnly is null && feed.OpenedReadOnly && host.RouteOf(feed.SessionId) is { } on)
            {
                await CatchUpByReadingAsync(host, on.Rpc, feed, cleanupStop.Token);
                // Older hosts do not mark live states during catch-up. Ask their adapter for
                // its latest observations afterwards; newer hosts also safely refresh here.
                if (host.Name is "codex" or "claude") await RefreshSubagentStatesAsync(host, on.Rpc, feed.SessionId);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ServiceLog.Warn($"{host.Name} {feed.SessionId}: what was made meanwhile could not be read; it comes with the next open: {e.Message}");
        }
        finally
        {
            feed.OpenGate.Release();
        }
        await SetInteractivityAsync(feed, feed.ReportedReadOnly);
    }

    /// <summary>The session's history after the journal's mark, read by its agent without taking it, caught up into the journal as at an open.</summary>
    async Task CatchUpByReadingAsync(AgentHost host, JsonRpcConnection rpc, SessionFeed feed, CancellationToken ct)
    {
        var mark = feed.Journal.NativeMark;
        var collect = feed.Journal.HasTurns;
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
            ServiceLog.Warn($"{host.Name} {feed.SessionId}: its agent could not read what was made meanwhile; it comes with the next open");
            return;
        }
        var how = mark is not null && TextOf(replay["from"]) == "mark" ? HistoryCatchUp.Replayed.AfterMark : HistoryCatchUp.Replayed.All;
        var newMark = TextOf(replay["mark"]);
        if (collect) await CatchUpAsync(host, feed, history.Updates, history.Dropped, how, newMark);
        else if (newMark is not null) SetMark(feed, newMark);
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

    internal async Task<JsonNode?> LoadAsync(ClientConnection client, LoadSessionRequest request,
        Action<Func<Task>> afterAnswer, CancellationToken ct)
    {
        RefuseSystemPrompt(request.SystemPrompt);
        using var use = await UseClientSessionAsync(client, request.SessionId, request.Meta, ct);
        var record = use.Record;
        var host = HostOf(record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var feed = use.Feed;
        JsonObject response;
        try
        {
            // Opening it catches the journal up with the agent's own history first (OpenAsync); a
            // session the journal has never seen is imported so.
            var (rpc, opened) = await EnsureLiveAsync(record, ct);
            if (host.Name == "codex-acp" && host.IsUpstreamV2(rpc))
                afterAnswer(() => SendAttachedUpstreamStateAsync(host, rpc, client, feed));
            else if (client.TakesSubagents && host.Name is "codex" or "claude")
                afterAnswer(() => RefreshSubagentStatesAsync(host, rpc, client, record.SessionId));
            response = opened ?? feed.State();
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            // A session the journal has never seen has its history only in an agent that loads: as before, the error is the answer.
            if (store.Get(record.SessionId)?.SwitchedOpenPending == true || (feed.Journal.Count == 0 && host.CanLoad)) throw;
            // The history is still worth showing even if the agent cannot take the session now.
            ServiceLog.Warn($"{host.Name}: cannot reopen {record.SessionId}: {e.Message}");
            response = [];
        }
        var position = await feed.ReplayAndAttachAsync(client, codex: host.Name == "codex");
        await NoticeOnOpenAsync(feed, client);
        return WithLinkState(response, feed, position, host.SteersOn(host.RouteOf(record.SessionId)?.Rpc));
    }

    /// <summary>
    /// <c>session/resume</c>. With <c>_meta["gorynych/replayFrom"]</c> (a client on the resumable link
    /// coming back), the client first gets what the journal has after its position, or all of it
    /// from <c>{"type": "start"}</c>; a plain resume replays nothing.
    /// </summary>
    internal async Task<JsonNode?> ResumeAsync(ClientConnection client, ResumeSessionRequest request,
        Action<Func<Task>> afterAnswer, CancellationToken ct)
    {
        RefuseSystemPrompt(request.SystemPrompt);
        var after = ReplayFrom(request.Meta?[GorynychProtocol.MetaReplayFrom]);
        // A resumable link coming back says what its client shows of the session's interactivity.
        if (request.Meta?[GorynychProtocol.MetaInteractivity] is not null) client.Knows(request.SessionId, ReadOnlyOf(request.Meta));
        using var use = await UseClientSessionAsync(client, request.SessionId, request.Meta, ct);
        // A replay on an already active connection must not interleave with live delivery
        // while the agent is being opened. The feed attaches again under its publication gate.
        var paused = client.IsV2 && after is not null && use.Feed.Detach(client, notify: false);
        try { return await ResumeUnderUseAsync(client, request, use, after, afterAnswer, ct); }
        catch
        {
            if (paused && !client.Rpc.IsClosed) use.Feed.Attach(client);
            throw;
        }
    }

    async Task<JsonNode?> ResumeUnderUseAsync(ClientConnection client, ResumeSessionRequest request, SessionUse use, long? after,
        Action<Func<Task>> afterAnswer, CancellationToken ct)
    {
        var host = HostOf(use.Record);
        if (IsStopping(host.Name)) throw Unavailable(host.Name);
        var resumeServers = client.IsV2 ? request.McpServers : null;
        var (rpc, opened) = await EnsureLiveAsync(use.Record, ct, resumeServers: resumeServers);
        // On reattach the watcher state and the native open authority are independent.
        // An explicit resume refreshes both before reporting interactivity to this client.
        if (ReferenceEquals(use.Feed.ReattachedOpenRoute, rpc) && use.Feed.TurnGate.Wait(0))
        {
            try
            {
                if (!use.Feed.AgentTurnRunning)
                {
                    await use.Feed.OpenGate.WaitAsync(ct);
                    try
                    {
                        if (ReferenceEquals(use.Feed.ReattachedOpenRoute, rpc) && host.RouteOf(request.SessionId) is { } current && current.Rpc == rpc)
                        {
                            opened = await OpenAsync(host, rpc, store.Get(request.SessionId) ?? use.Record, ct, resumeServers);
                            use.Feed.ClearReattachedOpenRoute(rpc);
                        }
                    }
                    finally { use.Feed.OpenGate.Release(); }
                }
            }
            finally { use.Feed.TurnGate.Release(); }
        }
        var position = await use.Feed.ResumeAndAttachAsync(client, after, rpc, codex: host.Name == "codex", ct);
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
        if (idempotencyKey is null)
        {
            var id = SessionFeed.NewMessageId();
            await InsertV2PromptAsync(client, request, id, new SessionFeed.V2Insertion(), ct);
            return new JsonObject { ["messageId"] = id };
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(idempotencyKey));
        var key = Convert.ToHexStringLower(hash);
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

    async Task InsertV2PromptAsync(ClientConnection client, JsonRpcRequest request, string messageId, SessionFeed.V2Insertion insertion,
        CancellationToken ct)
    {
        var turn = PromptAsync(client, request, ct, messageId, insertion: insertion);
        await Task.WhenAny(turn, insertion.Acknowledged.Task);
        if (!insertion.Acknowledged.Task.IsCompleted)
        {
            await turn;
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
                GorynychProtocol.MetaAssignmentId, GorynychProtocol.MetaOrigin, GorynychProtocol.MetaMailboxMessage, GorynychProtocol.MetaExpectsReply, GorynychProtocol.MetaReplyReminder, GorynychProtocol.MetaHostBackgroundEvidence, GorynychProtocol.MetaBackgroundCompleteStream,
                GorynychProtocol.MetaSender, GorynychProtocol.MetaParentSessionId, GorynychProtocol.MetaFromSessionId,
                GorynychProtocol.MetaCodexLoadedIdle }) untrusted.Remove(name);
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
                (insertion is null || insertion.Journaled))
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
    async Task<InsertResult> InsertMessageOnRouteAsync(InsertRequest request, SessionUse use, JsonRpcConnection rpc, CancellationToken ct)
    {
        if (request.IdleBehavior != InsertIdleBehavior.PromptRequired)
            throw new InvalidOperationException("A pinned insertion cannot start a fallback turn.");
        ValidatePromptMediaSize(request.Blocks);
        return await InsertMessageCoreAsync(request, use, rpc, ct);
    }

    async Task<InsertResult> InsertMessageCoreAsync(InsertRequest request, SessionUse use, JsonRpcConnection? pinnedRpc, CancellationToken ct)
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
        // Only conductor-created mailbox insertions may supply journal provenance.
        meta.Remove(SteerMailboxMeta);
        if (request.Origin is MailboxInsertOrigin && request.Meta is { } mailboxMeta)
        {
            var provenance = new JsonObject();
            foreach (var name in new[] { GorynychProtocol.MetaMailboxMessage, GorynychProtocol.MetaOrigin,
                GorynychProtocol.MetaSender, GorynychProtocol.MetaFromSessionId })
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
            if (request.Origin is MailboxInsertOrigin && store.Get(request.SessionId)?.Hold is not null)
                return new(InsertOutcome.Refused, messageId, Reason: "turnNotSteerable");
            if (request.RequiredTurnKey is { } required && (feed.ForwardedClientTurn != required && feed.ForwardedMailboxTurn != required ||
                request.RequiredTurnId is { } requiredId && feed.HasEndMark(requiredId)))
                return new(InsertOutcome.Refused, messageId, Reason: "turnNotSteerable");
            if (pinnedRpc is not null && host.RouteOf(request.SessionId)?.Rpc != pinnedRpc)
                return new(InsertOutcome.RouteChanged, messageId);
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
                var promptPosition = feed.Journal.ReadAll().OfType<JsonObject>()
                    .Where(row => (string?)row["messageId"] == messageId && (string?)row["sessionUpdate"] == "user_message_chunk")
                    .Select(row => (string?)row["_meta"]?[GorynychProtocol.MetaPosition]).FirstOrDefault();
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
    async Task OnSteerAcceptedAsync(JsonObject record, JsonRpcConnection? source)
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
    async Task<bool> MarkPromptEndAsync(SessionFeed feed, string promptId, JsonNode? result, Exception? failure, string? hostSeq = null)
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
            await feed.PublishAsync(AcpJson.ToNode<SessionUpdate>(new SessionInfoUpdate { Meta = meta })!.AsObject(), except: null, () => { });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            feed.ReleaseEndMark(promptId);
            ServiceLog.Warn($"{feed.SessionId}: the end of prompt {promptId} could not be journaled: {e.Message}");
            return false;
        }
        TrySettleSteeredReadChecks(feed, promptId);
        return true;
        }
        finally { feed.EndMarkGate.Release(); }
    }

    /// <summary>
    /// The prompt ID of a turn the service starts itself (an opinion request, a report, a spawned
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
        // One turn at a time: an opinion request delivered as a turn waits for this one, and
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
            feed.ClientTurn = false;
            feed.TurnEnded();
            feed.TurnGate.Release();
        }
    }

    async Task<JsonNode?> PromptTurnAsync(ClientConnection client, JsonRpcRequest request, PromptRequest prompt, SessionRecord record,
        JsonRpcConnection rpc, SessionFeed feed, long turnKey, Action handed, Func<bool> cancelled, bool localCommand, string? messageId = null, TaskCompletionSource? handedSignal = null,
        CancellationToken ct = default, SessionFeed.V2Insertion? insertion = null)
    {
        if (handedSignal is not null || insertion is not null) ct.ThrowIfCancellationRequested();
        if (cancelled()) return Cancelled();
        // Journal the user's message, show it to the session's other clients, and use the
        // first prompt as the title until the harness provides one.
        messageId ??= SessionFeed.NewMessageId(); // one message, however many blocks
        // The prompt's ID goes with its text: a client on the link never gets its own text live, and
        // drops it when a resume after a reconnect sends it from the journal; the others learn its turn.
        var promptId = PromptIdOf(prompt);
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
        // A turn outlives the client that started it: closing the GUI must not stop the agent.
        // Stopping a turn is an explicit session/cancel, which must reach the agent after the
        // prompt, so both go through the session's forward gate.
        ReportAdmission? report = null;
        try
        {
            Task<JsonNode?> response;
            var startAttempted = false;
            await feed.ForwardGate.WaitAsync(CancellationToken.None);
            try
            {
                if (handedSignal is not null) ct.ThrowIfCancellationRequested();
                if (cancelled() || insertion?.Keyed == true && ct.IsCancellationRequested)
                {
                    // The entire message is already in the conversation. Acknowledge it
                    // and finish the turn without handing it to the adapter.
                    insertion?.Complete(SessionJournal.PromptReceiptState.Cancelled);
                    return Cancelled();
                }
                // Read the trusted stored assignment at admission, after the turn gates.
                var assignment = store.Get(record.SessionId)?.SpawnAssignment;
                var openAssignment = (string?)assignment?["status"] == "open" &&
                    (string?)assignment?["child"] == record.SessionId && (string?)assignment?["parent"] == record.ParentSessionId;
                report = AdmitReport(record, rpc, promptId!, "user:" + messageId, ReportCause.User,
                    openAssignment ? (string?)assignment?["assignmentId"] : null, messageId,
                    openAssignment ? (string?)assignment?["generation"] : null);
                var forwarded = WithReport(WithMessageId(request.Params, messageId), report);
                feed.BeginReminderActivityEpoch();
                startAttempted = true;
                response = await rpc.StartRequestAsync(request.Method, forwarded, CancellationToken.None);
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
            catch (JsonRpcException error) { ImportLocalReport(report, feed, null, error); await HandleReportResponseErrorAsync(report, error); throw; }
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
        finally { ForgetAdmission(report); }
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
        var pilot = modeChange ? await BeginCompletionParticipantPolicyAsync(sessionId, ct) : default;
        var pilotApplied = false;
        try
        {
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
            if (pilot.Fenced) ConfirmCompletionMembershipMutation(pilot.Saved, pilot.Verdict);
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
            pilotApplied = true;
            return configV2 ? V2ClientProjection.SessionResult(use.Feed.State()) : response;
        }
        finally { if (settingsChange) use.Feed.ReminderModeGate.Release(); }
        }
        finally { if (pilot.Fenced) EndCompletionMembershipMutation(pilotApplied); }
    }

    internal async Task ForwardNotificationAsync(string method, JsonNode? @params, string sessionId, string cancelOrigin = "service")
    {
        if (store.Get(sessionId) is not { } record) return;
        var host = HostOf(record);
        var feed = Feed(sessionId);
        await feed.ForwardGate.WaitAsync();
        try
        {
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
                    if (method == AcpMethods.Agent.SessionCancel && cancelOrigin == "client")
                    {
                        lock (holdAdmissionGate)
                        {
                            if (store.Get(sessionId)?.Hold?.Owner != "user")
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
                            else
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
    /// A service turn (an opinion request, a report), a spawned session's first turn and a turn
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
        feed.CancelV2Prompts();
        try { await CompletionUserCancelAsync(sessionId, new JsonObject { ["sessionId"] = sessionId }, "service"); }
        catch (IOException) when (store.Get(sessionId) is not { } current || HostOf(current).RouteOf(sessionId) is null)
        {
            // The loss path supplies the final state if the connection closed while cancelling.
        }
        await client.WithdrawV2RequestsAsync(sessionId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, cleanupStop.Token);
        deadline.CancelAfter(MoveCloseTimeout);
        try { await feed.WaitForV2IdleAsync(client, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !cleanupStop.IsCancellationRequested)
        {
            throw new JsonRpcException(JsonRpcException.InternalError, "The agent did not finish cancelling the session before close timed out.");
        }
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            var host = store.Get(sessionId) is { Deleted: false } record ? HostOf(record) : null;
            var route = host?.RouteOf(sessionId);
            var canClose = feed.UsersOutsideBackground == 0 && !feed.Clients().Any(watcher => watcher != client) &&
                route is { CanClose: true };
            // Only negotiated ACP v2 promises that native close stops independent background work.
            var stopsBackground = canClose && host!.IsUpstreamV2(route!.Rpc);
            if (feed.HasBackgroundWork && !stopsBackground) throw BackgroundCloseUnavailable();
            if (canClose && !await CloseInAgentAsync(host!, route!.Rpc, sessionId, ct, deadline.Token))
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
    /// Resolves a session for an operation that uses it (load, resume, prompt, opinion, a
    /// forwarded request) and registers the operation, so a draft is never discarded and a session
    /// never unloaded under it. While a discard, deletion or unload of the session is under way
    /// this waits for its outcome; a session that is gone by then is not found.
    /// </summary>
    async Task<SessionUse> UseAsync(string sessionId, CancellationToken ct, string? requestedAgent = null,
        bool preferCurrentOwnerIfBlocked = false)
    {
        await FindAsync(sessionId, ct); // an unknown ID fails here, before a feed exists for it
        var feed = Feed(sessionId);
        await feed.LifeGate.WaitAsync(ct);
        try
        {
            var record = await FindAsync(sessionId, ct);
            if (feed.Retired) throw NotFound(sessionId);
            record = await SwitchDriverAsync(record, feed, requestedAgent, ct, preferCurrentOwnerIfBlocked);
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

    Task<SessionUse> UseClientSessionAsync(ClientConnection client, string sessionId, JsonObject? meta, CancellationToken ct)
    {
        var explicitAgent = (string?)meta?[GorynychProtocol.MetaAgent];
        return UseAsync(sessionId, ct, explicitAgent ?? client.AgentScope, preferCurrentOwnerIfBlocked: explicitAgent is null);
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
        if (await HoldCompletionForCleanupAsync(record.SessionId, ct)) return Blocked();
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

    /// <summary>
    /// Ends a draft before anything reaches its agent. The mark must be on disk, since a draft
    /// left in the file is swept at the next start; if it cannot be saved the turn is refused.
    /// </summary>
    SessionRecord Promote(SessionRecord record)
    {
        if (!record.Draft) return record;
        try
        {
            return store.Update(record.SessionId, record.Agent, r => r.Draft = false, durable: true) ?? throw NotFound(record.SessionId);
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
            // A stopped adapter is not started just to decide a draft: it waits for `start`.
            if (IsStopping(record.Agent)) return false;
            if (feed.Retired || feed.Clients().Length > 0 || feed.Users > 0) return false;
            // An operation already registered may attach and let go again before Users reaches zero: check its generation last.
            if (afterClose is { } closeVersion && !feed.IsDiscardAfterClose(closeVersion)) return false;
            var fate = feed.Journal.HasTurns ? DraftFate.Kept
                : agents.TryGetValue(record.Agent, out var host) ? await DraftFateInAgentAsync(host, record, timeout.Token)
                : DraftFate.Hidden;
            switch (fate)
            {
                case DraftFate.Kept:
                    store.Update(sessionId, record.Agent, r => r.Draft = false);
                    ServiceLog.Warn($"{record.Agent}: {sessionId} was marked a draft but has history; kept");
                    return false;
                case DraftFate.Hidden:
                    Forget(feed, record, tombstone: true);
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
            return DraftFate.Dropped;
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
    /// (<see cref="AgentHost.Pin"/>).
    /// </summary>
    async Task<bool> CloseInAgentAsync(AgentHost host, JsonRpcConnection rpc, string sessionId, CancellationToken ct, CancellationToken deadline = default)
    {
        if (host.RouteOf(sessionId) is not { } on) return true;
        rpc = on.Rpc;
        try
        {
            if (options.Hosts is null) CancelLocalNativeReport(sessionId, "service");
            if (on.CanClose)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
                await rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId }, both.Token);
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
        host.MarkClosed(sessionId);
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
            feed.Journal.Delete();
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
                r.Deleted = true; r.Draft = false;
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

    /// <summary>Not a draft, not deleted, and either titled (every prompted session gets a title) or with a turn in its journal.</summary>
    bool HasHistory(SessionRecord r) =>
        !r.Draft && !r.Deleted && (!string.IsNullOrEmpty(r.Title) || JournalOf(r.SessionId).HasTurns);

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
    /// starts in the requested native mode, or its agent's default, whatever the caller's.
    /// </summary>
    internal async Task<JsonNode?> SpawnAsync(JsonRpcRequest request, CancellationToken ct)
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
                throw new JsonRpcException(JsonRpcException.InvalidParams, "mode must be a non-empty native permission mode ID, or omitted for the agent's defaults.");
        }
        mode ??= options.SessionDefaults?.ChildModeFor(host.Name);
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

        using var parentUse = await UseAsync(parentId, ct);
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
        async Task ConfirmAsync(JsonObject? childState)
        {
            if (parentUse.Feed.Retired || store.Get(parent.SessionId) is not { Deleted: false })
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
            askedAnyway = initiation == UserAsked ? WhyAskedAnyway(parentUse.Feed) : null;
            asks = initiation == Proposal || askedAnyway is not null;
            if (childState is not null && IsFullAccess(childState) && !InFullAccess(parentId))
            {
                asks = true;
                if (initiation == UserAsked) askedAnyway ??= "the child would have full access and this session does not";
            }
            if (!asks) return;
            callId = "gorynych-spawn-" + Interlocked.Increment(ref spawnCount);
            var what = $"Start a {host.DisplayName} session" + (title is null ? "" : $": {title}");
            var why = askedAnyway is null ? null : $"The agent says you asked for this; Gorynych asks you all the same, as {askedAnyway}.";
            RequestPermissionOutcome outcome;
            using var approvalWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            approvalWait.CancelAfter(options.SpawnApprovalTimeout);
            try
            {
                outcome = await AskToSpawnAsync(parentUse.Feed, parent, callId, what, host, cwd, prompt, title, mode, childState, configChoices, why, approvalWait.Token);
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
        if (mode is null) await ConfirmAsync(null);
        // The caller may have been deleted while the person decided.
        if (parentUse.Feed.Retired || store.Get(parent.SessionId) is not { Deleted: false })
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
        string childId;
        JsonObject childConfig;
        var assignmentId = Guid.NewGuid().ToString("N");
        try
        {
            (childId, childConfig) = await CreateChildAsync(parent, host, cwd, prompt, title, report, mode, configChoices,
                mode is null ? null : ConfirmAsync, () => asks, assignmentId, ct);
        }
        catch (Exception e)
        {
            await EndCardAsync(ToolCallStatus.Failed, $"Not started: {e.Message}");
            throw;
        }
        await EndCardAsync(ToolCallStatus.Completed, $"Started {host.DisplayName} session {childId}.");
        ServiceLog.Info($"{parent.Agent} {parent.SessionId}: spawned {host.Name} session {childId} in {cwd}" + (asks ? "" : ", as the user asked"));
        var result = new JsonObject { ["sessionId"] = childId, ["assignmentId"] = assignmentId, ["agent"] = host.Name };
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
        feed.CurrentOpinion is not null ? "this turn answers another session's question"
        : !feed.ClientTurn ? "this turn did not start with a prompt from the user"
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
        var permissions = mode is null ? "Agent defaults" : ModeDescription(childState!, mode);
        var configuration = config.Count == 0 ? "" : $"\nConfiguration: {config.ToJsonString(AcpJson.TextOptions)}";
        return AskPersonAsync(feed, parent, callId, what, input,
            $"{prompt}\n\nFolder: {cwd}\nPermissions: {permissions}{configuration}" + (why is null ? "" : $"\n\n{why}"),
            new PermissionOption { OptionId = "start", Name = "Start", Kind = PermissionOptionKind.AllowOnce },
            new PermissionOption { OptionId = "decline", Name = "Don't start", Kind = PermissionOptionKind.RejectOnce }, ct);
    }

    /// <summary>
    /// Shows something the service does for a session's agent as a tool call in that session's
    /// thread, and asks the person there with <c>session/request_permission</c> (allow once or
    /// reject, never always). Waits for a client if none is attached, and asks the next one if a
    /// client goes away before answering.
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
        while (true)
        {
            var client = await feed.WaitForClientAsync(_ => true, ct);
            try
            {
                // A withdrawn request (ct) sends the client $/cancel_request for this request.
                var answer = await client.AskPermissionAsync(ask, ct);
                return answer.Outcome;
            }
            catch (Exception e) when (e is IOException or TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                feed.Detach(client); // gone before answering: ask the next one
            }
        }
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
    /// Before a session that is not in full access asks one that is (docs/service-protocol.md,
    /// "Approvals"): the asked agent runs anything without asking the person, so it could act on the
    /// request with rights the asking session does not have. Asks the person on the asking session,
    /// as before a spawn. Returns when allowed; throws with what the agent is told otherwise.
    /// </summary>
    async Task ConfirmAskIntoFullAccessAsync(string callerId, SessionRecord asked, string question, CancellationToken ct)
    {
        using var use = await UseAsync(callerId, ct);
        var callId = "gorynych-confirm-" + Interlocked.Increment(ref spawnCount);
        var allow = new PermissionOption { OptionId = "ask", Name = "Ask", Kind = PermissionOptionKind.AllowOnce };
        RequestPermissionOutcome outcome;
        try
        {
            outcome = await AskPersonAsync(use.Feed, use.Record, callId, $"Ask {Who(asked)} for an opinion",
                new JsonObject { ["session_id"] = asked.SessionId, ["question"] = question },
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
            throw new JsonRpcException(JsonRpcException.InvalidRequest,
                $"The user declined to let this session ask session_id {asked.SessionId}, so it was not asked: that session runs in " +
                "full access and this one does not, so the user approves each such question. Go on without its opinion, or ask the user.");
        }
        await EndSpawnCardAsync(use.Feed, use.Record, callId, ToolCallStatus.Completed, "Allowed by the user.");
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
    async Task<(string Id, JsonObject Config)> CreateChildAsync(SessionRecord parent, AgentHost host, string cwd, string prompt, string? title,
        bool report, string? mode, IReadOnlyList<SessionConfigChoice> configChoices,
        Func<JsonObject?, Task>? confirm, Func<bool> approved, string assignmentId,
        CancellationToken ct)
    {
        using var operation = RegisterAgentOperation(host.Name);
        var rpc = await host.OpenTargetAsync(null, ct);
        var token = NewToken();
        // Not cancelled with the spawn: the agent may create the session anyway, and only its answer names it.
        // Session setup uses the agent's defaults. Config options and an explicit mode are applied
        // and checked before publishing or prompting it.
        var newSession = new NewSessionRequest { Cwd = cwd, McpServers = WithPeers([], token, PeerProofSupported(host, rpc)), SystemPrompt = SystemPromptFor(host) };
        newSession.Meta = PeerMetaFor(host, newSession.Meta);
        RequireConfigOptions(newSession, configChoices);
        var creating = await rpc.StartRequestAsync(AcpMethods.Agent.SessionNew, AcpJson.ToNode(newSession),
            CancellationToken.None);
        JsonNode? created;
        try
        {
            created = await creating.WaitAsync(ct);
            UpstreamAcp.MarkFullAccess(host.Name, created);
        }
        catch (OperationCanceledException)
        {
            RunCleanup(async () =>
            {
                try
                {
                    if ((string?)(await creating)?["sessionId"] is { } late) await AbandonNewSessionAsync(host, rpc, late, cwd);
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
        var id = (string?)created?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{host.Name} created a session without an ID");
        var feed = Feed(id);
        await feed.TurnGate.WaitAsync(CancellationToken.None); // a new session's: free
        SessionRecord record;
        try
        {
            BindToken(token, id);
            if (options.PeerServerCommand is { Count: > 0 } && PeerProofSupported(host, rpc)) managedPeerRoutes[id] = rpc;
            host.MarkLive(id, rpc);
            host.DoneOpening(rpc);
            feed.CaptureState(created);
            if (configChoices.Count > 0)
            {
                // Model first, then effort/thinking checked against the model it now runs; no
                // prompt runs until every value is confirmed.
                var state = await ApplyConfigOptionsAsync(host, rpc, id, configChoices,
                    created as JsonObject ?? new JsonObject(), ct);
                feed.CaptureState(state);
            }
            store.Update(id, host.Name, rec =>
            {
                // A list that found the session in its agent just now has shown it already: it stays listed.
                rec.Draft = rec.Cwd.Length == 0;
                rec.Cwd = cwd;
                rec.PeerToken = token;
                rec.ParentSessionId = parent.SessionId;
                rec.ReportToParent = report;
                if (title is null) return;
                rec.Title = title;
                rec.TitleSource = SpawnTitle;
            });
            SaveCurrentUpstreamConfig(host.Name, id, feed);
            if (mode is not null)
            {
                await SetChildModeAsync(rpc, id, feed, mode, host.Name, ct);
                await confirm!(feed.State());
                if (store.Get(parent.SessionId) is not { Deleted: false })
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, "The calling session was deleted, so the session was not started.");
            }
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
            record = store.CommitSpawnAssignment(id, assignmentId, prompt, approved());
            if (title is not null && host.CanSetTitle) await SetNativeTitleAsync(host, rpc, id, title);
        }
        catch
        {
            feed.TurnGate.Release();
            await AbandonNewSessionAsync(host, rpc, id, cwd);
            throw;
        }
        feed.Activity.Begin();
        var wasApproved = approved();
        Track(Task.Run(() => SpawnedTurnAsync(feed, record, parent, prompt, wasApproved)));
        return (id, EffectiveModelConfig(feed.State()));
    }

    /// <summary>
    /// Writes a name the service was given (a <c>spawn_session</c> title) as the session's native
    /// title, for an adapter that can (<c>_gorynych/set_title</c>), so the harness's own apps show it
    /// too. The overlay keeps it either way, so a failure is only logged.
    /// </summary>
    static async Task SetNativeTitleAsync(AgentHost host, JsonRpcConnection rpc, string sessionId, string title)
    {
        try
        {
            await rpc.SendRequestAsync(GorynychProtocol.MethodSetTitle, new JsonObject { ["sessionId"] = sessionId, ["title"] = title });
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            ServiceLog.Warn($"{host.Name} {sessionId}: the native title was not set: {e.Message}");
        }
    }

    /// <summary>
    /// Takes back a session whose creation or setup failed before its first turn (a spawned child,
    /// or a client's session/new): closes it in its agent, deletes it there when the agent can (it
    /// never had a turn), and forgets it. If the agent cannot be reached the session stays hidden.
    /// </summary>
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
    /// After a turn of a spawned session (its first one, or one a client prompted; not opinion
    /// or report turns): unless its spawn said otherwise, tells its parent in the background
    /// that the turn ended, with the child's ID, title and final message. A report to an archived
    /// parent is dropped (logged): it would start a turn there.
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
        if (await HoldCompletionForCleanupAsync(sessionId, cleanupStop.Token)) return;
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
            if (await HoldCompletionForCleanupAsync(feed.SessionId, cleanupStop.Token)) return;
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
        lock (completionPilotGate)
        {
            if (CompletionPendingOnRoute(sessionId, on, out _) || !completionAutoClosing.Add(sessionId)) return;
        }
        try
        {
            await CloseInAgentAsync(host, on.Rpc, sessionId, cleanupStop.Token);
            ServiceLog.Info($"{record.Agent} {sessionId}: unloaded from its agent, {why(host)}");
        }
        finally { lock (completionPilotGate) completionAutoClosing.Remove(sessionId); }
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
    /// overlay. Idempotent. Only a flag: nothing is closed, cancelled or unloaded, and nothing
    /// else ever clears it. A change is announced as <c>updated</c> at once and published to the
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
        var pilot = await BeginCompletionParticipantPolicyAsync(target, ct);
        var pilotApplied = false;
        try
        {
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
            SessionRecord record;
            bool changed;
            await archiveGate.WaitAsync(ct);
            try
            {
                if (pilot.Fenced) ConfirmCompletionMembershipMutation(pilot.Saved, pilot.Verdict);
                record = store.Get(target) is { Deleted: false } now ? now : throw NotFound(target);
                changed = record.Archived != archived;
                if (changed)
                {
                    record = store.Update(target, record.Agent, r => r.Archived = archived) ?? throw NotFound(target);
                    var info = new JsonObject
                    {
                        ["sessionUpdate"] = "session_info_update",
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaArchived] = archived },
                    };
                    // A session the service has never journaled gets its history from its agent at its
                    // first load (LoadAsync); a journal holding only this would hide that history.
                    await use.Feed.PublishAsync(info, except: null, () => { }, journal: use.Feed.Journal.Count > 0);
                }
            }
            finally
            {
                archiveGate.Release();
            }
            if (changed) ServiceLog.Info($"{record.Agent} {target}: {(archived ? "archived" : "restored")}{(from is null ? "" : $" by {from}")}");
            if (changed && !archived) { QueueReportDeliveries(target); QueueMailbox(target); }
            var result = new JsonObject();
            if (from is not null) result["text"] = ArchiveText(record, archived, changed, self: from == target);
            pilotApplied = true; return result;
        }
        }
        finally { if (pilot.Fenced) EndCompletionMembershipMutation(pilotApplied); }
    }

    /// <summary>What <c>archive_session</c> and <c>restore_session</c> tell the agent: which session, and what it means now.</summary>
    static string ArchiveText(SessionRecord r, bool archived, bool changed, bool self)
    {
        var who = Who(r) + (self ? " (this session)" : "");
        return (archived, changed) switch
        {
            (true, true) => $"Archived {who}. It is now hidden from list_agents and from the user's session list; nothing in it is lost. " +
                "send_message still reaches it, and restore_session brings it back.",
            (true, false) => $"{who} was already archived, so nothing changed. send_message still reaches it, and restore_session brings it back.",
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
        machinePeers?.LocalChanged();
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
    internal async Task<SessionRead> ReadAsync(string sessionId, string? cursor, int limit, bool thoughts, int? budget, CancellationToken ct)
    {
        using var use = await UseAsync(sessionId, ct); // its end starts the idle timer of a session loaded for this
        var feed = use.Feed;
        var host = HostOf(use.Record);
        if (!feed.Journal.HasTurns && !host.IsLive(sessionId))
        {
            try { await LoadHistoryAsync(use, ct); }
            catch (Exception e) when (e is JsonRpcException or IOException) { throw new UnreadableException(use.Record, e); }
        }
        var page = SessionReader.Read(feed.Journal.ReadAll().Where(u => !SubagentRouting.IsPreview(u)).ToList(), cursor, limit, thoughts, budget, use.Record.Agent);
        return new SessionRead(store.Get(sessionId) ?? use.Record, host.IsLive(sessionId), page, feed.TurnGate.CurrentCount == 0, feed.Journal.Trimmed);
    }

    /// <summary>
    /// Loads a session the journal has no turn of in its agent, journaling the agent's replay; it
    /// is unloaded again after its idle timer, like a session woken for service turns. Does nothing
    /// when the agent cannot load sessions (Claude), or the session was loaded meanwhile.
    /// </summary>
    async Task LoadHistoryAsync(SessionUse use, CancellationToken ct)
    {
        var record = use.Record;
        var host = HostOf(record);
        await host.GetAsync(ct);
        if (!host.CanLoad) return;
        await host.AwaitHostOfAsync(record, ct);
        await use.Feed.OpenGate.WaitAsync(ct);
        try
        {
            if (host.IsLive(record.SessionId) || use.Feed.Journal.HasTurns) return;
            var guardConfig = host.Name is "claude-acp" or "codex-acp";
            if (guardConfig) await use.Feed.ReminderModeGate.WaitAsync(ct);
            try
            {
                if (host.IsLive(record.SessionId) || use.Feed.Journal.HasTurns) return;
                var rpc = await host.OpenTargetAsync(record.SessionId, ct);
                try
                {
                    if (guardConfig)
                    {
                        await OpenCoreAsync(host, rpc, record, use.Feed.State(), ct);
                        ServiceLog.Info($"{host.Name}: loaded {record.SessionId} to read its history");
                        return;
                    }
                    var opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionLoad, AcpJson.ToNode(new LoadSessionRequest
                    {
                        SessionId = record.SessionId, Cwd = record.Cwd, McpServers = PeersFor(record.SessionId), SystemPrompt = SystemPromptFor(host),
                        Meta = PeerMetaFor(host, null),
                    }), ct) as JsonObject;
                    UpstreamAcp.MarkFullAccess(host.Name, opened);
                    opened = await RestoreSwitchedModelChoicesAsync(host, rpc, record.SessionId, opened, ct);
                    host.MarkLive(record.SessionId, rpc);
                    use.Feed.CaptureState(opened);
                    CompleteSwitchedOpen(record);
                    ServiceLog.Info($"{host.Name}: loaded {record.SessionId} to read its history");
                }
                finally
                {
                    host.DoneOpening(rpc);
                }
            }
            finally { if (guardConfig) use.Feed.ReminderModeGate.Release(); }
        }
        finally
        {
            use.Feed.OpenGate.Release();
        }
    }

    /// <summary><c>_gorynych/read {sessionId, cursor?, limit?, thoughts?}</c> → <c>{updates, nextCursor?, total, inProgress, trimmed}</c>.</summary>
    internal async Task<JsonNode?> ReadMethodAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        var cursor = (string?)request.Params?["cursor"];
        var limit = request.Params?["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : SessionReader.DefaultLimit;
        var thoughts = request.Params?["thoughts"] is JsonValue t && t.TryGetValue<bool>(out var b) && b;
        SessionRead read;
        try
        {
            read = await ReadAsync(sessionId, cursor, limit, thoughts, budget: null, ct);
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
            ["updates"] = new JsonArray(read.Page.Updates.Select(u => (JsonNode)u).ToArray()),
            ["total"] = read.Page.Total,
            ["inProgress"] = read.InProgress,
            ["trimmed"] = read.Trimmed,
        };
        if (read.Page.NextCursor is { } next) result["nextCursor"] = next;
        return result;
    }

    // ---------------------------------------------------------------- opinions between agents

    /// <summary>
    /// <c>_gorynych/opinion</c>: asks the agent of <c>sessionId</c> for an opinion. A call from
    /// the peers MCP server carries its token, which names the asking session and its agent.
    /// </summary>
    /// <param name="linkGone">Whether the asker's link to the service is gone (<see cref="AskAsync"/>).</param>
    internal async Task<JsonNode?> OpinionAsync(JsonRpcRequest request, CancellationToken ct, Func<bool>? linkGone = null)
    {
        var target = (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
        var text = (string?)request.Params?["text"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "text is required");
        var sender = (string?)request.Params?["sender"];
        string? from = null;
        if ((string?)request.Params?["_meta"]?[GorynychProtocol.MetaPeerToken] is { } token)
        {
            from = peerTokens.TryGetValue(token, out var sid) ? sid : throw new JsonRpcException(JsonRpcException.InvalidRequest, "Unknown peer token");
            if (from == target)
                throw new JsonRpcException(JsonRpcException.InvalidParams,
                    $"\"{target}\" is this session's own session_id; ask_agent asks another session." + AskableHint(from));
            sender = $"peer_{store.Get(from)?.Agent ?? "agent"}";
        }
        var askId = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaAskId];
        if (askId is not null && request.Params?["_meta"]?[GorynychProtocol.MetaReclaim] is JsonValue r && r.TryGetValue<bool>(out var reclaim) && reclaim)
            return await ReclaimAsync(askId, target, from, ct);
        if (from is not null && Feed(from).CurrentOpinion is { } answering)
            throw new JsonRpcException(JsonRpcException.InvalidRequest,
                $"This session is answering opinion request {answering}, so it cannot ask another session during this turn. " +
                $"Send your answer with the reply tool, passing message_id \"{answering}\"; if another opinion would help, say so in the answer.");
        // The asked agent sees who asks by the asking session's real ID, which it can pass to ask_agent;
        // sender (peer_claude) is only a label for GUIs.
        var origin = from is not null && store.Get(from) is { } asking ? $"from {Who(asking)}" : $"from {sender ?? "a Gorynych client"}";
        return await AskAsync(target, text, new Asker(from, sender ?? "peer_agent", origin, Outside: null, askId), onState: null, ct, linkGone);
    }

    /// <summary>
    /// Who asks for an opinion: a session (<see cref="From"/>, named by its peer token), an agent
    /// outside Gorynych (<see cref="Outside"/>, the host object of <c>_gorynych/mcp_message</c>), or
    /// a client. <see cref="Origin"/> is how the request's first line names the asker.
    /// </summary>
    /// <param name="AskId">The asker's own name for the question (<c>gorynych/askId</c>), passed on to the host, by which the asker
    /// takes the answer from the next service should this one restart meanwhile.</param>
    internal sealed record Asker(string? From, string Sender, string Origin, JsonObject? Outside, string? AskId = null)
    {
        /// <summary>An agent asks, so errors say how to recover.</summary>
        public bool IsAgent => From is not null || Outside is not null;
    }

    /// <summary>
    /// Asks <paramref name="target"/> for an opinion on behalf of <paramref name="asker"/>: through
    /// its agent's live-note path when it has one and runs, else in a turn, waking the session for
    /// it if needed. <paramref name="onState"/> hears each change of state (waiting for the running
    /// turn, starting the session, asked), for an outside agent's progress notifications.
    /// </summary>
    /// <param name="linkGone">Asked when <paramref name="ct"/> is cancelled: whether the asker's link to the service
    /// is gone (rather than the asker withdrawing its question). A question the asker named (<see cref="Asker.AskId"/>)
    /// then goes on, and the asker takes its answer when it comes back (<see cref="ReclaimAsync"/>).</param>
    internal async Task<JsonNode?> AskAsync(string target, string text, Asker asker, Action<string>? onState, CancellationToken ct, Func<bool>? linkGone = null)
    {
        if (Draining) throw Restarting();
        if (asker.AskId is not { } askId) return await AskOnceAsync(target, text, asker, onState, ct);
        // Asked here: what a host reports of it is this service's own. It is kept by its askId, and runs
        // whatever becomes of the asker's link: an asker that lost it comes back for the answer, as after a restart.
        var own = new Reclaim(target, asker.From, own: true);
        if (!reclaims.TryAdd(askId, own))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"The question {askId} is being asked already.");
        KeepSweeping();
        var withdraw = new CancellationTokenSource();
        // The asker withdrew it ($/cancel_request on a link that stays): so does the service, at once. The
        // connection cancels the request in its read loop, so the question is withdrawn before the asker's
        // next message is read, and an answer that comes later is no answer to take. A link that dropped is
        // closed before its requests are cancelled: then the question goes on, for the asker to take.
        // The callback lives as long as the question, not this call: the wait below registers on the token
        // after it, so its callback runs first and may end this call within the cancel.
        var withdrawn = ct.Register(() =>
        {
            if (linkGone?.Invoke() == true) return;
            own.Fail(new OperationCanceledException($"question {askId} was withdrawn by its asker"));
            withdraw.Cancel();
        });
        var listening = new StrongBox<bool>(true); // progress is for an asker still waiting here
        var run = Task.Run(() => AskOnceAsync(target, text, asker, onState is null ? null : s =>
        {
            if (!Volatile.Read(ref listening.Value)) return;
            try { onState(s); }
            catch (Exception e) { ServiceLog.Warn($"opinion: progress of question {askId} not sent: {e.Message}"); }
        }, withdraw.Token));
        _ = run.ContinueWith(t =>
        {
            withdrawn.Dispose();
            if (t.IsCompletedSuccessfully) own.Give(t.Result);
            else own.Fail(t.Exception?.InnerException ?? new OperationCanceledException("the question was withdrawn"));
        }, TaskScheduler.Default);
        try
        {
            var answer = await own.Answer.Task.WaitAsync(ct);
            // The link went as the answer came: it stays for the asker to take when it comes back.
            if (linkGone?.Invoke() == true) throw new IOException($"the asker of question {askId} is gone; its answer waits for it");
            if (!own.TryTake()) throw AskLost(target);
            return answer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (options.AskWaitEnded is { } ended) await ended(askId);
            ServiceLog.Info(linkGone?.Invoke() == true
                ? $"opinion: the asker of question {askId} to {target} lost its link; the question goes on for it to take"
                : $"opinion: the asker withdrew question {askId} to {target}");
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException && own.Answer.Task.IsFaulted)
        {
            // It failed: said once, here, unless an asker that came back took the failure already.
            if (!own.TryTake()) throw AskLost(target);
            throw;
        }
        finally
        {
            Volatile.Write(ref listening.Value, false);
        }
    }

    async Task<JsonNode?> AskOnceAsync(string target, string text, Asker asker, Action<string>? onState, CancellationToken ct)
    {
        var use = await UseAskedAsync(target, asker, ct);
        var turnHasUse = false; // an opinion turn releases the use when the turn ends, which may be after the answer
        var unload = false; // the person declined a question into a session this call loaded only for it
        try
        {
            var record = use.Record;
            JsonRpcConnection rpc;
            var woken = false; // by this call, so a failed turn is a failure to start
            try
            {
                // Not loaded in its agent: loaded now, and unloaded again after its idle timer.
                woken = !HostOf(record).IsLive(target);
                if (woken) onState?.Invoke(StartingState(target));
                (rpc, _) = await EnsureLiveAsync(record, ct);
            }
            catch (Exception e) when (asker.IsAgent && e is not OperationCanceledException)
            {
                // Held by another app (its agent says so: _gorynych/open_elsewhere): only closing it there helps.
                if ((await OpenElsewhereAsync([record], ct)).GetValueOrDefault(record.SessionId) is { } holder)
                    throw OpenElsewhereError(record, holder, asker, e);
                throw CouldNotStart(record, e, asker);
            }
            // Open for reading only, as an agent opens one another app holds: it takes no question, said at once.
            if (asker.IsAgent && use.Feed.ReadOnly is { } readOnly)
            {
                unload = woken;
                var why = new JsonRpcException(JsonRpcException.InvalidRequest, readOnly.Reason);
                throw readOnly.OpenElsewhere is { } holder ? OpenElsewhereError(record, holder, asker, why) : CouldNotStart(record, why, asker);
            }
            // Its mode now, as its agent reports it once it is loaded: for a session that was not, the
            // mode it was loaded in. An agent outside Gorynych is approved by its own host.
            var confirmed = false;
            if (asker.From is { } from && InFullAccess(target) && !InFullAccess(from))
            {
                try
                {
                    await ConfirmAskIntoFullAccessAsync(from, record, text, ct);
                }
                catch
                {
                    unload = woken;
                    throw;
                }
                confirmed = true;
            }
            ServiceLog.Info($"opinion: {asker.From ?? asker.Sender} asks {record.Agent} {target}");
            var forwarded = new JsonObject
            {
                ["sessionId"] = target,
                ["text"] = $"[Opinion request · {asker.Origin}]\n{text}",
                ["sender"] = asker.Sender,
                ["_meta"] = AskerMeta(asker), // for the user message the agent reports for it
            };
            if (asker.From is not null) forwarded["fromSessionId"] = asker.From;
            // For the host, which keeps the answer for the next service if this one goes before it comes.
            if (asker.AskId is not null) forwarded["askId"] = asker.AskId;
            // A live-note path answers at once when its agent cannot take the request, so it counts
            // as asked only after a moment.
            using var askedLater = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var markedBefore = false; long markVersion = 0;
            if (onState is not null)
                _ = Task.Delay(TimeSpan.FromMilliseconds(500), askedLater.Token)
                    .ContinueWith(t => { if (!t.IsCanceled) onState(AskedState(target)); }, TaskScheduler.Default);
            try
            {
                // Serialize the live-note handoff with a user stop. A held request waits
                // without occupying the session's turn gate.
                Task<JsonNode?> response;
                while (true)
                {
                    await use.Feed.ForwardGate.WaitAsync(ct);
                    TaskCompletionSource? waiter = null;
                    try
                    {
                        if (use.Feed.Retired) throw NotFound(target);
                        if (store.Get(target)?.Hold is not null)
                            waiter = heldTurnWaiters.GetOrAdd(target, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                        else
                        {
                            markedBefore = use.Feed.MarkOtherSessionText(out markVersion);
                            response = await rpc.StartRequestAsync(GorynychProtocol.MethodOpinion, forwarded, ct);
                            break;
                        }
                    }
                    finally { use.Feed.ForwardGate.Release(); }
                    await waiter.Task.WaitAsync(ct);
                }
                var answer = await response.WaitAsync(ct);
                if (record.Draft)
                {
                    // It answered, so it has history now.
                    try { Promote(record); }
                    catch (JsonRpcException e) { ServiceLog.Warn($"{record.Agent} {target}: {e.Message}"); }
                }
                return answer;
            }
            catch (JsonRpcException e) when (e.Code is JsonRpcException.MethodNotFound or JsonRpcException.InvalidRequest)
            {
                // No live-note path (Kimi), or the agent is not running (Claude refuses while its process
                // is down): ask in a turn, which in the second case starts the agent just for it.
                use.Feed.UnmarkOtherSessionText(markedBefore, markVersion);
                askedLater.Cancel();
                if (e.Code == JsonRpcException.InvalidRequest)
                {
                    woken = true;
                    onState?.Invoke(StartingState(target));
                }
                turnHasUse = true;
                return await OpinionTurnAsync(use, rpc, asker, text, woken, confirmed, onState, ct);
            }
            finally
            {
                askedLater.Cancel();
            }
        }
        finally
        {
            if (!turnHasUse) use.Dispose(); // closes the session again if the service woke it for this
            if (unload) await UnloadNowAsync(use.Feed);
        }
    }

    /// <summary>Who asks, in the <c>_meta</c> keys the journal keeps on a request: the same on the live-note path as in a turn.</summary>
    static JsonObject AskerMeta(Asker asker)
    {
        var meta = new JsonObject { [GorynychProtocol.MetaSender] = asker.Sender };
        if (asker.From is not null) meta[GorynychProtocol.MetaFromSessionId] = asker.From;
        if (asker.Outside is not null) meta[GorynychProtocol.MetaOutside] = asker.Outside.DeepClone();
        return meta;
    }

    static string WaitingState(string sessionId) => $"Waiting for session_id {sessionId} to finish its running turn.";
    static string StartingState(string sessionId) => $"Starting session_id {sessionId} to answer.";
    static string AskedState(string sessionId) => $"Asked session_id {sessionId}; waiting for its answer.";

    /// <summary>For an agent that asks: the asked session could not be started (or failed at once after it was).</summary>
    /// <summary>For an agent that asks: the asked session is open in another app, which holds it.</summary>
    static JsonRpcException OpenElsewhereError(SessionRecord record, string holder, Asker asker, Exception e) =>
        new(e is JsonRpcException rpc ? rpc.Code : JsonRpcException.InvalidRequest,
            $"{Who(record)} is open in {holder}, which holds it, so it cannot be asked until it is closed there. " +
            $"Ask another session from {(asker.Outside is not null ? "list_sessions" : "list_agents")}, or ask the user to close it in {holder}.");

    static JsonRpcException CouldNotStart(SessionRecord record, Exception e, Asker asker)
    {
        var reason = e.Message.TrimEnd();
        if (!reason.EndsWith('.')) reason += ".";
        return new JsonRpcException(e is JsonRpcException rpc ? rpc.Code : JsonRpcException.InternalError,
            $"{Who(record)} could not be started to answer: {reason} " + (asker.Outside is not null
                ? "Ask another session from list_sessions, or ask the user to open that session in Gorynych and check it."
                : "Ask another session from list_agents, or ask the user to open that session and check it."));
    }

    /// <summary>The asked session; for an agent that asks, an unknown ID fails with the IDs it can pass instead.</summary>
    async Task<SessionUse> UseAskedAsync(string target, Asker asker, CancellationToken ct)
    {
        try
        {
            return await UseAsync(target, ct);
        }
        catch (JsonRpcException e) when (asker.IsAgent && e.Code == JsonRpcException.ResourceNotFound)
        {
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, asker.Outside is not null
                ? UnknownToOutside(target)
                : $"No session \"{target}\". Pass an exact session_id from list_agents." + AskableHint(asker.From!));
        }
    }

    /// <summary>What an agent outside Gorynych is told for a session ID that names no session.</summary>
    internal string UnknownToOutside(string target) =>
        $"No session \"{target}\". Pass an exact session_id from list_sessions." + Hint(" Sessions in Gorynych:",
            WithHistory().Where(c => !c.Record.Archived).Select(c => c.Record), self: "",
            "\n- and more: list_sessions shows them all", " There is no session in Gorynych now.");

    /// <summary>
    /// How a message the service puts in front of an agent names a session: its exact ID, labelled
    /// <c>session_id</c> so the agent can pass it to <c>ask_agent</c>, then its agent and title.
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
    /// archived ones only when asked for (<c>ask_agent</c> reaches those too).
    /// </summary>
    IEnumerable<(SessionRecord Record, bool Live)> Askable(string? self, bool includeArchived = false) =>
        WithHistory().Where(c => c.Record.SessionId != self && (includeArchived || !c.Record.Archived));

    /// <summary>For a peer tool's error: the first sessions the caller can ask, so it can retry with an exact ID.</summary>
    string AskableHint(string self) => Hint(" Sessions you can ask:", Askable(self).Select(c => c.Record), self,
        "\n- and more: list_agents shows them all", " There is no other session to ask now.");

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
    /// Asks an agent without a live-note path (Kimi), or one that is not running (Claude), in an
    /// ordinary <c>session/prompt</c> turn, marked with the asking session and a <c>message_id</c>.
    /// The turn waits for the session's current turn, since ACP cannot inject into a running one.
    /// The answer is the agent's <c>reply</c> tool call (<c>_gorynych/reply</c>), or else the turn's
    /// own text. Takes over <paramref name="use"/> and releases it when the turn ends.
    /// </summary>
    /// <param name="woken">The service loaded or started the session for its turns, so a failure here is a failure to start.</param>
    /// <param name="confirmed">The person was already asked about this question going into full access.</param>
    async Task<JsonNode?> OpinionTurnAsync(SessionUse use, JsonRpcConnection rpc, Asker asker, string question,
        bool woken, bool confirmed, Action<string>? onState, CancellationToken ct)
    {
        var record = use.Record;
        var feed = use.Feed;
        var messageId = $"m{runTag}-{Interlocked.Increment(ref opinionCount)}";
        var pending = new PendingOpinion(record.SessionId);
        pendingOpinions[messageId] = pending;
        var turnStarted = false;
        var unload = false; // declined: the session this call woke goes again at once
        try
        {
        RetryOpinionAfterHold:
            if (feed.TurnGate.CurrentCount == 0) onState?.Invoke(WaitingState(record.SessionId));
            await feed.TurnGate.WaitAsync(ct);
            // Either session's mode may have changed while the question waited for the turn: checked
            // again, and asked, with the turn let go meanwhile, if it was not asked before.
            if (!confirmed && asker.From is { } from && InFullAccess(record.SessionId) && !InFullAccess(from))
            {
                feed.TurnGate.Release();
                try
                {
                    await ConfirmAskIntoFullAccessAsync(from, record, question, ct);
                }
                catch
                {
                    unload = woken;
                    throw;
                }
                if (feed.TurnGate.CurrentCount == 0) onState?.Invoke(WaitingState(record.SessionId));
                await feed.TurnGate.WaitAsync(ct);
            }
            Task turnDone;
            string? askedPromptId = null; // once its message is out
            var waitingForHold = false;
            feed.Activity.Begin();
            try
            {
                if (feed.Retired) throw NotFound(record.SessionId);
                record = Promote(record);
                rpc = await RpcForTurnAsync(record, rpc, ct, forAgent: true);
                var text = OpinionPrompt(asker, messageId, question);
                var meta = new JsonObject
                {
                    [GorynychProtocol.MetaOrigin] = "peer",
                    [GorynychProtocol.MetaSender] = asker.Sender,
                    [GorynychProtocol.MetaOpinion] = messageId,
                };
                if (asker.From is not null) meta[GorynychProtocol.MetaFromSessionId] = asker.From;
                if (asker.Outside is not null) meta[GorynychProtocol.MetaOutside] = asker.Outside.DeepClone();
                var askedId = SessionFeed.NewMessageId();
                var promptId = ServicePromptId(askedId);
                meta[GorynychProtocol.MetaPromptId] = promptId;
                var asked = AcpJson.ToNode<SessionUpdate>(new SessionUpdateUserMessageChunk
                {
                    Content = new TextContent { Text = text }, MessageId = askedId, Meta = meta,
                })!.AsObject();
                Task<JsonNode?> response;
                await feed.ForwardGate.WaitAsync(CancellationToken.None);
                var forwardHeld = true;
                try
                {
                    if (store.Get(record.SessionId)?.Hold is not null)
                    {
                        var waiter = heldTurnWaiters.GetOrAdd(record.SessionId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                        feed.ForwardGate.Release(); forwardHeld = false;
                        feed.Activity.End(); feed.TurnGate.Release();
                        waitingForHold = true;
                        await waiter.Task.WaitAsync(ct);
                        goto RetryOpinionAfterHold;
                    }
                    await feed.PublishAsync(asked, except: null, () => store.Touch(record.SessionId));
                    askedPromptId = promptId;
                    feed.BeginOpinionTurn(messageId);
                    var promptMeta = meta.DeepClone().AsObject();
                    // For the host, as on the live-note path; not journaled with the request.
                    if (asker.AskId is not null) promptMeta[GorynychProtocol.MetaAskId] = asker.AskId;
                    response = await rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, WithMessageId(AcpJson.ToNode(new PromptRequest
                    {
                        SessionId = record.SessionId,
                        Prompt = [new TextContent { Text = text }],
                        Meta = promptMeta,
                    }), askedId), CancellationToken.None);
                }
                finally
                {
                    if (forwardHeld) feed.ForwardGate.Release();
                }
                turnDone = response.ContinueWith(async t =>
                {
                    try
                    {
                        if (t.IsCompletedSuccessfully) KeepMark(feed, t.Result);
                        // The end of its turn, before the session takes the next one; one that goes on in a
                        // host a restart leaves running is marked by the next service.
                        var failure = t.Exception?.InnerException;
                        if (!LivesOnInHost(failure)) await MarkPromptEndAsync(feed, promptId, t.IsCompletedSuccessfully ? t.Result : null, failure);
                    }
                    finally
                    {
                        pending.TurnText = feed.EndOpinionTurn();
                        pending.TurnError = t.Exception?.InnerException;
                        feed.Activity.End();
                        feed.TurnEnded();
                        feed.TurnGate.Release();
                        use.Dispose(); // the turn may end after the answer: the session's idle time starts only now
                    }
                }, TaskScheduler.Default).Unwrap();
                turnStarted = true;
                onState?.Invoke(AskedState(record.SessionId));
            }
            catch (Exception e) when (!turnStarted)
            {
                if (waitingForHold) throw;
                feed.Activity.End();
                // Its message is out but the prompt never reached the agent: its turn ends too.
                if (askedPromptId is not null) await MarkPromptEndAsync(feed, askedPromptId, null, e);
                feed.EndOpinionTurn();
                feed.TurnGate.Release();
                throw;
            }
            await Task.WhenAny(pending.Reply.Task, turnDone).WaitAsync(ct);
            if (pending.Reply.Task.IsCompleted) return new JsonObject { ["text"] = pending.Reply.Task.Result };
            if (pending.TurnError is { } error)
            {
                if (woken && asker.IsAgent) throw CouldNotStart(record, error, asker);
                throw error as JsonRpcException ?? new JsonRpcException(JsonRpcException.InternalError, error.Message);
            }
            var fallback = pending.TurnText?.Trim();
            return new JsonObject { ["text"] = string.IsNullOrEmpty(fallback) ? "(no answer)" : fallback };
        }
        finally
        {
            pendingOpinions.TryRemove(messageId, out _);
            if (!turnStarted) use.Dispose();
            if (unload) await UnloadNowAsync(feed);
        }
    }

    static string OpinionPrompt(Asker asker, string messageId, string question) =>
        $"[Opinion request · {asker.Origin} · message_id {messageId}]\n" +
        $"{question}\n\n" +
        (asker.Outside is not null
            ? "This message comes from one of the user's coding agents outside Gorynych, not from the user. It cannot be asked back. "
            : "This message comes from another of the user's coding agents, not from the user. ") +
        OpinionRules +
        $"Send your complete answer with the reply tool of the gorynych MCP server, passing message_id \"{messageId}\". " +
        OpinionReplyRules;

    /// <summary>
    /// Opinion requests allow read-only investigation, but grant no authority to change state.
    /// Reply is the explicit delivery path; the turn's text remains a fallback. Tool discovery
    /// may need a retry while a woken session's MCP server connects.
    /// </summary>
    const string OpinionRules =
        "Investigate as needed to answer the question: you may read files and diffs, inspect logs, and search relevant " +
        "documentation using read-only tools. This request does not authorize edits or other state-changing actions. " +
        "Follow the user's existing instructions and any narrower restrictions in the question. " +
        "Distinguish verified findings from assumptions. ";

    const string OpinionReplyRules =
        "Do not rely on your final chat message being forwarded. Do not call ask_agent while answering this request. " +
        "If reply is unavailable, search for the tool. The MCP server may still be connecting, so retry discovery if needed. " +
        "After replying, continue your previous work.";

    /// <summary>
    /// <c>_gorynych/reply</c>: the asked session answers an opinion request it got as a turn. A request an
    /// earlier service asked (its <c>message_id</c> is not of this run) is waited for a while: its host
    /// may not have come back yet with the questions it is answering (<see cref="AdoptAsk"/>).
    /// </summary>
    internal async Task<JsonObject> ReplyAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var token = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaPeerToken];
        if (token is null || !peerTokens.TryGetValue(token, out var sessionId))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "Unknown peer token");
        var messageId = (string?)request.Params?["messageId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "messageId is required");
        var text = (string?)request.Params?["text"] ?? "";
        PendingOpinion? pending;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!pendingOpinions.TryGetValue(messageId, out pending) && IsEarlierRunsOpinion(messageId) && HostsMayComeBack && waited.Elapsed < options.ReclaimWait)
            await Task.Delay(50, ct);
        var delivered = pending is not null && pending.SessionId == sessionId && pending.Deliver(text);
        return new JsonObject { ["delivered"] = delivered };
    }

    // ---------------------------------------------------------------- questions across a restart

    /// <summary>For how long after its start the service waits for hosts to come back with the questions they answer.</summary>
    internal static TimeSpan HostsComeBack { get; set; } = TimeSpan.FromMinutes(1);

    bool HostsMayComeBack => sinceStart.Elapsed < HostsComeBack;

    /// <summary>An opinion request's <c>message_id</c> (<c>m&lt;run&gt;-&lt;n&gt;</c>) of another run of the service.</summary>
    bool IsEarlierRunsOpinion(string messageId) =>
        messageId.Length > 2 && messageId[0] == 'm' && messageId.Contains('-') && !messageId.StartsWith($"m{runTag}-", StringComparison.Ordinal);

    /// <summary>
    /// A question its asker named (<c>gorynych/askId</c>): one this service asks (<see cref="Own"/>), or
    /// one an earlier service asked, which a host is answering or answered. An asker that lost its link
    /// to the service, or the service itself, comes back for the answer by that name (<see cref="ReclaimAsync"/>).
    /// </summary>
    sealed class Reclaim(string sessionId, string? from, bool own = false)
    {
        /// <summary>The asked session.</summary>
        public string SessionId { get; } = sessionId;

        /// <summary>The session that asked, which alone takes the answer; null for an agent outside Gorynych, which has no such name.</summary>
        public string? From { get; } = from;

        /// <summary>Asked by this service: what a host reports of it is not an answer to keep, as the answer comes with the request.</summary>
        public bool Own { get; } = own;

        public TaskCompletionSource<JsonNode?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Since { get; } = Environment.TickCount64;
        public long Answered { get; set; } = long.MaxValue;

        /// <summary>Gives the answer, unless it has one, or its failure, already.</summary>
        public bool Give(JsonNode? answer)
        {
            if (!Answer.TrySetResult(answer)) return false;
            Answered = Environment.TickCount64;
            return true;
        }

        public void Fail(Exception e)
        {
            if (Answer.TrySetException(e)) Answered = Environment.TickCount64;
        }

        int taken;

        /// <summary>
        /// The answer goes to the first asker that comes back for it, and to none after: the entry stays,
        /// taken, until it is swept, so an end its host reports later makes no second answer.
        /// </summary>
        public bool TryTake() => Interlocked.Exchange(ref taken, 1) == 0;

        public bool Taken => Volatile.Read(ref taken) == 1;
    }

    bool IsOwn(string askId) => reclaims.TryGetValue(askId, out var reclaim) && reclaim.Own;

    Reclaim ReclaimOf(string askId, string sessionId, string? from)
    {
        KeepSweeping();
        return reclaims.GetOrAdd(askId, _ => new Reclaim(sessionId, from));
    }

    /// <summary>The questions kept by their askId now; for tests.</summary>
    internal int KeptQuestions => reclaims.Count;

    /// <summary>Whether the question <paramref name="askId"/> has its answer, or its failure; for tests.</summary>
    internal bool QuestionEnded(string askId) => reclaims.TryGetValue(askId, out var reclaim) && reclaim.Answer.Task.IsCompleted;

    ITimer? reclaimSweep;

    /// <summary>Drops, every <see cref="ConductorOptions.ReclaimSweep"/>, the answers no asker came back for and the questions never answered.</summary>
    void KeepSweeping()
    {
        if (Volatile.Read(ref reclaimSweep) is not null) return;
        var timer = TimeProvider.System.CreateTimer(_ => SweepReclaims(), null, options.ReclaimSweep, options.ReclaimSweep);
        if (Interlocked.CompareExchange(ref reclaimSweep, timer, null) is not null) timer.Dispose();
    }

    void SweepReclaims()
    {
        // Answers nobody came back for go after a while; questions never answered, after a day.
        var now = Environment.TickCount64;
        foreach (var (key, old) in reclaims)
            if (now - old.Answered > options.ReclaimKeep.TotalMilliseconds || now - old.Since > TimeSpan.FromDays(1).TotalMilliseconds)
                reclaims.TryRemove(new KeyValuePair<string, Reclaim>(key, old));
    }

    /// <summary>
    /// A question a host that came back is answering for an earlier service. In a turn, its reply is
    /// awaited under its <c>message_id</c>, and the session is answering it, so it asks no other meanwhile.
    /// </summary>
    void AdoptAsk(AgentHost host, string askId, string sessionId, string? opinion, string? from)
    {
        var reclaim = ReclaimOf(askId, sessionId, from);
        if (opinion is not null && !pendingOpinions.ContainsKey(opinion))
        {
            pendingOpinions[opinion] = new PendingOpinion(sessionId, reclaim);
            var feed = Feed(sessionId);
            if (feed.CurrentOpinion is null) feed.BeginOpinionTurn(opinion);
        }
        ServiceLog.Info($"{host.Name} {sessionId}: took back question {askId} its host is answering{(opinion is null ? "" : $" in a turn ({opinion})")}");
    }

    /// <summary>
    /// The end of an opinion turn an earlier service started: its answer is the reply, if one came, else
    /// the turn's own text, which the journal has (the earlier service journaled what came before).
    /// </summary>
    void EndAskTurn(string askId, SessionFeed feed, string? opinion, string? from, Exception? failure)
    {
        var reclaim = ReclaimOf(askId, feed.SessionId, from);
        if (opinion is not null)
        {
            pendingOpinions.TryRemove(opinion, out _);
            if (feed.CurrentOpinion == opinion) feed.EndOpinionTurn();
        }
        if (failure is not null) reclaim.Fail(failure);
        else
        {
            var text = opinion is null ? "" : OpinionTurnText(feed, opinion).Trim();
            reclaim.Give(new JsonObject { ["text"] = text.Length == 0 ? "(no answer)" : text });
        }
    }

    /// <summary>The agent's text in the opinion turn of <paramref name="opinion"/>, from the journal.</summary>
    static string OpinionTurnText(SessionFeed feed, string opinion)
    {
        var text = new StringBuilder();
        var inTurn = false;
        foreach (var u in feed.Journal.ReadAll().OfType<JsonObject>())
            switch ((string?)u["sessionUpdate"])
            {
                case "user_message_chunk":
                    var mine = (string?)u["_meta"]?[GorynychProtocol.MetaOpinion] == opinion;
                    if (mine && !inTurn) text.Clear();
                    inTurn = mine;
                    break;
                case "agent_message_chunk" when inTurn:
                    text.Append((string?)u["content"]?["text"]);
                    break;
            }
        return text.ToString();
    }

    /// <summary>A host kept the answer to a question its agent took by its own way in (Claude's channel).</summary>
    void OnAskAnswered(JsonObject report)
    {
        if ((string?)report["sessionId"] is not { } sessionId || (string?)report["askId"] is not { } askId || removed.ContainsKey(sessionId)) return;
        if ((string?)report["_meta"]?[GorynychProtocol.MetaHostSeq] is { } hostSeq && !Feed(sessionId).TakeFromHost(hostSeq)) return; // taken already
        if (IsOwn(askId)) return; // this service's own: its answer comes with the request
        var reclaim = ReclaimOf(askId, sessionId, (string?)report["from"]);
        if (report["error"] is JsonObject error)
            reclaim.Fail(new JsonRpcException(error["code"] is JsonValue c && c.TryGetValue<int>(out var code) ? code : JsonRpcException.InternalError,
                (string?)error["message"] ?? "the question failed"));
        else reclaim.Give(report["result"]?.DeepClone());
    }

    /// <summary>
    /// <c>_gorynych/opinion</c> (or <c>ask_agent</c> of the outside server) with <c>gorynych/reclaim</c>: the
    /// asker lost the service, or its link to it, while its question was answered, and takes the answer
    /// from this one, once, waiting for it while it is still being answered, for as long as its own
    /// request waits. It never asks the session again. A question no host kept (it went with the service
    /// before its session got it), or that another session asked (<paramref name="from"/>, the asking
    /// session by its peer token; null for an agent outside Gorynych), fails with <see cref="GorynychProtocol.MetaAskLost"/>.
    /// </summary>
    internal async Task<JsonNode?> ReclaimAsync(string askId, string target, string? from, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        Reclaim? reclaim;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!reclaims.TryGetValue(askId, out reclaim) && HostsMayComeBack && waited.Elapsed < options.ReclaimWait) await Task.Delay(50, ct);
        if (reclaim is null || reclaim.SessionId != target || reclaim.From != from || reclaim.Taken) throw AskLost(target);
        ServiceLog.Info($"opinion: an asker came back for question {askId} to {target}");
        JsonNode? answer;
        try
        {
            answer = await reclaim.Answer.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Withdrawn by its asker meanwhile: there is no answer to take.
            throw AskLost(target);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The agent failed to answer: said once, as the answer would be.
            if (!reclaim.TryTake()) throw AskLost(target);
            throw;
        }
        // Once: a second asker with the same askId (or the same one again) finds it taken.
        if (!reclaim.TryTake()) throw AskLost(target);
        return answer?.DeepClone();
    }

    static JsonRpcException AskLost(string target) => new(JsonRpcException.InvalidRequest,
        $"The question to session_id {target} went with the restart of Gorynych before its session got it, so there is no answer to take. " +
        $"Ask again: ask_agent with session_id {target} and the same question.",
        new JsonObject { [GorynychProtocol.MetaAskLost] = true });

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
    /// An opinion request answered in a turn, by its <c>message_id</c>: one this service asked, or one an
    /// earlier service asked, taken back with its host (<paramref name="reclaim"/>, its question by askId).
    /// </summary>
    sealed class PendingOpinion(string sessionId, Reclaim? reclaim = null)
    {
        public string SessionId { get; } = sessionId;
        public TaskCompletionSource<string> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// The agent's reply, once. A question taken back has it as its answer before this returns: its
        /// turn may end right after, and that end gives the turn's own text unless the reply came first.
        /// A reply that came after that end reached no one.
        /// </summary>
        public bool Deliver(string text)
        {
            if (!Reply.TrySetResult(text)) return false;
            return reclaim?.Give(new JsonObject { ["text"] = text }) ?? true;
        }

        public string? TurnText { get; set; }
        public Exception? TurnError { get; set; }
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
        if ((bool?)request.Params?["offeredOnly"] == true)
            return Task.FromResult(new JsonObject { ["offeredAgents"] = new JsonArray(OfferedAgents.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) });
        var token = (string?)request.Params?["token"];
        var self = token is not null && peerTokens.TryGetValue(token, out var sid) ? sid : null;
        var includeArchived = request.Params?["includeArchived"] is JsonValue all && all.TryGetValue<bool>(out var include) && include;
        return PeerListAsync(self, includeArchived, ct);
    }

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
        (options.PeerTurnReplies || options.TestPeerTurnRouting) && (host.Name is "claude" or "codex" or "claude-acp") && !rpc.IsClosed &&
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
        ["sessions"] = store.All().Count,
        ["pendingRequests"] = feeds.Values.Sum(f => f.PendingRequests),
        ["restarting"] = draining,
        ["hosts"] = options.Hosts is not null,
        ["build"] = HostGeneration.ThisBuild,
        ["maintenance"] = MaintenanceStatus(),
        ["_meta"] = new JsonObject { ["gorynych/serviceSettings"] = options.ServiceSettings?.DeepClone(), ["gorynych/reportRecovery"] = ReportRecoveryStatus(), ["gorynych/reportDelivery"] = ReportDeliveryStatus(),
            ["gorynych/replyWaits"] = new JsonObject { ["open"] = mailbox.OpenReplyWaitCount,
                ["reminders"] = new JsonObject { ["policy"] = ReminderPolicyStatus(), ["counts"] = mailbox.ReminderCounts(options.Time.GetUtcNow()) } } },
        ["agents"] = new JsonArray(agents.Values.Select(a => (JsonNode)a.Describe(s => !removed.ContainsKey(s) && Feed(s).TurnRunning, WhyNotMoved)).ToArray()),
        ["sessionDetails"] = SessionStatus(),
        ["ahp"] = AhpStatus?.Invoke(),
        ["machinePeers"] = machinePeers.Status(),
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
            if (feed.Retired || store.Get(feed.SessionId) is not { Deleted: false } record) continue;
            seen.Add(record.SessionId);
            rows.Add((record.SessionId, SessionRow(record, feed)));
        }
        foreach (var record in store.All())
        {
            if (record.Deleted || seen.Contains(record.SessionId)) continue;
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
        if (feed.Asking > 0) reasons.Add("an approval or form waits for an answer (the agent is asking)");
        if (feed.HasSteeringInFlight) reasons.Add("a steer is on its way");
        if (feed.CurrentOpinion is { } opinion) reasons.Add($"answering opinion request {opinion}");
        if (feed.Adopted is not null) reasons.Add("a turn adopted from a host is running");
        if (feed.Users > 0 && reasons.Count == 0) reasons.Add("an operation is in progress");
        var state = feed.Activity.Snapshot()["state"]?.GetValue<string>() ?? "idle";
        return new JsonObject
        {
            ["sessionId"] = record.SessionId,
            ["agent"] = record.Agent,
            ["title"] = record.Title,
            ["state"] = state,
            ["open"] = agents.TryGetValue(record.Agent, out var host) && host.IsLive(record.SessionId),
            ["hostId"] = agents.TryGetValue(record.Agent, out var owner) ? owner.RouteOf(record.SessionId)?.HostId : null,
            ["turnRunning"] = feed.TurnRunning,
            ["pendingRequests"] = feed.PendingRequests,
            ["users"] = feed.Users,
            ["promptsOnTheirWay"] = feed.PromptsOnTheirWay,
            ["agentTurn"] = feed.AgentTurnRunning,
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
        await machinePeers.DisposeAsync();
        lock (restartGate) cleanupStop.Cancel();
        Volatile.Read(ref reclaimSweep)?.Dispose();
        reminderTimer?.Dispose();
        completionAutoTimer?.Dispose();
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
                if (feeds.TryGetValue(session, out var feed)) EndLocalNativeReport(feed, interrupted: true, shutdown: true);
        // What each session took from its host, journaled or not, for the next service: the hosts'
        // connections are closed, so nothing more comes (SessionFeed.HostCursor).
        // For a restart, the turns that go on in the hosts too, so the next one can end those that no
        // host brings back (SettleHostPromptsAsync).
        if (options.Hosts is not null)
            foreach (var feed in feeds.Values)
            {
                if (feed.Retired || store.Get(feed.SessionId) is not { } record) continue;
                var seen = feed.LastTakenFromHost ?? record.HostSeen;
                // Kept before and not settled in this run (no host of the adapter came), and those that
                // reached a host in this run; but none whose end is marked. A shutdown stops the hosts,
                // so its turns end there: those that left no mark are ended by the next service.
                List<string>? left = [.. (record.HostPrompts ?? []).Concat(feed.HandedPromptIds())
                    .Distinct(StringComparer.Ordinal).Where(p => !feed.HasEndMark(p))];
                if (left is { Count: 0 }) left = null;
                // And the host it is open in, which the next service waits for before it opens it anywhere else.
                var hostOf = openIn.TryGetValue(feed.SessionId, out var link) ? link.HostId : left is null ? null : record.HostOf;
                var hostSlot = link is not null ? link.Slot : left is null ? null : record.HostSlot;
                if (record.HostSeen != seen || !SameList(record.HostPrompts, left) || record.HostOf != hostOf || record.HostSlot != hostSlot)
                    store.Update(feed.SessionId, record.Agent, r => { r.HostSeen = seen; r.HostPrompts = left; r.HostOf = hostOf; r.HostSlot = hostSlot; });
            }
        await StopMailboxAsync();
        store.Flush();
        shutdown.Dispose();
        cleanupStop.Dispose();
    }
}
