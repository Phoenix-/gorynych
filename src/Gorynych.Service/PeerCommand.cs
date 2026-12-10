using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal static class PeerCommand
{
    internal static int Manage(CommandLine line)
    {
        var directory = ManagementCommand.DataDirectory(ServiceSettings.FromCommandLine(line));
        if (DataFolder.Refusal(directory) is { } refusal) { Console.Error.WriteLine(refusal); return 2; }
        var path = PeerConfiguration.PathIn(directory);
        if (!OperatingSystem.IsWindows() && line.Action == "list" && !File.Exists(path)) return 0;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        using var gate = OperatingSystem.IsWindows() ? new Mutex(false, "Gorynych.PeerConfiguration." + hash) : null;
        FileStream? fileGate = null;
        var held = false;
        try
        {
            if (gate is not null)
            {
                try { held = gate.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { held = true; }
            }
            else
            {
                if (line.Action != "list")
                {
                    Directory.CreateDirectory(directory);
                    DataFolder.Claim(directory);
                    if (DataFolder.Protect(directory) is { Failed: true } initialProtection) throw new IOException(initialProtection.Said);
                }
                fileGate = UnixFileLock.Acquire(directory, UnixFileLock.PeerKey, TimeSpan.FromSeconds(10));
                held = fileGate is not null;
            }
            if (!held) throw new IOException("Timed out waiting for another peer configuration command");
            var entries = PeerConfiguration.Read(path);
            if (line.Action == "list")
            {
                foreach (var entry in entries) Console.WriteLine($"{entry.Name}: " + string.Join(' ', new[] { entry.Command }.Concat(entry.Args).Select(Gorynych.Outside.DetachedProcess.Quote)));
                return 0;
            }
            var name = line.Arguments[0];
            if (!PeerConfiguration.ValidName(name)) throw new FormatException($"Invalid machine name '{name}'");
            var existing = entries.FindIndex(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            if (line.Action == "remove")
            {
                if (existing < 0) throw new FormatException($"No peer named '{name}'");
                entries.RemoveAt(existing);
            }
            else
            {
                if (existing >= 0) throw new FormatException($"Peer '{name}' already exists");
                if (string.IsNullOrWhiteSpace(line.Arguments[1])) throw new FormatException("Command cannot be empty");
                var env = new List<KeyValuePair<string, string>>();
                foreach (var item in line.Values("--env"))
                {
                    var at = item.IndexOf('=');
                    if (at <= 0) throw new FormatException("--env needs name=value");
                    var key = item[..at];
                    if (env.Any(e => string.Equals(e.Key, key, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                        throw new FormatException($"Duplicate environment variable '{key}'");
                    env.Add(new(key, item[(at + 1)..]));
                }
                entries.Add(new PeerEntry(name, line.Arguments[1], line.Arguments.Skip(2).ToArray(), env));
            }
            Directory.CreateDirectory(directory);
            DataFolder.Claim(directory);
            if (DataFolder.Protect(directory) is { Failed: true } protection)
                throw new IOException(protection.Said);
            PeerConfiguration.Write(path, entries);
            Console.WriteLine("Peer configuration changed. Restart Gorynych.Service to apply it.");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            Console.Error.WriteLine($"gorynych peer: {e.Message}");
            return 1;
        }
        finally { fileGate?.Dispose(); if (held && gate is not null) gate.ReleaseMutex(); }
    }

    internal static async Task<int> BridgeAsync(CommandLine line)
    {
        var options = ServiceSettings.FromCommandLine(line);
        var pipe = options.Pipe ?? GorynychProtocol.DefaultPipeName;
        try
        {
            await using var service = await AcpBridge.ConnectOrStartAsync(pipe, options.Arguments("--pipe"));
            using var stop = new CancellationTokenSource();
            var input = RelayPeerInputAsync(Console.OpenStandardInput(), service, stop.Token);
            var output = service.CopyToAsync(Console.OpenStandardOutput(), stop.Token);
            await await Task.WhenAny(input, output);
            stop.Cancel();
            return 0;
        }
        catch (Exception e) when (e is InvalidDataException or UsageException)
        {
            Console.Error.WriteLine($"gorynych peer: {e.Message}");
            return CommandLine.UsageExitCode;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or AcpBridge.NotStartedException)
        {
            Console.Error.WriteLine($"gorynych peer: cannot reach service on pipe {pipe}: {e.Message}{AcpBridge.Hint(e)}");
            return 1;
        }
    }

    // The bridge shares the ordinary service pipe, so constrain its input independently of
    // the service's dispatch. In particular, pipelined requests cannot race initialize and
    // reach an ordinary ACP method before the peer identity has been installed.
    internal static async Task RelayPeerInputAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var first = true;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            JsonObject message;
            try { message = JsonNode.Parse(line) as JsonObject ?? throw new InvalidDataException("peer expects a JSON-RPC object"); }
            catch (JsonException e) { throw new InvalidDataException("peer expects valid JSON-RPC", e); }
            if (first)
            {
                if ((string?)message["method"] != "initialize" || message["id"] is null ||
                    (bool?)message["params"]?["_meta"]?["gorynych/peer"] != true ||
                    (string?)message["params"]?["_meta"]?["gorynych/machine"] is not { Length: > 0 })
                    throw new InvalidDataException("peer requires initialize with a machine peer identity");
                first = false;
            }
            else if (message["method"] is { } method)
            {
                if (method is not JsonValue value || !value.TryGetValue<string>(out var name) || name is null ||
                    !(name.StartsWith("_gorynych/peer/", StringComparison.Ordinal) || name == "$/cancel_request" || name == GorynychProtocol.MethodStopSession))
                    throw new InvalidDataException("peer connection accepts only peer methods");
            }
            else if (message["id"] is null || (!message.ContainsKey("result") && !message.ContainsKey("error")))
                throw new InvalidDataException("peer expects a JSON-RPC response");
            await writer.WriteLineAsync(line.AsMemory(), ct);
        }
    }
}
