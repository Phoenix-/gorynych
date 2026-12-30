using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.PilotPair;

// A private, foreground companion of an operator-owned pilot. Its only
// control input is the launcher's stdin. It never starts the service.
internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var options = PairOptions.Parse(args);
            await using var coordinator = new Pair(options, options.CreateMailbox());
            Console.WriteLine(coordinator.Status(prepared: true).ToJsonString());
            Task<string?>? next = null;
            while (true)
            {
                var line = next is null ? Console.ReadLine() : await next;
                if (line is null) return 0;
                next = null;
                string? error = null;
                if (line == "stop") await coordinator.CloseAsync();
                else if (line == "enable") error = coordinator.Enable();
                else if (line.StartsWith("attach ", StringComparison.Ordinal) &&
                    int.TryParse(line.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                {
                    // A long replay can outlive its controller. Keep exactly
                    // one command of lookahead, and answer in input order.
                    var opening = coordinator.AttachAsync(pid);
                    if (!opening.IsCompleted)
                    {
                        next = Task.Run(Console.ReadLine);
                        if (await Task.WhenAny(opening, next) == next && await next is null or "stop")
                            coordinator.InterruptOpening();
                    }
                    error = await opening;
                }
                else if (line != "status") error = "invalid_command";
                Console.WriteLine(coordinator.Status(error).ToJsonString());
                if (line == "stop") return 0;
            }
        }
        catch (Exception ex)
        {
            // Never send the launcher an exception, remote payload, token or letter.
            Console.WriteLine(new JsonObject
            {
                ["ok"] = false, ["state"] = "faulted",
                ["error"] = ex is PairError e ? e.Code : "coordinator_failed",
            }.ToJsonString());
            return 1;
        }
    }
}

internal sealed class PairError(string code) : Exception(code)
{
    internal string Code => Message;
}

internal sealed record Target(string Root, string Cwd)
{
    internal const string Agent = "codex-acp";
    internal string Address => new JsonArray(Environment.MachineName, Agent, Root).ToJsonString();
}

internal sealed record PairOptions(string Service, string Pipe, string Data, Target First, Target Second)
{
    internal static PairOptions Parse(string[] args)
    {
        if (args is not ["--service", var service, "--pipe", var pipe, "--data", var data,
            "--root", var a, "--cwd", var cwdA, "--root", var b, "--cwd", var cwdB])
            throw new PairError("invalid_arguments");

        static bool Canonical(string text, string format) =>
            Guid.TryParseExact(text, format, out var id) && id != Guid.Empty && id.ToString(format) == text;

        if (!pipe.StartsWith("gyn207-", StringComparison.Ordinal) || !Canonical(pipe[7..], "N"))
            throw new PairError("invalid_pipe");
        if (!Canonical(a, "D") || !Canonical(b, "D") || a == b) throw new PairError("invalid_pair");
        if (!Path.IsPathFullyQualified(service) || !File.Exists(service) ||
            Path.GetFileName(service) != (OperatingSystem.IsWindows() ? "Gorynych.Service.exe" : "Gorynych.Service"))
            throw new PairError("invalid_service");
        if (!Path.IsPathFullyQualified(cwdA) || !Path.IsPathFullyQualified(cwdB) ||
            !Directory.Exists(cwdA) || !Directory.Exists(cwdB)) throw new PairError("invalid_workspace");
        if (!Path.IsPathFullyQualified(data) || Path.Exists(data) || DataFolder.IsDefaultPath(data) ||
            !Directory.Exists(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(data))))
            throw new PairError("fresh_data_required");
        return new(Path.GetFullPath(service), pipe, Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)),
            new(a, Path.GetFullPath(cwdA)), new(b, Path.GetFullPath(cwdB)));
    }

    internal MailboxStore CreateMailbox()
    {
        // Publish a private empty directory by a non-replacing rename. Two
        // launches racing on the same path cannot attach to the same queue.
        var staging = Path.Combine(Path.GetDirectoryName(Data)!, ".pair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        if (DataFolder.Protect(staging) is { Failed: true }) throw new PairError("cannot_protect_data");
        Directory.Move(staging, Data);
        return new MailboxStore(Path.Combine(Data, "gorynych.db"));
    }
}
