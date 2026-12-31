using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

/// <summary>
/// One running instance of an adapter as the conductor has it: the adapter in the service's own
/// process, or an adapter host (docs/service-protocol.md, "Adapter hosts"), with the generation it
/// runs and the sessions open in it.
/// </summary>
public sealed class HostLink
{
    internal HostLink(JsonRpcConnection rpc, InitializeResponse info)
    {
        Rpc = rpc;
        Info = info;
    }

    public JsonRpcConnection Rpc { get; }
    internal bool NativeRead { get; init; }
    internal JsonObject? ReturningWorkspaces { get; init; }
    internal AgentHost? NativeOwner { get; init; }

    /// <summary>Its <c>initialize</c> answer.</summary>
    public InitializeResponse Info { get; }

    /// <summary>The host's ID; null for the adapter in the service's own process.</summary>
    public string? HostId { get; init; }

    /// <summary>Which host it is of its adapter: the adapter-wide one of a generation, or one for a session (Claude).</summary>
    public string Slot { get; init; } = "";

    /// <summary>What it runs, as its hello said; null when it did not say (a host of an earlier version).</summary>
    public HostGeneration? Generation { get; init; }

    /// <summary>Of the generation the conductor would start now: new sessions open in it. A stale one only keeps its own until they move.</summary>
    bool current;
    internal Func<bool>? CheckCurrent { get; init; }
    public bool Current { get => CheckCurrent?.Invoke() ?? current; init => current = value; }

    /// <summary>A host for one session (Claude), not the adapter's.</summary>
    public bool ForSession { get; init; }

    public int ProcessId { get; init; }
    public string? ProcessStart { get; init; }
    internal string? CompletionProcessStart { get; init; }

    internal readonly HashSet<string> Sessions = new(StringComparer.Ordinal); // under the AgentHost's linksGate
    internal UpstreamAirTasks? AirTasks { get; init; }
    internal int Opening; // opens on their way to it; under linksGate
    internal bool Stopping; // under linksGate

    public bool CanClose => Info.AgentCapabilities?.SessionCapabilities?.Close is not null;

    /// <summary>Its agent keeps nothing of a session before its first prompt, so a draft cannot open in another instance (Codex).</summary>
    public bool DraftsNotDurable =>
        Info.AgentCapabilities?.Meta?[GorynychProtocol.CapDraftsNotDurable] is JsonValue v && v.TryGetValue<bool>(out var on) && on;
}

/// <summary>What a host said in its hello (<see cref="Conductor.ServeHostAsync"/>).</summary>
internal sealed record HostHello(string HostId, string Slot, HostGeneration? Generation, int ProcessId, bool NativeShadow = false, bool NativeRead = false);

/// <summary>
/// Keeps an adapter running and initialized, and knows where each of its sessions is open. Without
/// hosts the adapter runs in this process, started on first use and again after it exits. With
/// hosts it has one or more: the adapter-wide host of the current generation, hosts of earlier
/// generations whose sessions have not moved yet, and for an adapter with a host per session
/// (Claude) one host for each open session (docs/service-protocol.md, "Updating adapters").
/// A restarted agent, or a new host, has to resume or load a session before it can take a prompt.
/// </summary>
public sealed class AgentHost(IAgentAdapter adapter, Conductor conductor) : IAsyncDisposable
{
    // Only the conductor can promise the bridge a request never ran.
    // Both an in-process adapter and a returning host may have executed it.
    static readonly string[] RestartErrorKeys = [GorynychProtocol.MetaRestarting, GorynychProtocol.MetaRestart];

    readonly string[] returningSlots = conductor.ReturningNativeSlots(adapter.Name);
    readonly SemaphoreSlim startGate = new(1, 1);
    readonly Lock linksGate = new();
    readonly List<HostLink> links = [];                                                          // under linksGate
    readonly Dictionary<string, HostLink> route = new(StringComparer.Ordinal);                     // session -> where it is open; under linksGate
    // At most one evidence candidate per session during authenticated reattach. It is
    // not a route and cannot authorize a prompt. Cleared when that handshake finishes.
    readonly Dictionary<string, HostLink> pendingBackgroundEvidence = new(StringComparer.Ordinal);
    const int PendingBackgroundEvidenceLimit = 1024;
    readonly Dictionary<string, TaskCompletionSource<HostLink>> arriving = new(StringComparer.Ordinal); // slot -> its attach; under linksGate
    readonly HashSet<string> goneHosts = new(StringComparer.Ordinal);                             // under linksGate
    readonly HashSet<string> claimed = new(StringComparer.Ordinal);                                // slots started for an open; under linksGate
    readonly Dictionary<string, HostLink> pinned = new(StringComparer.Ordinal);                    // session -> the host whose close of it failed; under linksGate
    readonly Dictionary<string, HostFailure> failures = new(StringComparer.Ordinal);               // FailureKey(slot) -> its last failure; under linksGate
    bool closing;                                  // the conductor exits: a host that connects now is not taken (CloseAsync); under linksGate
    bool closed;                                   // the conductor let go of its hosts (DisposeAsync): none is taken after; under linksGate
    int attaching;                                 // hosts in the middle of their handshake; under linksGate
    TaskCompletionSource? handshakesEnded;         // what CloseAsync waits for while some are; under linksGate
    AgentInstance? instance;

    public string Name => adapter.Name;
    public string DisplayName => adapter.DisplayName;
    public PromptCapabilities PromptCapabilities => adapter.PromptCapabilities;
    internal void RefreshGenerationIdentity() => (adapter as IGenerationIdentity)?.RefreshGenerationIdentity();

    IHostLauncher? Hosts => conductor.Hosts;

    /// <summary>Each session in a host of its own (Claude), rather than all in the adapter's.</summary>
    bool PerSession => Hosts is not null && conductor.HostPerSession(Name);

    HostGeneration? Expected => conductor.ExpectedGeneration(Name);

    /// <summary>The slot of the adapter-wide host of the current generation; empty when the conductor tells no generations.</summary>
    string GeneralSlot => Expected?.Key ?? "";

    HostLink? GeneralLocked() => links.LastOrDefault(l => l.Current && !l.ForSession && !l.Stopping && !l.Rpc.IsClosed);

    HostLink? General
    {
        get { lock (linksGate) return GeneralLocked(); }
    }

    /// <summary>The adapter's <c>initialize</c> result, once an instance of the current generation runs (or any, before).</summary>
    public InitializeResponse? Info
    {
        get
        {
            lock (linksGate) return (GeneralLocked() ?? links.LastOrDefault(l => l.Current) ?? links.LastOrDefault())?.Info;
        }
    }

    /// <summary>Capabilities of the actual host selected for a session, including older generations.</summary>
    internal PromptCapabilities? PromptCapabilitiesFor(JsonRpcConnection rpc)
    {
        lock (linksGate) return links.FirstOrDefault(l => ReferenceEquals(l.Rpc, rpc))?.Info.AgentCapabilities?.PromptCapabilities;
    }

    public bool IsRunning
    {
        get { lock (linksGate) return links.Any(l => !l.Rpc.IsClosed); }
    }

    /// <summary>The adapter-wide connection when it runs, or null: never starts it (unlike <see cref="GetAsync"/>).</summary>
    public JsonRpcConnection? Running => General?.Rpc;
    internal HostLink? OptionsLink => General;

