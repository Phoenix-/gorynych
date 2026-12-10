using System.CommandLine;
using System.CommandLine.Parsing;

namespace Gorynych.Service;

/// <summary>The parsed command and its explicit options.</summary>
internal sealed class CommandLine
{
    internal const int UsageExitCode = LegacyCommandLine.UsageExitCode;
    internal const string Usage = LegacyCommandLine.Usage;
    internal static readonly string[] ServiceValues = LegacyCommandLine.ServiceValues;
    internal static readonly string[] ServiceFlags = LegacyCommandLine.ServiceFlags;
    internal static readonly string[] AdapterNames = LegacyCommandLine.AdapterNames;

    readonly List<(string Name, string? Value)> options = [];
    CommandLine(string? command, string? action) { Command = command; Action = action; }
    internal string? Command { get; }
    internal string? Action { get; }
    internal List<string> Arguments { get; } = [];
    internal IEnumerable<string> Values(string name) => options.Where(o => o.Name == name).Select(o => o.Value).OfType<string>();
    internal string? Value(string name) => options.FirstOrDefault(o => o.Name == name).Value;
    internal bool Flag(string name) => options.Any(o => o.Name == name);
    internal IReadOnlyList<(string Name, string? Value)> ServiceOptionTokens() =>
        options.Where(o => ServiceValues.Contains(o.Name) || ServiceFlags.Contains(o.Name) || o.Name == "--console").ToArray();
    internal static void Check(string name, string value) => LegacyCommandLine.Check(name, value);
    internal static TimeSpan? MinutesOf(string? value) => LegacyCommandLine.MinutesOf(value);
    internal static TimeSpan? DurationOf(string? value) => LegacyCommandLine.DurationOf(value);

