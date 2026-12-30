using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Gorynych.Service;

/// <summary>Per-machine service options, read by the service and its starters. Command-line options take precedence.</summary>
internal static class ServiceSettings
{
    internal static readonly string[] Excluded = ["--pipe", "--data", "--console"];
    // The value indicates whether a retired service option consumed the following token.
    internal static readonly Dictionary<string, bool> RetiredServiceOptions = new(StringComparer.Ordinal)
    {
        ["--peer-turn-replies"] = false, ["--completion-auto"] = false,
        ["--completion-project"] = true, ["--completion-group"] = true, ["--completion-instance"] = true,
        ["--completion-observe-project"] = true, ["--completion-observe-group"] = true, ["--completion-observe-instance"] = true,
    };
    static readonly HashSet<string> RemovedKeys = RetiredServiceOptions.Keys.Select(Key).ToHashSet(StringComparer.Ordinal);

    internal static string Key(string option)
    {
        var parts = option[2..].Split('-');
        return parts[0] + string.Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    internal static IReadOnlyDictionary<string, string> Keys { get; } =
        CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags)
            .Where(n => !Excluded.Contains(n) && n != "--no-peer-turn-replies")
            .ToDictionary(Key, n => n, StringComparer.Ordinal);

    internal static ServiceOptions FromCommandLine(CommandLine command) => Bind(null, command, FlagValues(command));

    internal static ServiceOptions Load(string directory, CommandLine command, out JsonObject snapshot)
    {
        var path = Path.Combine(directory, "settings.json");
        var flags = FlagValues(command);
        var entries = new JsonObject();
        snapshot = new JsonObject { ["path"] = path, ["found"] = false, ["options"] = entries };
        foreach (var (keyName, value) in flags)
            entries[keyName] = Entry(value.DeepClone(), "flag");

        string? key = null;
        string? content = null;
        try
        {
            try { content = File.ReadAllText(path); }
            catch (FileNotFoundException) { return Bind(null, command, flags); }
            catch (DirectoryNotFoundException) { return Bind(null, command, flags); }
            snapshot["found"] = true;
            return ValidateContent(content, command, flags, entries, ref key);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or FormatException or UsageException)
        {
            var location = key ?? (e is JsonException && content is not null ? LastProperty(content) : null) ?? (e as JsonException)?.Path;
            throw new InvalidDataException($"{path}{(location is null ? "" : $" ({location})")}: {e.Message}", e);
        }
    }

    internal static ServiceOptions Load(string directory, CommandLine command) => Load(directory, command, out _);

    internal static ServiceOptions ValidateContent(string content, CommandLine command)
    {
        string? key = null;
        return ValidateContent(content, command, FlagValues(command), new JsonObject(), ref key);
    }

    static ServiceOptions ValidateContent(string content, CommandLine command, Dictionary<string, JsonNode> flags, JsonObject entries, ref string? key)
    {
        using var json = JsonDocument.Parse(content);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException("expected a JSON object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
        {
            key = property.Name;
            if (!seen.Add(key)) throw new FormatException("duplicate key");
            if (RemovedKeys.Contains(key)) continue;
            if (key == "$schema")
            {
                if (property.Value.ValueKind != JsonValueKind.String) throw new FormatException("expected a string");
                continue;
            }
            if (!Keys.TryGetValue(key, out var option)) throw new FormatException("unknown key");
            if (!entries.ContainsKey(key)) entries[key] = Entry(JsonNode.Parse(property.Value.GetRawText()), "file");
            ValidateValue(option, property.Value);
        }
        key = "defaultAgent/agents";
        var retained = JsonNode.Parse(content)!.AsObject();
        foreach (var removed in RemovedKeys) retained.Remove(removed);
        var options = Bind(retained.ToJsonString(), command, flags);
        ServiceOptions.ValidateOfferedAgent(options.DefaultAgent, options.Agents);
        return options;
    }

    static JsonObject Entry(JsonNode? value, string source) => new() { ["value"] = value, ["source"] = source };

    static Dictionary<string, JsonNode> FlagValues(CommandLine command)
    {
        var flags = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        // Keep the snapshot's existing order and let a negative reply flag win in either CLI order.
        foreach (var name in CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags).Append("--console"))
        {
            if (!command.Flag(name)) continue;
            var key = name == "--no-peer-turn-replies" ? "peerTurnReplies" : Key(name);
            var value = command.Value(name);
            flags[key] = (name switch
            {
                "--no-peer-turn-replies" => JsonValue.Create(false),
                "--upstream-acp-v2" when value is null => JsonValue.Create(true),
                "--upstream-acp-v2" or "--agents" or "--native-peer-roots" => new JsonArray(value!.Split(',', StringSplitOptions.TrimEntries).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                "--unload-after" => JsonValue.Create(double.Parse(value!, CultureInfo.InvariantCulture)),
                "--ahp" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) => JsonValue.Create(port),
                _ when value is null => JsonValue.Create(true),
                _ => JsonValue.Create(value),
            })!;
        }
        return flags;
    }

