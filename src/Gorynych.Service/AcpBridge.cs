using System.ComponentModel;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Link;
using Gorynych.Management;
using Gorynych.Outside;

namespace Gorynych.Service;

/// <summary>
/// The stdio entry point for external ACP clients (Zed and the like), which spawn an agent and
/// speak ACP over its stdin and stdout: <c>Gorynych.Service acp --agent claude|kimi|codex|dsh [--pipe P]</c>.
/// It starts the service if needed, connects to its pipe and passes messages through on the
/// resumable link (<see cref="ResumableLink"/>), so the client keeps one connection while the
/// service restarts. It adds <c>_meta["gorynych/agent"]</c> to the client's <c>initialize</c>,
/// which scopes the connection to that agent, so the client itself stays plain ACP.
/// </summary>
public static class AcpBridge
{
    /// <param name="serviceArgs">Arguments for the service if the bridge has to start it.</param>
    public static async Task<int> RunAsync(string agent, string pipe, IReadOnlyList<string> serviceArgs,
        bool nativePilot = false, bool nativeSessions = false)
    {
        NamedPipeClientStream service;
        try
        {
            service = await ConnectOrStartAsync(pipe, serviceArgs, nativePilot: nativePilot, nativeSessions: nativeSessions);
        }
        catch (Exception e) when (e is InvalidDataException or UsageException)
        {
            Console.Error.WriteLine($"gorynych acp: {e.Message}");
            return CommandLine.UsageExitCode;
        }
        catch (NotStartedException e)
        {
            Console.Error.WriteLine($"gorynych acp: {e.Message}");
            return 1;
        }
        catch (Exception e) when (e is TimeoutException or IOException or Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"gorynych acp: cannot reach the service on pipe {pipe}: {e.Message}");
            return 1;
        }
        catch (UnauthorizedAccessException e)
        {
            Console.Error.WriteLine($"gorynych acp: cannot reach the service on pipe {pipe}: {e.Message}{Hint(e)}");
            return 1;
        }
        // The client that goes cancels a reconnect: no service is started for a bridge whose client is gone.
        var link = new ResumableLink(Console.OpenStandardInput(), Console.OpenStandardOutput(), async ct =>
        {
            try
            {
                var again = await ConnectOrStartAsync(pipe, serviceArgs, ct, nativePilot, nativeSessions);
                return (again, again);
            }
            catch (Exception e) when (e is InvalidDataException or UsageException)
            {
                throw new ResumableLink.StartupException(e.Message, CommandLine.UsageExitCode);
            }
        }, LinkOptions(agent, nativePilot || nativeSessions));
        return await link.RunAsync((service, service));
    }

    /// <summary>
    /// The bridge's link: it scopes the client's <c>initialize</c> to its agent, says on stderr what
    /// happens to the connection, and gives up when no service is back within 60 seconds.
    /// </summary>
    internal static ResumableLinkOptions LinkOptions(string agent, bool nativePilot = false) => new()
    {
        CountV2ReplayProgress = nativePilot,
        RetryV2Resume = nativePilot ? static error => error.Code == JsonRpcException.InternalError &&
            (error.Message == Conductor.NativeHistoryUnavailable().Message ||
             error.Message == Hosts.NativeHostRead.Unavailable().Message) : null,
        V2ResumeLossReason = nativePilot
            ? "Updates stopped. The agent may still be working. In Zed, choose … → Reload Agent to reopen this thread."
            : null,
        Log = m => Console.Error.WriteLine($"gorynych acp: {m}"),
        InitializeMeta = new JsonObject { [GorynychProtocol.MetaAgent] = agent },
    };

    /// <summary>Connects to the service's pipe; when it is missing, starts the service and waits for it.</summary>
    internal static async Task<NamedPipeClientStream> ConnectOrStartAsync(string pipe, IReadOnlyList<string> serviceArgs,
        CancellationToken ct = default, bool nativePilot = false, bool nativeSessions = false)
    {
        if (await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(300), ct) is { } running) return running;
        ct.ThrowIfCancellationRequested();
        if (!nativePilot && !nativeSessions) return await StartAndConnectAsync(pipe, serviceArgs);

        // A service contender can wait for the instance lock and take it
        // just after an explicit shutdown. Share the launch itself across
        // native bridges. Check the pipe again inside the claim in case a
        // previous launcher has already connected and released it.
        var directory = DataDirectoryOf(serviceArgs);
        var deadline = Environment.TickCount64 + 20_000;
        do
        {
            using var launch = nativePilot ? TryClaimPilotLaunch(pipe, directory) : TryClaimNativeLaunch(pipe, directory);
            var poll = launch is null ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero;
            if (await ServicePipe.ConnectAsync(pipe, poll, ct) is { } joined) return joined;
            ct.ThrowIfCancellationRequested();
            if (launch is not null) return await StartAndConnectAsync(pipe, serviceArgs, nativePilot);
        }
        while (Environment.TickCount64 < deadline);
        throw new TimeoutException("Another native bridge did not finish starting the service.");
    }

    internal static IDisposable? TryClaimPilotLaunch(string pipe, string directory)
    {
        if (TestIsolation.IsDefaultPipe(pipe) || DataFolder.IsDefaultPath(directory))
            throw new NotStartedException("A pilot launch requires isolated --pipe and --data.");
        return TryClaimNativeLaunch(pipe, directory);
    }

    static IDisposable? TryClaimNativeLaunch(string pipe, string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // The first handle keeps the name alive across awaits. No
            // thread owns the mutex. A lost bridge releases its handle.
            var handle = new Mutex(false, "Gorynych.PilotLaunch." + pipe.ToUpperInvariant(),
                Hosts.HostNames.MutexOptions, out var first);
            if (first) return handle;
            handle.Dispose();
            return null;
        }
        // Unix Native AOT needs a real file lock shared by processes.
        if (DataFolder.Refusal(directory) is { } refusal) throw new NotStartedException(refusal);
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DataFolder.Claim(directory);
        if (DataFolder.Protect(directory) is { Failed: true } protection) throw new IOException(protection.Said);
        return UnixFileLock.Acquire(directory, "pilot-launch", TimeSpan.Zero);
    }

    /// <summary>The elevation hint for a pipe whose ACL refused this process; none for a pipe someone else owns.</summary>
    internal static string Hint(Exception e) => e is UnauthorizedAccessException and not ServicePipe.ForeignPipeException ? " " + ElevationHint : "";

    internal const string ElevationHint =
        "A service started elevated (from an administrator terminal) serves only elevated clients; a plain service " +
        "serves the user's plain and elevated clients alike.";

    /// <summary>
    /// <c>Gorynych.Service shutdown [--pipe P]</c>: asks the running service to exit, as a client's
    /// <c>_gorynych/shutdown</c> does, and waits up to <paramref name="waitSeconds"/> for its process
    /// to end. 0 when it stopped, 1 when no service runs on the pipe or it could not be asked, 2
    /// when it was asked but still runs.
    /// </summary>
    public static Task<int> ShutdownAsync(string pipe, int waitSeconds = 30) => StopAsync("shutdown", pipe, waitSeconds, async (rpc, processId) =>
    {
        await rpc.SendRequestAsync(GorynychProtocol.MethodShutdown, new JsonObject());
        Console.Error.WriteLine($"gorynych shutdown: asked the service (process {processId}) to exit; turns still running are cancelled");
        return null;
    });

    /// <summary>The exit code of <c>restart</c> when turns still ran after the wait and the restart was called off.</summary>
    public const int RestartCalledOffExitCode = 4;

    /// <summary>
    /// <c>Gorynych.Service restart [--pipe P] [--timeout M] [--no-wait] [--force]</c>: asks the running
    /// service to restart (<c>_gorynych/restart</c>): it starts no new turn and waits up to
    /// <paramref name="timeout"/> for the running ones (none with <c>--no-wait</c>). If none is left
    /// it exits, and this waits for its process to end. If some are left, the restart is called off
    /// and the service serves on: this lists them and exits with <see cref="RestartCalledOffExitCode"/>;
    /// with <paramref name="force"/> they are cancelled and the service exits all the same. The bridges
    /// connected to it start the next service, with the executable now at the path they were started
    /// from, or its logon task: so an update renames the running executable aside, copies the new one
    /// in its place, and runs this. Other exit codes as for <see cref="ShutdownAsync"/>. A service
    /// without restart (an older version) is asked to exit instead.
    /// </summary>
    public static Task<int> RestartAsync(string pipe, bool wait, TimeSpan timeout, bool force, int waitSeconds = 30) => StopAsync("restart", pipe, waitSeconds, async (rpc, processId) =>
    {
        // A service whose adapters run in hosts waits for no turn: they go on in the hosts (docs/service-protocol.md, "Adapter hosts").
        var status = await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject());
        var hosted = status?["hosts"] is JsonValue h && h.TryGetValue<bool>(out var on) && on;
        var waiting = !wait || timeout <= TimeSpan.Zero ? "does not wait for the running ones"
            : $"waits up to {(timeout < TimeSpan.FromMinutes(1) ? $"{timeout.TotalSeconds:0.#} s" : $"{timeout.TotalMinutes:0.#} min")} for the running ones";
        Console.Error.WriteLine(hosted
            ? $"gorynych restart: asked the service (process {processId}) to restart; its adapters run in hosts, which keep the running turns " +
              "for the next service, so it waits for none"
            : $"gorynych restart: asked the service (process {processId}) to restart; it starts no new turn and {waiting}, " +
              (force ? "then cancels what still runs" : "and stays if any still runs"));
        try
        {
            var reply = await rpc.SendRequestAsync(GorynychProtocol.MethodRestart,
                new JsonObject { ["wait"] = wait, ["timeoutSeconds"] = timeout.TotalSeconds, ["force"] = force });
            var seconds = (double?)reply?["waitedSeconds"] ?? 0;
            if (reply?["restarted"] is JsonValue r && r.TryGetValue<bool>(out var restarted) && !restarted)
            {
                var running = reply["running"] as JsonArray ?? [];
                Console.Error.WriteLine($"gorynych restart: {running.Count} turn{(running.Count == 1 ? "" : "s")} still ran after {seconds:0.#} s, " +
                    "so the restart was called off and the service goes on:");
                foreach (var s in running.OfType<JsonObject>())
                    Console.Error.WriteLine($"  {(string?)s["agent"] ?? "?",-7} {(string?)s["sessionId"]}  {(string?)s["title"] ?? "(untitled)"}");
                Console.Error.WriteLine("gorynych restart: run it again once they end, with a longer --timeout, or with --force, which cancels them");
                return RestartCalledOffExitCode;
            }
            var cancelled = (int?)reply?["cancelledTurns"] ?? 0;
            if (reply?["turnsInHosts"] is JsonValue t && t.TryGetValue<int>(out var inHosts))
            {
                Console.Error.WriteLine($"gorynych restart: it is exiting; {inHosts} running turn{(inHosts == 1 ? " goes" : "s go")} on in {(inHosts == 1 ? "its host" : "their hosts")}");
                // What keeps running: a host of another build than the next service's is stale there, and
                // its sessions move to a host of the new build as they go idle (docs/service-protocol.md, "Updating adapters").
                foreach (var row in HostRows(status)) Console.Error.WriteLine("  " + row);
                Console.Error.WriteLine("gorynych restart: sessions in hosts of another build than the next service's move to its hosts as they go idle, " +
                    "and those hosts exit when they have none; `Gorynych.Service status` shows what still waits");
            }
            else
                Console.Error.WriteLine($"gorynych restart: it waited {seconds:0.#} s" +
                    (cancelled > 0 ? $" and cancelled {cancelled} turn{(cancelled == 1 ? "" : "s")} that still ran" : "") + "; it is exiting");
        }
        catch (JsonRpcException e) when (e.Code == JsonRpcException.MethodNotFound)
        {
            await rpc.SendRequestAsync(GorynychProtocol.MethodShutdown, new JsonObject());
            Console.Error.WriteLine("gorynych restart: the service is an older version without restart, so it was asked to exit; its running turns are cancelled");
        }
        return null;
    }, stopped: "; the next bridge or the logon task starts the new one");

    /// <summary>
    /// <c>Gorynych.Service status [--pipe P]</c>: the running service, its build, and per adapter its
    /// hosts: of the current build or stale, their options, sessions and running turns, and what still
    /// waits to move after an update. 0, or 1 when no service runs on the pipe or it could not be asked.
    /// </summary>
    /// <summary>
    /// <c>ahp address</c>: the entry for VS Code's user setting <c>chat.remoteAgentHosts</c>, with the port the running
    /// service's AHP face listens on and its token from the data folder. Changing VS Code's settings is the user's step.
    /// </summary>
    public static async Task<int> AhpAddressAsync(string pipe)
    {
        NamedPipeClientStream? stream;
        try { stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(1)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"gorynych ahp: cannot reach the service on pipe {pipe}: {e.Message}{Hint(e)}");
            return 1;
        }
        if (stream is null)
        {
            Console.Error.WriteLine($"gorynych ahp: no service is running on pipe {pipe}");
            return 1;
        }
        await using var rpc = new JsonRpcConnection(stream, stream, "ahp address");
        rpc.Start();
        JsonNode? status;
        try
        {
            await rpc.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, new InitializeRequest
            {
                ProtocolVersion = AcpMethods.ProtocolVersion,
                ClientInfo = new Implementation { Name = "gorynych-ahp-address", Version = AgentHost.Version },
            });
            status = await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject());
        }
        catch (Exception e) when (e is IOException or JsonRpcException)
        {
            Console.Error.WriteLine($"gorynych ahp: the service on pipe {pipe} did not answer: {e.Message}");
            return 1;
        }
        if (status?["ahp"] is not JsonObject ahp)
        {
            Console.Error.WriteLine($"gorynych ahp: the service on pipe {pipe} runs without the AHP face; start it with --ahp on (or a port)");
            return 1;
        }
        if ((string?)ahp["error"] is { } off || (int?)ahp["port"] is not { } port)
        {
            Console.Error.WriteLine($"gorynych ahp: {(string?)ahp["error"] ?? "the AHP face has no port"}");
            return 1;
        }
        string token;
        try { token = File.ReadAllText(Path.Combine((string?)status["dataDirectory"] ?? "", Ahp.AhpEndpoint.TokenFile)).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"gorynych ahp: cannot read the face's token: {e.Message}");
            return 1;
        }
        var entry = new JsonObject { ["name"] = "Gorynych", ["address"] = $"127.0.0.1:{port}/ahp", ["connectionToken"] = token };
        Console.WriteLine(entry.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = AcpJson.TextOptions.TypeInfoResolver }));
        return 0;
    }

    public static async Task<int> StatusAsync(string pipe)
    {
        NamedPipeClientStream? stream;
        try
        {
            stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"gorynych status: cannot reach the service on pipe {pipe}: {e.Message}{Hint(e)}");
            return 1;
        }
        if (stream is null)
        {
            Console.Error.WriteLine($"gorynych status: no service is running on pipe {pipe}");
            return 1;
        }
        await using var rpc = new JsonRpcConnection(stream, stream, "status");
        rpc.Start();
        JsonNode? status;
        try
        {
            await rpc.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, new InitializeRequest
            {
                ProtocolVersion = AcpMethods.ProtocolVersion,
                ClientInfo = new Implementation { Name = "gorynych-status", Version = AgentHost.Version },
            });
            status = await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject());
        }
        catch (Exception e) when (e is IOException or JsonRpcException)
        {
            Console.Error.WriteLine($"gorynych status: the service on pipe {pipe} did not answer: {e.Message}");
            return 1;
        }
        var hosted = status?["hosts"] is JsonValue h && h.TryGetValue<bool>(out var on) && on;
        Console.WriteLine($"service: process {(int?)status?["processId"]}, version {(string?)status?["version"]}" +
            (hosted ? $", build {(string?)status?["build"]}, adapters in hosts" : ", adapters in its own process") +
            $", {(int?)status?["clients"] ?? 0} clients, {(int?)status?["sessions"] ?? 0} sessions");
        if ((string?)status?["dataFolderOpen"] is { } open) Console.WriteLine($"warning: {open}");
        if (status?["ahp"] is JsonObject ahp)
            Console.WriteLine((string?)ahp["error"] is { } off ? $"ahp: {off}"
                : $"ahp: the face listens on 127.0.0.1:{(int?)ahp["port"]}/ahp, {(int?)ahp["clients"] ?? 0} clients, {(int?)ahp["open"] ?? 0} sessions open for them");
        foreach (var row in HostRows(status)) Console.WriteLine("  " + row);
        if (hosted)
        {
            var stale = (status?["agents"] as JsonArray ?? []).OfType<JsonObject>()
                .SelectMany(a => (a["hosts"] as JsonArray ?? []).OfType<JsonObject>().Where(x => x["current"] is JsonValue c && c.TryGetValue<bool>(out var current) && !current))
                .ToList();
            var waiting = stale.Sum(x => (x["waiting"] as JsonObject)?.Count ?? (x["sessions"] as JsonArray)?.Count ?? 0);
            // The executable renamed aside by an update (Gorynych.Service.*.old.exe) is free once no host of an earlier build runs.
            Console.WriteLine(stale.Count == 0 ? "nothing waits to move: every host runs the current build, and no process runs an earlier executable"
                : waiting == 0 ? $"{stale.Count} host{(stale.Count == 1 ? "" : "s")} of an earlier build {(stale.Count == 1 ? "is" : "are")} on {(stale.Count == 1 ? "its" : "their")} way out"
                : $"{waiting} session{(waiting == 1 ? "" : "s")} wait{(waiting == 1 ? "s" : "")} in hosts of an earlier build, each for what is said above");
        }
        return 0;
    }

    /// <summary>
    /// A line per adapter host of a <c>_gorynych/status</c>: its adapter, build, whether stale, options,
    /// sessions and running turns; under a stale one, a line per session for what keeps it there.
    /// </summary>
    static IEnumerable<string> HostRows(JsonNode? status)
    {
        foreach (var agent in (status?["agents"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var x in (agent["hosts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var current = x["current"] is JsonValue c && c.TryGetValue<bool>(out var now) && now;
                var sessions = (x["sessions"] as JsonArray ?? []).Select(s => (string?)s).OfType<string>().ToList();
                var options = string.Join(' ', (x["options"] as JsonArray ?? []).Select(o => (string?)o));
                var turns = (int?)x["turns"] ?? 0;
                var stopping = x["stopping"] is JsonValue s && s.TryGetValue<bool>(out var going) && going;
                yield return $"{(string?)agent["name"],-7} host {(string?)x["hostId"]} (process {(int?)x["processId"]}): " +
                    $"{(current ? "current" : "stale")}{(stopping ? ", stopping" : "")}, build {(string?)x["build"] ?? "(an earlier version)"}{(options.Length > 0 ? $" {options}" : "")}, " +
                    $"{sessions.Count} session{(sessions.Count == 1 ? "" : "s")}{(sessions.Count > 0 ? $" ({string.Join(", ", sessions)})" : "")}, " +
                    $"{turns} turn{(turns == 1 ? "" : "s")} running";
                foreach (var (session, why) in x["waiting"] as JsonObject ?? [])
                    yield return $"          {session}: {(string?)why}";
            }
    }

    /// <summary>
    /// Connects to the running service, asks it with <paramref name="ask"/>, and waits up to
    /// <paramref name="waitSeconds"/> for its process to end: 0 when it stopped, 1 when no service runs
    /// on the pipe or it could not be asked, 2 when it was asked but still runs. An exit code from
    /// <paramref name="ask"/> ends it at once: the service was not asked to stop after all.
    /// </summary>
    static async Task<int> StopAsync(string command, string pipe, int waitSeconds, Func<JsonRpcConnection, int, Task<int?>> ask, string stopped = "")
    {
        NamedPipeClientStream? stream;
        try
        {
            stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"gorynych {command}: cannot reach the service on pipe {pipe}: {e.Message}{Hint(e)}");
            return 1;
        }
        if (stream is null)
        {
            Console.Error.WriteLine($"gorynych {command}: no service is running on pipe {pipe}");
            return 1;
        }
        int processId;
        await using (var rpc = new JsonRpcConnection(stream, stream, command))
        {
            rpc.Start();
            try
            {
                await rpc.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, new InitializeRequest
                {
                    ProtocolVersion = AcpMethods.ProtocolVersion,
                    ClientInfo = new Implementation { Name = "gorynych-" + command, Version = AgentHost.Version },
                });
                processId = (int?)(await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject()))?["processId"] ?? 0;
                if (await ask(rpc, processId) is { } code) return code;
            }
            catch (Exception e) when (e is IOException or JsonRpcException)
            {
                Console.Error.WriteLine($"gorynych {command}: the service on pipe {pipe} did not take the request: {e.Message}");
                return 1;
            }
        }
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(waitSeconds));
        }
        catch (ArgumentException) { } // already gone
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"gorynych {command}: the service (process {processId}) still runs after {waitSeconds} s");
            return 2;
        }
        Console.Error.WriteLine($"gorynych {command}: the service has stopped{stopped}");
        return 0;
    }

    /// <summary>
    /// Starts the service, as <see cref="ServiceLaunch.Decide"/> says, and waits for its pipe: with
    /// the logon task when there is one, else as a detached process, but never from an ssh login.
    /// </summary>
    static async Task<NamedPipeClientStream> StartAndConnectAsync(string pipe, IReadOnlyList<string> serviceArgs,
        bool nativePilot = false)
    {
        const int wait = 20;
        // A management stop-all is explicit: a bridge or a client must not undo it by starting a service.
        var dataDirectory = DataDirectoryOf(serviceArgs);
        if (ManagementState.Read(dataDirectory).StoppedAll)
        {
            // A pilot never saves its launch arguments. Starting a service
            // from remembered options would lose the selected profile.
            var hint = nativePilot
                ? "Run `Gorynych.Service start --agent <name> --pipe <pilot-pipe> --data <pilot-directory>` and relaunch the pilot."
                : "Run `Gorynych.Service start --all` (or `start --agent <name>`) to enable it again.";
            throw new NotStartedException("Gorynych was stopped by `Gorynych.Service stop --all`. " + hint);
        }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        List<string> args = ["--pipe", pipe, .. serviceArgs];
        ServiceLaunch.Way way;
        try
        {
            way = ServiceLaunch.Start(pipe, exe, args, serviceArgs.Count > 0,
                message => Console.Error.WriteLine($"gorynych acp: {message}"),
                message => Console.Error.WriteLine($"gorynych acp: {message}"), () => {
                if (serviceArgs.ToList().IndexOf("--data") is var data and >= 0 && data + 1 < serviceArgs.Count
                    && DataFolder.Refusal(serviceArgs[data + 1]) is { } refused)
                    throw new NotStartedException(refused);
                });
        }
        catch (ServiceLaunch.RefusedException e) { throw new NotStartedException(e.Message); }
        return await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(wait)) ?? throw new TimeoutException(
            way == ServiceLaunch.Way.RunTask ? ServiceLaunch.TaskTimeout(pipe, wait) : "the service did not open its pipe");
    }

    /// <summary>The data folder in a service argument list, as the service itself would read it.</summary>
    internal static string DataDirectoryOf(IReadOnlyList<string> serviceArgs)
    {
        for (var i = 0; i < serviceArgs.Count - 1; i++)
            if (serviceArgs[i] == "--data") return Path.GetFullPath(serviceArgs[i + 1]);
        return ManagementState.DefaultDirectory();
    }

    /// <summary>The bridge started no service, on purpose; the message says why.</summary>
    internal sealed class NotStartedException(string message) : Exception(message);
}