    /// <summary>The ID of the adapter-wide host of the current generation, if one is connected.</summary>
    public string? HostId => General?.HostId;

    /// <summary>Its instances now.</summary>
    public IReadOnlyList<HostLink> Links
    {
        get { lock (linksGate) return links.ToList(); }
    }

    public static string Version =>
        typeof(AgentHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0";

    InitializeRequest InitializeParams(bool nativeShadow = false) => new()
    {
        ProtocolVersion = AcpMethods.ProtocolVersion,
        ClientCapabilities = new ClientCapabilities
        {
            Fs = new FileSystemCapabilities { ReadTextFile = false, WriteTextFile = false },
            Terminal = false,
            Meta = Hosts is null ? UpstreamAirTasks.ClientMeta(Name) : null,
            // The service relays forms to a client that declared them.
            Elicitation = new ElicitationCapabilities { Form = new ElicitationFormCapabilities() },
            Subagents = Name is "codex" or "claude" ? new SubagentCapabilities() : null,
        },
        ClientInfo = new Implementation { Name = "gorynych", Title = "Gorynych", Version = Version },
        Meta = Name is "codex" or "claude" ? new JsonObject { [GorynychProtocol.MetaSubagentLiveState] = true,
            [GorynychProtocol.CapHostCodexProvisionalIdle] = Name == "codex" && Hosts is not null,
            [GorynychProtocol.CapHostClaudePromptObservation] = Name == "claude" && Hosts is not null } :
            nativeShadow ? new JsonObject { [NativeHostShadow.Key] = true } : null,
    };

    /// <summary>The adapter-wide connection, for a list or what no session has open: started, or waited for.</summary>
    public Task<JsonRpcConnection> GetAsync(CancellationToken ct) => GetAsync(ct, timing: null);

    internal async Task<JsonRpcConnection> GetAsync(CancellationToken ct, SessionOpenTiming? timing) =>
        (await GeneralLinkAsync(ct, timing)).Rpc;

    async Task<HostLink> GeneralLinkAsync(CancellationToken ct, SessionOpenTiming? timing = null)
    {
        if (General is { } ready) return ready;
        using (timing?.Measure(SessionOpenTiming.Phase.Queue)) await startGate.WaitAsync(ct);
        try
        {
            if (General is { } again) return again;
            if (Hosts is { } hosts) return await HostedAsync(hosts, GeneralSlot, ct, timing);
            using (timing?.Measure(SessionOpenTiming.Phase.HostStart)) return await StartInProcessAsync(ct);
        }
        finally
        {
            startGate.Release();
        }
    }

    async Task<HostLink> StartInProcessAsync(CancellationToken ct)
    {
        ServiceLog.Info($"{Name}: starting");
        var started = await adapter.StartAsync(ct);
        var rpc = new JsonRpcConnection(started.Input, started.Output, Name)
        {
            LocalErrorDataKeys = RestartErrorKeys,
            RequestDone = conductor.OnAgentRequestDone,
            Log = m => ServiceLog.Warn(m),
        };
        rpc.RequestArrived = request => conductor.OnAgentRequestArrived(this, request, rpc);
        rpc.RequestHandler = (req, token) => conductor.OnAgentRequestAsync(this, req, token, rpc);
        var airTasks = UpstreamAirTasks.Supports(Name) ? new UpstreamAirTasks(Name) : null;
        rpc.NotificationHandler = (method, p) =>
        {
            if (airTasks is not null && method == AcpMethods.Client.SessionUpdate && p is JsonObject args &&
                args["sessionId"] is JsonValue id && id.TryGetValue<string>(out var sessionId) &&
                args["update"] is JsonObject update)
            {
                if (UpstreamAirTasks.IsTaskUpdate(update) || UpstreamAirTasks.IsReplayEnd(update))
                {
                    if (conductor.Store.Get(sessionId) is not { Deleted: false } owner || owner.Agent != Name)
                        return Task.CompletedTask;
                    var importing = conductor.Feed(sessionId).IsHistoryImport(rpc);
                    if ((RouteOf(sessionId)?.Rpc != rpc && !importing) || !airTasks.AcceptLiveUpdate(sessionId, update, importing))
                        return Task.CompletedTask;
                    return airTasks.Synchronized(() =>
                    {
                        if (airTasks.Apply(sessionId, update) is not { } activity) return Task.CompletedTask;
                        args["update"] = activity;
                        return conductor.OnAgentNotificationAsync(this, method, p, rpc);
                    });
                }
                else UpstreamAirTasks.StripTaskMarker(update);
            }
            return conductor.OnAgentNotificationAsync(this, method, p, rpc);
        };
        rpc.Start();
        InitializeResponse init;
        try
        {
            init = await rpc.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, InitializeParams(), ct);
        }
        catch
        {
            await rpc.DisposeAsync();
            await started.DisposeAsync();
            throw;
        }
        ServiceLog.Info($"{Name}: initialized {init.AgentInfo?.Name} {init.AgentInfo?.Version}");
        var link = new HostLink(rpc, init) { Current = true, AirTasks = UpstreamV2Projection.IsNegotiated(init.Meta) ? null : airTasks };
        var previous = instance;
        List<HostLink> old;
        lock (linksGate)
        {
            old = [.. links];
            links.Clear();
            foreach (var (session, oldRoute) in route) conductor.InvalidateRouteEvidence(session, oldRoute.Rpc);
            route.Clear();
            links.Add(link);
        }
        instance = started;
        _ = rpc.Completion.ContinueWith(_ => OnClosed(link), TaskScheduler.Default);
        if (previous is not null)
            try { await previous.DisposeAsync(); } catch (Exception e) { ServiceLog.Warn($"{Name}: old instance: {e.Message}"); }
        return link;
    }

    /// <summary>
    /// Where a session is opened or created: the adapter-wide instance, or with a host per session a
    /// new host of its own; a session whose close failed in a host (<see cref="Pin"/>) opens there
    /// again while that host runs, and elsewhere only once it has gone. It counts as an open on its
    /// way, so the host is not stopped as empty, until <see cref="DoneOpening"/>.
    /// </summary>
    /// <param name="sessionId">The session that opens; null for a new one.</param>
    internal async Task<JsonRpcConnection> OpenTargetAsync(string? sessionId, CancellationToken ct, SessionOpenTiming? timing = null)
    {
        if (sessionId is not null)
            using (timing?.Measure(SessionOpenTiming.Phase.Queue))
                if (await PinnedTargetAsync(sessionId, ct) is { } again) return again.Rpc;
        HostLink link;
        if (PerSession)
        {
            var slot = $"{GeneralSlot}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}";
            lock (linksGate) claimed.Add(slot); // its host counts the open from its attach on
            try
            {
                link = await HostedAsync(Hosts!, slot, ct, timing);
            }
            finally
            {
                lock (linksGate) claimed.Remove(slot);
            }
        }
        else
        {
            link = await GeneralLinkAsync(ct, timing);
            lock (linksGate) link.Opening++;
        }
        return link.Rpc;
    }

