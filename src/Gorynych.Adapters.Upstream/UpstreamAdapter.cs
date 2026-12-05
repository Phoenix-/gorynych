using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gorynych.Acp.Hosting;

namespace Gorynych.Adapters.Upstream;

/// <summary>Runs an upstream ACP agent on stdio with the person's installed native CLI.</summary>
public sealed class UpstreamAdapter(string name, string? executable, string dataDirectory, Action<string>? log = null) : IAgentAdapter, IGenerationIdentity
{
    public string Name => name;
    public string DisplayName => name == "claude-acp" ? "Claude ACP (preview)" : "Codex ACP (preview)";
    public Gorynych.Acp.PromptCapabilities PromptCapabilities => new() { Image = true, Audio = false, EmbeddedContext = true };
    string Bin => name == "claude-acp" ? "claude-agent-acp" : "codex-acp";
    readonly object identityGate = new();
    string? lastIdentity;
    string? candidateIdentity;
    string? lastStamp;
    string? lastHash;
    string? knownPackage;
    public string? GenerationIdentity { get { lock (identityGate) return lastIdentity; } }
    public void RefreshGenerationIdentity()
    {
        var sample = ReadIdentity();
        if (sample is null) { lock (identityGate) candidateIdentity = null; return; }
        lock (identityGate)
        {
            if (sample == candidateIdentity) lastIdentity = sample;
            candidateIdentity = sample;
        }
    }
    public string? Resolve() => executable is null ? ExecutableLocator.Find(Bin) : Path.GetFullPath(executable);

    // npm bin shims are stable across updates; include the actual package entry and metadata.
    internal string? ReadIdentity()
    {
        var path = Resolve();
        if (path is null) return null;
        try
        {
            path = Path.GetFullPath(path);
            var files = new List<string> { path };
            var folder = Path.GetDirectoryName(path)!;
            var candidates = new List<string>();
            var filename = Path.GetFileName(path);
            if (string.Equals(filename, Bin, StringComparison.OrdinalIgnoreCase) || string.Equals(filename, Bin + ".cmd", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.GetFullPath(Path.Combine(folder, "..", "@agentclientprotocol", Bin)));
                candidates.Add(Path.Combine(folder, "node_modules", "@agentclientprotocol", Bin));
            }
            var target = new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path;
            if (Path.GetFileName(target) == "index.js")
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(target)!);
                if (dir.Name == "dist" && dir.Parent is { } package && package.Name == Bin &&
                    package.Parent?.Name == "@agentclientprotocol" && package.Parent.Parent?.Name == "node_modules")
                    candidates.Add(package.FullName);
            }
            var foundPackage = false;
            foreach (var package in candidates)
            {
                var metadata = Path.Combine(package, "package.json");
                if (!File.Exists(metadata)) continue;
                using var document = JsonDocument.Parse(File.ReadAllBytes(metadata));
                if (!document.RootElement.TryGetProperty("name", out var packageName) ||
                    packageName.GetString() != "@agentclientprotocol/" + Bin) continue;
                files.Add(metadata);
                files.Add(Path.Combine(package, "dist", "index.js"));
                lock (identityGate) knownPackage = package;
                foundPackage = true;
                break;
            }
            lock (identityGate) if (!foundPackage && knownPackage is not null) return null;
            string Stamp() => string.Join("\n", files.Select(file =>
            {
                var info = new FileInfo(file);
                if (!info.Exists) throw new IOException("Identity file missing: " + file);
                return file + "\0" + info.Length + "\0" + info.LastWriteTimeUtc.Ticks;
            }));
            var stamp = Stamp();
            lock (identityGate) if (stamp == lastStamp) return lastHash;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files) { using var stream = File.OpenRead(file); hash.AppendData(SHA256.HashData(stream)); }
            if (stamp != Stamp()) return null;
            var result = path + ":" + Convert.ToHexString(hash.GetHashAndReset());
            lock (identityGate) { lastStamp = stamp; lastHash = result; }
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }


    static ProcessStartInfo StartInfo(string path, string cwd, bool version = false)
    {
        var script = OperatingSystem.IsWindows() && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var javascript = OperatingSystem.IsWindows() && path.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo(script ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : javascript ? ExecutableLocator.Find("node") ?? throw new InvalidOperationException("node was not found on PATH") : path)
        {
            WorkingDirectory = cwd, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        if (script) psi.Arguments = "/d /s /c \"\"" + path + "\"" + (version ? " --version" : "") + "\"";
        else
        {
            if (javascript) psi.ArgumentList.Add(path);
            if (version) psi.ArgumentList.Add("--version");
        }
        return psi;
    }

    public async Task<AgentInstance> StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Resolve() ?? throw new InvalidOperationException(Bin + " was not found on PATH");
        var native = ExecutableLocator.Find(name == "claude-acp" ? "claude" : "codex")
            ?? throw new InvalidOperationException((name == "claude-acp" ? "claude" : "codex") + " was not found on PATH");
        var version = await Version(path, ct);
        var expected = name == "claude-acp" ? "0.115.0" : "2.13.0";
        log?.Invoke($"{name}: version {version ?? "unknown"}" + (version == expected ? "" : $"; warning: checked against {expected}"));
        var psi = StartInfo(path, dataDirectory);
        psi.Environment[name == "claude-acp" ? "CLAUDE_CODE_EXECUTABLE" : "CODEX_PATH"] = native;
        var process = Process.Start(psi) ?? throw new InvalidOperationException(Bin + " did not start");
        _ = Task.Run(async () => { string? line; while ((line = await process.StandardError.ReadLineAsync()) is not null) log?.Invoke(name + ": " + line); });
        var exited = process.WaitForExitAsync(CancellationToken.None);
        return new AgentInstance(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, exited, async () =>
        {
            try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            if (await Task.WhenAny(exited, Task.Delay(6000)) != exited)
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.Dispose();
        });
    }

    async Task<string?> Version(string path, CancellationToken ct)
    {
        try
        {
            var psi = StartInfo(path, dataDirectory, version: true);
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token); await error;
                if (process.ExitCode != 0) return null;
                var result = (await output).Trim();
                const string codexPrefix = "@agentclientprotocol/codex-acp ";
                return result.StartsWith(codexPrefix, StringComparison.Ordinal) ? result[codexPrefix.Length..] : result;
            }
            finally { if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { } }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }
}
