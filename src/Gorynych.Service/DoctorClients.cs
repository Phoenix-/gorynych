using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal static class DoctorClients
{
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

    internal static IReadOnlyList<DoctorCommand.Check> Check(string local, string appData, string? path,
        Func<string, bool> exists, Func<string, string> read, Func<string, string?> version, string? stock,
        IEnumerable<string>? runningPaths = null, IEnumerable<string>? downloadParents = null)
    {
        var dirs = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('"')).ToList();
        var executableNames = OperatingSystem.IsWindows() ? new[] { "zed.exe", "zed-gorynych.exe" } : new[] { "zed", "zed-gorynych" };
        var candidates = new List<string>();
        void AddFolder(string root) { foreach (var name in executableNames) candidates.Add(Path.Combine(root, name)); }
        AddFolder(Path.Combine(local, "Programs", "zed-gorynych"));
        AddFolder(Path.Combine(local, "Programs", "Zed"));
        foreach (var dir in dirs) { AddFolder(dir); AddFolder(Path.Combine(dir, "zed-gorynych")); }
        foreach (var dir in downloadParents ?? []) AddFolder(Path.Combine(dir, "zed-gorynych"));
        foreach (var found in (runningPaths ?? []).Concat(stock is null ? [] : [stock]))
        {
            candidates.Add(found);
            if (Path.GetDirectoryName(found) is { } dir) AddFolder(Path.Combine(dir, "zed-gorynych"));
        }
        var cache = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? VersionOf(string exe) { if (!cache.TryGetValue(exe, out var value)) cache[exe] = value = version(exe); return value; }
        bool IsFork(string exe)
        {
            var folder = Path.GetDirectoryName(exe) ?? "";
            if (folder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.Equals("zed-gorynych", StringComparison.OrdinalIgnoreCase))) return true;
            if (Path.GetFileNameWithoutExtension(exe).Equals("zed-gorynych", StringComparison.OrdinalIgnoreCase)) return true;
            var v = VersionOf(exe);
            return v is not null && (v.Contains("gorynych", StringComparison.OrdinalIgnoreCase) || v.Contains("dev", StringComparison.OrdinalIgnoreCase));
        }
        var foundPaths = candidates.Where(exists).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        var fork = foundPaths.FirstOrDefault(IsFork);
        stock = foundPaths.FirstOrDefault(exe => !IsFork(exe));
        var checks = new List<DoctorCommand.Check>();
        void Client(string name, string? exe)
        {
            if (exe is null) { checks.Add(new(name, "missing", null, null, $"{name} was not found.")); return; }
            var v = VersionOf(exe); if (string.IsNullOrWhiteSpace(v)) v = null;
            checks.Add(new(name, v is null ? "warn" : "ok", exe, v, v is null ? "Version or commit is unavailable." : null));
        }
        Client("zed-gorynych", fork); Client("zed", stock);
        var settings = Path.Combine(appData, OperatingSystem.IsWindows() ? "Zed" : "zed", "settings.json");
        if (!exists(settings)) checks.Add(new("zed-settings", "missing", settings, null, "Zed settings were not found."));
        else
        {
            try
            {
                var entries = ParseEntries(read(settings));
                var unknown = entries.Any(e => e.Agent is null);
                checks.Add(new("zed-settings", unknown ? "warn" : "ok", settings,
                    entries.Count == 0 ? "No Gorynych entries" : string.Join(", ", entries.Select(e => e.Name + " -> " + (e.Agent ?? "unknown"))), unknown ? "Some Gorynych entries do not specify --agent." : null,
                    new JsonArray(entries.Select(e => (JsonNode)new JsonObject { ["name"] = e.Name, ["agent"] = e.Agent }).ToArray())));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { checks.Add(new("zed-settings", "warn", settings, null, "Cannot read Zed settings: " + e.Message)); }
        }
        return checks;
    }

    static string[] RunningZed()
    {
        var paths = new List<string>();
        foreach (var process in Process.GetProcessesByName("zed"))
            using (process)
                try { if (process.MainModule?.FileName is { } path) paths.Add(path); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        return paths.ToArray();
    }

    static string[] DownloadParents()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try { return Directory.Exists(root) ? Directory.GetDirectories(root) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<DoctorCommand.Check> Check() => Check(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetEnvironmentVariable("PATH"), File.Exists, File.ReadAllText, p =>
        {
            try { var info = FileVersionInfo.GetVersionInfo(p); return info.ProductVersion ?? info.FileVersion; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        }, ExecutableLocator.Find("zed"), RunningZed(), DownloadParents());
}