    /// <summary>
    /// The host a session's failed close left it with (<see cref="Pin"/>), counted as an open on its
    /// way, while it runs and is not stopping. One that is on its way out may still hold the session:
    /// it is waited for (up to <see cref="AttachTimeout"/>) and the session opens elsewhere after.
    /// </summary>
    async Task<HostLink?> PinnedTargetAsync(string sessionId, CancellationToken ct)
    {
        HostLink? link;
        lock (linksGate)
        {
            if (!pinned.TryGetValue(sessionId, out link)) return null;
            if (!link.Stopping && !link.Rpc.IsClosed && links.Contains(link))
            {
                link.Opening++;
                return link;
            }
        }
        // Its connection closes first; the host answers its stop before it stops its agent, so the
        // process's exit is what tells that it let go.
        var waited = Stopwatch.StartNew();
        await Task.WhenAny(link.Rpc.Completion, Task.Delay(AttachTimeout, ct));
        ct.ThrowIfCancellationRequested();
        if (!link.Rpc.IsClosed || !await ExitedAsync(link.ProcessId, AttachTimeout - waited.Elapsed, ct))
            ServiceLog.Warn($"{Name} {sessionId}: host {link.HostId}, whose close of it failed, has not exited within {AttachTimeout.TotalSeconds:0} s; it opens elsewhere all the same");
        lock (linksGate)
            if (pinned.TryGetValue(sessionId, out var still) && still == link) pinned.Remove(sessionId);
        return null;
    }

