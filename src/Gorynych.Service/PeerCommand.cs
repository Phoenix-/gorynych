using System.Security.Cryptography;
using System.Text;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal static class PeerCommand
{
    internal static int Manage(CommandLine line)
    {
        var directory = ManagementCommand.DataDirectory(line);
        if (DataFolder.Refusal(directory) is { } refusal) { Console.Error.WriteLine(refusal); return 2; }
        var path = PeerConfiguration.PathIn(directory);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        using var gate = new Mutex(false, "Gorynych.PeerConfiguration." + hash);
        var held = false;
        try
        {
            try { held = gate.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { held = true; }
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
        finally { if (held) gate.ReleaseMutex(); }
    }

    internal static async Task<int> BridgeAsync(CommandLine line)
    {
        var pipe = line.Value("--pipe") ?? GorynychProtocol.DefaultPipeName;
        try
        {
            await using var service = await AcpBridge.ConnectOrStartAsync(pipe, line.ServiceArguments("--pipe"));
            using var stop = new CancellationTokenSource();
            var input = Console.OpenStandardInput().CopyToAsync(service, stop.Token);
            var output = service.CopyToAsync(Console.OpenStandardOutput(), stop.Token);
            await await Task.WhenAny(input, output);
            stop.Cancel();
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or AcpBridge.NotStartedException)
        {
            Console.Error.WriteLine($"gorynych peer: cannot reach service on pipe {pipe}: {e.Message}{AcpBridge.Hint(e)}");
            return 1;
        }
    }
}
