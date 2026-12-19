using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Outside;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal interface ISetupActions
{
    bool Windows { get; }
    string ServiceExecutable { get; }
    string ZedDestination { get; }
    Task<string?> InstallNpmAsync(SetupPlan.NpmAction action, CancellationToken ct);
    bool HasNpmNode();
    Task<DoctorEnvironment.TaskInfo> ReadTaskAsync(CancellationToken ct);
    string[] ParseTaskArguments(string? arguments);
    (int Code, string Output) InstallTask(string executable, IReadOnlyList<string> arguments, DoctorEnvironment.TaskInfo current);
    Task<string?> FindZedAsync(CancellationToken ct);
    bool ZedInstalled(string path);
    Task<ZedDownload.Result> InstallZedAsync(bool migrate, TextWriter output, CancellationToken ct);
    string SettingsPath { get; }
    string? ReadSettings();
    string? WriteSettings(string? original, string updated);
    string ServiceSettingsPath { get; }
    string ServiceSettingsPathFor(string? data);
    string? ReadServiceSettings(string path);
    void WriteServiceSettings(string path, string? original, string updated);
    string? StartTask();
    Task<bool> WaitForServiceAsync(CancellationToken ct);
    Task<SetupCleanup.Target?> CheckCleanupTargetAsync(CancellationToken ct);
    SetupCleanup.Plan PrepareCleanup(string install);
    SetupCleanup.Result ApplyCleanup(SetupCleanup.Plan plan);
}

