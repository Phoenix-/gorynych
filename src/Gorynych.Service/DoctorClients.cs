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
        using var settings = ParseSettings(text);
        return ParseEntries(settings.RootElement);
    }

    static JsonDocument ParseSettings(string text) => JsonDocument.Parse(text.TrimStart('\uFEFF'),
        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

    static IEnumerable<JsonProperty> GorynychEntries(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a settings object");
        return root.TryGetProperty("agent_servers", out var agents) && agents.ValueKind == JsonValueKind.Object
            ? agents.EnumerateObject().Where(p => p.Name.StartsWith("Gorynych: ", StringComparison.Ordinal))
            : [];
    }

    static IReadOnlyList<(string Name, string? Agent)> ParseEntries(JsonElement root) =>
        GorynychEntries(root).Select(p =>
        {
            if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
                for (var i = 0; i + 1 < args.GetArrayLength(); i++)
                    if (args[i].ValueKind == JsonValueKind.String && args[i].ValueEquals("--agent"))
                        return (p.Name, args[i + 1].ValueKind == JsonValueKind.String ? args[i + 1].GetString() : null);
            return (p.Name, (string?)null);
        }).ToArray();

    internal static (string? Value, bool HasFeatureFlags, string? Problem) ReadAcpBeta(JsonElement root)
    {
        var sections = root.EnumerateObject().Where(p => p.NameEquals("feature_flags")).ToArray();
        if (sections.Length == 0) return default;
        if (sections.Length > 1) return (null, false, "Multiple feature_flags properties are ambiguous.");
        if (sections[0].Value.ValueKind != JsonValueKind.Object) return (null, false, "feature_flags must be an object.");
        var flags = sections[0].Value.EnumerateObject().Where(p => p.NameEquals("acp-beta")).ToArray();
        if (flags.Length == 0) return (null, true, null);
        if (flags.Length > 1) return (null, true, "Multiple acp-beta properties are ambiguous.");
        var value = flags[0].Value;
        return (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? $"set ({value.ValueKind})" : value.GetRawText(), true, null);
    }

    internal static IReadOnlyList<DoctorCommand.Check> Check(string local, string appData,
        Func<string, bool> exists, Func<string, string> read, Func<string, string?> version,
        IEnumerable<string>? runningPaths = null, bool macOS = false, string? userHome = null, string? settingsPath = null, string? installLocation = null)
    {
        var executableNames = OperatingSystem.IsWindows() ? new[] { "zed.exe", "zed-gorynych.exe" } : new[] { "zed", "zed-gorynych" };
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(installLocation)) candidates.Add(Path.Combine(installLocation, "zed.exe"));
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
        var installedExe = string.IsNullOrWhiteSpace(installLocation) ? null : Path.Combine(installLocation, "zed.exe");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var forks = foundPaths.Where(p => IsFork(p) || comparer.Equals(p, installedExe)).ToArray();
        bool IsInstalled(string p) => comparer.Equals(p, installedExe) || exists(Path.Combine(Path.GetDirectoryName(p)!, "gorynych-installed"));
        var installed = forks.FirstOrDefault(IsInstalled);
        var fork = installed ?? forks.FirstOrDefault();
        var stock = foundPaths.FirstOrDefault(exe => !forks.Contains(exe, comparer));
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
            var portable = name == "zed-gorynych" && OperatingSystem.IsWindows() && !IsInstalled(exe);
            var kind = name == "zed-gorynych" && OperatingSystem.IsWindows() ? (portable ? "portable" : "installed") : null;
            var hint = v is null ? "Version or commit is unavailable." : null;
            if (portable) hint = (hint is null ? "" : hint + " ") + "Portable fork updates manually.";
            checks.Add(new(name, v is null ? "warn" : "ok", exe, kind is null ? v : (v is null ? kind : v + " (" + kind + ")"), hint,
                kind is null ? null : new JsonObject { ["kind"] = kind }));
        }
        Client("zed-gorynych", fork);
        foreach (var other in forks.Where(p => !comparer.Equals(p, fork))) Client("zed-gorynych", other);
        Client("zed", stock);
        var settings = settingsPath ?? Path.Combine(appData, OperatingSystem.IsWindows() ? "Zed" : "zed", "settings.json");
        const string acpBetaHint = "Run setup to enable ACP v2.";
        if (!exists(settings))
            checks.Add(new("zed-settings", fork is null ? "missing" : "warn", settings, "acp-beta: absent",
                fork is null ? "Zed settings were not found." : "Zed settings were not found. " + acpBetaHint));
        else
        {
            try
            {
                using var doc = ParseSettings(read(settings));
                var root = doc.RootElement;
                var entries = ParseEntries(root);
                var unknown = entries.Any(e => e.Agent is null);
                var invalidType = GorynychEntries(root).Any(p => p.Value.ValueKind != JsonValueKind.Object ||
                    !p.Value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("custom"));
                var acpBeta = ReadAcpBeta(root);
                var flagHint = fork is null ? null : acpBeta.Problem ?? (acpBeta.Value is null ? acpBetaHint : null);
                var hint = invalidType ? "Gorynych entries require type: custom; run setup to repair them."
                    : unknown ? "Some Gorynych entries do not specify --agent." : null;
                if (flagHint is not null) hint = hint is null ? flagHint : hint + " " + flagHint;
                var summary = entries.Count == 0 ? "No Gorynych entries" : string.Join(", ", entries.Select(e => e.Name + " -> " + (e.Agent ?? "unknown")));
                var flagState = acpBeta.Value ?? (acpBeta.Problem is null ? "absent" : "unavailable");
                checks.Add(new("zed-settings", hint is null ? "ok" : "warn", settings, summary + ", acp-beta: " + flagState, hint,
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

    static string? ReadInstallLocation()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{EEA10A57-3BF1-4920-BDDD-31ACDBAB55A1}_is1");
        return key?.GetValue("InstallLocation") as string;
    }

    internal static async Task<IReadOnlyList<DoctorCommand.Check>> CheckAsync()
    {
        var scan = await RunningZedAsync(RunningZed);
        var checks = Check(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        File.Exists, File.ReadAllText, p =>
        {
            try { var info = FileVersionInfo.GetVersionInfo(p); return info.ProductVersion ?? info.FileVersion; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        }, scan.Paths, OperatingSystem.IsMacOS(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), SettingsPath(), ReadInstallLocation());
        return scan.Incomplete ? checks.Select(c => c.Name is "zed" or "zed-gorynych" && c.Status == "missing"
            ? c with { Status = "warn", Hint = "Process scan was incomplete; the client may still be running." } : c).ToArray() : checks;
    }
}
