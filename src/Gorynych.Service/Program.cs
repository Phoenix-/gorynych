using System.Text.Json;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Claude;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Dsh;
using Gorynych.Adapters.Omp;
using Gorynych.Adapters.Upstream;
using Gorynych.Adapters.Kimi;
using Gorynych.Management;
using Gorynych.Service;

if (args is ["--internal-sqlite-smoke", var sqlitePath]) return SqliteSmoke.Run(sqlitePath);
if (args is ["--internal-session-import-exit", var importDirectory])
{
    SqliteSessionBackend.Import(Path.Combine(importDirectory, "gorynych.db"), Path.Combine(importDirectory, "sessions.json"), () => Environment.Exit(73));
    return 1;
}
if (args is ["--internal-mailbox-import-exit", var mailboxDirectory, var phase])
{
    MailboxStorage.Open(mailboxDirectory,
        afterCommit: phase == "after" ? () => Environment.Exit(73) : null,
        beforeCommit: phase == "before" ? () => Environment.Exit(73) : null);
    return 1;
}

// Consume the test runner guard at this process boundary. Hosts, bridges and agents
// started by the service inherit its normal environment.
var testIsolation = Environment.GetEnvironmentVariable("GORYNYCH_TEST_REQUIRE_ISOLATION") == "1";
if (testIsolation) Environment.SetEnvironmentVariable("GORYNYCH_TEST_REQUIRE_ISOLATION", null);

// The commands and their options: CommandLine.Usage. A wrong command line, or --help, prints the
// usage and exits with 2; it never runs the service.
CommandLine line;
try
{
    line = CommandLine.Parse(args);
}
catch (UsageException e)
{
    if (e.Problem is { } problem) Console.Error.WriteLine($"Gorynych.Service: {problem}");
    Console.Error.Write(e.Help ?? CommandLine.Usage);
    return CommandLine.UsageExitCode;
}
if ((testIsolation || line.Flag("--native-test-mode") || line.Flag("--native-test-root") || line.Flag("--native-test-write-root") ||
    line.Flag("--native-test-peer-pin") || line.Flag("--native-test-ingress")) &&
    !TestIsolation.Allows(line))
{
    Console.Error.WriteLine("Gorynych test isolation requires an explicit non-default --pipe and --data where supported.");
    return 2;
}

switch (line.Command)
{
    // The gorynych MCP server agents start over stdio: peer tools and Claude's TUI channel.
    case "peers":
        return await PeersServer.RunAsync(line.Value("--pipe"), line.Value("--token"), line.Value("--channel-url"), line.Flag("--peer-turn-replies"), line.Value("--agents")?.Split(',', StringSplitOptions.TrimEntries));
    case "peer":
        return line.Action is null
            ? await PeerCommand.BridgeAsync(line)
            : PeerCommand.Manage(line);
    // Asks the running service to exit and waits for it; exit code 1 when none runs on the pipe.
    case "shutdown":
        return await AcpBridge.ShutdownAsync(line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName);
    // Shows the running service, its hosts, owned harness processes and external agents; useful without a service too.
    case "status":
        return await StatusCommand.RunAsync(line);
    case "doctor":
        return await DoctorCommand.RunAsync(line.Flag("--json"), line.Flag("--verbose"));
    case "setup":
        return await SetupCommand.RunAsync(line);
    // Safely stops adapters, or everything, with a maintenance barrier and blocker enumeration.
    case "stop":
        return await ManagementCommand.StopAsync(line);
    // Restores adapters stop disabled, and clears the stopped-all marker.
    case "start":
        return await ManagementCommand.StartAsync(line);
    // Updates only Gorynych from a checked package; no harness update.
    case "update":
        return await UpdateCommand.RunAsync(line);
    // Asks it to exit for an update without breaking its clients' work; its bridges start the new one.
    case "restart":
        return await AcpBridge.RestartAsync(line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName, !line.Flag("--no-wait"),
            line.Value("--timeout") is { } timeout ? CommandLine.DurationOf(timeout) ?? Conductor.DefaultRestartTimeout : Conductor.DefaultRestartTimeout,
            line.Flag("--force"));
    // The stdio entry point for external ACP clients (Zed); starts the service when needed.
    case "acp":
        var bridgeOptions = ServiceSettings.FromCommandLine(line);
        var launch = bridgeOptions.Arguments("--pipe");
        NativeProcessExperiment? bridgeExperiment;
        var nativeBridge = bridgeOptions.NativeSessions;
        try
        {
            bridgeExperiment = NativeProcessExperiment.Read(line, bridgeOptions);
            bridgeExperiment?.ForwardToService(launch);
            // The regular editor command has only --agent. Detect the
            // installed profile for startup arbitration and long replays.
            // A damaged file must not block a connection to a live service.
            if (bridgeExperiment is null && !nativeBridge)
            {
                try { nativeBridge = ServiceSettings.Load(DataDirectory(bridgeOptions), line).NativeSessions; }
                catch (InvalidDataException) { } // the actual starter validates before launching
            }
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine($"gorynych acp: {e.Message}");
            return CommandLine.UsageExitCode;
        }
        return await AcpBridge.RunAsync(line.Value("--agent")!, bridgeOptions.Pipe ?? GorynychProtocol.DefaultPipeName,
            launch, nativePilot: bridgeExperiment?.Discovery?.Pilot == true, nativeSessions: nativeBridge);
    // The Windows logon task that starts the service in this user's session (docs/external-clients.md).
    case "task":
        return TaskCommand(line);
    // ahp address: the entry for VS Code's chat.remoteAgentHosts, with the running service's port and token.
    case "ahp":
        return await AcpBridge.AhpAddressAsync(line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName);
    // An adapter host, which the service starts: one adapter and its agents, outliving a restart of the service.
    case "host":
        return await HostCommand(line);
}

