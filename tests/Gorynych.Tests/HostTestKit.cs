using System.Collections.Concurrent;
using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

static class ReportHostProbe
{
    public static Process Start(params string[] args)
    {
        var configured = Environment.GetEnvironmentVariable("GORYNYCH_TEST_REPORT_HOST_PROBE");
        if (configured is { Length: > 0 } && File.Exists(configured))
        {
            var isolated = new ProcessStartInfo(configured) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) isolated.ArgumentList.Add(arg);
            return Process.Start(isolated) ?? throw new InvalidOperationException("Could not start the report host probe");
        }
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output.Parent!.Parent!.Parent!.Parent!.FullName;
        var exe = Path.Combine(root, "Gorynych.ReportHostProbe", "bin", output.Parent.Name, output.Name, TestDirs.Exe("Gorynych.ReportHostProbe"));
        Assert.IsTrue(File.Exists(exe), $"Build the report host probe for {output.Parent.Name}: {exe}");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the report host probe");
    }
}

/// <summary>
/// Adapter hosts in the test's process: each runs a fake adapter and dials whichever conductor
/// <see cref="Service"/> names now, as a host process dials the host pipe of the service that runs.
/// Each host has its slot, and runs the <see cref="Build"/> it was started with, as a process runs
/// the executable it was started from.
/// </summary>
sealed class InProcessHosts(Func<string, IAgentAdapter> adapters) : IHostLauncher
{
    public const string Token = "0123456789abcdef0123456789abcdef-test";

    readonly ConcurrentDictionary<string, Running> hosts = new(StringComparer.Ordinal); // adapter/slot -> the host
    readonly ConcurrentQueue<Running> started = new();
    int launches;

    /// <summary>The conductor the hosts reach now; null: none runs.</summary>
    public Conductor? Service { get; set; }

