using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Dsh;
using Gorynych.Adapters.Omp;
using Gorynych.Adapters.Upstream;

namespace Gorynych.Service;

internal static class DoctorCommand
{
    internal sealed record Check(string Name, string Status, string? Path, string? Version, string? Hint, JsonNode? Details = null);
    static readonly string[] Names = ["claude", "codex", "node", "npm", "claude-agent-acp", "codex-acp", "kimi", "dsh", "omp"];

    internal static async Task<IReadOnlyList<Check>> CheckAsync(Func<string, string?> find,
        Func<string, string, CancellationToken, Task<string?>> probe, CancellationToken ct = default,
        AdapterBundle? bundle = null)
    {
        var result = new List<Check>();
        foreach (var name in Names)
        {
            if (bundle is not null && name == "npm") continue;
            var bundled = bundle is not null && name is "node" or "claude-agent-acp" or "codex-acp";
            var path = bundled ? name == "node" ? bundle!.Node : bundle!.Entry(name) : find(name);
            if (bundled && !File.Exists(path))
            {
                result.Add(new(name, "missing", path, null, "Incomplete adapter bundle. Reinstall Gorynych."));
                continue;
            }
            if (path is null)
            {
                result.Add(name is "kimi" or "dsh" or "omp"
                    ? new(name, "skip", null, "not installed (optional)", null)
                    : new(name, "missing", null, null, $"Install {name} and add it to PATH."));
                continue;
            }
            string? version;
            try { version = await probe(name, path, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { version = null; }
            if (version is null) { result.Add(new(name, "warn", path, null, "Could not determine version.")); continue; }
            var checkedSet = bundled ? [AdapterBundle.Version(name)] : name switch
            {
                "claude" => CheckedVersions.Claude, "codex" => CheckedVersions.Codex,
                "kimi" => CheckedVersions.Kimi, "dsh" => CheckedVersions.Dsh, "omp" => CheckedVersions.Omp,
                "claude-agent-acp" => [CheckedVersions.ClaudeAcp], "codex-acp" => [CheckedVersions.CodexAcp],
                _ => Array.Empty<string>(),
            };
            var match = Regex.Match(version, @"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?");
            var parsed = match.Success ? match.Value : null;
            if (parsed is null) { result.Add(new(name, "warn", path, version, "Version output was not recognized.")); continue; }
            if (name == "claude" && Version.TryParse(parsed, out var current) && current < Version.Parse(CheckedVersions.ClaudeMinimum))
                result.Add(new(name, "warn", path, parsed, $"claude-acp requires Claude Code {CheckedVersions.ClaudeMinimum} or newer."));
            else if (checkedSet.Length > 0 && !checkedSet.Contains(parsed, StringComparer.Ordinal))
                result.Add(new(name, "warn", path, parsed, $"Checked against {string.Join(", ", checkedSet)}."));
            else result.Add(new(name, "ok", path, parsed, null));
        }
        return result;
    }

    internal static async Task<string?> ProbeAsync(string name, string path, CancellationToken ct)
    {
        if (name == "npm") return NpmVersion(path, File.Exists, File.ReadAllText);
        if (name == "dsh" && DshAdapter.FindPackage() is { } package) return DshAdapter.VersionOf(package);
        var script = OperatingSystem.IsWindows() && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        if (name == "omp" && !script) return await OmpAdapter.ReadVersionAsync(path, Environment.CurrentDirectory, ct);
        if (name is "claude-agent-acp" or "codex-acp")
            return await UpstreamAdapter.ReadVersionAsync(path, Environment.CurrentDirectory, ct, AdapterBundle.Current?.Node);
        var info = VersionStartInfo(path, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("ComSpec"));
        using var process = Process.Start(info);
        if (process is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout; await stderr;
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { } }
    }

    internal static ProcessStartInfo VersionStartInfo(string path, bool windows, string? comSpec)
    {
        var script = windows && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var info = new ProcessStartInfo(script ? comSpec ?? "cmd.exe" : path)
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (script) info.Arguments = "/d /s /c \"\"" + path + "\" --version\"";
        else info.ArgumentList.Add("--version");
        return info;
    }

    internal static string? NpmVersion(string shim, Func<string, bool> exists, Func<string, string> read)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(shim));
            if (dir is null) return null;
            var candidates = new List<string> { Path.Combine(dir, "node_modules", "npm", "package.json"),
                Path.GetFullPath(Path.Combine(dir, "..", "lib", "node_modules", "npm", "package.json")) };
            try
            {
                if (File.Exists(shim) && File.ResolveLinkTarget(shim, true) is { } target && Path.GetDirectoryName(target.FullName) is { } bin && Path.GetDirectoryName(bin) is { } package)
                    candidates.Insert(0, Path.Combine(package, "package.json"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            foreach (var file in candidates)
            {
                if (!exists(file)) continue;
                var json = JsonNode.Parse(read(file));
                if ((string?)json?["name"] == "npm" && (string?)json?["version"] is { Length: > 0 } value) return value;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    internal static string FormatLine(Check c, bool verbose = false)
    {
        var value = c.Path is null ? c.Version ?? (c.Status == "missing" ? "not found" : "") :
            c.Path + (c.Version is null ? "" : " (" + c.Version + ")");
        if (verbose && c.Name == "logon-task" && (string?)c.Details?["arguments"] is { Length: > 0 } arguments)
            value += "; arguments: " + arguments;
        return $"{c.Status} {c.Name}: {value}" + (c.Hint is null ? "" : "; " + c.Hint);
    }

    internal static async Task<IReadOnlyList<Check>> CollectAsync()
    {
        var checks = (await CheckAsync(ExecutableLocator.Find, ProbeAsync, bundle: AdapterBundle.Current)).ToList();
        try { checks.AddRange(await DoctorEnvironment.CheckAsync()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        { checks.Add(new("gorynych", "warn", null, null, "Cannot inspect installation: " + e.Message)); }
        try { checks.AddRange(await DoctorClients.CheckAsync()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        { checks.Add(new("clients", "warn", null, null, "Cannot inspect clients: " + e.Message)); }
        return checks;
    }

    internal static async Task<int> RunAsync(bool json, bool verbose = false)
    {
        var checks = await CollectAsync();
        if (json) Console.WriteLine(ToJson(checks).ToJsonString());
        else foreach (var c in checks) Console.WriteLine(FormatLine(c, verbose));
        return 0;
    }

    internal static JsonObject ToJson(IReadOnlyList<Check> checks) => new() { ["checks"] = new JsonArray(checks.Select(c => (JsonNode)new JsonObject
        { ["name"] = c.Name, ["status"] = c.Status, ["path"] = c.Path, ["version"] = c.Version, ["hint"] = c.Hint, ["details"] = c.Details?.DeepClone() }).ToArray()) };
}