var explicitOptions = ServiceSettings.FromCommandLine(line);
var pipeName = explicitOptions.Pipe ?? GorynychProtocol.DefaultPipeName;
var dataDirectory = DataDirectory(explicitOptions);
if (!OperatingSystem.IsWindows())
{
    foreach (var candidate in new[] { pipeName, Gorynych.Service.Hosts.HostNames.Pipe(pipeName) })
    {
        try
        {
            if (UnixSocketProbe.InsideData(candidate, dataDirectory))
            {
                Console.Error.WriteLine("gorynych: the socket path must be outside the data folder");
                return CommandLine.UsageExitCode;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"refusing to replace a non-socket file at {UnixFileLock.SocketPath(candidate)}: {e.Message}");
            return CommandLine.UsageExitCode;
        }
    }
}
// The service closes its data folder to every other account: never a drive, the profile, or a folder of someone else's files.
if (DataFolder.Refusal(dataDirectory) is { } refused)
{
    Console.Error.WriteLine($"gorynych: {refused}");
    return CommandLine.UsageExitCode;
}
ServiceOptions options;
System.Text.Json.Nodes.JsonObject settingsSnapshot;
try
{
    options = ServiceSettings.Load(dataDirectory, line, out settingsSnapshot);
}
catch (Exception e) when (e is InvalidDataException or UsageException)
{
    try
    {
        ServiceLog.Init(Path.Combine(dataDirectory, "logs"), console: false);
        ServiceLog.Error($"service: {e.Message}");
    }
    catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"gorynych: could not log the startup error: {logError.Message}");
    }
    Console.Error.WriteLine($"gorynych: {e.Message}");
    return CommandLine.UsageExitCode;
}
// Report an invalid test selection on stderr only. Creating logs before
// claiming an empty directory would make the next launch refuse it.
NativeProcessExperiment? experiment;
NativePeerAddress[]? nativePeerRoots = null;
try
{
    experiment = NativeProcessExperiment.Read(line, options);
    if (options.NativePeerRoots is { } selected)
    {
        nativePeerRoots = selected.Select(entry =>
        {
            var slash = entry.IndexOf('/');
            return new NativePeerAddress(entry[..slash], entry[(slash + 1)..]);
        }).ToArray();
        if (!options.NativeSessions || nativePeerRoots.Length == 0 ||
            nativePeerRoots.Distinct().Count() != nativePeerRoots.Length ||
            nativePeerRoots.Any(address => !NativeRootFlags.Valid(address) || options.Agents?.Contains(address.Agent) != true))
            throw new UsageException("Select distinct native peer roots of offered adapters with --native-sessions.");
    }
    if (options.NativeSessions && (experiment is not null || !options.RunHosts || !options.AcpV2 ||
        options.JournalShadow || options.Ahp.Port is not null || options.Agents is not { Length: > 0 } offered ||
        offered.Any(a => a is not ("codex-acp" or "claude-acp") || !options.UpstreamAcpV2.Contains(a))))
        throw new UsageException("Native sessions require explicit hosted codex-acp and/or claude-acp agents with upstream ACP v2, no experiments, AHP or journal shadow.");
}
catch (UsageException e)
{
    Console.Error.WriteLine($"gorynych: {e.Message}");
    return CommandLine.UsageExitCode;
}
if (experiment is not null) options = options with { NativeIngressAdapterForTests = experiment.Adapter };
var nativeRuntime = experiment is not null || options.NativeSessions;
Directory.CreateDirectory(dataDirectory);
DataFolder.Claim(dataDirectory);
ServiceLog.Init(Path.Combine(dataDirectory, "logs"), console: options.Console);
// Every session's journal, the peer tokens and the logs are the user's alone (Codex's sandbox could read them).
var closed = DataFolder.Protect(dataDirectory);
if (closed is { } said)
{
    if (said.Failed) ServiceLog.Warn($"service: {said.Said}");
    else ServiceLog.Info($"service: {said.Said}");
}
// Per-agent defaults for new sessions, from the service's own data folder (never a harness's
// configuration). A malformed file stops the start: silently ignoring a person's configuration
// would leave every new session on a model they did not choose.
SessionDefaults sessionDefaults;
try
{
    sessionDefaults = SessionDefaults.Load(dataDirectory);
    if (!nativeRuntime) _ = PeerConfiguration.Read(PeerConfiguration.PathIn(dataDirectory));
}
catch (Exception e) when (e is InvalidDataException or FormatException or IOException or UnauthorizedAccessException)
{
    ServiceLog.Error($"service: {e.Message}");
    Console.Error.WriteLine($"gorynych: {e.Message}");
    return CommandLine.UsageExitCode;
}
// What it runs is read now, before an update can rename its executable aside and copy another in its place.
var (serviceBuild, buildTook) = Gorynych.Service.Hosts.HostGeneration.ReadAtStart(m => ServiceLog.Warn($"service: {m}"));
// Started by the logon task, it has a console window of its own: let it go, so that closing it cannot stop the service.
if (!options.Console && Gorynych.Outside.DetachedProcess.ReleaseOwnConsole())
    ServiceLog.Info("service: let go of its own console window");

