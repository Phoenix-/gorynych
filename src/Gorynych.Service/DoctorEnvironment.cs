using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Outside;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

internal static class DoctorEnvironment
{
    internal const int OldCopiesWarningThreshold = 20;
    internal sealed record TaskInfo(bool Found, string? Executable, string? Arguments, string? LastRun, int? LastResult, bool? ExecutableExists = null, bool RegistrationTrigger = false);
    internal sealed record Snapshot(string Install, string Data, string Pipe, string? RunningBuild, string? DiskBuild,
        bool PipeReachable, string? AclError, int? OldCount, bool Windows, TaskInfo? Task,
        int CurrentSession, IReadOnlyList<DoctorWindowsSessions.Session> Sessions, string? TaskError, string? SessionError, bool StatusTimedOut = false, bool StatusUnsupported = false);

    internal static IReadOnlyList<DoctorCommand.Check> Describe(Snapshot s)
    {
        var result = new List<DoctorCommand.Check>
        {
            new("install", "ok", s.Install, null, null),
            new("pipe", s.StatusTimedOut ? "fail" : s.StatusUnsupported ? "warn" : s.PipeReachable ? "ok" : "warn", s.Pipe, null, s.StatusTimedOut ? "The service accepted the connection but did not answer before the deadline." : s.StatusUnsupported ? "The running service does not support read-only doctor status; update it." : s.PipeReachable ? null : "Service is not reachable on this pipe.", new JsonObject { ["reachable"] = s.PipeReachable }),
            new("build", s.RunningBuild is not null && s.DiskBuild is not null && s.RunningBuild == s.DiskBuild ? "ok" : "warn", s.Install,
                $"running {s.RunningBuild ?? "unknown"}; on disk {s.DiskBuild ?? "unknown"}",
                s.RunningBuild is not null && s.DiskBuild is not null && s.RunningBuild == s.DiskBuild ? null : "The running and installed builds could not be confirmed equal.",
                new JsonObject { ["runningBuild"] = s.RunningBuild, ["diskBuild"] = s.DiskBuild }),
            new("data-acl", s.AclError is null ? "ok" : "warn", s.Data, null, s.AclError),
            new("old-copies", s.OldCount is null || s.OldCount > OldCopiesWarningThreshold ? "warn" : "ok", s.Install, s.OldCount?.ToString(), s.OldCount is null ? "Could not count old copies." : s.OldCount > OldCopiesWarningThreshold ? "These rollback copies are safe to delete once the current build works; setup will offer to clean them." : null,
                new JsonObject { ["count"] = s.OldCount }),
        };
        if (!s.Windows)
        {
            result.Add(new("logon-task", "skip", null, null, "Windows only."));
            result.Add(new("windows-sessions", "skip", null, null, "Windows only."));
        }
        else
        {
            var task = s.Task;
            if (s.TaskError is { } taskError) result.Add(new("logon-task", "warn", null, null, taskError));
            else if (task is null) result.Add(new("logon-task", "warn", null, null, "Task information is unavailable."));
            else if (!task.Found) result.Add(new("logon-task", "missing", null, null, "The logon task is not registered."));
            else
            {
                var code = task.LastResult is { } last ? $"0x{unchecked((uint)last):X8}" : "unknown";
                var alreadyRunning = task.LastResult is { } resultCode && unchecked((uint)resultCode) == 0x800710E0 && s.PipeReachable;
                var taskOk = task.LastResult is 0 or 267011 || alreadyRunning;
                result.Add(new("logon-task", task.ExecutableExists == false ? "fail" : task.ExecutableExists is null ? "warn" : taskOk ? "ok" : "warn", task.Executable,
                    $"last run: {task.LastRun ?? "unknown"}; last result: {code}" + (alreadyRunning ? " (an instance was already running)" : ""),
                    task.ExecutableExists == false ? "The task executable does not exist; repair the logon task." : task.ExecutableExists is null ? "Could not verify the task executable." : taskOk ? null : task.LastResult is { } lastCode && unchecked((uint)lastCode) == 0xC0000142
                        ? "The task may start in a dead session. End the disconnected session or reboot." : "Inspect the task's last result.",
                    new JsonObject { ["registered"] = true, ["executable"] = task.Executable, ["executableExists"] = task.ExecutableExists, ["arguments"] = task.Arguments,
                        ["lastRun"] = task.LastRun, ["lastResult"] = code }));
            }
            if (s.SessionError is { } sessionError) result.Add(new("windows-sessions", "warn", null, $"current {s.CurrentSession}", sessionError));
            else result.Add(DoctorWindowsSessions.Describe(s.CurrentSession, s.Sessions, task?.LastResult));
        }
        return result;
    }

