using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gorynych.Acp.Hosting;

namespace Gorynych.Adapters.Upstream;

/// <summary>Runs an upstream ACP agent on stdio with the person's installed native CLI.</summary>
public sealed class UpstreamAdapter(string name, string? executable, string dataDirectory, Action<string>? log = null,
    AdapterBundle? bundle = null) : IAgentAdapter, IGenerationIdentity
{
    readonly AdapterBundle? bundled = executable is null ? bundle : null;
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
    public string? Resolve() => executable is null ? bundled?.Entry(Bin) ?? ExecutableLocator.Find(Bin) : Path.GetFullPath(executable);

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
            var candidates = new List<(string Package, string Entry)>();
            var filename = Path.GetFileName(path);
            var resolved = new FileInfo(path).ResolveLinkTarget(true)?.FullName;
            if (resolved is not null)
            {
                // npm link can target a checkout outside node_modules, with any package entry path.
                var directory = new DirectoryInfo(Path.GetDirectoryName(resolved)!);
                for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
                    candidates.Add((directory.FullName, resolved));
            }
            else if (Path.GetFileName(path) == "index.js")
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
                if (dir.Name == "dist" && dir.Parent is { } package && package.Name == Bin &&
                    package.Parent?.Name == "@agentclientprotocol" && package.Parent.Parent?.Name == "node_modules")
                    candidates.Add((package.FullName, path));
            }
            if (string.Equals(filename, Bin, StringComparison.OrdinalIgnoreCase) || string.Equals(filename, Bin + ".cmd", StringComparison.OrdinalIgnoreCase))
            {
                var local = Path.GetFullPath(Path.Combine(folder, "..", "@agentclientprotocol", Bin));
                var global = Path.Combine(folder, "node_modules", "@agentclientprotocol", Bin);
                candidates.Add((local, Path.Combine(local, "dist", "index.js")));
                candidates.Add((global, Path.Combine(global, "dist", "index.js")));
            }
            var foundPackage = false;
            foreach (var (package, entry) in candidates)
            {
                var metadata = Path.Combine(package, "package.json");
                if (!File.Exists(metadata)) continue;
                using var document = JsonDocument.Parse(File.ReadAllBytes(metadata));
                if (!document.RootElement.TryGetProperty("name", out var packageName) ||
                    packageName.GetString() != "@agentclientprotocol/" + Bin) continue;
                files.Add(metadata);
                files.Add(entry);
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


    internal static ProcessStartInfo StartInfo(string path, string cwd, string? node, bool version = false)
    {
        var script = OperatingSystem.IsWindows() && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var javascript = node is not null || OperatingSystem.IsWindows() && path.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
        var program = script ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" :
            javascript ? node ?? ExecutableLocator.Find("node") ?? throw new InvalidOperationException("node was not found on PATH") :
            path;
        var psi = new ProcessStartInfo(program)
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
        if (bundled is not null && (!File.Exists(path) || !File.Exists(bundled.Node)))
            throw new InvalidOperationException("Incomplete adapter bundle. Reinstall Gorynych.");
        var version = await ReadVersionAsync(path, dataDirectory, ct, bundled?.Node);
        var expected = bundled is not null ? AdapterBundle.Version(Bin) :
            name == "claude-acp" ? CheckedVersions.ClaudeAcp : CheckedVersions.CodexAcp;
        log?.Invoke($"{name}: version {version ?? "unknown"}" + (version == expected ? "" : $"; warning: checked against {expected}"));
        var psi = StartInfo(path, dataDirectory, bundled?.Node);
        psi.Environment[name == "claude-acp" ? "CLAUDE_CODE_EXECUTABLE" : "CODEX_PATH"] = native;
        var contained = ContainedProcess.Start(psi);
        var process = contained.Process;
        _ = Task.Run(async () => { string? line; while ((line = await process.StandardError.ReadLineAsync()) is not null) log?.Invoke(name + ": " + line); });
        var exited = process.WaitForExitAsync(CancellationToken.None);
        return new AgentInstance(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, exited, async () =>
        {
            try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            contained.Dispose();
            await Task.WhenAny(exited, Task.Delay(6000));
            process.Dispose();
        }) { NativeProcessId = process.Id };
    }

    public static async Task<string?> ReadVersionAsync(string path, string cwd, CancellationToken ct, string? node = null)
    {
        try
        {
            var psi = StartInfo(path, cwd, node, version: true);
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Loading a freshly extracted module tree can take longer on the first scan.
            timeout.CancelAfter(TimeSpan.FromSeconds(node is null ? 5 : 15));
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
