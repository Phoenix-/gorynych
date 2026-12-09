using System.Globalization;

namespace Gorynych.Service;

/// <summary>A wrong command line, or a request for help: the usage is printed and the exit code is 2.</summary>
internal sealed class UsageException(string? problem) : Exception(problem ?? "usage")
{
    /// <summary>What is wrong; null when help was asked for.</summary>
    public string? Problem { get; } = problem;
}

/// <summary>
/// The service executable's command line, shared with the processes that start it.
/// Every option must be one the command knows, and an option that takes a value must have one,
/// so a typo or <c>--help</c> never starts the service in the foreground.
/// </summary>
internal sealed class CommandLine
{
    public const int UsageExitCode = 2;
    internal const int DefaultAhpPort = 8766;

    public const string Usage = """
        Usage:
          Gorynych.Service [serve] [service options]
              runs the service in the foreground (docs/service-protocol.md)
          Gorynych.Service acp --agent claude|kimi|codex|dsh|omp|claude-acp|codex-acp [--pipe <name>] [service options]
              the stdio bridge for ACP clients such as Zed; starts the service when its pipe is missing
          Gorynych.Service shutdown [--pipe <name>]
              asks the running service to exit and waits for it
          Gorynych.Service status [--pipe <name>] [--data <dir>] [--tree] [--json]
              shows the running service and its adapter hosts: their build, sessions and running turns,
              and which sessions still wait to move to a host of the current build after an update.
              --tree shows service -> adapter host -> harness -> descendants; --json prints the same as
              one JSON object. A service that is not running is reported too, with what was stopped
          Gorynych.Service doctor [--json] [--verbose]
              checks harness executables and versions without checking authentication
          Gorynych.Service setup [--yes] [--agents <list>] [--no-npm] [--no-task] [--no-zed] [--no-zed-entries] [--no-cleanup]
              interactively diagnoses, configures agents, the logon task and Zed; --yes accepts defaults
          Gorynych.Service stop --agent <name> [--agent <name>...] | --all [--wait] [--timeout <duration>]
              safely stops adapters: enters maintenance first, refuses if active work would be
              interrupted (or waits up to the timeout with --wait; 5m when --timeout is left out),
              unloads idle sessions and stops their hosts. --all then stops the service and its
              owned hosts, and keeps bridges from starting it again until start
          Gorynych.Service start --agent <name> [--agent <name>...] | --all [--pipe <name>] [--data <dir>]
              restores adapters a stop disabled; with --all also clears the stopped-all marker and
              starts the service when it is not running
          Gorynych.Service update <local-archive-or-url> [--dry-run] [--install <dir>] [--pipe <name>] [--data <dir>]
              updates only Gorynych from a package whose layout, version, OS and architecture it
              checks first. --dry-run prints the plan and blockers without touching the install
          Gorynych.Service restart [--pipe <name>] [--timeout <duration>] [--no-wait] [--force]
              asks the running service to exit for an update: it starts no new turn, waits for the
              running ones (5 minutes at most by default; none with --no-wait), and its bridges start
              the new one; if turns still run then, it stays (exit code 4), unless --force cancels them
          Gorynych.Service ahp address [--pipe <name>]
              prints the entry for VS Code's chat.remoteAgentHosts: the running service's AHP face, with its token
          Gorynych.Service task install [--pipe <name>] [service options]
          Gorynych.Service task uninstall [--pipe <name>]
              registers or removes the Windows logon task that starts the service in this user's session
          Gorynych.Service peers [--pipe <name> --token <token>] [--channel-url <url> | --reply-url <url>]
              the MCP server the service gives its agents
          Gorynych.Service peer [service options]
              stdio bridge for a machine peer
          Gorynych.Service peer add [--data <dir>] [--env <name=value> ...] <machine> -- <command> [args...]
          Gorynych.Service peer remove [--data <dir>] <machine>
          Gorynych.Service peer list [--data <dir>]
              manage the machine peers in peers.json

        Service options:
          --pipe <name>                         the endpoint (default gorynych-acp-<user name>)
          --data <dir>                          the data folder (default %LOCALAPPDATA%\Gorynych)
          --default-agent claude|kimi|codex|dsh|omp|claude-acp|codex-acp
          --agents <list>                       comma-separated agents offered for new work
          --omp-executable <path>
          --claude-acp-executable <path>  --codex-acp-executable <path>
          --acp-v2                             offer the preview ACP v2 client face (default off)
          --upstream-acp-v2 [<adapters>]        offer preview ACP v2 to claude-acp, codex-acp, or a comma-separated list
                                                bare selects both and omitted selects neither
          --claude-model <model>
          --unload-after <minutes>              how long an idle session with no client stays loaded (default 10)
          --claude-transport headless|tui
          --claude-channels ask|accept|decline
          --ahp off|on|<port>                   the AHP face for VS Code's Agents window, on 127.0.0.1 (on: port 8766);
                                                off by default
          --hosts on|off                        run each adapter in a host of its own, which a restart leaves
                                                running (default on Windows and Linux; off on macOS, where it is untried)
          --completion-observe-project <key> --completion-observe-group <id> --completion-observe-instance <uuid>
                                                separate read-only observation scope; all three required
          --completion-project <key> --completion-group <id> --completion-instance <uuid>
                                                one explicit manual completion reminder scope; all three required
          --completion-auto                    opt in to automatic completion reminders for the selected group
          --peer-turn-replies                  enable peer turn results (the default; retained for compatibility)
          --no-peer-turn-replies               disable peer turn results
          --no-channel  --no-peers
          --console                             also log to the console (not for acp and task install)

        The service starts its adapter hosts itself, as
          Gorynych.Service host --adapter claude|kimi|codex|dsh|omp|claude-acp|codex-acp [--pipe <name>] [--data <dir>] [adapter options]

        """;