internal sealed class SystemSetupActions : ISetupActions
{
    public bool Windows => OperatingSystem.IsWindows();
    public string ServiceExecutable => Environment.ProcessPath ?? throw new InvalidOperationException("Service executable path is unavailable");
    public string ZedDestination => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zed Gorynych");
    public string SettingsPath => DoctorClients.SettingsPath();
    public string ServiceSettingsPath => Path.Combine(DataFolder.Resolve(null), "settings.json");
    public string ServiceSettingsPathFor(string? data) => Path.Combine(DataFolder.Resolve(data), "settings.json");
    public string? ReadServiceSettings(string path) => ReadServiceSettingsFile(path);
    internal static string? ReadServiceSettingsFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    public void WriteServiceSettings(string path, string? original, string updated) => WriteServiceSettingsFile(path, original, updated);
    internal static void WriteServiceSettingsFile(string path, string? original, string updated)
    {
        if (ReadServiceSettingsFile(path) != original) throw new IOException("Service settings changed during confirmation; run setup again.");
        var directory = Path.GetDirectoryName(path) ?? throw new IOException("Settings directory is unavailable.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".gorynych-service-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            if (original is not null)
            {
                var backup = path + ".gorynych-" + Guid.NewGuid().ToString("N") + ".bak";
                if (OperatingSystem.IsWindows()) File.Copy(path, backup, overwrite: false);
                else
                {
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var saved = new FileStream(backup, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    });
                    source.CopyTo(saved); saved.Flush(flushToDisk: true);
                }
                File.Copy(path, temp, overwrite: false);
                created = true;
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            }
            var fileOptions = new FileStreamOptions
            {
                Mode = original is null ? FileMode.CreateNew : FileMode.Truncate,
                Access = FileAccess.Write, Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows() && original is null)
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, fileOptions))
            {
                created = true;
                using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true);
                writer.Write(updated); writer.Flush(); stream.Flush(flushToDisk: true);
            }
            if (ReadServiceSettingsFile(path) != original) throw new IOException("Service settings changed while preparing the edit; run setup again.");
            if (OperatingSystem.IsWindows() && original is not null) File.Replace(temp, path, null);
            else File.Move(temp, path, overwrite: original is not null);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
    public string? ReadSettings() => ReadSettings(SettingsPath);
    internal static string? ReadSettings(string path) => File.Exists(path) ? new System.Text.UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)) : null;

    public string? WriteSettings(string? original, string updated) => WriteSettings(SettingsPath, original, updated);
    internal static string? WriteSettings(string path, string? original, string updated)
    {
        if (ReadSettings(path) != original) throw new IOException("Zed settings changed during confirmation; run setup again.");
        var directory = Path.GetDirectoryName(path) ?? throw new IOException("Settings directory is unavailable.");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) return WriteUnixSettings(path, original, updated);
        string? backup = null;
        if (original is not null)
        {
            backup = path + ".gorynych-" + Guid.NewGuid().ToString("N") + ".bak";
            File.Copy(path, backup, overwrite: false);
        }
        var temp = Path.Combine(directory, ".gorynych-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            if (original is not null)
            {
                File.Copy(path, temp, overwrite: false);
                created = true;
            }
            using (var stream = new FileStream(temp, original is null ? FileMode.CreateNew : FileMode.Truncate, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
                writer.Write(updated);
            }
            if (ReadSettings(path) != original) throw new IOException("Zed settings changed while preparing the edit; run setup again.");
            if (original is not null) File.Replace(temp, path, null);
            else File.Move(temp, path, overwrite: original is not null);
            return backup;
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    static string? WriteUnixSettings(string path, string? original, string updated)
    {
        var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        string? backup = null;
        if (original is not null)
        {
            backup = path + ".gorynych-" + Guid.NewGuid().ToString("N") + ".bak";
            using var backupStream = new FileStream(backup, new FileStreamOptions
            { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = privateMode });
            File.SetUnixFileMode(backup, privateMode);
            var oldBytes = System.Text.Encoding.UTF8.GetBytes(original);
            backupStream.Write(oldBytes); backupStream.Flush(flushToDisk: true);
        }
        if (ReadSettings(path) != original) throw new IOException("Zed settings changed while preparing the edit; run setup again.");
        using var stream = new FileStream(path, new FileStreamOptions
        { Mode = original is null ? FileMode.CreateNew : FileMode.Open, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = original is null ? privateMode : null });
        stream.SetLength(0);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(updated));
        stream.Flush(flushToDisk: true);
        return backup;
    }
    public string? StartTask() => LogonTask.Run(GorynychProtocol.DefaultPipeName);

    public async Task<SetupCleanup.Target?> CheckCleanupTargetAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var probe = await StatusCommand.ProbeAsync(GorynychProtocol.DefaultPipeName, readOnly: true);
        ct.ThrowIfCancellationRequested();
        return SetupCleanup.VerifyTarget(ServiceExecutable, (string?)probe.Status?["processPath"],
            (string?)probe.Status?["build"], path => HostGeneration.OnDisk(path).Build);
    }

    public SetupCleanup.Plan PrepareCleanup(string install) => SetupCleanup.Prepare(install);
    public SetupCleanup.Result ApplyCleanup(SetupCleanup.Plan plan) => SetupCleanup.Apply(plan);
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
        var executable = ExecutableLocator.Find(Windows ? "npm.cmd" : "npm");
        if (executable is null) return $"{(Windows ? "npm.cmd" : "npm")} is no longer on PATH.";
        var node = FindNpmNode(Windows, executable, () => ExecutableLocator.Find("node"), File.Exists);
        if (node is null) return "Node.js was not found beside npm.cmd or on PATH.";
        var info = NpmStartInfo(Windows, node, executable, action.Arguments, File.Exists);
        if (info is null) return $"npm-cli.js was not found beside npm.cmd. Run manually: npm.cmd {string.Join(' ', action.Arguments)}";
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

    public bool HasNpmNode()
    {
        var npm = ExecutableLocator.Find(Windows ? "npm.cmd" : "npm");
        return npm is not null && FindNpmNode(Windows, npm, () => ExecutableLocator.Find("node"), File.Exists) is not null;
    }

    internal static string? FindNpmNode(bool windows, string npm, Func<string?> findOnPath, Func<string, bool> exists)
    {
        if (windows)
        {
            var adjacent = Path.Combine(Path.GetDirectoryName(npm)!, "node.exe");
            if (exists(adjacent)) return adjacent;
        }
        return findOnPath();
    }

    internal static ProcessStartInfo? NpmStartInfo(bool windows, string node, string npm, IReadOnlyList<string> arguments, Func<string, bool> exists)
    {
        var cli = windows ? Path.Combine(Path.GetDirectoryName(npm)!, "node_modules", "npm", "bin", "npm-cli.js") : null;
        if (cli is not null && !exists(cli)) return null;
        var info = new ProcessStartInfo(windows ? node : npm) { UseShellExecute = false };
        if (cli is not null) info.ArgumentList.Add(cli);
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    public Task<DoctorEnvironment.TaskInfo> ReadTaskAsync(CancellationToken ct) => DoctorEnvironment.ReadTaskAsync(GorynychProtocol.DefaultPipeName);
    public string[] ParseTaskArguments(string? arguments) => SetupTask.ParseWindowsArguments(arguments);
    public (int Code, string Output) InstallTask(string executable, IReadOnlyList<string> arguments, DoctorEnvironment.TaskInfo current) => current.Found
        ? LogonTask.Update(GorynychProtocol.DefaultPipeName, current.Executable!, current.Arguments, arguments, executable, current.RegistrationTrigger)
        : LogonTask.Install(GorynychProtocol.DefaultPipeName, executable, arguments);

    public async Task<string?> FindZedAsync(CancellationToken ct)
    {
        var checks = await DoctorClients.CheckAsync();
        var check = checks.Single(c => c.Name == "zed-gorynych");
        if (check.Status == "warn" && check.Path is null) throw new InvalidOperationException(check.Hint ?? "Zed discovery is incomplete");
        return check.Path;
    }

    public bool ZedInstalled(string path) => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "gorynych-installed"));
    public Task<ZedDownload.Result> InstallZedAsync(bool migrate, TextWriter output, CancellationToken ct) => ZedDownload.InstallAsync(migrate, output, ct);
}