// Windows keeps the existing cross-session mutex. Unix uses an exclusive file in the protected data folder.
Mutex? instance = null;
FileStream? fileInstance = null;
bool owned;
if (OperatingSystem.IsWindows())
{
    instance = new Mutex(initiallyOwned: false, "Gorynych.Service." + pipeName,
        new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
    try
    {
        owned = instance.WaitOne(0);
        if (!owned)
        {
            ServiceLog.Info($"another service holds {pipeName}; waiting up to 15 s for it to exit");
            owned = instance.WaitOne(TimeSpan.FromSeconds(15));
        }
    }
    catch (AbandonedMutexException) { owned = true; }
}
else
{
    try
    {
        fileInstance = UnixFileLock.Acquire(dataDirectory, UnixFileLock.ServiceKey, TimeSpan.FromSeconds(15),
            () => ServiceLog.Info($"another service holds {pipeName}; waiting up to 15 s for it to exit"));
        owned = fileInstance is not null;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        ServiceLog.Error($"service: cannot acquire instance lock: {e.Message}");
        Console.Error.WriteLine($"gorynych: cannot acquire instance lock: {e.Message}"); return 2;
    }
}
using var serviceMutex = instance;
using var serviceFileLock = fileInstance;
if (!owned)
{
    ServiceLog.Info($"another service already serves {pipeName}; exiting");
    return 3;
}
if (!OperatingSystem.IsWindows())
{
    // Do not unlink a live service or host socket, even when it uses a different data folder.
    var paths = options.RunHosts ? new[] { pipeName, Gorynych.Service.Hosts.HostNames.Pipe(pipeName) } : new[] { pipeName };
    foreach (var candidate in paths)
    {
        var inspection = await UnixSocketProbe.InspectAsync(candidate, TimeSpan.FromMilliseconds(500));
        if (inspection.Refuse)
        {
            var message = $"refusing to replace a non-socket file at {inspection.Path}";
            ServiceLog.Error(message); Console.Error.WriteLine(message); return 2;
        }
        var result = await UnixSocketProbe.CheckAsync(candidate, TimeSpan.FromMilliseconds(500));
        if (result != UnixSocketProbe.Result.Vacant)
        {
            var why = result == UnixSocketProbe.Result.TimedOut ? "socket probe timed out; treating it as occupied" : "socket is occupied";
            var message = $"another service already serves {candidate}: {why}";
            ServiceLog.Info(message); Console.Error.WriteLine(message); return 3;
        }
    }
}

var adapters = Adapters(options, dataDirectory);
if (experiment is not null) adapters.RemoveAll(a => a.Name != experiment.Adapter);
if (options.NativeSessions) adapters.RemoveAll(a => !options.Agents!.Contains(a.Name));
foreach (var identity in adapters.OfType<IGenerationIdentity>()) { identity.RefreshGenerationIdentity(); identity.RefreshGenerationIdentity(); }
// A native-only process has no custody of service deliveries. Do not
// import their stores or consume the previous owner's clean marker.
SessionStore? sessions = null;
ReportStore? reports = null;
MailboxStore? mailbox = null;
UiMetadataStore? uiMetadata = null;
if (!nativeRuntime)
{
    try
    {
        var previousClean = SessionStorage.HasCleanMarker(dataDirectory);
        IReadOnlyList<SessionRecord>? migrationSessions = null;
        IReadOnlyList<SessionRecord> ReadMigrationSessions() => migrationSessions ??= SessionStorage.ReadForMigration(dataDirectory);
        bool HostIsAlive(string adapter, string slot) => Gorynych.Service.Hosts.HostNames.IsHeldForMigration(pipeName, adapter, slot, dataDirectory);
        string? CurrentSlot(string adapter) => Generation(options, adapter, serviceBuild, adapters)?.Key;

        // Check the host gate for this data folder and acquire report producer leases before any domain writes.
        reports = ReportStorage.Open(dataDirectory, ReadMigrationSessions, CommandLine.AdapterNames, HostIsAlive, CurrentSlot, previousClean);
        sessions = SessionStorage.Import(dataDirectory);
        mailbox = MailboxStorage.Open(dataDirectory);
        uiMetadata = UiMetadataStorage.Open(dataDirectory);
        SessionStorage.ConsumeCleanMarker(dataDirectory);
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or
        Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException or FormatException)
    {
        ServiceLog.Error($"service storage: {error.Message}");
        Console.Error.WriteLine($"gorynych: {error.Message}");
        return 2;
    }
}

// Only the owner may record its arguments; a losing competing start must not replace them.
if (experiment is null) RememberedServiceOptions.Write(dataDirectory, options.PersistentServiceArguments());

var state = LoadState(Path.Combine(dataDirectory, "service.json"));
ServiceLog.Info($"service {state.ServiceId} starting, pid {Environment.ProcessId}, pipe {pipeName}, data {dataDirectory}, build {serviceBuild} (read in {buildTook.TotalMilliseconds:0} ms)");
if (Gorynych.Outside.DetachedProcess.KillOnCloseJob() is { } job) ServiceLog.Warn($"service: {job}");
// What a management command stopped before this start stays stopped: a service restart or an
// update must not bring a disabled adapter back on its own (see `Gorynych.Service start`).
var managed = ManagementState.Read(dataDirectory);
IReadOnlySet<string> stoppedAgents = managed.StoppedAll
    ? new HashSet<string>(CommandLine.AdapterNames, StringComparer.Ordinal)
    : managed.Agents;
// Adapter hosts: on by default on Windows and Linux, where they are tried; on macOS only when asked for.
var hosted = options.RunHosts;
Gorynych.Service.Hosts.IHostLauncher? hosts = null;
string? hostToken = null;
if (hosted)
{
    hostToken = Gorynych.Service.Hosts.HostNames.EnsureToken(dataDirectory);
    hosts = new Gorynych.Service.Hosts.ProcessHostLauncher(Environment.ProcessPath!, pipeName, dataDirectory, options.AdapterArguments);
    ServiceLog.Info($"service: the adapters run in hosts, which a restart leaves running (pipe {Gorynych.Service.Hosts.HostNames.Pipe(pipeName)})");
}

NativeArchiveOverlay? nativeArchive = null;
if (options.NativeSessions)
{
    try { nativeArchive = new NativeArchiveOverlay(Path.Combine(dataDirectory, "native-archive")); }
    catch (Exception e) when (e is not OutOfMemoryException)
    {
        // Keep existing sessions available but do not publish a misleading
        // directory without its flags to editors that reconcile archives.
        ServiceLog.Warn($"Native archive unavailable ({e.GetType().Name}). Listing is disabled.");
    }
}

// The coordinator owns its own storage and pipe. An unavailable mailbox
// must not prevent the use of either native adapter.
INativeCoordinator? StartNativePeers()
{
    if (!options.NativeSessions || options.NoPeers || nativeArchive is null) return null;
    try
    {
        var path = Path.Combine(dataDirectory, "Gorynych-native-coordination");
        return NativeCoordinator.Start(new(Environment.ProcessPath!, path, nativePeerRoots), nativeArchive);
    }
    catch (Exception e) when (e is not OutOfMemoryException)
    {
        ServiceLog.Warn($"Native coordination unavailable ({e.GetType().Name}). Session transport remains available.");
        return null;
    }
}

await using var nativePeers = StartNativePeers();
await using var conductor = new Conductor(new ConductorOptions
{
    ServiceSettings = settingsSnapshot,
    DataDirectory = dataDirectory,
    SessionStoreFactory = sessions is null ? null : () => sessions,
    MailboxStoreFactory = mailbox is null ? null : () => mailbox,
    UiMetadataStoreFactory = uiMetadata is null ? null : () => uiMetadata,
    ReportStoreFactory = reports is null ? null : () => reports,
    SessionCleanExit = !nativeRuntime ? () => SessionStorage.WriteCleanMarker(dataDirectory) : null,
    ServiceId = state.ServiceId,
    DefaultAgent = experiment?.Adapter ?? options.DefaultAgent,
    NativeRuntime = nativeRuntime,
    NativeArchive = nativeArchive,
    NativePeers = nativePeers,
    NativePeersRequested = options.NativeSessions && !options.NoPeers,
    NativeHistoryRootForTests = experiment?.Root,
    NativeSelection = options.NativeSessions
        ? NativeDiscovery.Catalog(options.DefaultAgent ?? options.Agents![0]) : experiment?.Discovery,
    FollowNativeHistory = nativeRuntime,
    ReplayNativeWork = nativeRuntime,
    NativeNewAdapterForTests = experiment is { Root: null, Discovery: null or { Pilot: true } } ? experiment.Adapter : null,
    NativePromptKeysForTests = experiment is { Root: null, Keys: true },
    NativeContinueAdapterForTests = experiment is { Continue: true } ? experiment.Adapter : null,
    OfferedAgents = options.Agents,
    PeerTurnReplies = options.PeerTurnReplies,
    JournalShadow = options.JournalShadow,
    AcpV2 = options.AcpV2,
    SessionDefaults = sessionDefaults,
    UnloadAfter = options.UnloadAfter ?? ConductorOptions.DefaultUnloadAfter,
    PeerServerCommand = nativeRuntime || options.NoPeers ? null : options.PeerTurnReplies
        ? [Environment.ProcessPath!, "peers", "--pipe", pipeName, "--peer-turn-replies"] : [Environment.ProcessPath!, "peers", "--pipe", pipeName],
    Hosts = hosts,
    HostToken = hostToken,
    // A host of another build, or with other options for its adapter, is stale: its sessions move once idle.
    HostGeneration = hosted ? a => Generation(options, a, serviceBuild, adapters) : null,
    SessionHosts = new HashSet<string>(["claude"], StringComparer.Ordinal),
    DataFolderOpen = closed is { Failed: true } ? closed.Value.Said : null,
    StoppedAgents = stoppedAgents,
}, adapters);

// The AHP face (docs/ahp-face.md), for VS Code's Agents window: off unless --ahp on or a port.
await using var ahp = await AhpFaceStart(options, dataDirectory, conductor);

// Drafts a client left behind in an earlier run (Zed quits without closing them), once the bridges
// that come back after a restart had the time to resume theirs.
if (!nativeRuntime) _ = Task.Run(() => conductor.SweepDraftsAsync(ConductorOptions.DefaultComeBackGrace));

using var stop = CancellationTokenSource.CreateLinkedTokenSource(conductor.ShutdownRequested);
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop(stop); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop(stop);

// Hosts left running by the service before (a restart) come back on their own pipe. Without it no
// adapter could run: the service says so and exits, rather than leave every request waiting for a
// host that cannot connect.
var hostPipe = Gorynych.Service.Hosts.HostNames.Pipe(pipeName);
var hostListener = hosted ? PipeListener.RunHostsAsync(conductor, hostPipe, stop.Token) : Task.CompletedTask;
var hostPipeFailed = false;
_ = hostListener.ContinueWith(t =>
{
    hostPipeFailed = true;
    var why = $"service: the host pipe {hostPipe} failed, so no adapter host can connect: {t.Exception?.GetBaseException().Message}; the service exits";
    ServiceLog.Error(why);
    if (!ServiceLog.Console) Console.Error.WriteLine(why);
    conductor.RequestShutdown();
}, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
if (!hostListener.IsFaulted) await PipeListener.RunAsync(conductor, pipeName, stop.Token);
try { await hostListener; } catch { hostPipeFailed = true; }
ServiceLog.Info(conductor.StopHostsOnExit ? "service stopping" : "service stopping; its hosts keep their agents for the next one");
return hostPipeFailed ? 1 : 0;

// --ahp off|on|<port>: the face on that port, its token in the data folder. A port another process holds
// leaves the face off, said in the log and in status; the ACP side runs on.
static async Task<AhpFaceRun?> AhpFaceStart(ServiceOptions options, string dataDirectory, Conductor conductor)
{
    if (options.Ahp.Port is not { } port) return null;
    var face = new Gorynych.Service.Ahp.AhpFace(conductor, new Gorynych.Service.Ahp.AhpFaceOptions { StateFile = Path.Combine(dataDirectory, "ahp-face.json") });
    conductor.AhpStatus = face.Status;
    try
    {
        var token = Gorynych.Service.Ahp.AhpEndpoint.EnsureToken(dataDirectory);
        var endpoint = await Gorynych.Service.Ahp.AhpEndpoint.StartAsync(face, port, token);
        face.Port = endpoint.Port;
        _ = face.StartAsync();
        ServiceLog.Info($"ahp: the face listens on ws://127.0.0.1:{endpoint.Port}/ahp; `ahp address` prints the entry for VS Code");
        return new AhpFaceRun(face, endpoint);
    }
    catch (Exception e)
    {
        // Whatever stops the face, the ACP side runs on.
        face.Error = $"the AHP face is off: it could not start on port {port} ({e.GetBaseException().Message})";
        ServiceLog.Warn($"ahp: {face.Error}");
        return new AhpFaceRun(face, null);
    }
}

static string DataDirectory(ServiceOptions options) => DataFolder.Resolve(options.Data);

// The adapters, as the service runs them in its process or a host runs one of them.
static List<IAgentAdapter> Adapters(ServiceOptions options, string dataDirectory, bool hosted = false) =>
[
    new ClaudeAdapter(new ClaudeAdapterOptions
    {
        DataDirectory = Path.Combine(dataDirectory, "claude"),
        Transport = options.ClaudeTransport == ClaudeTransportSetting.Tui ? ClaudeTransport.Tui : ClaudeTransport.Headless,
        Model = options.ClaudeModel,
        ChannelServerCommand = options.NoChannel ? null : [Environment.ProcessPath!, "peers"],
        Channels = options.ClaudeChannels switch { ClaudeChannelsSetting.Accept => ChannelConsent.Accept, ClaudeChannelsSetting.Decline => ChannelConsent.Decline, _ => ChannelConsent.Ask },
        AutoTitle = true,
        HostedPromptObservation = hosted,
        HostedPeerTerminal = hosted && options.PeerTurnReplies,
        Log = ServiceLog.Info,
    }),
    new KimiAdapter(new KimiAdapterOptions { Log = ServiceLog.Info }),
    new CodexAdapter(new CodexAdapterOptions { Log = ServiceLog.Info, ClientVersion = AgentHost.Version, AutoTitle = true, HostedIdleEvidence = hosted, HostedPeerTerminal = hosted && options.PeerTurnReplies }),
    UpstreamAcpAdapter(options, dataDirectory, "claude-acp", hosted),
    UpstreamAcpAdapter(options, dataDirectory, "codex-acp", hosted),
    new OmpAdapter(new OmpAdapterOptions { DataDirectory = Path.Combine(dataDirectory, "omp"), Executable = options.OmpExecutable, Instructions = options.NoPeers ? null : PeersServer.SystemPrompt, Log = ServiceLog.Info }),
    new DshAdapter(new DshAdapterOptions
    {
        DataDirectory = Path.Combine(dataDirectory, "dsh"),
        Instructions = options.NoPeers ? null : PeersServer.SystemPrompt,
        Log = ServiceLog.Info,
    }),
];

static IAgentAdapter UpstreamAcpAdapter(ServiceOptions options, string dataDirectory, string name, bool hosted)
{
    var adapter = new UpstreamAdapter(name, options.UpstreamExecutable(name),
        Path.Combine(dataDirectory, name), ServiceLog.Info, AdapterBundle.Current);
    return new UpstreamV2Adapter(adapter, preferV2: options.UpstreamAcpV2.Contains(name))
    {
        // Only the child host owns this connection and its retained window.
        Ingress = hosted && (options.NativeSessions || options.NativeIngressAdapterForTests == name)
            ? new NativeIngress(NativeIngress.FollowMaxRows, NativeIngress.FollowMaxBytes, options.NativeSessions) : null,
    };
}

static Gorynych.Service.Hosts.HostGeneration? Generation(ServiceOptions options, string adapter, string build, IEnumerable<IAgentAdapter> adapters)
{
    var args = options.AdapterArguments(adapter);
    if (adapters.FirstOrDefault(a => a.Name == adapter) is IGenerationIdentity identity)
    {
        if (identity.GenerationIdentity is not { } value) return null;
        args.Add("upstream:" + value);
    }
    return new Gorynych.Service.Hosts.HostGeneration(build, args);
}

// host --adapter <name> [--pipe] [--data] [adapter options]: runs one adapter for the service on --pipe,
// dialling its host pipe; the service starts it (docs/service-protocol.md, "Adapter hosts").
static async Task<int> HostCommand(CommandLine line)
{
    var options = ServiceSettings.FromCommandLine(line);
    var adapterName = line.Value("--adapter")!;
    if (options.NativeSessions && (line.Flag("--native-test-ingress") ||
        adapterName is not ("claude-acp" or "codex-acp") || !options.UpstreamAcpV2.Contains(adapterName)))
    {
        Console.Error.WriteLine("Native sessions require an upstream ACP v2 host.");
        return CommandLine.UsageExitCode;
    }
    if (line.Flag("--native-test-ingress"))
    {
        if (adapterName is not ("claude-acp" or "codex-acp") || !options.UpstreamAcpV2.Contains(adapterName))
        {
            Console.Error.WriteLine("Native test ingress requires a hosted upstream ACP v2 adapter.");
            return CommandLine.UsageExitCode;
        }
        options = options with { NativeIngressAdapterForTests = adapterName };
    }
    var pipe = options.Pipe ?? GorynychProtocol.DefaultPipeName;
    var data = DataDirectory(options);
    var slot = line.Value("--slot") ?? "";
    if (!OperatingSystem.IsWindows() && (!CommandLine.AdapterNames.Contains(adapterName, StringComparer.Ordinal) || !UnixFileLock.ValidSlot(slot)))
    {
        Console.Error.WriteLine("gorynych: invalid host adapter or slot"); return 2;
    }
    ServiceLog.Init(Path.Combine(data, "logs"), console: options.Console, name: "host-" + adapterName);
    if (!options.Console) Gorynych.Outside.DetachedProcess.ReleaseOwnConsole();
    // What it runs is read now, before an update can rename its executable aside. It reads its own
    // files rather than take the build from the service: a service on its way out of an update starts
    // the executable now in place, which is the new one (about 25 ms for the 27 MB Native AOT build).
    var (build, buildTook) = Gorynych.Service.Hosts.HostGeneration.ReadAtStart(m => ServiceLog.Warn($"host {adapterName}: {m}"));
    var adapters = Adapters(options, data, hosted: true);
    var adapter = adapters.Single(a => a.Name == adapterName);
    if (adapter is IGenerationIdentity identity) { identity.RefreshGenerationIdentity(); identity.RefreshGenerationIdentity(); }
    var generation = Generation(options, adapterName, build, adapters);
    Mutex? hostMutex = null;
    FileStream? hostFileLock = null;
    var hostOwned = false;
    if (OperatingSystem.IsWindows())
    {
        hostMutex = new Mutex(initiallyOwned: false, Gorynych.Service.Hosts.HostNames.Mutex(pipe, adapterName, slot), Gorynych.Service.Hosts.HostNames.MutexOptions);
        try { hostOwned = hostMutex.WaitOne(0); }
        catch (AbandonedMutexException) { hostOwned = true; }
    }
    else
    {
        try { hostFileLock = UnixFileLock.Acquire(data, UnixFileLock.HostKey(adapterName, slot), TimeSpan.FromSeconds(2)); hostOwned = hostFileLock is not null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Error($"host {adapterName}: cannot acquire instance lock: {e.Message}");
            Console.Error.WriteLine($"gorynych: cannot acquire host lock: {e.Message}"); return 2;
        }
    }
    using var instance = hostMutex;
    using var fileLock = hostFileLock;
    if (!hostOwned)
    {
        ServiceLog.Info($"host {adapterName}: another host runs this adapter for {pipe}; exiting");
        return 3;
    }
    if (OperatingSystem.IsWindows() && options.NativeSessions)
    {
        try { Gorynych.Service.Hosts.HostNames.RememberNativeSlot(data, adapterName, slot); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Error($"host {adapterName}: cannot record its slot before launch: {e.Message}");
            return 2;
        }
    }
    string? token = null;
    for (var i = 0; i < 100 && (token = Gorynych.Service.Hosts.HostNames.ReadToken(data)) is null; i++) await Task.Delay(100);
    if (token is null)
    {
        ServiceLog.Error($"host {adapterName}: no {Gorynych.Service.Hosts.HostNames.TokenPath(data)}; the service writes it before it starts a host");
        return 1;
    }
    var database = Path.Combine(data, "gorynych.db");
    // Only the ordinary host is a report producer. The private ingress
    // host starts without a database and gets neither producer callback.
    var nativeOnly = options.NativeSessions || options.NativeIngressAdapterForTests == adapterName;
    if (!nativeOnly && (!SqliteSessionBackend.HasImportMarker(database) || !DomainImport.HasMarker(database, "reports")))
    {
        ServiceLog.Error($"host {adapterName}: storage migration is incomplete. Start the service before adapter hosts");
        return 2;
    }
    AgentInstance agent;
    try
    {
        agent = await adapter.StartAsync(CancellationToken.None);
    }
    catch (Exception e)
    {
        ServiceLog.Error($"host {adapterName}: the adapter did not start: {e.Message}");
        return 1;
    }
    var host = new Gorynych.Service.Hosts.AdapterHost(agent, async ct =>
    {
        var stream = await ServicePipe.ConnectAsync(Gorynych.Service.Hosts.HostNames.Pipe(pipe), TimeSpan.FromSeconds(1), ct)
            ?? throw new IOException("no conductor on the host pipe");
        return (stream, stream);
    }, new Gorynych.Service.Hosts.AdapterHostOptions { Adapter = adapterName, Token = token, Slot = slot, Generation = generation, Log = ServiceLog.Info,
        Shadow = (adapter as UpstreamV2Adapter)?.Shadow,
        Ingress = (adapter as UpstreamV2Adapter)?.Ingress,
        ReportStore = nativeOnly ? null : ReportStore.ForDataDirectory(data),
        NativeReportSession = nativeOnly ? null : id => SessionStorage.ReadForHost(data, id),
        PeerTerminal = !nativeOnly && options.PeerTurnReplies,
        });
    ServiceLog.Info($"host {adapterName} {host.HostId} starting, pid {Environment.ProcessId}, pipe {pipe}, data {data}, slot {(slot.Length == 0 ? "(none)" : slot)}, " +
        $"build {build} (read in {buildTook.TotalMilliseconds:0} ms)");
    var code = await host.RunAsync();
    ServiceLog.Info($"host {adapterName} {host.HostId} exits ({code})");
    return code;
}

static ServiceState LoadState(string path)
{
    if (File.Exists(path))
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllText(path), ServiceJsonContext.Default.ServiceState) is { ServiceId.Length: > 0 } existing)
                return existing;
        }
        catch (JsonException) { }
    var created = new ServiceState { ServiceId = Guid.NewGuid().ToString(), CreatedAt = DateTimeOffset.UtcNow };
    File.WriteAllText(path, JsonSerializer.Serialize(created, ServiceJsonContext.Default.ServiceState));
    return created;
}