    static ServiceOptions Bind(string? content, CommandLine command, Dictionary<string, JsonNode> flags)
    {
        using var stream = content is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(content));
        var builder = new ConfigurationBuilder();
        if (stream is not null) builder.AddJsonStream(stream);
        var root = builder.AddInMemoryCollection(ConfigurationValues(flags)).Build();
        var options = root.Get<ServiceOptions>(o => o.ErrorOnUnknownConfiguration = true) ?? new();
        var upstream = flags.TryGetValue("upstreamAcpV2", out var flag)
            ? flag is JsonArray explicitNames ? ReadNames(explicitNames) : ["claude-acp", "codex-acp"]
            : bool.TryParse(options.UpstreamAcpV2Value, out var enabled)
                ? enabled ? ["claude-acp", "codex-acp"] : []
                : root.GetSection("upstreamAcpV2").Get<string[]>() ?? (command.Command == "host" ? [] : ["codex-acp"]);
        // By default Configuration merges array indexes. An explicit list replaces the whole file value.
        return options with
        {
            Agents = flags.TryGetValue("agents", out var names) ? ReadNames((JsonArray)names) : options.Agents,
            NativePeerRoots = flags.TryGetValue("nativePeerRoots", out var peers) ? ReadNames((JsonArray)peers) : options.NativePeerRoots,
            UpstreamAcpV2 = new HashSet<string>(upstream, StringComparer.Ordinal),
            ExplicitOptions = command.ServiceOptionTokens(),
        };
    }

    static string[] ReadNames(JsonArray array) => array.Select(n => n!.GetValue<string>()).ToArray();

    static IEnumerable<KeyValuePair<string, string?>> ConfigurationValues(Dictionary<string, JsonNode> flags)
    {
        foreach (var (key, node) in flags)
        {
            if (node is JsonArray array)
            {
                for (var i = 0; i < array.Count; i++)
                    yield return new(ConfigurationPath.Combine(key, i.ToString(CultureInfo.InvariantCulture)), array[i]!.GetValue<string>());
            }
            else yield return new(key, node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString());
        }
    }

    // The configuration providers flatten scalars to strings. Validate JSON kinds and value
    // spelling first, even for a file option that a flag will override.
    static void ValidateValue(string option, JsonElement value)
    {
        string? argument;
        if (option is "--agents" or "--upstream-acp-v2" or "--native-peer-roots" && value.ValueKind == JsonValueKind.Array)
        {
            var names = value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException("expected an array of strings")).ToArray();
            if (names.Length == 0 || names.Any(n => n.Contains(',') || n != n.Trim())) throw new FormatException("expected a non-empty array of adapter names");
            foreach (var name in names) CommandLine.Check(option, name);
            return;
        }
        if (option is "--agents" or "--native-peer-roots") throw new FormatException("expected an array of strings");
        if (CommandLine.ServiceFlags.Contains(option))
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new FormatException("expected a boolean");
            return;
        }
        if (option == "--unload-after" || option == "--ahp" && value.ValueKind == JsonValueKind.Number)
        {
            if (value.ValueKind != JsonValueKind.Number) throw new FormatException("expected a number");
            argument = value.GetRawText();
            if (option == "--ahp" && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number)
                argument = number.ToString("0", CultureInfo.InvariantCulture);
        }
        else
        {
            if (value.ValueKind != JsonValueKind.String) throw new FormatException("expected a string");
            argument = value.GetString()!;
            if (option == "--ahp" && argument is not ("on" or "off")) throw new FormatException("--ahp takes off, on or a port");
        }
        if (argument.Length == 0 || argument.StartsWith("--", StringComparison.Ordinal)) throw new FormatException($"{option} needs a value");
        CommandLine.Check(option, argument);
        if (option == "--default-agent" && !CommandLine.AdapterNames.Contains(argument)) throw new FormatException("--default-agent must name an offered agent");
    }

    static string? LastProperty(string content)
    {
        string? name = null;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(content));
        try
        {
            while (reader.Read())
                if (reader.TokenType == JsonTokenType.PropertyName) name = reader.GetString();
        }
        catch (JsonException) { }
        return name;
    }
}