    /// <summary>Whether the process has exited within <paramref name="wait"/>; one not known (no ID, or not to be opened) counts as exited.</summary>
    static async Task<bool> ExitedAsync(int processId, TimeSpan wait, CancellationToken ct)
    {
        if (processId <= 0 || processId == Environment.ProcessId) return true;
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }
    }

    /// <summary>
    /// A close of the session failed in <paramref name="link"/> (an error, or no answer in time): the
    /// agent there may still have it open, Codex's app-server its writer lock. It is open nowhere as
    /// far as requests go, but opens in that host again while it runs, and elsewhere only once that
    /// host has gone (<see cref="OpenTargetAsync"/>). A host left with no session is stopped as usual,
    /// which lets go of everything.
    /// </summary>
    internal void Pin(string sessionId, HostLink link)
    {
        lock (linksGate)
        {
            if (route.Remove(sessionId, out var on)) { conductor.InvalidateRouteEvidence(sessionId, on.Rpc); on.Sessions.Remove(sessionId); }
            if (links.Contains(link)) pinned[sessionId] = link;
        }
        Reap();
    }

    /// <summary>The sessions whose close failed in a host, and which open there again: they have not moved yet.</summary>
    internal string[] PinnedTo(HostLink link)
    {
        lock (linksGate) return [.. pinned.Where(p => p.Value == link).Select(p => p.Key)];
    }

    /// <summary>An open on <paramref name="rpc"/> (<see cref="OpenTargetAsync"/>) is over: marked live there, or failed.</summary>
    internal void DoneOpening(JsonRpcConnection rpc)
    {
        lock (linksGate)
            if (links.FirstOrDefault(l => l.Rpc == rpc) is { Opening: > 0 } link) link.Opening--;
        Reap();
    }

    /// <summary>The connection a session's request goes to: where it is open, else the adapter-wide one.</summary>
    internal async Task<JsonRpcConnection> SessionRpcAsync(string sessionId, CancellationToken ct) =>
        RouteOf(sessionId)?.Rpc ?? await GetAsync(ct);

    // ---------------------------------------------------------------- hosts

    /// <summary>How long a request for the agent waits for its host to connect.</summary>
    public static TimeSpan AttachTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The host of <paramref name="slot"/>: one that runs already is waited for (a host comes back to
    /// a new conductor on its own), else one is started.
    /// </summary>
    async Task<HostLink> HostedAsync(IHostLauncher hosts, string slot, CancellationToken ct, SessionOpenTiming? timing = null)
    {
        var waited = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            HandleClosed();
            Task<HostLink> arrival;
            lock (linksGate)
            {
                if (links.FirstOrDefault(l => l.Slot == slot && !l.Stopping && !l.Rpc.IsClosed) is { } ready)
                {
                    failures.Remove(FailureKey(slot));
                    return ready;
                }
                if (failures.GetValueOrDefault(FailureKey(slot)) is { } failed && Environment.TickCount64 < failed.RetryAt)
                    throw HostFailed($"{failed.Why} Gorynych starts it again in {(failed.RetryAt - Environment.TickCount64 + 999) / 1000} seconds.");
                if (!arriving.TryGetValue(slot, out var waiting))
                    arriving[slot] = waiting = new TaskCompletionSource<HostLink>(TaskCreationOptions.RunContinuationsAsynchronously);
                arrival = waiting.Task;
            }
            var startedHere = !hosts.IsAlive(Name, slot);
            using var phase = timing?.Measure(startedHere ? SessionOpenTiming.Phase.HostStart : SessionOpenTiming.Phase.Queue);
            if (startedHere) hosts.Launch(Name, slot);
            var gone = false;
            while (await Task.WhenAny(arrival, Task.Delay(HostCheckInterval, ct)) != arrival)
            {
                ct.ThrowIfCancellationRequested();
                if (!hosts.IsAlive(Name, slot))
                {
                    // The one started for this request exited before it connected: its log says why.
                    // One that ran before (it went, or was stopped as it came back) makes way for the next.
                    if (startedHere)
                        Fail(slot, $"The {DisplayName} host exited before it connected to Gorynych{(hosts.WhyExited(Name, slot) is { } why ? $": {why}" : "")}; " +
                            $"its log is in Gorynych's logs folder (host-{Name}-*.log).");
                    gone = true;
                    break;
                }
                if (waited.Elapsed >= AttachTimeout)
                    Fail(slot, $"The {DisplayName} host did not connect to Gorynych within {AttachTimeout.TotalSeconds:0} seconds; its log is in Gorynych's logs folder " +
                        $"(host-{Name}-*.log). If its process (Gorynych.Service host --adapter {Name}) hangs, stopping it lets Gorynych start another.");
            }
            if (!gone && arrival.IsCompletedSuccessfully && arrival.Result is { Stopping: false } got && !got.Rpc.IsClosed)
            {
                lock (linksGate) failures.Remove(FailureKey(slot));
                return got;
            }
            // It went as it connected (it died, or its link broke): the next one, in the same wait.
            if (attempt >= 3 || waited.Elapsed >= AttachTimeout)
                Fail(slot, $"The {DisplayName} host went each time it connected to Gorynych; its log is in Gorynych's logs folder (host-{Name}-*.log).");
            ServiceLog.Warn($"{Name}: its host went as it connected; waiting for the next one");
        }
    }

    /// <summary>
    /// The host could not be had: the requests for the same kind of host that come in the next while
    /// fail at once with the same words, rather than each wait for a host that fails again; the while
    /// doubles up to 5 minutes. Other hosts of the adapter start as before (<see cref="FailureKey"/>).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    void Fail(string slot, string why)
    {
        lock (linksGate)
        {
            var key = FailureKey(slot);
            var backoff = failures.GetValueOrDefault(key) is { } before ? TimeSpan.FromTicks(Math.Min(before.Backoff.Ticks * 2, MaxHostBackoff.Ticks)) : HostBackoff;
            failures[key] = new HostFailure(why, Environment.TickCount64 + (long)backoff.TotalMilliseconds, backoff);
            arriving.Remove(slot); // a host that comes after all is no one's open on its way
        }
        ServiceLog.Warn($"{Name}: {why}");
        throw HostFailed(why);
    }

    /// <summary>
    /// What a failure holds back: the host of its slot, and for a session's host (Claude) every
    /// session's host of that generation, since each is started anew with a slot of its own and would
    /// fail the same way; not the adapter-wide host, nor the hosts of another generation.
    /// </summary>
    static string FailureKey(string slot) => slot.IndexOf('.') is var dot and >= 0 ? slot[..dot] + ".*" : slot;

    static JsonRpcException HostFailed(string why) => new(JsonRpcException.InternalError, why);

    sealed record HostFailure(string Why, long RetryAt, TimeSpan Backoff);

    /// <summary>How often a request that waits for the host looks whether it still runs.</summary>
    internal static TimeSpan HostCheckInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long after a host could not be had the next one is not started; it doubles up to <see cref="MaxHostBackoff"/>.</summary>
    internal static TimeSpan HostBackoff { get; set; } = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan MaxHostBackoff = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A host of this adapter connected and proved itself (<see cref="Conductor.ServeHostAsync"/>):
    /// the conductor initializes it as it would the adapter (a host that comes back answers from what
    /// its agent said the first time), and if it comes back, takes its report (open sessions, running
    /// turns), adopts its turns, and has it send what the journal lacks after each session's cursor.
    /// Then its sessions' requests go to it, and, if it is of the current generation, new ones. False
    /// when it is refused: a second host of the same slot, one this conductor already saw go, or one
    /// that connects or ends its handshake as the conductor exits (<see cref="CloseAsync"/>).
    /// </summary>
    internal async Task<bool> AttachAsync(JsonRpcConnection rpc, HostHello hello, CancellationToken ct)
    {
        bool exiting;
        lock (linksGate)
        {
            exiting = closing;
            if (!exiting) attaching++;
        }
        if (exiting) return await NotTakenAsync(rpc, hello);
        var takeoverStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return await TakeAsync(rpc, hello, ct);
        }
        finally
        {
            var duration = System.Diagnostics.Stopwatch.GetElapsedTime(takeoverStarted);
            if (duration >= TimeSpan.FromSeconds(5)) ServiceLog.Warn($"{Name}: host {hello.HostId} takeover took {duration.TotalMilliseconds:0} ms");
            lock (linksGate)
                if (--attaching == 0) handshakesEnded?.TrySetResult();
        }
    }

    async Task<bool> TakeAsync(JsonRpcConnection rpc, HostHello hello, CancellationToken ct)
    {
        // A host before that closed and is not handled yet is now, so another host may have its slot.
        HandleClosed();
        bool gone;
        HostLink? serving;
        lock (linksGate)
        {
            // A host has one connection at a time: one that says hello again lost the one this conductor
            // took, which ends its turns as it closes (OnClosed), whether or not that is handled yet.
            gone = goneHosts.Contains(hello.HostId) || links.Any(l => l.HostId == hello.HostId);
            serving = links.FirstOrDefault(l => l.Slot == hello.Slot && l.HostId != hello.HostId && !l.Rpc.IsClosed);
        }
        if (serving is not null)
        {
            ServiceLog.Warn($"{Name}: a second host ({hello.HostId}) connected for {SlotName(hello.Slot)} while {serving.HostId} serves it; refused");
            return false;
        }
        if (gone)
        {
            // This conductor ended its turns when it went: they cannot be taken back now.
            ServiceLog.Warn($"{Name}: host {hello.HostId} came back after this service saw it go; stopped");
            HostStopWatchdog.Arm(hello.ProcessId, ProcessStartedAt(hello.ProcessId), Name);
            try { await rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { }
            return false;
        }
        // A question counts from the moment it is read: the ones a host that comes back asks again come
        // before the answer to its replay, so before its sessions can move (Conductor.OnAgentRequestArrived).
        rpc.LocalErrorDataKeys = RestartErrorKeys;
        rpc.RequestArrived = request => conductor.OnAgentRequestArrived(this, request, rpc);
        rpc.RequestDone = conductor.OnAgentRequestDone;
        rpc.RequestHandler = (req, token) => conductor.OnAgentRequestAsync(this, req, token, rpc);
        var shadow = hello.NativeShadow && conductor.WantsNativeShadow && Name is "claude-acp" or "codex-acp";
        // A returning host may replay a confirmed insertion before its route
        // is published. Only its negotiated projection can supply this signal.
        var returningProjection = false;
        rpc.NotificationHandler = (method, p) => conductor.OnAgentNotificationAsync(this, method, p, rpc, hello.HostId,
            shadow, Volatile.Read(ref returningProjection));
        var phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var request = InitializeParams(shadow);
        var init = await rpc.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, request, ct);
        var initializeElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        var reattached = init.Meta?[GorynychProtocol.MetaHost]?["reattached"] is JsonValue r && r.TryGetValue<bool>(out var back) && back;
        JsonObject? report = null;
        if (reattached)
        {
            Volatile.Write(ref returningProjection, UpstreamV2Projection.ReportsPromptAcceptance(init.Meta));
            report = await rpc.SendRequestAsync(GorynychProtocol.MethodHostState, new JsonObject(), ct) as JsonObject;
        }
        var sessions = Strings(report?["sessions"]);
        var expected = Expected;
        var link = new HostLink(rpc, init)
        {
            NativeRead = hello.NativeRead && UpstreamV2Projection.IsNegotiated(init.Meta),
            NativeOwner = hello.NativeRead ? this : null,
            ReturningWorkspaces = conductor.NativeRuntime && hello.NativeRead &&
                report?["_meta"]?[GorynychProtocol.MetaHost]?["nativeWorkspaces"] is JsonObject workspaces
                ? (JsonObject)workspaces.DeepClone() : null,
            HostId = hello.HostId, Slot = hello.Slot, Generation = hello.Generation, ProcessId = hello.ProcessId,
            ProcessStart = ProcessStartedAt(hello.ProcessId),
            CompletionProcessStart = ProcessIncarnation.Read(hello.ProcessId),
            Current = expected is null || expected.Same(hello.Generation),
            CheckCurrent = adapter is IGenerationIdentity
                ? () => Expected is not { } now || now.Same(hello.Generation) : null,
            ForSession = hello.Slot.Contains('.'),
        };
        conductor.RestoreNativeRoots(Name, link, sessions);
        lock (linksGate)
        {
            if (Name == "claude" && link.Info.Meta?[GorynychProtocol.CapHostBackgroundEvidence] is JsonValue cap &&
                cap.TryGetValue<bool>(out var supported) && supported)
                foreach (var session in sessions)
                {
                    if (pendingBackgroundEvidence.Count >= PendingBackgroundEvidenceLimit) break;
                    if (session.Length is > 0 and <= 512 && !route.ContainsKey(session)) pendingBackgroundEvidence.TryAdd(session, link);
                }
        }
        try
        {
        // Not seen by requests until it has sent what it kept: a client that resumes one of its sessions
        // meanwhile waits for it (AwaitHostOfAsync), and so finds the ends of the turns it reported.
        JsonNode? replayed;
        var stage = "adoption";
        var takeoverTime = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan inventoryElapsed = default, replayElapsed = default, settleElapsed = default;
        try
        {
            if (conductor.BeforeHostAdoptionForTests is { } beforeAdoption) await beforeAdoption(hello.HostId);
            if (report is not null) await conductor.AdoptAsync(this, link, report, ct);
            stage = "inventory";
            phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var inventory = conductor.NativeRuntime ? null : await conductor.ReconcileReportInventoryAsync(hello.HostId);
            inventoryElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
            stage = "replay";
            var unloaded = report?["_meta"] is JsonObject meta && meta[GorynychProtocol.MetaHost] is JsonObject state
                ? state["unloaded"] as JsonObject : null;
            var after = conductor.HostCursors(hello.HostId, sessions.Concat(Strings(report?["buffered"])).Distinct(StringComparer.Ordinal),
                inventory, unloaded);
            phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var pending = reattached && !conductor.NativeRuntime ? conductor.ReplyMailbox.BeginSteerReplay(hello.HostId) : null;
            HashSet<string>? coverage = null;
            try
            {
                replayed = await rpc.SendRequestAsync(GorynychProtocol.MethodHostReplay, new JsonObject { ["after"] = after }, ct);
                var trimmed = Strings(replayed?["trimmed"]);
                foreach (var session in trimmed) conductor.HostTrimmed(this, session, returningProjection);
                if (replayed?["trimmed"] is JsonArray list && list.Count == trimmed.Count && trimmed.All(s => s.Length > 0))
                    coverage = trimmed.ToHashSet(StringComparer.Ordinal);
            }
            finally
            {
                if (pending != null) await conductor.FinishSteerReplayAsync(pending, coverage);
            }
            replayElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // This service exits (ct): the host lives on with its turns, for the next one, which takes
            // them back; they are kept at the exit (Conductor.DisposeAsync). Otherwise it went in the
            // middle of its handshake, with the turns it brought back: they end as a host's that dies
            // do, and the host is stopped if it comes again.
            ServiceLog.Warn($"{Name}: host {hello.HostId} build {ServiceLog.Field(hello.Generation?.Build)} went before it was taken back during {stage} after {takeoverTime.Elapsed.TotalMilliseconds:0} ms; its turns end: {ServiceLog.ExceptionText(e)}");
            var lost = Forget(link);
            conductor.OnAgentStopped(this, link, lost);
            throw;
        }
        // The turns a service before left to a host that no longer has them (it died, or exited
        // alone) never ended anywhere: they end here, cancelled.
        phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        await conductor.SettleAsync(this, link, reattached ? report : null);
        settleElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        ServiceLog.Info($"{Name}: host {hello.HostId} takeover phases: initialize {initializeElapsed.TotalMilliseconds:0} ms, report inventory {inventoryElapsed.TotalMilliseconds:0} ms, replay {replayElapsed.TotalMilliseconds:0} ms, settle {settleElapsed.TotalMilliseconds:0} ms");
        if (conductor.TakingHost is { } taking) await taking(hello.HostId);
        // A reattached Codex host can still have opened a thread for reading even
        // after its watcher reported the holder gone. A legacy host cannot prove
        // which native opens took the writer, so require a pre-handoff retake.
        var retake = reattached && Name == "codex" ? conductor.PrepareReattachedCodexRetake(sessions) : null;
        TaskCompletionSource<HostLink>? arrival = null;
        bool late;
        lock (linksGate)
        {
            // The conductor let go of its hosts meanwhile (CloseAsync stopped waiting for this one):
            // taken now, it would stay connected to a conductor that is gone.
            late = closed;
            if (!late)
            {
                links.Add(link);
                foreach (var s in sessions)
                    if (route.TryAdd(s, link))
                    {
                        link.Sessions.Add(s);
                        if (retake is not null && retake.TryGetValue(s, out var feed))
                        feed.RequireReattachedOpen(link.Rpc);
                    }
                    else ServiceLog.Warn($"{Name}: host {hello.HostId} has {s} open, which host {route[s].HostId} has too; it goes on there");
                if (link.NativeRead && link.Current && !link.ForSession && !rpc.IsClosed &&
                    report?["_meta"]?[GorynychProtocol.MetaHost]?["nativePilot"] is JsonObject granted)
                    conductor.RestorePilot(Name, granted);
                // Started for an open: it is not stopped as empty before the session is opened in it.
                if (link.ForSession && claimed.Remove(link.Slot)) link.Opening++;
                arriving.Remove(link.Slot, out arrival);
            }
        }
        if (late) return await NotTakenAsync(rpc, hello);
        _ = rpc.Completion.ContinueWith(_ => OnClosed(link), TaskScheduler.Default);
        conductor.HostTaken(this, link);
        ServiceLog.Info($"{Name}: host {hello.HostId} ({SlotName(link.Slot)}, {(link.Current ? "current" : "stale")}, {hello.Generation?.ToString() ?? "no generation"}) " +
            $"{(reattached ? "came back" : "started")}: {init.AgentInfo?.Name} {init.AgentInfo?.Version}, {sessions.Count} sessions open, " +
            $"{(report?["turns"] as JsonArray)?.Count ?? 0} turns running, {(int?)replayed?["replayed"] ?? 0} updates sent again");
        arrival?.TrySetResult(link);
        conductor.HostAttached(this, link);
        return true;
        }
        finally
        {
            lock (linksGate)
                foreach (var session in sessions)
                    if (pendingBackgroundEvidence.TryGetValue(session, out var pending) && ReferenceEquals(pending, link))
                        pendingBackgroundEvidence.Remove(session);
        }
    }

    // Keep route selection and evidence read under the same lock used for admission
    // and replacement; a once-current open connection is not enough.
    internal BackgroundEvidence? CurrentBackgroundEvidence(string sessionId, SessionFeed feed)
    {
        lock (linksGate)
            return !closed && route.TryGetValue(sessionId, out var current) ? feed.BackgroundEvidenceFor(current) : null;
    }

    // Source admission and evidence publication share linksGate, so a late rejected or
    // replaced connection cannot overwrite the active route between check and storage.
    internal void ObserveBackgroundEvidence(string sessionId, JsonRpcConnection source, JsonNode? value, SessionFeed feed)
    {
        lock (linksGate)
        {
            if (closed || source.IsClosed) return;
            HostLink? candidate;
            if (route.TryGetValue(sessionId, out var active)) candidate = active;
            else pendingBackgroundEvidence.TryGetValue(sessionId, out candidate);
            if (candidate is null || !ReferenceEquals(candidate.Rpc, source) || candidate.HostId is null ||
                candidate.Info.Meta?[GorynychProtocol.CapHostBackgroundEvidence] is not JsonValue cap ||
                !cap.TryGetValue<bool>(out var supported) || !supported) return;
            if (BackgroundEvidence.TryStamp(value, out var stampHost, out _) && stampHost != candidate.HostId) return;
            feed.ObserveBackgroundEvidence(source, value);
        }
    }

    static string SlotName(string slot) => slot.Length == 0 ? "the adapter" : slot.Contains('.') ? $"a session's host {slot}" : $"the adapter's host {slot}";

    static List<string> Strings(JsonNode? array) =>
        (array as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList();

    /// <summary>Forgets an instance: its sessions are open nowhere now. Returns them.</summary>
    List<string> Forget(HostLink link)
    {
        lock (linksGate)
        {
            if (link.HostId is { } id && Hosts is not null) goneHosts.Add(id); // also one that went before it was taken
            foreach (var p in pinned.Where(p => p.Value == link).Select(p => p.Key).ToList()) pinned.Remove(p); // it holds nothing now
            if (!links.Remove(link)) return [];
            var lost = link.Sessions.ToList();
            foreach (var s in lost)
                if (route.TryGetValue(s, out var on) && on == link)
                { conductor.InvalidateRouteEvidence(s, on.Rpc); route.Remove(s); }
            link.Sessions.Clear();
            return lost;
        }
    }

    /// <summary>An instance's connection closed: handled once, by whichever of its callers comes first.</summary>
    void OnClosed(HostLink link)
    {
        bool known;
        lock (linksGate) known = links.Contains(link);
        if (!known) return;
        var stopping = link.Stopping;
        var lost = Forget(link);
        if (!stopping) ServiceLog.Warn($"{Name}: {(link.HostId is { } id ? $"host {id}" : "its agent")}: connection closed");
        conductor.OnAgentStopped(this, link, lost);
    }

    /// <summary>Instances whose connection closed while their close is not handled yet.</summary>
    void HandleClosed()
    {
        foreach (var link in Links.Where(l => l.Rpc.IsClosed)) OnClosed(link);
    }

    public bool IsLive(string sessionId) => RouteOf(sessionId) is not null;

    /// <summary>The sessions open in an instance now.</summary>
    internal string[] SessionsOf(HostLink link)
    {
        lock (linksGate) return [.. link.Sessions];
    }

    /// <summary>The instance the session is open in, if any.</summary>
    internal HostLink? RouteOf(string sessionId)
    {
        // Closing the RPC can wake a prompt before its completion callback removes this route.
        lock (linksGate) return route.TryGetValue(sessionId, out var link) && !link.Rpc.IsClosed ? link : null;
    }

    // Execute while route publication/removal is excluded. Never authorizes a new route.
    internal T OnCurrentRoute<T>(string sessionId, JsonRpcConnection? expected, Func<HostLink, T> read, T missing)
    {
        lock (linksGate)
            return route.TryGetValue(sessionId, out var link) && !link.Rpc.IsClosed &&
                (expected is null || ReferenceEquals(expected, link.Rpc)) ? read(link) : missing;
    }

    /// <summary>The session is open in a host of an earlier generation: it moves once it is idle.</summary>
    internal bool IsStale(string sessionId) => RouteOf(sessionId) is { Current: false };

    internal bool AllowsNativeCreation(HostLink link, NativeDiscovery? pilot)
    {
        lock (linksGate) return links.Contains(link) && !link.Rpc.IsClosed && !link.Stopping &&
            (pilot is { Pilot: true }
                // OpenTargetAsync may have restored more tabs from a returning host
                // since the initial capacity check. Veto before the adapter creates one.
                ? link.Current && link.Opening > 0 && pilot.HasRoom && link.Sessions.All(pilot.Reserved)
                : link.Opening == 1 && link.Sessions.Count == 0);
    }

    // Serialize the open response with route replacement and link removal.
    internal bool ApplyOpenState(string sessionId, JsonRpcConnection rpc, Func<bool> apply)
    {
        lock (linksGate)
        {
            if (links.FirstOrDefault(l => l.Rpc == rpc) is not { } link || rpc.IsClosed ||
                route.TryGetValue(sessionId, out var current) && current != link) return false;
            return apply();
        }
    }

    /// <summary>The session is open now in the instance of <paramref name="rpc"/>.</summary>
    // An old open response must not replace a route published while it waited.
    internal bool MarkLiveFromOpen(string sessionId, JsonRpcConnection rpc)
    {
        lock (linksGate)
        {
            if (links.FirstOrDefault(l => l.Rpc == rpc) is not { } link || rpc.IsClosed ||
                route.TryGetValue(sessionId, out var current) && current != link) return false;
            route[sessionId] = link;
            link.Sessions.Add(sessionId);
            pinned.Remove(sessionId);
            return true;
        }
    }

    public void MarkLive(string sessionId, JsonRpcConnection rpc)
    {
        lock (linksGate)
        {
            if (links.FirstOrDefault(l => l.Rpc == rpc) is not { } link) return; // it went meanwhile
            if (route.TryGetValue(sessionId, out var was) && was != link)
            { conductor.InvalidateRouteEvidence(sessionId, was.Rpc); was.Sessions.Remove(sessionId); }
            route[sessionId] = link;
            link.Sessions.Add(sessionId);
            pinned.Remove(sessionId);
        }
    }

    internal void ApplyAirSnapshot(string sessionId, JsonRpcConnection rpc, Action<JsonArray> apply)
    {
        UpstreamAirTasks? tasks;
        lock (linksGate) tasks = links.FirstOrDefault(l => l.Rpc == rpc)?.AirTasks;
        tasks?.Synchronized(() =>
        {
            if (tasks.Snapshot(sessionId) is { } snapshot) apply(snapshot);
            return true;
        });
    }

    internal void EndAirImport(string sessionId, JsonRpcConnection rpc)
    {
        lock (linksGate) links.FirstOrDefault(l => l.Rpc == rpc)?.AirTasks?.EndImport(sessionId);
    }

    public void MarkClosed(string sessionId) => MarkClosed(sessionId, expected: null);

    internal void MarkClosed(string sessionId, JsonRpcConnection? expected)
    {
        lock (linksGate)
            if (route.TryGetValue(sessionId, out var link) && (expected is null || link.Rpc == expected))
            {
                route.Remove(sessionId);
                conductor.InvalidateRouteEvidence(sessionId, link.Rpc);
                link.Sessions.Remove(sessionId);
                link.AirTasks?.Forget(sessionId);
            }
        Reap();
    }

    /// <summary>
    /// Stops the hosts left with nothing: a stale one whose sessions all moved, and a host per session
    /// whose session closed (or that was started for an open that did not happen).
    /// </summary>
    internal void Reap()
    {
        if (Hosts is null) return;
        List<HostLink> idle;
        lock (linksGate)
        {
            idle = links.Where(l => l.HostId is not null && !l.Stopping && !l.Rpc.IsClosed && l.Sessions.Count == 0 && l.Opening == 0
                && (l.ForSession || !l.Current)).ToList();
            foreach (var l in idle) l.Stopping = true;
        }
        foreach (var link in idle) _ = StopAsync(link, link.Current ? "its session closed" : "its sessions moved to a host of the current generation");
    }

    /// <summary>
    /// Marks a stale host as stopping, so no new session or open goes to it, when nothing is on its
    /// way to it: the first step of stopping it as a whole (<see cref="Conductor.TryStopWholeAsync"/>).
    /// False when it is current, already stopping, gone, or an open is on its way to it.
    /// </summary>
    internal bool BeginStop(HostLink link)
    {
        lock (linksGate)
        {
            if (link.Current || link.Stopping || link.Rpc.IsClosed || link.Opening > 0 || !links.Contains(link)) return false;
            link.Stopping = true;
            return true;
        }
    }

    /// <summary>A stop begun (<see cref="BeginStop"/>) is called off: one of its sessions was busy.</summary>
    internal void CancelStop(HostLink link)
    {
        lock (linksGate) link.Stopping = false;
    }

    /// <summary>Stops a host begun to stop (<see cref="BeginStop"/>), and forgets it at once: its sessions are open nowhere when this returns.</summary>
    internal async Task StopAndForgetAsync(HostLink link, string why)
    {
        await StopAsync(link, why);
        OnClosed(link);
    }

    /// <summary>Stops a host the conductor has no more use for: it stops its agent and exits.</summary>
    internal async Task StopAsync(HostLink link, string why)
    {
        ServiceLog.Info($"{Name}: host {link.HostId} ({SlotName(link.Slot)}) stopped: {why}");
        HostStopWatchdog.Arm(link.ProcessId, link.ProcessStart, Name);
        try { await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { }
        await link.Rpc.DisposeAsync();
    }

    /// <summary>
    /// A session that a host of the service before had open (<see cref="SessionRecord.HostSlot"/>), or
    /// any session while a host of an earlier version that runs the whole adapter is about: that host,
    /// if it still runs and has not come back yet, is waited for, so the session is never opened in two.
    /// </summary>
    internal async Task AwaitHostOfAsync(SessionRecord record, CancellationToken ct)
    {
        if (Hosts is not { } hosts || IsLive(record.SessionId)) return;
        HashSet<string> slots = [""];
        if (record.HostSlot is { } slot) slots.Add(slot);
        // An abrupt stop may leave no catalog slot. Wait for the isolated
        // host before taking TurnGate, which it needs to adopt a running turn.
        if (conductor.NativeRuntime && !PerSession)
        {
            slots.Add(GeneralSlot);
            slots.UnionWith(returningSlots);
        }
        foreach (var s in slots)
        {
            Task<HostLink> arrival;
            lock (linksGate)
            {
                if (links.Any(l => l.Slot == s && !l.Rpc.IsClosed)) continue;
                if (!arriving.TryGetValue(s, out var waiting))
                    arriving[s] = waiting = new TaskCompletionSource<HostLink>(TaskCreationOptions.RunContinuationsAsynchronously);
                arrival = waiting.Task;
            }
            var waited = Stopwatch.StartNew();
            while (hosts.IsAlive(Name, s) && !arrival.IsCompleted && waited.Elapsed < AttachTimeout)
            {
                ct.ThrowIfCancellationRequested();
                await Task.WhenAny(arrival, Task.Delay(HostCheckInterval, ct));
            }
            ct.ThrowIfCancellationRequested();
            if (!arrival.IsCompleted && hosts.IsAlive(Name, s))
            {
                ServiceLog.Warn($"{Name} {record.SessionId}: the host from before ({SlotName(s)}) runs but did not come back within {AttachTimeout.TotalSeconds:0} s");
                if (conductor.NativeCatalog) throw Conductor.NativeHistoryUnavailable();
            }
        }
        if (record.HostOf is not null && !IsLive(record.SessionId) && !HostIsAround(record))
            await conductor.SettleGoneAsync(this, record);
    }

    // An adapter-wide host from before a restart may own a session even when an old
    // record has no HostOf. Refuse transfers until that host has reattached.
    internal bool HasUnattachedHost(SessionRecord record)
    {
        if (Hosts is not { } hosts) return false;
        HashSet<string> slots = [""];
        if (record.HostSlot is { } slot) slots.Add(slot);
        lock (linksGate)
            slots.ExceptWith(links.Where(l => !l.Rpc.IsClosed).Select(l => l.Slot));
        return slots.Any(s => hosts.IsAlive(Name, s));
    }

    /// <summary>Whether the host a record names (<see cref="SessionRecord.HostOf"/>) is connected, or runs and may come.</summary>
    internal bool HostIsAround(SessionRecord record)
    {
        if (Hosts is not { } hosts || record.HostOf is not { } hostId) return false;
        var slot = record.HostSlot ?? "";
        lock (linksGate)
        {
            if (links.Any(l => l.HostId == hostId)) return true;
            if (links.Any(l => l.Slot == slot && !l.Rpc.IsClosed)) return false; // another host has its slot now
        }
        return hosts.IsAlive(Name, slot);
    }

    public bool CanList => Info?.AgentCapabilities?.SessionCapabilities?.List is not null;
    public bool CanResume => Info?.AgentCapabilities?.SessionCapabilities?.Resume is not null;
    public bool CanLoad => Info?.AgentCapabilities?.LoadSession == true;
    public bool CanClose => Info?.AgentCapabilities?.SessionCapabilities?.Close is not null;
    public bool CanDelete => Info?.AgentCapabilities?.SessionCapabilities?.Delete is not null;

    /// <summary>The agent takes <c>systemPrompt</c> in append mode on new, load and resume.</summary>
    public bool TakesSystemPrompt => Info?.AgentCapabilities?.SessionCapabilities?.SystemPrompt is not null;

    /// <summary>The adapter advertises the shared steering extension at its top-level <c>initialize</c> <c>_meta</c>.</summary>
    public bool Steers => AcpSteering.Supports(Info);

    internal bool PrefersUpstreamV2 => adapter is UpstreamV2Adapter { PrefersV2: true };

    internal bool IsUpstreamV2(JsonRpcConnection? rpc)
    {
        if (rpc is null) return false;
        lock (linksGate) return UpstreamV2Projection.IsNegotiated(links.FirstOrDefault(link => link.Rpc == rpc)?.Info.Meta);
    }

    internal bool SteersOn(JsonRpcConnection? rpc)
    {
        if (rpc is null || !UpstreamAirTasks.Supports(Name)) return Steers;
        lock (linksGate) return AcpSteering.Supports(links.FirstOrDefault(link => link.Rpc == rpc)?.Info);
    }

    /// <summary>The adapter sets native titles (<c>_gorynych/set_title</c>).</summary>
    public bool CanSetTitle => Flag(GorynychProtocol.CapSetTitle);
    internal bool CanSetStandardTitleOn(JsonRpcConnection rpc)
    {
        lock (linksGate) return links.FirstOrDefault(link => ReferenceEquals(link.Rpc, rpc))?.Info.AgentCapabilities?.SessionCapabilities?.Title is not null;
    }

    /// <summary>The adapter generates a native title for a session whose title is still provisional (<c>_gorynych/generate_title</c>).</summary>
    public bool GeneratesTitle => Flag(GorynychProtocol.CapAutoTitle);

    /// <summary>The adapter tells when a row of its list changes (<c>_gorynych/sessions_changed</c>).</summary>
    public bool TellsListChanges => Flag(GorynychProtocol.MetaSessionsChanged);

    /// <summary>The adapter tells which sessions another app has open (<c>_gorynych/open_elsewhere</c>).</summary>
    public bool TellsOpenElsewhere => Flag(GorynychProtocol.CapOpenElsewhere);

    /// <summary>The adapter replays its own history after a mark on <c>session/resume</c> (<c>gorynych/replayFrom</c>).</summary>
    public bool ReplaysFrom => Flag(GorynychProtocol.CapReplayFrom);

    /// <summary>The adapter replays a session's history after a mark without taking it (<c>_gorynych/catch_up</c>).</summary>
    public bool CatchesUp => Flag(GorynychProtocol.CapCatchUp);

    internal bool CanPreview(JsonRpcConnection rpc)
    {
        lock (linksGate) return links.FirstOrDefault(link => link.Rpc == rpc)?.Info.AgentCapabilities?.Meta?
            [UpstreamV2Connection.PreviewHistory] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;
    }

    /// <summary>The agent keeps nothing durable before a session's first prompt.</summary>
    public bool DraftsNotDurable => Flag(GorynychProtocol.CapDraftsNotDurable);

    /// <summary>Slash commands the adapter answers without creating a native turn.</summary>
    public string[] LocalCommands => Info?.AgentCapabilities?.Meta?[GorynychProtocol.CapLocalCommands] is JsonArray commands
        ? commands.Select(c => (string?)c).OfType<string>().ToArray()
        : [];

    /// <summary>The idle time the adapter asks for its sessions (at most a day), or null for the service's own.</summary>
    public TimeSpan? UnloadAfter =>
        Info?.AgentCapabilities?.Meta?[GorynychProtocol.CapUnloadAfter] is JsonValue v && v.TryGetValue<double>(out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, MaxUnloadAfter.TotalSeconds))
            : null;

    static readonly TimeSpan MaxUnloadAfter = TimeSpan.FromDays(1);

    bool Flag(string key) => Info?.AgentCapabilities?.Meta?[key] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    /// <summary>
    /// Its instances for <c>_gorynych/status</c>: generation, sessions and, as the conductor sees them,
    /// running turns; for a stale one, what keeps each of its sessions there (<paramref name="why"/>),
    /// and the sessions whose close failed in it, which open there again (<see cref="Pin"/>).
    /// </summary>
    internal JsonObject Describe(Func<string, bool>? turnRuns = null, Func<HostLink, string, string>? why = null)
    {
        turnRuns ??= _ => false;
        var hosts = new JsonArray();
        foreach (var link in Links.Where(l => l.HostId is not null))
        {
            string[] sessions;
            lock (linksGate) sessions = [.. link.Sessions];
            if (conductor.NativeRuntime) sessions = Array.FindAll(sessions, conductor.VisibleSession);
            var row = new JsonObject
            {
                ["hostId"] = link.HostId, ["slot"] = link.Slot, ["current"] = link.Current, ["forSession"] = link.ForSession,
                ["build"] = link.Generation?.Build, ["options"] = new JsonArray((link.Generation?.Options ?? []).Select(o => (JsonNode)o).ToArray()),
                ["processId"] = link.ProcessId, ["sessions"] = new JsonArray(sessions.Select(s => (JsonNode)s).ToArray()),
                ["turns"] = sessions.Count(turnRuns), ["stopping"] = link.Stopping,
                ["processStartedAt"] = link.ProcessStart,
            };
            if (!link.Current)
            {
                var held = new JsonObject();
                foreach (var s in sessions) held[s] = why?.Invoke(link, s) ?? "it moves at the next look";
                foreach (var s in PinnedTo(link))
                    if (conductor.VisibleSession(s))
                        held[s] = "its close failed there: it opens there again at its next use, and moves once a close succeeds or that host has exited";
                row["waiting"] = held;
            }
            hosts.Add((JsonNode)row);
        }
        return new JsonObject
        {
            ["name"] = Name,
            ["displayName"] = DisplayName,
            ["running"] = IsRunning,
            ["host"] = General?.HostId,
            ["generation"] = Expected?.ToString(),
            ["hosts"] = hosts,
            ["agentInfo"] = Info?.AgentInfo is { } a ? AcpJson.ToNode(a) : null,
        };
    }

    /// <summary>A process's start time, for telling a PID that was reused from the one a host reported; null when unknown.</summary>
    internal static string? ProcessStartedAt(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The conductor exits: a host that connects from now on is not taken, and those in the middle of
    /// their handshake end it first, taken or not, so that where each session is open is known before
    /// the conductor lets go of its hosts (<see cref="DisposeAsync"/>), which closes the connections of
    /// all it took. One that takes longer than <see cref="HandshakesAtExit"/> is not taken.
    /// </summary>
    internal async Task CloseAsync()
    {
        Task? handshakes;
        lock (linksGate)
        {
            closing = true;
            handshakes = attaching == 0 ? null : (handshakesEnded ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        if (handshakes is null) return;
        try { await handshakes.WaitAsync(HandshakesAtExit); }
        catch (TimeoutException) { ServiceLog.Warn($"{Name}: a host still in its handshake after {HandshakesAtExit.TotalSeconds:0} s is not taken"); }
    }

    /// <summary>How long the exit waits for the hosts in the middle of their handshake (<see cref="CloseAsync"/>).</summary>
    internal static readonly TimeSpan HandshakesAtExit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A host that connected, or ended its handshake, as the conductor exits is not taken: its
    /// connection closes, and it comes back to the next service with its turns; or, when the
    /// service shuts down, it stops, as the hosts it took do (<see cref="DisposeAsync"/>).
    /// </summary>
    async Task<bool> NotTakenAsync(JsonRpcConnection rpc, HostHello hello)
    {
        if (!conductor.StopHostsOnExit)
        {
            ServiceLog.Info($"{Name}: host {hello.HostId} is not taken, since this service exits; it goes on to the next one");
            return false;
        }
        ServiceLog.Info($"{Name}: host {hello.HostId} is not taken, since this service shuts down; stopped");
        try { await rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { }
        return false;
    }

    /// <summary>
    /// Stops this adapter for a management stop, without ending the service: its hosts are asked to
    /// stop (<c>_gorynych/host_stop</c>), and an adapter that runs in this process is disposed. Unlike
    /// <see cref="DisposeAsync"/> it leaves the adapter able to start again when a later
    /// <c>_gorynych/start</c> makes it available; the conductor has already unloaded its idle sessions.
    /// </summary>
    internal async Task StopForMaintenanceAsync()
    {
        List<HostLink> all;
        lock (linksGate)
        {
            all = [.. links];
            links.Clear();
            foreach (var (session, oldRoute) in route) conductor.InvalidateRouteEvidence(session, oldRoute.Rpc);
            route.Clear();
            pinned.Clear();
            claimed.Clear();
        }
        var running = Interlocked.Exchange(ref instance, null);
        foreach (var link in all)
        {
            if (link.HostId is not null)
            {
                HostStopWatchdog.Arm(link.ProcessId, link.ProcessStart, Name);
                try { await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException)
                {
                    ServiceLog.Warn($"{Name}: host {link.HostId} did not take its stop: {e.Message}");
                }
            }
            await link.Rpc.DisposeAsync();
        }
        if (running is not null)
            try { await running.DisposeAsync(); }
            catch (Exception e) { ServiceLog.Warn($"{Name}: its in-process adapter did not stop cleanly: {e.Message}"); }
        ServiceLog.Info($"{Name}: stopped for maintenance");
    }

    /// <summary>
    /// Stops the adapter. A host is stopped only when the service shuts down
    /// (<see cref="Conductor.StopHostsOnExit"/>); for a restart the hosts keep their agents and come
    /// back to the next conductor. No host is taken after this (<see cref="CloseAsync"/>).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<HostLink> all;
        lock (linksGate)
        {
            closing = closed = true;
            all = [.. links];
            links.Clear();
            foreach (var (session, oldRoute) in route) conductor.InvalidateRouteEvidence(session, oldRoute.Rpc);
            route.Clear();
        }
        var running = Interlocked.Exchange(ref instance, null);
        foreach (var link in all)
        {
            if (link.HostId is not null && conductor.StopHostsOnExit)
                try { await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostStop, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception e) when (e is IOException or JsonRpcException or TimeoutException) { ServiceLog.Warn($"{Name}: host {link.HostId} did not take its stop: {e.Message}"); }
            await link.Rpc.DisposeAsync();
        }
        if (running is not null) await running.DisposeAsync();
    }
}