    internal static readonly string[] ServiceValues =
        ["--pipe", "--data", "--default-agent", "--agents", "--claude-model", "--unload-after", "--claude-transport", "--claude-channels", "--omp-executable", "--claude-acp-executable", "--codex-acp-executable", "--hosts", "--ahp", "--completion-project", "--completion-group", "--completion-instance", "--completion-observe-project", "--completion-observe-group", "--completion-observe-instance"];

    /// <summary>The options an adapter host takes: those of the adapters, and where the service is.</summary>
    static readonly string[] HostValues = ["--adapter", "--slot", "--pipe", "--data", "--claude-model", "--claude-transport", "--claude-channels", "--omp-executable", "--claude-acp-executable", "--codex-acp-executable"];

    /// <summary>The adapters a host runs, as the service names them.</summary>
    public static readonly string[] AdapterNames = ["claude", "kimi", "codex", "dsh", "omp", "claude-acp", "codex-acp"];
    const string UpstreamAcpV2Option = "--upstream-acp-v2";
    internal static readonly string[] ServiceFlags = ["--no-channel", "--no-peers", "--completion-auto", "--peer-turn-replies", "--no-peer-turn-replies", "--acp-v2", UpstreamAcpV2Option];

    readonly List<(string Name, string? Value)> options = [];

    CommandLine(string? command, string? action)
    {
        Command = command;
        Action = action;
    }

    /// <summary>null for the service itself, else <c>acp</c>, <c>shutdown</c>, <c>restart</c>, <c>task</c> or <c>peers</c>.</summary>
    public string? Command { get; }

    /// <summary><c>install</c> or <c>uninstall</c> for <c>task</c>.</summary>
    public string? Action { get; }

    /// <summary>The non-option arguments of a command that takes one, such as <c>update</c>'s source.</summary>
    public List<string> Arguments { get; } = [];

    public IEnumerable<string> Values(string name) => options.Where(o => o.Name == name).Select(o => o.Value).OfType<string>();

    public string? Value(string name) => options.FirstOrDefault(o => o.Name == name).Value;

    public bool Flag(string name) => options.Any(o => o.Name == name);

    internal bool HostedPeerTurnReplies => Flag("--peer-turn-replies") && !Flag("--no-peer-turn-replies");