    public TimeSpan OrphanIdle { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan OrphanQuietPeriod { get; set; } = TimeSpan.Zero;
    public TimeSpan OrphanBusy { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(10);
    public long BufferBytes { get; set; } = 32 << 20;
    public bool CaptureReports { get; set; } = true;
    public bool WriteV2JournalRecords { get; set; } = SessionJournal.WriteV2RecordsByDefault;
    // Host protocol tests can drive the receipt store without the conductor scheduling delivery.
    public ReportStore? HostReportStore { get; set; }
    public Func<string, SessionRecord?>? NativeReportSession { get; set; }
    public CompletionHostLedger? HostCompletionLedger { get; set; }
    public Action<ReportCapture>? CaptureOpened { get; set; }
    public Action? BeforeProducerEvidence { get; set; }
    public Func<Task>? GuardedWriterTakenForTests { get; set; }
    public Action? OrderedWriteWaitingForTests { get; set; }
    public Func<Task>? OrphanBeforeDecisionForTests { get; set; }
    public bool PeerTerminalForTests { get; set; }
    public bool FilterCodexIdleForTests { get; set; }
    public Action? IdleFrameProcessedForTests { get; set; }
    public List<string> Said { get; } = [];
    public int Launches => Volatile.Read(ref launches);

    /// <summary>What the hosts it starts from now on run, as the executable on disk; an update changes it.</summary>
    public string Build { get; set; } = "build-1";

    /// <summary>The adapter options the hosts it starts from now on run with, and a conductor made now expects.</summary>
    public Func<string, IReadOnlyList<string>> Options { get; set; } = _ => [];

    /// <summary>A conductor made now tells hosts' generations apart (<see cref="ConductorOptions.HostGeneration"/>).</summary>
    public bool Generations { get; set; }

    /// <summary>The adapters with a host per session, for a conductor made now.</summary>
    public HashSet<string> SessionHosts { get; } = new(StringComparer.Ordinal);

    /// <summary>For a conductor made now: awaited as it is about to take a host that connected (<see cref="ConductorOptions.TakingHost"/>).</summary>
    public Func<string, Task>? TakingHost { get; set; }

    public sealed record Running(string Adapter, string Slot, string Build, AdapterHost Host, Task<int> Run, AgentInstance Agent);

    /// <summary>The adapter's host started last.</summary>
    public Running this[string adapter] => started.Last(r => r.Adapter == adapter);

    /// <summary>The adapter's hosts, in the order they were started.</summary>
    public Running[] Of(string adapter) => started.Where(r => r.Adapter == adapter).ToArray();

    /// <summary>The adapter's hosts that run now.</summary>
    public Running[] Alive(string adapter) => Of(adapter).Where(r => !r.Run.IsCompleted).ToArray();

    public bool IsAlive(string adapter, string slot) => hosts.TryGetValue(adapter + "/" + slot, out var running) && !running.Run.IsCompleted;

    /// <summary>While set, a launch of a slot it picks starts nothing, as a host that exits before it connects.</summary>
    public Func<string, bool>? FailLaunch { get; set; }

    public void Launch(string adapter, string slot)
    {
        Interlocked.Increment(ref launches);
        if (FailLaunch?.Invoke(slot) == true) return;
        var key = adapter + "/" + slot;
        var agent = adapters(adapter).StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        var host = new AdapterHost(agent, ct => ConnectAsync(key, ct), new AdapterHostOptions
        {
            Adapter = adapter, Token = Token, RetryDelays = [TimeSpan.FromMilliseconds(50)], Slot = slot,
            Generation = new HostGeneration(Build, Options(adapter)),
            OrphanIdle = OrphanIdle, OrphanQuietPeriod = OrphanQuietPeriod, OrphanBusy = OrphanBusy, CancelGrace = CancelGrace, BufferBytes = BufferBytes,
            ReportStore = CaptureReports ? HostReportStore ?? Service?.ReportStorage : null, CompletionHostLedger = HostCompletionLedger, CaptureOpened = CaptureOpened,
            NativeReportSession = id => NativeReportSession is { } lookup ? lookup(id) : Service?.Store.Get(id),
            GuardedWriterTakenForTests = GuardedWriterTakenForTests, OrderedWriteWaitingForTests = OrderedWriteWaitingForTests,
            OrphanBeforeDecisionForTests = OrphanBeforeDecisionForTests,
            BeforeProducerEvidence = BeforeProducerEvidence, PeerTerminal = PeerTerminalForTests,
            FilterCodexIdleForTests = FilterCodexIdleForTests, IdleFrameProcessedForTests = IdleFrameProcessedForTests,
            Log = m => { lock (Said) Said.Add(m); },
        });
        var running = new Running(adapter, slot, Build, host, host.RunAsync(), agent);
        hosts[adapter + "/" + slot] = running;
        started.Enqueue(running);
    }

    readonly List<Wire> wires = [];

    /// <summary>While set, a host that dials a conductor waits for it, as a host that comes back late.</summary>
    public TaskCompletionSource? ConnectGate { get; set; }

    /// <summary>
    /// While set, what a host writes to a conductor it dials from now on and this picks waits, while
    /// what it writes after goes on, until <see cref="LetGoAsync"/> (<see cref="Wire.HoldBackFromService"/>).
    /// </summary>
    public Func<string, bool>? HoldBack { get; set; }

    /// <summary>What <see cref="HoldBack"/> held reaches the conductors now, and nothing more waits.</summary>
    public async Task LetGoAsync()
    {
        HoldBack = null;
        Wire[] all;
        lock (wires) all = [.. wires];
        foreach (var wire in all) await wire.LetGoToServiceAsync();
    }

    readonly ConcurrentDictionary<string, Wire> lastWireOf = new(StringComparer.Ordinal); // adapter/slot -> its connection now

    /// <summary>The connection the host made last, to the conductor it reaches now.</summary>
    public Wire WireOf(Running host) => lastWireOf[host.Adapter + "/" + host.Slot];

    async Task<(Stream, Stream)> ConnectAsync(string key, CancellationToken ct)
    {
        if (ConnectGate is { } gate) await gate.Task.WaitAsync(ct);
        var to = Service ?? throw new IOException("no conductor on the host pipe");
        var wire = new Wire(to, "host", host: true);
        if (HoldBack is { } which) wire.HoldBackFromService(which);
        lock (wires) wires.Add(wire);
        lastWireOf[key] = wire;
        return wire.LinkEnd;
    }

    /// <summary>The newest connection a host made, for pausing one direction.</summary>
    public Wire LastWire
    {
        get { lock (wires) return wires[^1]; }
    }

    /// <summary>Every host's connection drops, as when the conductor's process is killed.</summary>
    public void BreakAll()
    {
        lock (wires)
            foreach (var w in wires) w.Break();
    }

    /// <summary>
    /// The adapter's host started last dies, as its process would: its connection drops, and its agent
    /// goes with it. Or only its connection drops (<paramref name="agentToo"/> false), and the host lives on.
    /// </summary>
    public async Task KillAsync(string adapter, bool agentToo = true)
    {
        var running = this[adapter];
        BreakAll();
        if (agentToo) await running.Agent.DisposeAsync();
    }

    public string Log()
    {
        lock (Said) return string.Join("\n", Said);
    }

    /// <summary>A conductor on <paramref name="data"/> that runs its adapters in these hosts, and expects the build they run now.</summary>
    public Conductor Conductor(string data, params IAgentAdapter[] names)
    {
        var build = Build;
        var options = Options;
        return new(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "test-service", Hosts = this, HostToken = Token, CleanupQuietPeriod = TimeSpan.Zero,
            HostGeneration = Generations ? a => new HostGeneration(build, options(a)) : null,
            SessionHosts = new HashSet<string>(SessionHosts, StringComparer.Ordinal),
            TakingHost = TakingHost,
            WriteV2JournalRecords = WriteV2JournalRecords,
        }, names);
    }
}
