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
    Console.Error.Write(CommandLine.Usage);
    return CommandLine.UsageExitCode;
}
switch (line.Command)
{
    // The gorynych MCP server agents start over stdio: peer tools, reply, and Claude's channel (TUI) or reply route (headless).
    case "peers":
        return await PeersServer.RunAsync(line.Value("--pipe"), line.Value("--token"), line.Value("--channel-url"), line.Value("--reply-url"), line.Flag("--peer-turn-replies"));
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
        return await AcpBridge.RunAsync(line.Value("--agent")!, line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName, line.ServiceArguments("--pipe"));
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

var pipeName = line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName;
var dataDirectory = DataDirectory(line);
// The service closes its data folder to every other account: never a drive, the profile, or a folder of someone else's files.
if (DataFolder.Refusal(dataDirectory) is { } refused)
{
    Console.Error.WriteLine($"gorynych: {refused}");
    return CommandLine.UsageExitCode;
}
Directory.CreateDirectory(dataDirectory);
DataFolder.Claim(dataDirectory);
// What this start runs with, so `start --all` brings the service back the same way.
ServiceOptions.Write(dataDirectory, line.PersistentServiceArguments());
ServiceLog.Init(Path.Combine(dataDirectory, "logs"), console: line.Flag("--console"));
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
    _ = PeerConfiguration.Read(PeerConfiguration.PathIn(dataDirectory));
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
if (!line.Flag("--console") && Gorynych.Outside.DetachedProcess.ReleaseOwnConsole())
    ServiceLog.Info("service: let go of its own console window");

// One service per user and endpoint, across logon sessions (RDP included).
using var instance = new Mutex(initiallyOwned: false, "Gorynych.Service." + pipeName,
    new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
bool owned;
try
{
    owned = instance.WaitOne(0);
    if (!owned)
    {
        // A bridge starts a service when the pipe is missing: the one that holds the mutex may be
        // on its way out (a restart), so this one waits a while for it rather than leave nobody.
        ServiceLog.Info($"another service holds {pipeName}; waiting up to 15 s for it to exit");
        owned = instance.WaitOne(TimeSpan.FromSeconds(15));
    }
}
catch (AbandonedMutexException) { owned = true; }
if (!owned)
{
    ServiceLog.Info($"another service already serves {pipeName}; exiting");
    return 3;
}

var state = LoadState(Path.Combine(dataDirectory, "service.json"));
ServiceLog.Info($"service {state.ServiceId} starting, pid {Environment.ProcessId}, pipe {pipeName}, data {dataDirectory}, build {serviceBuild} (read in {buildTook.TotalMilliseconds:0} ms)");
// Started without breaking away from a host's job (the stdio bridge, the outside server): say so.
if (Gorynych.Outside.DetachedProcess.KillOnCloseJob() is { } job) ServiceLog.Warn($"service: {job}");

var adapters = Adapters(line, dataDirectory);
foreach (var identity in adapters.OfType<IGenerationIdentity>()) { identity.RefreshGenerationIdentity(); identity.RefreshGenerationIdentity(); }
// What a management command stopped before this start stays stopped: a service restart or an
// update must not bring a disabled adapter back on its own (see `Gorynych.Service start`).
var managed = ManagementState.Read(dataDirectory);
IReadOnlySet<string> stoppedAgents = managed.StoppedAll
    ? new HashSet<string>(CommandLine.AdapterNames, StringComparer.Ordinal)
    : managed.Agents;
// Adapter hosts: on by default on Windows and Linux, where they are tried; on macOS only when asked for.
var hosted = line.Value("--hosts") switch { "on" => true, "off" => false, _ => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() };
Gorynych.Service.Hosts.IHostLauncher? hosts = null;
string? hostToken = null;
if (hosted)
{
    hostToken = Gorynych.Service.Hosts.HostNames.EnsureToken(dataDirectory);
    hosts = new Gorynych.Service.Hosts.ProcessHostLauncher(Environment.ProcessPath!, pipeName, dataDirectory, a => AdapterArguments(line, a));
    ServiceLog.Info($"service: the adapters run in hosts, which a restart leaves running (pipe {Gorynych.Service.Hosts.HostNames.Pipe(pipeName)})");
}

await using var conductor = new Conductor(new ConductorOptions
{
    DataDirectory = dataDirectory,
    ServiceId = state.ServiceId,
    DefaultAgent = line.Value("--default-agent"),
    CompletionObservationConfiguration = line.Value("--completion-observe-project") is { } observeProject &&
        line.Value("--completion-observe-group") is { } observeGroup && line.Value("--completion-observe-instance") is { } observeInstance
        ? (observeProject, observeGroup, observeInstance) : null,
    CompletionAuto = line.Flag("--completion-auto"),
    PeerTurnReplies = !line.Flag("--no-peer-turn-replies"),
    CompletionConfiguration = line.Value("--completion-project") is { } completionProject &&
        line.Value("--completion-group") is { } completionGroup && line.Value("--completion-instance") is { } completionInstance
        ? (completionProject, completionGroup, completionInstance) : null,
    SessionDefaults = sessionDefaults,
    UnloadAfter = UnloadAfter(line.Value("--unload-after")),
    PeerServerCommand = line.Flag("--no-peers") ? null : !line.Flag("--no-peer-turn-replies")
        ? [Environment.ProcessPath!, "peers", "--pipe", pipeName, "--peer-turn-replies"] : [Environment.ProcessPath!, "peers", "--pipe", pipeName],
    Hosts = hosts,
    HostToken = hostToken,
    // A host of another build, or with other options for its adapter, is stale: its sessions move once idle.
    HostGeneration = hosted ? a => Generation(line, a, serviceBuild, adapters) : null,
    SessionHosts = new HashSet<string>(["claude"], StringComparer.Ordinal),
    DataFolderOpen = closed is { Failed: true } ? closed.Value.Said : null,
    StoppedAgents = stoppedAgents,
}, adapters);

// The AHP face (docs/ahp-face.md), for VS Code's Agents window: off unless --ahp on or a port.
await using var ahp = await AhpFaceStart(line, dataDirectory, conductor);

// Drafts a client left behind in an earlier run (Zed quits without closing them), once the bridges
// that come back after a restart had the time to resume theirs.
_ = Task.Run(() => conductor.SweepDraftsAsync(ConductorOptions.DefaultComeBackGrace));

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
static async Task<AhpFaceRun?> AhpFaceStart(CommandLine line, string dataDirectory, Conductor conductor)
{
    if (CommandLine.AhpPortOf(line.Value("--ahp")) is not { } port) return null;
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

static string DataDirectory(CommandLine line) => line.Value("--data") is { } data ? Path.GetFullPath(data) : DataFolder.DefaultPath();

// The adapters, as the service runs them in its process or a host runs one of them.
static List<IAgentAdapter> Adapters(CommandLine line, string dataDirectory, bool hosted = false) =>
[
    new ClaudeAdapter(new ClaudeAdapterOptions
    {
        DataDirectory = Path.Combine(dataDirectory, "claude"),
        Transport = Transport(line.Value("--claude-transport")),
        Model = line.Value("--claude-model"),
        ChannelServerCommand = line.Flag("--no-channel") ? null : [Environment.ProcessPath!, "peers"],
        Channels = Channels(line.Value("--claude-channels")),
        AutoTitle = true,
        HostedPromptObservation = hosted,
        HostedCompletionGuarded = hosted,
        HostedPeerTerminal = hosted && line.Flag("--peer-turn-replies"),
        Log = ServiceLog.Info,
    }),
    new KimiAdapter(new KimiAdapterOptions { Log = ServiceLog.Info }),
    new CodexAdapter(new CodexAdapterOptions { Log = ServiceLog.Info, ClientVersion = AgentHost.Version, AutoTitle = true, HostedIdleEvidence = hosted, HostedPeerTerminal = hosted && line.Flag("--peer-turn-replies") }),
    ClaudeAcpAdapter(line, dataDirectory),
    new UpstreamAdapter("codex-acp", line.Value("--codex-acp-executable"), Path.Combine(dataDirectory, "codex-acp"), ServiceLog.Info),
    new OmpAdapter(new OmpAdapterOptions { DataDirectory = Path.Combine(dataDirectory, "omp"), Executable = line.Value("--omp-executable"), Instructions = line.Flag("--no-peers") ? null : PeersServer.SystemPrompt, Log = ServiceLog.Info }),
    new DshAdapter(new DshAdapterOptions
    {
        DataDirectory = Path.Combine(dataDirectory, "dsh"),
        Instructions = line.Flag("--no-peers") ? null : PeersServer.SystemPrompt,
        Log = ServiceLog.Info,
    }),
];

static IAgentAdapter ClaudeAcpAdapter(CommandLine line, string dataDirectory)
{
    var adapter = new UpstreamAdapter("claude-acp", line.Value("--claude-acp-executable"),
        Path.Combine(dataDirectory, "claude-acp"), ServiceLog.Info);
    return line.Flag("--upstream-acp-v2") ? new UpstreamV2Adapter(adapter) : adapter;
}

// The service's options a host needs for its adapter.
// The options of the service's that an adapter's host runs with: those of that adapter. They are
// part of a host's generation, so a service restarted with other ones moves the sessions to new hosts.
static List<string> AdapterArguments(CommandLine line, string adapter)
{
    var args = new List<string>();
    (string[] Values, string[] Flags) mine = adapter switch
    {
        "claude" => (["--claude-model", "--claude-transport", "--claude-channels"], ["--no-channel", "--peer-turn-replies"]),
        "codex" => ([], ["--peer-turn-replies"]),
        "dsh" => ([], ["--no-peers"]),
        "omp" => (["--omp-executable"], ["--no-peers"]),
        "claude-acp" => (["--claude-acp-executable"], ["--upstream-acp-v2"]),
        "codex-acp" => (["--codex-acp-executable"], []),
        _ => ([], []),
    };
    if ((adapter is "claude" or "codex" || adapter == "claude-acp" && line.Flag("--upstream-acp-v2")) &&
        !line.Flag("--no-peer-turn-replies")) args.Add("--peer-turn-replies");
    foreach (var name in mine.Values)
        if (line.Value(name) is { } value) args.AddRange([name, value]);
    foreach (var flag in mine.Flags)
        if (line.Flag(flag) && !args.Contains(flag) && !(flag == "--peer-turn-replies" && line.Flag("--no-peer-turn-replies"))) args.Add(flag);
    return args;
}

static Gorynych.Service.Hosts.HostGeneration? Generation(CommandLine line, string adapter, string build, IEnumerable<IAgentAdapter> adapters)
{
    var args = AdapterArguments(line, adapter);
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
    var adapterName = line.Value("--adapter")!;
    var pipe = line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName;
    var data = DataDirectory(line);
    ServiceLog.Init(Path.Combine(data, "logs"), console: line.Flag("--console"), name: "host-" + adapterName);
    if (!line.Flag("--console")) Gorynych.Outside.DetachedProcess.ReleaseOwnConsole();
    var slot = line.Value("--slot") ?? "";
    // What it runs is read now, before an update can rename its executable aside. It reads its own
    // files rather than take the build from the service: a service on its way out of an update starts
    // the executable now in place, which is the new one (about 25 ms for the 27 MB Native AOT build).
    var (build, buildTook) = Gorynych.Service.Hosts.HostGeneration.ReadAtStart(m => ServiceLog.Warn($"host {adapterName}: {m}"));
    var adapters = Adapters(line, data, hosted: true);
    var adapter = adapters.Single(a => a.Name == adapterName);
    if (adapter is IGenerationIdentity identity) { identity.RefreshGenerationIdentity(); identity.RefreshGenerationIdentity(); }
    var generation = Generation(line, adapterName, build, adapters);
    using var instance = new Mutex(initiallyOwned: false, Gorynych.Service.Hosts.HostNames.Mutex(pipe, adapterName, slot), Gorynych.Service.Hosts.HostNames.MutexOptions);
    try
    {
        if (!instance.WaitOne(0))
        {
            ServiceLog.Info($"host {adapterName}: another host runs this adapter for {pipe}; exiting");
            return 3;
        }
    }
    catch (AbandonedMutexException) { }
    string? token = null;
    for (var i = 0; i < 100 && (token = Gorynych.Service.Hosts.HostNames.ReadToken(data)) is null; i++) await Task.Delay(100);
    if (token is null)
    {
        ServiceLog.Error($"host {adapterName}: no {Gorynych.Service.Hosts.HostNames.TokenPath(data)}; the service writes it before it starts a host");
        return 1;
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
        ReportStore = new ReportStore(Path.Combine(data, "reports")),
        NativeReportSession = id => new SessionStore(Path.Combine(data, "sessions.json")).Get(id),
        PeerTerminal = line.Flag("--peer-turn-replies"),
        CompletionHostLedger = adapterName == "claude" ? new Gorynych.Service.Hosts.CompletionHostLedger(Path.Combine(data, "completion-host-ledger.json")) : null });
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
    var pipe = line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName;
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
    var serviceArgs = line.ServiceArguments();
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

// --claude-channels ask|accept|decline: whether Claude may be started with development channels, a Claude Code
// research preview whose notice the adapter then confirms on each launch. ask (the default) asks the person once
// and keeps the answer in <data>\claude\channels.json; accept and decline answer up front, for headless use.
static ChannelConsent Channels(string? value) => value switch
{
    null or "ask" => ChannelConsent.Ask,
    "accept" => ChannelConsent.Accept,
    "decline" => ChannelConsent.Decline,
    _ => throw new ArgumentException($"--claude-channels takes ask, accept or decline; got '{value}'"),
};

// --claude-transport headless|tui: how the Claude adapter drives Claude Code. headless (the default) runs
// `claude -p` with stream-json; tui runs the interactive TUI in a pseudo console, the fallback (Windows only).
static ClaudeTransport Transport(string? value) => value switch
{
    null or "headless" => ClaudeTransport.Headless,
    "tui" => ClaudeTransport.Tui,
    _ => throw new ArgumentException($"--claude-transport takes headless or tui; got '{value}'"),
};

// --unload-after <minutes>: how long an idle session with no client stays loaded in its agent; 0 unloads at once.
static TimeSpan UnloadAfter(string? minutes)
{
    if (minutes is null) return ConductorOptions.DefaultUnloadAfter;
    if (double.TryParse(minutes, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) && m >= 0)
        return TimeSpan.FromMinutes(m);
    throw new ArgumentException($"--unload-after takes a number of minutes, 0 or more; got '{minutes}'");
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