    /// <summary>Declare all commands and their supported options for System.CommandLine.</summary>
    internal static CommandLine Parse(string[] args)
    {
        var helpArguments = args.Length >= 2 && args[0] == "peer" && args[1] == "add" ? args.TakeWhile(a => a != "--") : args;
        if (helpArguments.Any(a => a is "--help" or "-h" or "-?" or "/?"))
            LegacyCommandLine.Parse(args);

        foreach (var token in args.TakeWhile(a => a != "--"))
            if (token.StartsWith("--", StringComparison.Ordinal) && token.Contains('='))
                return LegacyError(args, $"unknown option '{token}'");

        var root = new RootCommand();
        root.SetAction(_ => 0);
        var declarations = new Dictionary<Command, Dictionary<string, Option>>();
        void Declare(Command command, IEnumerable<string> values, IEnumerable<string> flags, bool positional = false)
        {
            command.SetAction(_ => 0);
            var symbols = new Dictionary<string, Option>(StringComparer.Ordinal);
            foreach (var name in values)
            {
                Option option = name == "--env"
                    ? new Option<string[]>(name) { Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = false, CustomParser = result => result.Tokens.Select(t => t.Value).ToArray() }
                    : new Option<string>(name) { Arity = ArgumentArity.ExactlyOne };
                command.Add(option);
                symbols.Add(name, option);
            }
            foreach (var name in flags)
            {
                Option option = name == "--upstream-acp-v2"
                    ? new Option<string>(name) { Arity = ArgumentArity.ZeroOrOne }
                    : new Option<bool>(name);
                command.Add(option);
                symbols.Add(name, option);
            }
            if (positional) command.Add(new Argument<string[]>("arguments") { Arity = ArgumentArity.ZeroOrMore });
            declarations.Add(command, symbols);
        }
        var serviceFlags = ServiceFlags.Concat(["--console", "--remembered-options"]).ToArray();
        Declare(root, ServiceValues, serviceFlags);
        Command Add(Command parent, string name, IEnumerable<string> values, IEnumerable<string> flags, bool positional = false)
        {
            var command = new Command(name);
            parent.Add(command);
            Declare(command, values, flags, positional);
            return command;
        }
        Add(root, "serve", ServiceValues, serviceFlags);
        Add(root, "acp", ServiceValues.Append("--agent"), ServiceFlags);
        var peer = Add(root, "peer", ServiceValues, ServiceFlags);
        Add(peer, "add", ["--data", "--env"], [], true);
        Add(peer, "remove", ["--data"], [], true);
        Add(peer, "list", ["--data"], [], true);
        Add(root, "shutdown", ["--pipe"], []);
        Add(root, "status", ["--pipe", "--data"], ["--tree", "--json"]);
        Add(root, "doctor", [], ["--json", "--verbose"]);
        Add(root, "setup", ["--agents"], ["--yes", "--no-npm", "--no-task", "--no-zed", "--no-zed-entries", "--no-cleanup"]);
        Add(root, "stop", ["--pipe", "--data", "--agent", "--timeout"], ["--all", "--wait"]);
        Add(root, "start", ["--pipe", "--data", "--agent"], ["--all"]);
        Add(root, "update", ["--pipe", "--data", "--install"], ["--dry-run"], true);
        Add(root, "restart", ["--pipe", "--timeout"], ["--no-wait", "--force"]);
        Add(root, "host", ["--adapter", "--slot", "--pipe", "--data", "--claude-model", "--claude-transport", "--claude-channels", "--omp-executable", "--claude-acp-executable", "--codex-acp-executable"], ["--no-channel", "--no-peers", "--console", "--peer-turn-replies", "--no-peer-turn-replies", "--upstream-acp-v2"]);
        Add(root, "peers", ["--pipe", "--token", "--channel-url", "--reply-url", "--agents"], ["--peer-turn-replies"]);
        var ahp = Add(root, "ahp", [], []);
        Add(ahp, "address", ["--pipe"], []);
        var task = Add(root, "task", [], []);
        Add(task, "install", ServiceValues, ServiceFlags);
        Add(task, "uninstall", ["--pipe"], []);

        // The old peer add permits the machine name on either side of -- and passes the
        // remaining words unchanged to the machine command.
        var separator = Array.IndexOf(args, "--");
        var peerAdd = args.Length >= 2 && args[0] == "peer" && args[1] == "add";
        if (!peerAdd && separator >= 0) return LegacyError(args, "unexpected --");
        var parsedArgs = peerAdd && separator >= 0 ? args[..separator] : args;
        var result = root.Parse(parsedArgs, new ParserConfiguration { EnablePosixBundling = false, ResponseFileTokenReplacer = null });
        if (result.Errors.Count > 0) return LegacyError(args, result.Errors[0].Message);
        var selected = result.CommandResult.Command;
        var commandName = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        if (commandName == "serve") commandName = null;
        var action = commandName is "peer" or "task" or "ahp" && args.Length > 1 &&
            args[1] is "add" or "remove" or "list" or "install" or "uninstall" or "address" ? args[1] : null;
        var line = new CommandLine(commandName, action);
        var symbols = declarations[selected];
        var valuesByName = new Dictionary<string, Queue<string?>>(StringComparer.Ordinal);
        foreach (var (name, symbol) in symbols)
        {
            var match = result.GetResult(symbol);
            if (match is null || match.IdentifierTokenCount == 0) continue;
            if (name != "--env" && match.IdentifierTokenCount != 1) return LegacyError(args, $"{name} is given twice");
            var values = match.Tokens.Select(t => (string?)t.Value).ToArray();
            if (symbol is Option<bool> && values.Length > 0) return LegacyError(args, $"unexpected argument '{values[0]}'");
            if (symbol is Option<bool>) values = [null];
            else if (values.Length == 0 && name == "--upstream-acp-v2") values = [null];
            foreach (var value in values)
            {
                if (value is not null && (value.Length == 0 || value.StartsWith("--", StringComparison.Ordinal)))
                    return LegacyError(args, $"{name} needs a value");
                if (value is not null) Check(name, value);
            }
            valuesByName[name] = new Queue<string?>(values);
        }
        foreach (var token in result.Tokens)
        {
            if (token.Type == TokenType.Option && valuesByName.TryGetValue(token.Value, out var values) && values.Count > 0)
                line.options.Add((token.Value, values.Dequeue()));
        }
        if (result.CommandResult.GetValue<string[]>("arguments") is { } positional) line.Arguments.AddRange(positional);
        if (peerAdd && separator >= 0) line.Arguments.AddRange(args[(separator + 1)..]);
        if (commandName == "acp" && line.Value("--agent") is null) throw new UsageException("acp needs --agent");
        if (commandName == "host" && line.Value("--adapter") is null) throw new UsageException("host needs --adapter");
        if (commandName == "setup" && line.Value("--agents") is { } setupAgents)
        {
            var names = setupAgents.Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(name => name is not ("claude-acp" or "codex-acp" or "kimi" or "dsh" or "omp")) || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new UsageException("setup --agents takes distinct names from claude-acp,codex-acp,kimi,dsh,omp");
        }
        ServiceOptions.ValidateOfferedAgent(line.Value("--default-agent"), line.Value("--agents")?.Split(',', StringSplitOptions.TrimEntries));
        if (commandName is "stop" or "start" && line.Flag("--all") == line.Values("--agent").Any())
            throw new UsageException($"{commandName} needs --all or --agent <name>");
        if (commandName == "update" && line.Arguments.Count != 1) throw new UsageException("update needs one local archive or URL");
        if (commandName == "peer" && ((action == "add" && line.Arguments.Count < 2) ||
            (action == "remove" && line.Arguments.Count != 1) || (action == "list" && line.Arguments.Count != 0)))
            throw new UsageException("peer add needs <machine> -- <command> [args...]; remove needs <machine>; list takes no arguments");
        if (commandName == "task" && action is null) throw new UsageException("task takes install or uninstall");
        if (commandName == "ahp" && action is null) throw new UsageException("ahp takes address");
        return line;
    }

    static CommandLine LegacyError(string[] args, string fallback)
    {
        try { LegacyCommandLine.Parse(args); }
        catch (UsageException) { throw; }
        throw new UsageException(fallback);
    }
}