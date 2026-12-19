using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal static class DoctorClients
{
    internal static string SettingsPath(bool windows, bool macOS, string appData, string home, string? xdg)
    {
        var root = windows ? Path.Combine(appData, "Zed") :
            Path.Combine(!macOS && !string.IsNullOrEmpty(xdg) && Path.IsPathFullyQualified(xdg) ? xdg : Path.Combine(home, ".config"), "zed");
        return Path.Combine(root, "settings.json");
    }
    internal static string SettingsPath() => SettingsPath(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
    internal static IReadOnlyList<(string Name, string? Agent)> ParseEntries(string text)
    {
        var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (root is not JsonObject) throw new JsonException("Expected a settings object");
        if (root["agent_servers"] is not JsonObject agents) return [];
        return agents.Where(p => p.Key.StartsWith("Gorynych: ", StringComparison.Ordinal)).Select(p =>
        {
            var args = p.Value?["args"] as JsonArray;
            string? agent = null;
            if (args is not null)
                for (var i = 0; i + 1 < args.Count; i++)
                    if ((string?)args[i] == "--agent") { agent = (string?)args[i + 1]; break; }
            return (p.Key, agent);
        }).ToArray();
    }

    internal static IReadOnlyList<DoctorCommand.Check> Check(string local, string appData,
        Func<string, bool> exists, Func<string, string> read, Func<string, string?> version,
        IEnumerable<string>? runningPaths = null, bool macOS = false, string? userHome = null, string? settingsPath = null)
    {
        var executableNames = OperatingSystem.IsWindows() ? new[] { "zed.exe", "zed-gorynych.exe" } : new[] { "zed", "zed-gorynych" };
        var candidates = new List<string>();
        void AddFolder(string root) { foreach (var name in executableNames) candidates.Add(Path.Combine(root, name)); }
        AddFolder(Path.Combine(local, "Programs", "Zed Gorynych"));
        AddFolder(Path.Combine(local, "Programs", "zed-gorynych"));
        AddFolder(Path.Combine(local, "Programs", "Zed"));
        if (macOS)
        {
            candidates.Add(Path.Combine("/Applications", "Zed.app", "Contents", "MacOS", "zed"));
            if (!string.IsNullOrEmpty(userHome)) candidates.Add(Path.Combine(userHome, "Applications", "Zed.app", "Contents", "MacOS", "zed"));
        }
        foreach (var found in runningPaths ?? [])
        {
            candidates.Add(found);
            if (Path.GetDirectoryName(found) is { } dir) { AddFolder(Path.Combine(dir, "Zed Gorynych")); AddFolder(Path.Combine(dir, "zed-gorynych")); }
        }
        var cache = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? VersionOf(string exe) { if (!cache.TryGetValue(exe, out var value)) cache[exe] = value = version(exe); return value; }
        bool IsFork(string exe)
        {
            var folder = Path.GetDirectoryName(exe) ?? "";
            if (folder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.Equals("Zed Gorynych", StringComparison.OrdinalIgnoreCase) || part.Equals("zed-gorynych", StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }
        var foundPaths = candidates.Where(exists).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        var fork = foundPaths.FirstOrDefault(IsFork);
        var stock = foundPaths.FirstOrDefault(exe => !IsFork(exe));
        var checks = new List<DoctorCommand.Check>();
        void Client(string name, string? exe)
        {
            if (exe is null)
            {
                checks.Add(name == "zed" && fork is not null
                    ? new(name, "skip", null, "not installed (optional)", null)
                    : new(name, "missing", null, null, null));
                return;
            }
            var v = VersionOf(exe); if (string.IsNullOrWhiteSpace(v)) v = null;
            var portable = name == "zed-gorynych" && OperatingSystem.IsWindows() && !exists(Path.Combine(Path.GetDirectoryName(exe)!, "gorynych-installed"));
            var kind = name == "zed-gorynych" && OperatingSystem.IsWindows() ? (portable ? "portable" : "installed") : null;
            var hint = v is null ? "Version or commit is unavailable." : null;
            if (portable) hint = (hint is null ? "" : hint + " ") + "Portable fork updates manually.";
            checks.Add(new(name, v is null ? "warn" : "ok", exe, kind is null ? v : (v is null ? kind : v + " (" + kind + ")"), hint));
        }
        Client("zed-gorynych", fork); Client("zed", stock);
        var settings = settingsPath ?? Path.Combine(appData, OperatingSystem.IsWindows() ? "Zed" : "zed", "settings.json");
        if (!exists(settings)) checks.Add(new("zed-settings", "missing", settings, null, "Zed settings were not found."));
        else
        {
            try
            {
                var content = read(settings);
                var entries = ParseEntries(content);
                var unknown = entries.Any(e => e.Agent is null);
                var root = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var invalidType = root?["agent_servers"] is JsonObject servers && servers.Any(p => p.Key.StartsWith("Gorynych: ", StringComparison.Ordinal) &&
                    (p.Value is not JsonObject obj || obj["type"] is not JsonValue v || !v.TryGetValue<string>(out var type) || type != "custom"));
                checks.Add(new("zed-settings", unknown || invalidType ? "warn" : "ok", settings,
                    entries.Count == 0 ? "No Gorynych entries" : string.Join(", ", entries.Select(e => e.Name + " -> " + (e.Agent ?? "unknown"))),
                    invalidType ? "Gorynych entries require type: custom; run setup to repair them." : unknown ? "Some Gorynych entries do not specify --agent." : null,
                    new JsonArray(entries.Select(e => (JsonNode)new JsonObject { ["name"] = e.Name, ["agent"] = e.Agent }).ToArray())));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { checks.Add(new("zed-settings", "warn", settings, null, "Cannot read Zed settings: " + e.Message)); }
        }
        return checks;
    }

    internal const int ProcessScanLimit = 32;
    internal static readonly TimeSpan ProcessScanDeadline = TimeSpan.FromMilliseconds(500);

    static ProcessScan RunningZed()
    {
        var processes = Process.GetProcessesByName("zed");
        try
        {
            return ScanProcesses(processes, process =>
            {
                try { return process.MainModule?.FileName; }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
            });
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal sealed record ProcessScan(string[] Paths, bool Incomplete);
    internal static ProcessScan ScanProcesses<T>(IReadOnlyList<T> processes, Func<T, string?> path)
    {
        var paths = new List<string>(); var started = Stopwatch.StartNew(); var incomplete = processes.Count > ProcessScanLimit;
        foreach (var process in processes.Take(ProcessScanLimit))
        {
            if (started.Elapsed >= ProcessScanDeadline) { incomplete = true; break; }
            if (path(process) is { } found) paths.Add(found);
        }
        return new(paths.ToArray(), incomplete);
    }
    internal static async Task<ProcessScan> RunningZedAsync(Func<ProcessScan> scan, TimeSpan? deadline = null)
    {
        try { return await Task.Run(scan).WaitAsync(deadline ?? ProcessScanDeadline); }
        catch (TimeoutException) { return new([], true); }
    }

    internal static async Task<IReadOnlyList<DoctorCommand.Check>> CheckAsync()
    {
        var scan = await RunningZedAsync(RunningZed);
        var checks = Check(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        File.Exists, File.ReadAllText, p =>
        {
            try { var info = FileVersionInfo.GetVersionInfo(p); return info.ProductVersion ?? info.FileVersion; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        }, scan.Paths, OperatingSystem.IsMacOS(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), SettingsPath());
        return scan.Incomplete ? checks.Select(c => c.Name is "zed" or "zed-gorynych" && c.Status == "missing"
            ? c with { Status = "warn", Hint = "Process scan was incomplete; the client may still be running." } : c).ToArray() : checks;
    }
}