    internal static async Task<IReadOnlyList<DoctorCommand.Check>> CheckAsync()
    {
        var pipe = Gorynych.Acp.Hosting.GorynychProtocol.DefaultPipeName;
        var probe = await StatusCommand.ProbeAsync(pipe, readOnly: true);
        var status = probe.Status;
        var data = (string?)status?["dataDirectory"] ?? DataFolder.DefaultPath();
        var exe = (string?)status?["processPath"] ?? Environment.ProcessPath;
        var install = exe is null ? AppContext.BaseDirectory : Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
        var disk = HostGeneration.OnDisk(exe);
        string? acl = null;
        try
        {
            if (!Directory.Exists(data)) acl = "The data folder does not exist.";
            else if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var wanted = DataFolder.Wanted(identity.User ?? throw new InvalidOperationException("No user SID"));
                var actual = new DirectoryInfo(data).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                var marker = Path.Combine(data, DataFolder.ClosedFile);
                if (!string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase) || !File.Exists(marker) || File.ReadAllText(marker) != wanted)
                    acl = "The folder ACL or its .closed verification marker differs from the expected state.";
            }
            else if (File.GetUnixFileMode(data) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) acl = "The data folder is not mode 700.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { acl = "Cannot inspect data-folder ACL: " + e.Message; }
        int? old = null; try { old = Directory.EnumerateFiles(install, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }).Count(IsOldCopy); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        TaskInfo? task = null; IReadOnlyList<DoctorWindowsSessions.Session> sessions = []; string? taskError = null; string? sessionError = null; var current = 0;
        if (OperatingSystem.IsWindows())
        {
            try { using var self = Process.GetCurrentProcess(); current = self.SessionId; sessions = DoctorWindowsSessions.EnumerateCurrentUser(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
            { sessionError = "Cannot inspect Windows sessions: " + e.Message; }
            try { task = await ReadTaskAsync(pipe); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
            { taskError = "Cannot inspect the logon task: " + e.Message; }
        }
        return Describe(new(install, data, pipe, (string?)status?["build"], disk.Build, status is not null || probe.Unsupported, acl, old, OperatingSystem.IsWindows(), task, current, sessions, taskError, sessionError, probe.TimedOut, probe.Unsupported));
    }

    internal static bool IsOldCopy(string path) => path.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).StartsWith("Gorynych.Service.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".old.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool? TaskExecutableExists(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        try { return (File.GetAttributes(Environment.ExpandEnvironmentVariables(executable).Trim('"')) & FileAttributes.Directory) == 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { return null; }
    }

    internal static async Task<TaskInfo> ReadTaskAsync(string pipe)
    {
        const string script = "$ErrorActionPreference='Stop'; try { $t=Get-ScheduledTask -TaskName $env:GORYNYCH_DOCTOR_TASK -ErrorAction Stop } catch { if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { '{\"found\":false}'; exit }; throw }; $i=$t | Get-ScheduledTaskInfo; $matches=@($t.Actions | Where-Object { $_.Execute -and [System.IO.Path]::GetFileName([Environment]::ExpandEnvironmentVariables($_.Execute).Trim('\"')) -ieq 'Gorynych.Service.exe' }); if ($matches.Count -ne 1) { throw 'Expected exactly one Gorynych.Service.exe action' }; $a=$matches[0]; [xml]$xml=Export-ScheduledTask -TaskName $env:GORYNYCH_DOCTOR_TASK; $registrationTrigger=$null -ne $xml.SelectSingleNode(\"//*[local-name()='RegistrationTrigger']\"); @{found=$true; executable=$a.Execute; arguments=$a.Arguments; lastRun=$i.LastRunTime.ToString('o'); lastResult=[long]$i.LastTaskResult; registrationTrigger=$registrationTrigger} | ConvertTo-Json -Compress";
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) info.ArgumentList.Add(arg);
        info.Environment["GORYNYCH_DOCTOR_TASK"] = LogonTask.Name(pipe);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start task query");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token); var text = await output; var errors = await error;
            if (process.ExitCode != 0) throw new InvalidOperationException("Task query failed: " + errors.Trim());
            var value = JsonNode.Parse(text) ?? throw new InvalidOperationException("Task query returned no result");
            var found = (bool?)value["found"] == true;
            var taskExecutable = (string?)value["executable"];
            return new(found, taskExecutable, (string?)value["arguments"], (string?)value["lastRun"], unchecked((int?)(long?)value["lastResult"]), found ? TaskExecutableExists(taskExecutable) : null, (bool?)value["registrationTrigger"] == true);
        }
        catch (OperationCanceledException) { throw new InvalidOperationException("Task query timed out"); }
        finally { if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { } }
    }
}