static void Stop(CancellationTokenSource cts)
{
    try { cts.Cancel(); } catch (ObjectDisposedException) { }
}

// task install|uninstall [--pipe <name>] [service options]: registers or removes the logon task that starts
// this executable with these options in the user's session, with a limited token; it works from an elevated
// ssh login too, and the bridge and the outside server run it when the pipe is missing.
static int TaskCommand(CommandLine line)
{
    var options = ServiceSettings.FromCommandLine(line);
    var pipe = options.Pipe ?? GorynychProtocol.DefaultPipeName;
    var name = Gorynych.Outside.LogonTask.Name(pipe);
    if (line.Action == "uninstall")
    {
        var (removed, said) = Gorynych.Outside.LogonTask.Uninstall(pipe);
        if (removed != 0)
        {
            Console.Error.WriteLine($"gorynych task: cannot remove the logon task {name}: {said}");
            return removed;
        }
        Console.WriteLine($"gorynych task: removed the logon task {name}. A running service keeps running; " +
            $"Gorynych.Service shutdown{(line.Value("--pipe") is null ? "" : $" --pipe {pipe}")} stops it.");
        return 0;
    }
    var exe = Environment.ProcessPath!;
    var serviceArgs = options.Arguments();
    // The task starts in the executable's folder, so a relative data folder is made absolute here.
    var data = serviceArgs.IndexOf("--data");
    if (data >= 0) serviceArgs[data + 1] = Path.GetFullPath(serviceArgs[data + 1]);
    if (data >= 0 && DataFolder.Refusal(serviceArgs[data + 1]) is { } refused)
    {
        Console.Error.WriteLine($"gorynych task: {refused}");
        return CommandLine.UsageExitCode;
    }
    var (code, output) = Gorynych.Outside.LogonTask.Install(pipe, exe, serviceArgs);
    if (code != 0)
    {
        Console.Error.WriteLine($"gorynych task: cannot register the logon task {name}: {output}");
        return code;
    }
    Console.WriteLine($"gorynych task: registered the logon task {name}. At this user's logon it runs " +
        $"{string.Join(' ', new[] { exe }.Concat(serviceArgs).Select(Gorynych.Outside.DetachedProcess.Quote))} " +
        "in their session with a limited token. The bridge and the outside server run it whenever the service's pipe is " +
        $"missing; to start it now: schtasks /Run /TN {name}");
    return 0;
}

/// <summary>
/// The AHP face and its endpoint, stopped with the service: the face first, which closes its clients' sockets,
/// so that the endpoint has no WebSocket left to wait for. Neither stops the service's exit.
/// </summary>
sealed record AhpFaceRun(Gorynych.Service.Ahp.AhpFace Face, Gorynych.Service.Ahp.AhpEndpoint? Endpoint) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try { await Face.DisposeAsync(); }
        catch (Exception e) { ServiceLog.Warn($"ahp: the face stopping: {e.Message}"); }
        if (Endpoint is null) return;
        try { await Endpoint.DisposeAsync(); }
        catch (Exception e) { ServiceLog.Warn($"ahp: the endpoint stopping: {e.Message}"); }
    }
}
