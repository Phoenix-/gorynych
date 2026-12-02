using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Adapters.Omp;

public sealed class OmpAdapterOptions
{
    public required string DataDirectory { get; init; }
    public string? Executable { get; init; }
    public string? Instructions { get; init; }
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public Action<string>? Log { get; init; }
    public Func<bool, string, CancellationToken, Task<AgentInstance>>? Launch { get; init; }
}

public sealed class OmpAdapter(OmpAdapterOptions options) : IAgentAdapter
{
    public static readonly string[] CheckedVersions = ["19.3.0"];
    internal static string? VersionWarning(string? version) =>
        version is not null && CheckedVersions.Contains(version, StringComparer.Ordinal) ? null :
        $"omp: warning: version {version ?? "unknown"} is not one Gorynych was checked against ({string.Join(", ", CheckedVersions)})";
    public string Name => "omp";
    public string DisplayName => "Oh My Pi";

    public async Task<AgentInstance> StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(options.DataDirectory);
        var main = await StartLaneAsync(OmpModes.ReadOnly, ct);
        var link = new DuplexLink();
        var modes = new OmpModeStore(Path.Combine(options.DataDirectory, "modes.json"), options.Log);
        var router = new OmpRouter(options, link.AgentEnd, main,
            mode => StartLaneAsync(mode, CancellationToken.None), modes);
        router.Start();
        var (input, output) = link.ClientEnd;
        return new AgentInstance(input, output, router.Completion, async () =>
        {
            await router.StopAsync();
            try { await output.DisposeAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
    }

    async Task<OmpLane> StartLaneAsync(OmpMode mode, CancellationToken ct)
    {
        var overlay = Path.Combine(options.DataDirectory, "gorynych.yml");
        AtomicFile.WriteAllText(overlay, OmpLaunch.Overlay);
        var agent = options.Launch is { } launch
            ? await launch(mode == OmpModes.FullAccess, overlay, ct)
            : StartProcess(overlay, mode);
        return new OmpLane(mode, agent.Input, agent.Output, agent.Exited, () => agent.DisposeAsync());
    }

    AgentInstance StartProcess(string overlay, OmpMode mode)
    {
        var executable = options.Executable ?? ExecutableLocator.Find("omp")
            ?? throw new InvalidOperationException("omp was not found on PATH");
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = options.DataDirectory,
        };
        foreach (var arg in OmpLaunch.Arguments(overlay, mode == OmpModes.FullAccess, options.Instructions)) psi.ArgumentList.Add(arg);
        if (VersionWarning(null) is { } warning) options.Log?.Invoke(warning);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("omp --mode acp did not start");
        options.Log?.Invoke($"omp: started {executable} ({mode.Id}), pid {process.Id}");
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
