using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Read-only view of the live registry used by Claude Agent ACP's writer guard.</summary>
internal sealed class ClaudeSessionWriters(string directory, int? ownAdapter)
{
    static readonly Lazy<string?> PidDomain = new(LocalPidDomain);

    internal static string DefaultDirectory() => Path.Combine(
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "sessions");

    internal bool? IsHeld(string session, DateTimeOffset now)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return null;
        var unknown = false;
        Dictionary<int, int>? parents = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                    pid <= 0 || Path.GetFileName(path) != pid.ToString(CultureInfo.InvariantCulture) + ".json") continue;
                JsonObject? record;
                try { record = ReadRecord(path); }
                catch (FileNotFoundException) { continue; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    unknown = true;
                    continue;
                }
                if (record is null)
                {
                    unknown = true;
                    continue;
                }
                if (record["pid"] is not JsonValue id || !id.TryGetValue<int>(out var recordedPid) || recordedPid != pid ||
                    UpdateMetadata.Text(record["sessionId"]) != session) continue;
                if (UpdateMetadata.Text(record["pidDomain"]) is { } domain && domain != PidDomain.Value)
                {
                    unknown |= PidDomain.Value is null;
                    continue;
                }
                var alive = IsAlive(pid);
                if (alive != true)
                {
                    unknown |= alive is null;
                    continue;
                }
                var start = UpdateMetadata.Text(record["procStart"]);
                var actual = start is null ? null : ProcessStart(pid);
                if (start is not null && actual is not null && Normalize(start) != actual) continue;
                var lastSeen = Math.Max(Stamp(record["startedAt"]), Math.Max(Stamp(record["updatedAt"]), Stamp(record["statusUpdatedAt"])));
                if (now.ToUnixTimeMilliseconds() - lastSeen > TimeSpan.FromHours(24).TotalMilliseconds && actual is null) continue;
                if (ownAdapter is { } root && IsOwn(pid, root, parents ??= ProcessInspector.Parents())) continue;
                return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        return unknown ? null : false;
    }

    static JsonObject? ReadRecord(string path)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var text = File.ReadAllText(path);
            try { return JsonNode.Parse(text) as JsonObject; }
            catch (JsonException) { } // A writer may have been replacing the record.
        }
        return null;
    }

    static double Stamp(JsonNode? value) => value is JsonValue json && json.TryGetValue<double>(out var stamp) &&
        double.IsFinite(stamp) ? stamp : 0;

    static bool IsOwn(int pid, int root, Dictionary<int, int> parents)
    {
        for (var depth = 0; pid > 0 && depth < 32; depth++)
        {
            if (pid == root) return true;
            pid = parents.GetValueOrDefault(pid);
        }
        return false;
    }

    static bool? IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (Win32Exception e) when (e.NativeErrorCode == (OperatingSystem.IsWindows() ? 5 : 1)) { return true; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { return null; }
    }

    static string? LocalPidDomain()
    {
        if (OperatingSystem.IsWindows()) return "win32:" + Environment.MachineName.ToLowerInvariant();
        if (OperatingSystem.IsMacOS()) return "darwin";
        try
        {
            var machine = File.ReadAllText("/etc/machine-id").Trim();
            var pidNamespace = new FileInfo("/proc/self/ns/pid").LinkTarget;
            return pidNamespace is null ? null : $"linux:{machine}:{pidNamespace}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    static string Normalize(string start) => string.Join(' ', start.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static string? ProcessStart(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var end = stat.LastIndexOf(')');
                if (end < 0) return null;
                var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length > 19 ? fields[19] : null;
            }
            if (!OperatingSystem.IsMacOS()) return null; // ACP's registry reader has no procStart source on Windows.
            var ps = new ProcessStartInfo("/bin/ps") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            ps.ArgumentList.Add("-o");
            ps.ArgumentList.Add("lstart=");
            ps.ArgumentList.Add("-p");
            ps.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
            ps.Environment["LC_ALL"] = "C";
            ps.Environment["TZ"] = "UTC";
            using var process = Process.Start(ps);
            if (process is null) return null;
            if (!process.WaitForExit(1000)) { process.Kill(); return null; }
            return process.ExitCode == 0 ? Normalize(process.StandardOutput.ReadToEnd()) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException)
        { return null; }
    }
}
