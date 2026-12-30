using System.CommandLine;
using System.CommandLine.Parsing;
using System.CommandLine.Help;
using System.Globalization;

namespace Gorynych.Service;

/// <summary>The parsed command and its explicit options.</summary>
internal sealed class CommandLine
{
    internal const int UsageExitCode = 2;
    internal static readonly string[] AdapterNames = ["claude", "kimi", "codex", "dsh", "omp", "claude-acp", "codex-acp"];
    static readonly string[] UpstreamNames = ["claude-acp", "codex-acp"];
    enum OptionKind { Value, Flag, OptionalList }
    sealed record Definition(string Name, OptionKind Kind, bool Service, bool Host, string Description);
    // This table owns service/host membership, help and the settings key inventory.
    static readonly Definition[] Definitions =
    [
        new("--pipe", OptionKind.Value, true, true, "Service endpoint name"),
        new("--data", OptionKind.Value, true, true, "Service data directory"),
        new("--default-agent", OptionKind.Value, true, false, "Default offered agent"),
        new("--agents", OptionKind.Value, true, false, "Comma-separated offered agents"),
        new("--claude-model", OptionKind.Value, true, true, "Claude model"),
        new("--unload-after", OptionKind.Value, true, false, "Idle unload delay in minutes"),
        new("--claude-transport", OptionKind.Value, true, true, "Claude transport"),
        new("--claude-channels", OptionKind.Value, true, true, "Claude channels policy"),
        new("--omp-executable", OptionKind.Value, true, true, "Oh My Pi executable"),
        new("--claude-acp-executable", OptionKind.Value, true, true, "Claude ACP executable"),
        new("--codex-acp-executable", OptionKind.Value, true, true, "Codex ACP executable"),
        new("--hosts", OptionKind.Value, true, false, "Enable adapter hosts"),
        new("--ahp", OptionKind.Value, true, false, "AHP off, on or port"),
        new("--no-channel", OptionKind.Flag, true, true, "Disable Claude channels"),
        new("--no-peers", OptionKind.Flag, true, true, "Disable peer tools"),
        new("--no-peer-turn-replies", OptionKind.Flag, true, true, "Disable peer turn results"),
        new("--journal-shadow", OptionKind.Flag, true, false, "Write a v1 primary journal and a v2 diagnostic copy"),
        new("--acp-v2", OptionKind.Flag, true, false, "Enable ACP v2"),
        new("--native-sessions", OptionKind.Flag, true, true, "Serve the native Codex and Claude ACP v2 catalogs"),
        new("--native-peer-roots", OptionKind.Value, true, false, "Restrict native peer tools to comma-separated adapter/session IDs"),
        new("--upstream-acp-v2", OptionKind.OptionalList, true, true, "Enable ACP v2 for upstream adapters"),
        new("--console", OptionKind.Flag, false, true, "Also log to console"),
        new("--adapter", OptionKind.Value, false, true, "Adapter to host"),
        new("--slot", OptionKind.Value, false, true, "Adapter host slot"),
    ];
    internal static readonly string[] ServiceValues = Definitions.Where(d => d.Service && d.Kind == OptionKind.Value).Select(d => d.Name).ToArray();
    internal static readonly string[] ServiceFlags = Definitions.Where(d => d.Service && d.Kind != OptionKind.Value).Select(d => d.Name).ToArray();
    internal static string Usage { get { var root = Build(out _, false); var result = root.Parse([]); return HelpText(result); } }
    static string HelpText(ParseResult result) { using var writer = new StringWriter(); result.InvocationConfiguration.Output = writer; new HelpAction().Invoke(result); return writer.ToString(); }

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
    internal static TimeSpan? MinutesOf(string? value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || n < 0) return null;
        try { return TimeSpan.FromMinutes(n); } catch (OverflowException) { return null; }
    }
    internal static TimeSpan? DurationOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim(); var unit = text[^1];
        if (unit is not ('s' or 'm' or 'h' or 'd')) return MinutesOf(text);
        if (!double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || n < 0) return null;
        try
        {
            var span = unit switch { 's' => TimeSpan.FromSeconds(n), 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), _ => TimeSpan.FromDays(n) };
            return span <= TimeSpan.FromDays(1) ? span : null;
        }
        catch (OverflowException) { return null; }
    }

    // Settings validation uses the same typed declaration and parser as the command line.
    internal static void Check(string name, string value)
    {
        var cmd = new RootCommand(); cmd.Add(CreateOption(name, false));
        var parsed = cmd.Parse([name, value], new ParserConfiguration { EnablePosixBundling = false, ResponseFileTokenReplacer = null });
        if (parsed.Errors.Count > 0) throw new UsageException(parsed.Errors[0].Message);
    }

    static Option CreateOption(string name, bool flag)
    {
        var description = Definitions.FirstOrDefault(d => d.Name == name)?.Description ?? name[2..].Replace('-', ' ');
        Option option;
        string? Input(ArgumentResult result) => result.Tokens.Count == 0 ? null : result.Tokens[0].Value;
        string Required(ArgumentResult result)
        {
            var value = Input(result);
            if (string.IsNullOrEmpty(value) || value.StartsWith("--", StringComparison.Ordinal)) { result.AddError($"{name} requires a value"); return ""; }
            return value;
        }
        switch (name)
        {
            case "--unload-after":
            case "--timeout":
                option = new Option<TimeSpan>(name) { CustomParser = r => { var value = Required(r); var duration = name == "--timeout" ? DurationOf(value) : MinutesOf(value); if (duration is null) r.AddError($"Invalid duration for {name}: '{value}'"); return duration ?? default; } };
                break;
            case "--ahp":
                option = new Option<AhpSetting>(name) { CustomParser = r => { var value = Required(r); if (value is not ("on" or "off") && !(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536)) { r.AddError($"Invalid AHP setting: '{value}'"); return default; } return AhpSetting.Parse(value); } };
                break;
            case "--native-peer-roots":
                option = new Option<string[]>(name)
                {
                    Arity = ArgumentArity.ExactlyOne,
                    CustomParser = r =>
                    {
                        var roots = Required(r).Split(',', StringSplitOptions.TrimEntries);
                        foreach (var address in roots)
                        {
                            var slash = address.IndexOf('/');
                            if (slash < 1 || !UpstreamNames.Contains(address[..slash]) ||
                                address[(slash + 1)..] is not { Length: > 0 and <= 512 } root ||
                                root.Trim() != root || root.Any(char.IsControl) || root == "*")
                                r.AddError("Expected adapter/sessionId for each native peer root.");
                        }
                        return roots;
                    },
                };
                break;
            case "--agents":
            case "--upstream-acp-v2":
                option = new Option<string[]>(name) { Arity = name == "--upstream-acp-v2" ? ArgumentArity.ZeroOrOne : ArgumentArity.ExactlyOne,
                    CustomParser = r => { if (name == "--upstream-acp-v2" && r.Tokens.Count == 0) return UpstreamNames; var value = Required(r); var names = value.Split(',', StringSplitOptions.TrimEntries); var allowed = name == "--agents" ? AdapterNames : UpstreamNames; if (names.Any(n => !allowed.Contains(n))) r.AddError($"Invalid {name}: '{value}'"); return names; } };
                break;
            case "--claude-transport": case "--claude-channels": case "--hosts": case "--adapter": case "--default-agent":
                var accepted = name switch { "--claude-transport" => new[] { "headless", "tui" }, "--claude-channels" => new[] { "ask", "accept", "decline" }, "--hosts" => new[] { "on", "off" }, _ => AdapterNames };
                var choice = new Option<string>(name) { CustomParser = r => { var value = Required(r); if (!accepted.Contains(value)) r.AddError($"Invalid {name}: '{value}' (choose {string.Join(", ", accepted)})"); return value; } };
                choice.AcceptOnlyFromAmong(accepted); option = choice;
                break;
            case "--env":
            case "--native-test-root":
            case "--native-test-write-root":
            case "--native-test-peer-pin":
                option = new Option<string[]>(name) { Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = false, CustomParser = r => r.Tokens.Select(t => t.Value).ToArray() };
                break;
            default:
                option = flag ? new Option<bool>(name) { Arity = ArgumentArity.Zero } : new Option<string>(name) { CustomParser = Required };
                break;
        }
        option.Description = description;
        if (name.StartsWith("--native-test-", StringComparison.Ordinal)) option.Hidden = true;
        option.Validators.Add(r =>
        {
            bool selector = name is "--native-test-root" or "--native-test-write-root" or "--native-test-peer-pin";
            if (!selector && name != "--env" && r.IdentifierTokenCount > 1)
                r.AddError($"{name} may be specified once");
            if (selector && r.Tokens.Count != r.IdentifierTokenCount)
                r.AddError(name == "--native-test-peer-pin" ? $"Each {name} requires one pin." : $"Each {name} requires one session ID.");
            if (r.Tokens.Any(t => t.Value.Length == 0 || t.Value.StartsWith("--", StringComparison.Ordinal))) r.AddError($"{name} requires a value");
        });
        return option;
    }

    static RootCommand Build(out Dictionary<Command, Dictionary<string, Option>> declarations, bool hasSeparator, int trailingCount = 0, string[]? rawArgs = null)
    {
        var root = new RootCommand("Run the Gorynych service or a management command.");
        root.Directives.Clear();
        root.Options.Remove(root.Options.First(o => o.Name == "--version"));
        root.SetAction(_ => 0);
        var registry = new Dictionary<Command, Dictionary<string, Option>>();
        void Declare(Command command, IEnumerable<string> values, IEnumerable<string> flags, bool positional = false)
        {
            command.SetAction(_ => 0);
            command.TreatUnmatchedTokensAsErrors = true;
            var symbols = new Dictionary<string, Option>(StringComparer.Ordinal);
            foreach (var name in values)
            {
                Option option = CreateOption(name, false);
                command.Add(option);
                symbols.Add(name, option);
            }
            foreach (var name in flags)
            {
                Option option = CreateOption(name, true);
                command.Add(option);
                symbols.Add(name, option);
            }
            if (positional) command.Add(new Argument<string[]>("arguments") { Arity = ArgumentArity.ZeroOrMore });
            command.Validators.Add(result =>
            {
                if (rawArgs?.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal) && (a.Contains('=') || a.Contains(':'))) is { } joined)
                    result.AddError($"Options require separate values: '{joined}'");
                bool Has(string name) => symbols.TryGetValue(name, out var option) && result.GetResult(option) is { IdentifierTokenCount: > 0 };
                string? Text(string name) => symbols.TryGetValue(name, out var option) ? result.GetResult(option)?.Tokens.FirstOrDefault()?.Value : null;
                if (command.Name == "acp" && !Has("--agent")) result.AddError("acp requires --agent");
                if (command.Name == "host" && !Has("--adapter")) result.AddError("host requires --adapter");
                if (command.Name is "start" or "stop" && Has("--all") == Has("--agent")) result.AddError($"{command.Name} requires --all or --agent");
                var agent = Text("--default-agent"); var agents = Text("--agents")?.Split(',', StringSplitOptions.TrimEntries);
                if (agent is not null && agents is not null && !agents.Contains(agent)) result.AddError("--default-agent must name an offered agent");
                if (command.Name == "setup" && agents is not null && (agents.Any(n => n is not ("claude-acp" or "codex-acp" or "kimi" or "dsh" or "omp")) || agents.Distinct(StringComparer.Ordinal).Count() != agents.Length))
                    result.AddError("setup --agents requires distinct supported adapter names");
                var positionalValues = positional ? result.GetValue<string[]>("arguments") ?? [] : [];
                if (positionalValues.Any(value => value.StartsWith("-", StringComparison.Ordinal)))
                    result.AddError("Positional arguments cannot start with '-'");
                var count = positionalValues.Length;
                if (command.Name == "update" && count != 1) result.AddError("update requires one local archive or URL");
                if (command.Name == "add" && (!hasSeparator || count != 1 || trailingCount < 1)) result.AddError("peer add requires <machine> -- <command>");
                if (command.Name == "remove" && count != 1) result.AddError("peer remove requires <machine>");
                if (command.Name == "list" && count != 0) result.AddError("peer list takes no arguments");
                if (command.Name is "task" or "ahp") result.AddError($"{command.Name} requires a subcommand");
            });
            registry.Add(command, symbols);
        }
        var serviceFlags = ServiceFlags.Concat(["--console"]).ToArray();
        // Isolated process fixtures only. Keep these out of settings, saved options and tasks.
        var launchValues = ServiceValues.Concat(["--native-test-mode", "--native-test-root", "--native-test-write-root"]);
        var directValues = launchValues.Append("--native-test-peer-pin");
        Declare(root, directValues, serviceFlags);
        Command Add(Command parent, string name, IEnumerable<string> values, IEnumerable<string> flags, bool positional = false)
        {
            var command = new Command(name) { Description = name switch { "serve" => "Run the service", "acp" => "Run the ACP bridge", "peer" => "Connect or manage machine peers", "status" => "Show service status", "doctor" => "Diagnose the installation", "setup" => "Configure the installation", "host" => "Run an adapter host", _ => name + " service resources" } };
            parent.Add(command);
            Declare(command, values, flags, positional);
            return command;
        }
        Add(root, "serve", directValues, serviceFlags);
        Add(root, "acp", launchValues.Append("--agent"), ServiceFlags);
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
        Add(root, "host", Definitions.Where(d => d.Host && d.Kind == OptionKind.Value).Select(d => d.Name), Definitions.Where(d => d.Host && d.Kind != OptionKind.Value).Select(d => d.Name).Append("--native-test-ingress"));
        Add(root, "peers", ["--pipe", "--token", "--channel-url", "--agents"], ["--peer-turn-replies"]);
        var ahp = Add(root, "ahp", [], []);
        Add(ahp, "address", ["--pipe"], []);
        var task = Add(root, "task", [], []);
        Add(task, "install", ServiceValues, ServiceFlags);
        Add(task, "uninstall", ["--pipe"], []);

        declarations = registry;
        return root;
    }

    internal static CommandLine Parse(string[] args)
    {
        var separator = Array.IndexOf(args, "--");
        var peerAdd = args.Length >= 2 && args[0] == "peer" && args[1] == "add";
        var root = Build(out var declarations, peerAdd && separator >= 0, peerAdd && separator >= 0 ? args.Length - separator - 1 : 0, peerAdd && separator >= 0 ? args[..separator] : args);
        var parsedArgs = peerAdd && separator >= 0 ? args[..separator] : args;
        var valueOptions = declarations.Values.SelectMany(d => d.Values)
            .Where(o => o.Arity.MaximumNumberOfValues > 0).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        var input = parsedArgs.Select((a, i) =>
            (a == "/?" && (i == 0 || !valueOptions.Contains(parsedArgs[i - 1]))) || i == 0 && a == "help" ? "--help" : a).ToArray();
        var result = root.Parse(input, new ParserConfiguration { EnablePosixBundling = false, ResponseFileTokenReplacer = null });
        var helpText = result.Errors.Count > 0 || result.Action is HelpAction ? HelpText(result) : null;
        // The parser consumes an explicit root name without retaining it in Tokens.
        if (input.Length > 0 && (string.Equals(Path.GetFileName(input[0]), root.Name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(input[0]), root.Name + ".exe", StringComparison.OrdinalIgnoreCase)))
            throw new UsageException("The program name is not a command", helpText);
        // System.CommandLine still tokenizes unknown directives even with an empty registry.
        if (result.Tokens.Any(t => t.Type == TokenType.Directive) ||
            input.Length > 0 && input[0].StartsWith('[') && input[0].EndsWith(']'))
            throw new UsageException("Directives are not supported", helpText);
        if (result.Action is HelpAction) throw new UsageException(null, helpText);
        if (!peerAdd && separator >= 0) throw new UsageException("Unexpected --", helpText);
        if (result.Errors.Count > 0) throw new UsageException(string.Join(Environment.NewLine, result.Errors.Select(e => e.Message)), helpText);
        var selected = result.CommandResult.Command;
        var path = new List<string>();
        for (SymbolResult? current = result.CommandResult; current is CommandResult command; current = current.Parent)
            if (command.Command != root) path.Insert(0, command.Command.Name);
        // Only the finally selected command owns its options. System.CommandLine can
        // otherwise bind an option on any ancestor and silently drop it downstream.
        for (var ancestor = result.CommandResult.Parent; ancestor is CommandResult parent; ancestor = parent.Parent)
            if (parent.Children.OfType<OptionResult>().Any(option => option.IdentifierTokenCount > 0))
                throw new UsageException("Options must follow their command", helpText);
        var commandName = path.Count == 0 || path[0] == "serve" ? null : path[0];
        var action = path.Count > 1 ? path[1] : null;
        var line = new CommandLine(commandName, action);
        var symbols = declarations[selected];
        var valuesByName = new Dictionary<string, Queue<string?>>(StringComparer.Ordinal);
        foreach (var (name, symbol) in symbols)
        {
            var match = result.GetResult(symbol);
            if (match is null || match.IdentifierTokenCount == 0) continue;
            var values = match.Tokens.Select(t => (string?)t.Value).ToArray();
            if (symbol is Option<bool>) values = [null];
            else if (values.Length == 0 && name == "--upstream-acp-v2") values = [null];
            valuesByName[name] = new Queue<string?>(values);
        }
        foreach (var token in result.Tokens)
        {
            if (token.Type == TokenType.Option && valuesByName.TryGetValue(token.Value, out var values) && values.Count > 0)
                line.options.Add((token.Value, values.Dequeue()));
        }
        if (result.CommandResult.GetValue<string[]>("arguments") is { } positional) line.Arguments.AddRange(positional);
        if (peerAdd && separator >= 0) line.Arguments.AddRange(args[(separator + 1)..]);
        return line;
    }

}
