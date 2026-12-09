using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Outside;

namespace Gorynych.Service;

internal interface ISetupActions
{
    bool Windows { get; }
    string ServiceExecutable { get; }
    string ZedDestination { get; }
    Task<string?> InstallNpmAsync(SetupPlan.NpmAction action, CancellationToken ct);
    Task<DoctorEnvironment.TaskInfo> ReadTaskAsync(CancellationToken ct);
    string[] ParseTaskArguments(string? arguments);
    (int Code, string Output) InstallTask(string executable, IReadOnlyList<string> arguments);
    Task<string?> FindZedAsync(CancellationToken ct);
    Task<string?> InstallZedAsync(CancellationToken ct);
}

internal sealed class SystemSetupActions : ISetupActions
{
    public bool Windows => OperatingSystem.IsWindows();
    public string ServiceExecutable => Environment.ProcessPath ?? throw new InvalidOperationException("Service executable path is unavailable");
    public string ZedDestination => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zed Gorynych");

    public async Task<string?> InstallNpmAsync(SetupPlan.NpmAction action, CancellationToken ct)
    {
        if (ExecutableLocator.Find("node") is null) return "Node.js is no longer on PATH.";
        var executable = ExecutableLocator.Find(Windows ? "npm.cmd" : "npm");
        if (executable is null) return $"{(Windows ? "npm.cmd" : "npm")} is no longer on PATH.";
        var info = Windows ? new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : new ProcessStartInfo(executable);
        info.UseShellExecute = false;
        if (Windows) info.Arguments = "/d /s /c \"\"" + executable + "\" install -g " + action.Package + "@" + action.Version + "\"";
        else foreach (var argument in action.Arguments) info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("npm did not start");
            try { await process.WaitForExitAsync(ct); }
            finally { if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { } }
            return process.ExitCode == 0 ? null : $"npm exited with code {process.ExitCode}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return "Cannot start npm: " + e.Message; }
    }

    public Task<DoctorEnvironment.TaskInfo> ReadTaskAsync(CancellationToken ct) => DoctorEnvironment.ReadTaskAsync(GorynychProtocol.DefaultPipeName);
    public string[] ParseTaskArguments(string? arguments) => SetupTask.ParseWindowsArguments(arguments);
    public (int Code, string Output) InstallTask(string executable, IReadOnlyList<string> arguments) => LogonTask.Install(GorynychProtocol.DefaultPipeName, executable, arguments);

    public async Task<string?> FindZedAsync(CancellationToken ct)
    {
        var checks = await DoctorClients.CheckAsync();
        var check = checks.Single(c => c.Name == "zed-gorynych");
        if (check.Status == "warn" && check.Path is null) throw new InvalidOperationException(check.Hint ?? "Zed discovery is incomplete");
        return check.Path;
    }

    public Task<string?> InstallZedAsync(CancellationToken ct) => ZedDownload.InstallAsync(ct);
}