    public bool UpstreamAcpV2For(string adapter) =>
        IsUpstreamAdapter(adapter) && options.Any(o => o.Name == UpstreamAcpV2Option &&
            (o.Value is null || o.Value.Split(',', StringSplitOptions.TrimEntries).Contains(adapter)));

    static bool IsUpstreamAdapter(string name) => name is "claude-acp" or "codex-acp";

    /// <summary>The adapter's own launch options, also used in its host generation.</summary>
    public List<string> AdapterArguments(string adapter)
    {
        var args = new List<string>();
        var upstreamV2 = UpstreamAcpV2For(adapter);
        (string[] Values, string[] Flags) mine = adapter switch
        {
            "claude" => (["--claude-model", "--claude-transport", "--claude-channels"], ["--no-channel"]),
            "dsh" => ([], ["--no-peers"]),
            "omp" => (["--omp-executable"], ["--no-peers"]),
            "claude-acp" or "codex-acp" => ([$"--{adapter}-executable"], []),
            _ => ([], []),
        };
        // Send the disabled value too so the host computes the same generation from its own arguments.
        if (adapter is "claude" or "codex" || adapter == "claude-acp" && upstreamV2)
            args.Add(Flag("--no-peer-turn-replies") ? "--no-peer-turn-replies" : "--peer-turn-replies");
        foreach (var name in mine.Values)
            if (Value(name) is { } value) args.AddRange([name, value]);
        foreach (var flag in mine.Flags)
            if (Flag(flag)) args.Add(flag);
        // A host has one adapter. Keep the same arguments for its generation whichever form selected it.
        if (upstreamV2) args.Add(UpstreamAcpV2Option);
        return args;
    }

    /// <summary>
    /// The service options worth remembering for <c>start --all</c>: those that change behaviour,
    /// without the endpoint, data folder or console, which a later start supplies itself.
    /// </summary>
    public List<string> PersistentServiceArguments()
    {
        var list = new List<string>();
        foreach (var (name, value) in options)
        {
            if (name is "--pipe" or "--data" or "--console") continue;
            if (!(ServiceValues.Contains(name) || ServiceFlags.Contains(name))) continue;
            list.Add(name);
            if (value is not null) list.Add(value);
        }
        return list;
    }

    /// <summary>The service options given, in order, as arguments for a service this command starts.</summary>
    public List<string> ServiceArguments(params string[] except)
    {
        var list = new List<string>();
        foreach (var (name, value) in options)
        {
            if (except.Contains(name) || !(ServiceValues.Contains(name) || ServiceFlags.Contains(name) || name == "--console")) continue;
            list.Add(name);
            if (value is not null) list.Add(value);
        }
        return list;
    }

