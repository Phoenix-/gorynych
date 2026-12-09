using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Globalization;

namespace Gorynych.Service;

/// <summary>Per-machine service options, read by the service and its starters. Command-line options take precedence.</summary>
internal static class ServiceSettings
{
    internal static readonly string[] Excluded = ["--pipe", "--data", "--console"];

    internal static string Key(string option)
    {
        var parts = option[2..].Split('-');
        return parts[0] + string.Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    internal static IReadOnlyDictionary<string, string> Keys =>
        CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags)
            .Where(n => !Excluded.Contains(n) && n != "--no-peer-turn-replies")
            .ToDictionary(Key, n => n, StringComparer.Ordinal);

    internal static CommandLine Load(string directory, CommandLine command) => Load(directory, command, out _);

    internal static CommandLine Load(string directory, CommandLine command, out JsonObject snapshot)
    {
        var path = Path.Combine(directory, "settings.json");
        var entries = new JsonObject();
        snapshot = new JsonObject { ["path"] = path, ["found"] = false, ["options"] = entries };
        foreach (var name in CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags).Append("--console"))
        {
            if (!command.Flag(name)) continue;
            var keyName = name == "--no-peer-turn-replies" ? "peerTurnReplies" : Key(name);
            var value = command.Value(name);
            JsonNode? node = name switch
            {
                "--no-peer-turn-replies" => JsonValue.Create(false),
                "--upstream-acp-v2" when value is null => JsonValue.Create(true),
                "--upstream-acp-v2" or "--agents" => new JsonArray(value!.Split(',', StringSplitOptions.TrimEntries).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                "--unload-after" => JsonValue.Create(double.Parse(value!, CultureInfo.InvariantCulture)),
                "--ahp" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) => JsonValue.Create(port),
                _ when value is null => JsonValue.Create(true),
                _ => JsonValue.Create(value),
            };
            entries[keyName] = new JsonObject { ["value"] = node, ["source"] = "flag" };
        }
        string? key = null;
        string? content = null;
        try
        {
            try { content = File.ReadAllText(path); }
            catch (FileNotFoundException) { return command; }
            catch (DirectoryNotFoundException) { return command; }
            snapshot["found"] = true;
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("expected a JSON object");
            var fileArgs = new List<(string Name, string? Value)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                key = property.Name;
                if (!seen.Add(key)) throw new FormatException("duplicate key");
                if (key == "$schema")
                {
                    if (property.Value.ValueKind != JsonValueKind.String) throw new FormatException("expected a string");
                    continue;
                }
                if (!Keys.TryGetValue(key, out var option)) throw new FormatException("unknown key");
                if (!entries.ContainsKey(key)) entries[key] = new JsonObject { ["value"] = JsonNode.Parse(property.Value.GetRawText()), ["source"] = "file" };
                var value = property.Value;
                string? argument = null;
                bool enabled = true;
                if (option is "--agents" or "--upstream-acp-v2" && value.ValueKind == JsonValueKind.Array)
                {
                    var names = value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException("expected an array of strings")).ToArray();
                    if (names.Length == 0 || names.Any(n => n.Contains(',') || n != n.Trim())) throw new FormatException("expected a non-empty array of adapter names");
                    foreach (var name in names) CommandLine.Check(option, name);
                    argument = string.Join(',', names);
                }
                else if (option == "--agents") throw new FormatException("expected an array of strings");
                else if (option == "--upstream-acp-v2" || CommandLine.ServiceFlags.Contains(option))
                {
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new FormatException("expected a boolean");
                    enabled = value.GetBoolean();
                    if (option == "--peer-turn-replies" && !enabled) { option = "--no-peer-turn-replies"; enabled = true; }
                }
                else if (option == "--unload-after" || option == "--ahp" && value.ValueKind == JsonValueKind.Number)
                {
                    if (value.ValueKind != JsonValueKind.Number) throw new FormatException("expected a number");
                    argument = value.GetRawText();
                    if (option == "--ahp" && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number)
                        argument = number.ToString("0", CultureInfo.InvariantCulture);
                }
                else
                {
                    if (value.ValueKind != JsonValueKind.String) throw new FormatException("expected a string");
                    argument = value.GetString();
                    if (option == "--ahp" && argument is not ("on" or "off")) throw new FormatException("--ahp takes off, on or a port");
                }
                if (argument is not null)
                {
                    if (argument.Length == 0 || argument.StartsWith("--", StringComparison.Ordinal)) throw new FormatException($"{option} needs a value");
                    CommandLine.Check(option, argument);
                    if (option == "--default-agent" && !CommandLine.AdapterNames.Contains(argument)) throw new FormatException("--default-agent must name an offered agent");
                }
                if (enabled) fileArgs.Add((option, argument));
            }
            var explicitArgs = command.ServiceArguments();
            var combined = new List<string>(explicitArgs);
            foreach (var (name, value) in fileArgs)
            {
                if (command.Flag(name) || name is "--peer-turn-replies" or "--no-peer-turn-replies" &&
                    (command.Flag("--peer-turn-replies") || command.Flag("--no-peer-turn-replies"))) continue;
                combined.Add(name);
                if (value is not null) combined.Add(value);
            }
            key = "defaultAgent/agents";
            return CommandLine.Parse(["serve", .. combined]);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or FormatException or UsageException)
        {
            var location = key ?? (e is JsonException && content is not null ? LastProperty(content) : null) ?? (e as JsonException)?.Path;
            throw new InvalidDataException($"{path}{(location is null ? "" : $" ({location})")}: {e.Message}", e);
        }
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
