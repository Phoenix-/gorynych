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
    string SettingsPath { get; }
    string? ReadSettings();
    string? WriteSettings(string? original, string updated);
    string? StartTask();
    Task<bool> WaitForServiceAsync(CancellationToken ct);
}

internal sealed class SystemSetupActions : ISetupActions
{
    public bool Windows => OperatingSystem.IsWindows();
    public string ServiceExecutable => Environment.ProcessPath ?? throw new InvalidOperationException("Service executable path is unavailable");
    public string ZedDestination => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zed Gorynych");
    public string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Windows ? "Zed" : "zed", "settings.json");
    public string? ReadSettings() => ReadSettings(SettingsPath);
    internal static string? ReadSettings(string path) => File.Exists(path) ? new System.Text.UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)) : null;

    public string? WriteSettings(string? original, string updated) => WriteSettings(SettingsPath, original, updated);
    internal static string? WriteSettings(string path, string? original, string updated)
    {
        if (ReadSettings(path) != original) throw new IOException("Zed settings changed during confirmation; run setup again.");
        var directory = Path.GetDirectoryName(path) ?? throw new IOException("Settings directory is unavailable.");
        Directory.CreateDirectory(directory);
        string? backup = null;
        if (original is not null)
        {
            backup = path + ".gorynych-" + Guid.NewGuid().ToString("N") + ".bak";
            using var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
            writer.Write(original);
        }
        var temp = Path.Combine(directory, ".gorynych-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
                writer.Write(updated);
            }
            if (ReadSettings(path) != original) throw new IOException("Zed settings changed while preparing the edit; run setup again.");
            File.Move(temp, path, overwrite: original is not null);
            return backup;
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
    public string? StartTask() => LogonTask.Run(GorynychProtocol.DefaultPipeName);
    public async Task<bool> WaitForServiceAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var status = await StatusCommand.ProbeAsync(GorynychProtocol.DefaultPipeName, readOnly: true, deadline: TimeSpan.FromSeconds(2));
            if (status.Status is not null || status.Unsupported) return true;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        return false;
    }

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
