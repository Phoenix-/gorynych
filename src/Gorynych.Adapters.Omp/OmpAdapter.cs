using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Adapters.Omp;

public sealed class OmpAdapterOptions
{
    public required string DataDirectory { get; init; }
    public string? Executable { get; init; }
    public string? Instructions { get; init; }
    public Action<string>? Log { get; init; }
    internal string? PeerTerminalVersionForTests { get; init; }
    internal Func<Task>? BeforeNativeConfigPublish { get; init; }
    internal Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>>? Lease { get; init; }
    internal Func<string?, System.Text.Json.Nodes.JsonObject, string?>? PermissionPolicy { get; init; }
    public Func<string, CancellationToken, Task<AgentInstance>>? Launch { get; init; }
}

public sealed class OmpAdapter(OmpAdapterOptions options) : IAgentAdapter
{
    public static System.Text.Json.Nodes.JsonObject ChildPermissions()
    {
        var state = new System.Text.Json.Nodes.JsonObject();
        OmpModes.AddTo(state, OmpModes.ReadOnly);
        return state;
    }

    public static readonly string[] CheckedVersions = Gorynych.Acp.Hosting.CheckedVersions.Omp;
    internal static string? VersionWarning(string? version) =>
        version is not null && CheckedVersions.Contains(version, StringComparer.Ordinal) ? null :
        $"omp: warning: version {version ?? "unknown"} is not one Gorynych was checked against ({string.Join(", ", CheckedVersions)})";
    // Prereleases and unparseable versions are not known to contain the terminal barrier.
    internal static bool SupportsPeerTerminal(string? version) =>
        version is not null && Version.TryParse(version, out var parsed) && parsed >= new Version(19, 7, 0);
    public string Name => "omp";
    public string DisplayName => "Oh My Pi";
    public Gorynych.Acp.PromptCapabilities PromptCapabilities => new() { Image = true, Audio = false, EmbeddedContext = true };

    public async Task<AgentInstance> StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(options.DataDirectory);
        var executable = options.Launch is null ? options.Executable ?? ExecutableLocator.Find("omp")
            ?? throw new InvalidOperationException("omp was not found on PATH") : null;
        var version = options.PeerTerminalVersionForTests;
        if (executable is not null)
        {
            version = await ReadVersionAsync(executable, options.DataDirectory, ct);
            options.Log?.Invoke($"omp: version {version ?? "unknown"}");
            if (VersionWarning(version) is { } warning) options.Log?.Invoke(warning);
        }
        var main = await StartLaneAsync(executable, ct);
        var link = new DuplexLink();
        var modes = new OmpModeStore(Path.Combine(options.DataDirectory, "modes.json"), options.Log);
        var router = new OmpRouter(options, link.AgentEnd, main, modes,
            options.Lease ?? (executable is null ? ((_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>())) :
                (ids, token) => OmpLease.FindAsync(executable, options.DataDirectory, ids, token)), options.PermissionPolicy, SupportsPeerTerminal(version));
        router.Start();
        var (input, output) = link.ClientEnd;
        return new AgentInstance(input, output, router.Completion, async () =>
        {
            await router.StopAsync();
            try { await output.DisposeAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
    }

    async Task<OmpLane> StartLaneAsync(string? executable, CancellationToken ct)
    {
        var overlay = Path.Combine(options.DataDirectory, "gorynych.yml");
        AtomicFile.WriteAllText(overlay, OmpLaunch.Overlay);
        var agent = options.Launch is { } launch
            ? await launch(overlay, ct)
            : StartProcess(executable!, overlay);
        return new OmpLane(agent.Input, agent.Output, () => agent.DisposeAsync());
    }

    internal static string? ParseVersion(string line)
    {
        var value = line.Trim();
        if (!value.StartsWith("omp/", StringComparison.Ordinal)) return null;
        value = value[4..];
        return value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ? value : null;
    }

    public static async Task<string?> ReadVersionAsync(string executable, string cwd, CancellationToken ct)
    {
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            } };
            process.StartInfo.ArgumentList.Add("--version");
            if (!process.Start()) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var output = process.StandardOutput.ReadLineAsync(timeout.Token).AsTask();
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                await stderr;
                return process.ExitCode == 0 && await output is { } line ? ParseVersion(line) : null;
            }
            finally
            {
                if (!process.HasExited) try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    AgentInstance StartProcess(string executable, string overlay)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = options.DataDirectory,
        };
        foreach (var arg in OmpLaunch.Arguments(overlay, options.Instructions)) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("omp --mode acp did not start");
        options.Log?.Invoke($"omp: started {executable}, pid {process.Id}");
        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) is not null) options.Log?.Invoke("omp: " + line);
        });
        var exited = process.WaitForExitAsync(CancellationToken.None);
        return new AgentInstance(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, exited, async () =>
        {
            try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            if (await Task.WhenAny(exited, Task.Delay(6000)) != exited)
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.Dispose();
        });
    }
}