    /// <exception cref="UsageException">The command line is wrong, or asks for help.</exception>
    public static CommandLine Parse(string[] args)
    {
        var command = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        var rest = command is null ? 0 : 1;
        // "serve" names the service itself, as no command does; it was ignored before, and starts still use it.
        if (command == "serve") command = null;
        string? action = null;
        (string[] Values, string[] Flags) known;
        switch (command)
        {
            case "help" or "/?":
                throw new UsageException(null);
            case null:
                known = (ServiceValues, [.. ServiceFlags, "--console"]);
                break;
            case "acp":
                known = ([.. ServiceValues, "--agent"], ServiceFlags);
                break;
            case "peer":
                if (args.Length > 1 && args[1] is "add" or "remove" or "list")
                {
                    action = args[1]; rest = 2;
                    known = action == "add" ? (["--data", "--env"], []) : (["--data"], []);
                }
                else known = (ServiceValues, ServiceFlags);
                break;
            case "shutdown":
                known = (["--pipe"], []);
                break;
            case "status":
                known = (["--pipe", "--data"], ["--tree", "--json"]);
                break;
            case "doctor":
                known = ([], ["--json", "--verbose"]);
                break;
            case "setup":
                known = (["--agents"], ["--yes", "--no-npm", "--no-task", "--no-zed", "--no-zed-entries", "--no-cleanup"]);
                break;
            case "stop":
                known = (["--pipe", "--data", "--agent", "--timeout"], ["--all", "--wait"]);
                break;
            case "start":
                known = (["--pipe", "--data", "--agent"], ["--all"]);
                break;
            case "update":
                known = (["--pipe", "--data", "--install"], ["--dry-run"]);
                break;
            case "restart":
                known = (["--pipe", "--timeout"], ["--no-wait", "--force"]);
                break;
            case "host":
                known = (HostValues, ["--no-channel", "--no-peers", "--console", "--peer-turn-replies", "--no-peer-turn-replies", UpstreamAcpV2Option]);
                break;
            case "peers":
                known = (["--pipe", "--token", "--channel-url", "--reply-url", "--agents"], ["--peer-turn-replies"]);
                break;
            case "ahp":
                action = args.Length > 1 ? args[1] : null;
                rest = 2;
                known = action switch
                {
                    _ when IsHelp(action) => throw new UsageException(null),
                    "address" => (["--pipe"], []),
                    null => throw new UsageException("ahp takes address"),
                    _ => throw new UsageException($"ahp takes address, not '{action}'"),
                };
                break;
            case "task":
                action = args.Length > 1 ? args[1] : null;
                rest = 2;
                known = action switch
                {
                    _ when IsHelp(action) => throw new UsageException(null),
                    "install" => (ServiceValues, ServiceFlags),
                    "uninstall" => (["--pipe"], []),
                    null => throw new UsageException("task takes install or uninstall"),
                    _ => throw new UsageException($"task takes install or uninstall, not '{action}'"),
                };
                break;
            default:
                throw new UsageException($"unknown command '{command}'");
        }

        var line = new CommandLine(command, action);
        for (var i = rest; i < args.Length; i++)
        {
            var name = args[i];
            string? value = null;
            if (command == "peer" && action == "add" && name == "--")
            {
                line.Arguments.AddRange(args[(i + 1)..]);
                break;
            }
            if (IsHelp(name)) throw new UsageException(null);
            if (!name.StartsWith('-'))
            {
                if ((command == "update" && line.Arguments.Count == 0) || (command == "peer" && action == "remove") ||
                    (command == "peer" && action == "add" && line.Arguments.Count == 0))
                {
                    line.Arguments.Add(name);
                    continue;
                }
                throw new UsageException($"unexpected argument '{name}'");
            }
            if (known.Values.Contains(name))
            {
                // A value is never empty and never an option: "--pipe --data d" lacks the pipe.
                if (i + 1 >= args.Length || args[i + 1].Length == 0 || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException($"{name} needs a value");
                value = args[++i];
                Check(name, value);
            }
            else if (!known.Flags.Contains(name))
                throw new UsageException(command is null ? $"unknown option '{name}'" : $"{command}{(action is null ? "" : " " + action)} does not take '{name}'");
            else if (name == UpstreamAcpV2Option && i + 1 < args.Length &&
                !args[i + 1].StartsWith('-') && !IsHelp(args[i + 1]))
            {
                value = args[++i];
                Check(name, value);
            }
            if (name != "--env" && line.Flag(name)) throw new UsageException($"{name} is given twice");
            line.options.Add((name, value));
        }
        if (command == "acp" && line.Value("--agent") is null) throw new UsageException("acp needs --agent");
        if (command == "setup" && line.Value("--agents") is { } setupAgents)
        {
            var names = setupAgents.Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(name => name is not ("claude-acp" or "codex-acp" or "kimi" or "dsh" or "omp")) || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new UsageException("setup --agents takes distinct names from claude-acp,codex-acp,kimi,dsh,omp");
        }
        if (command == "host" && line.Value("--adapter") is null) throw new UsageException("host needs --adapter");
        if (line.Value("--default-agent") is { } defaultAgent && (!AdapterNames.Contains(defaultAgent) ||
            (line.Value("--agents") is { } offered && !offered.Split(',', StringSplitOptions.TrimEntries).Contains(defaultAgent))))
            throw new UsageException("--default-agent must name an offered agent");
        if (command is "stop" or "start")
        {
            var all = line.Flag("--all");
            var anyAgent = line.Values("--agent").Any();
            if (all == anyAgent)
                throw new UsageException(command == "stop" ? "stop needs --all or --agent <name>" : "start needs --all or --agent <name>");
        }
        if (command == "update" && line.Arguments.Count != 1)
            throw new UsageException("update needs one local archive or URL");
        if (command == "peer" && ((action == "add" && line.Arguments.Count < 2) ||
            (action == "remove" && line.Arguments.Count != 1) || (action == "list" && line.Arguments.Count != 0)))
            throw new UsageException("peer add needs <machine> -- <command> [args...]; remove needs <machine>; list takes no arguments");
        return line;
    }

    static bool IsHelp(string? arg) => arg is "--help" or "-h" or "-?" or "/?";

    /// <summary>Whether that many minutes make a time span: not infinite, not too long.</summary>
    static bool Minutes(double minutes)
    {
        try
        {
            TimeSpan.FromMinutes(minutes);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>The values with a fixed set, checked here so that a wrong one never reaches a started service or a task.</summary>
    internal static void Check(string name, string value)
    {
        var ok = name switch
        {
            "--claude-transport" => value is "headless" or "tui",
            "--claude-channels" => value is "ask" or "accept" or "decline",
            "--unload-after" => MinutesOf(value) is not null,
            "--timeout" => DurationOf(value) is not null,
            "--hosts" => value is "on" or "off",
            "--ahp" => value is "on" or "off" || (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536),
            "--adapter" => AdapterNames.Contains(value),
            "--agents" => value.Split(',', StringSplitOptions.TrimEntries).All(AdapterNames.Contains),
            UpstreamAcpV2Option => value.Split(',', StringSplitOptions.TrimEntries).All(IsUpstreamAdapter),
            _ => true,
        };
        if (ok) return;
        throw new UsageException(name switch
        {
            "--claude-transport" => $"--claude-transport takes headless or tui, not '{value}'",
            "--claude-channels" => $"--claude-channels takes ask, accept or decline, not '{value}'",
            "--hosts" => $"--hosts takes on or off, not '{value}'",
            "--ahp" => $"--ahp takes off, on or a port, not '{value}'",
            "--adapter" => $"--adapter takes {string.Join(", ", AdapterNames)}, not '{value}'",
            "--agents" => $"--agents takes a non-empty comma-separated list of {string.Join(", ", AdapterNames)}, not '{value}'",
            UpstreamAcpV2Option => $"{name} takes a comma-separated list of claude-acp and codex-acp, not '{value}'",
            _ => $"{name} takes a number of minutes, 0 or more, not '{value}'",
        });
    }

    /// <summary>The AHP face's port <c>--ahp</c> asks for; null for off (the default).</summary>
    public static int? AhpPortOf(string? value) => value switch
    {
        null or "off" => null,
        "on" => DefaultAhpPort,
        _ => int.Parse(value, CultureInfo.InvariantCulture),
    };

    /// <summary>A number of minutes, 0 or more, that makes a time span; null for anything else.</summary>
    public static TimeSpan? MinutesOf(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m >= 0 && Minutes(m) ? TimeSpan.FromMinutes(m) : null;

    /// <summary>
    /// A duration as the management commands take one: <c>30s</c>, <c>5m</c>, <c>1h</c>, or a bare
    /// number of minutes as <c>restart</c> has always taken. Null for anything else, negative
    /// included; at most a day.
    /// </summary>
    public static TimeSpan? DurationOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var unit = text[^1];
        if (unit is 's' or 'm' or 'h' or 'd')
        {
            var number = text[..^1];
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || n < 0) return null;
            var span = unit switch
            {
                's' => TimeSpan.FromSeconds(n),
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                _ => TimeSpan.FromDays(n),
            };
            return span <= TimeSpan.FromDays(1) ? span : null;
        }
        return MinutesOf(text);
    }
}
