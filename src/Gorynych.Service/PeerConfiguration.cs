using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>A command that connects this service to another machine.</summary>
internal sealed record PeerEntry(string Name, string Command, IReadOnlyList<string> Args, IReadOnlyList<KeyValuePair<string, string>> Env)
{
    public bool SameLaunch(PeerEntry other) => Name == other.Name && Command == other.Command &&
        Args.SequenceEqual(other.Args) && Env.SequenceEqual(other.Env);
}

/// <summary>The machine-peer configuration, independent of harness configuration.</summary>
internal static class PeerConfiguration
{
    public static string PathIn(string directory) => Path.Combine(directory, "peers.json");

    public static List<PeerEntry> Read(string path)
    {
        if (!File.Exists(path)) return [];
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path)); }
        catch (JsonException e) { throw new FormatException($"{path}: invalid JSON: {e.Message}", e); }
        if (root is not JsonArray array) throw new FormatException($"{path}: expected an array");
        var entries = new List<PeerEntry>();
        foreach (var item in array)
        {
            if (item is not JsonObject obj || Text(obj["name"]) is not { } name || Text(obj["command"]) is not { } command)
                throw new FormatException($"{path}: each peer needs a name and command");
            if (!ValidName(name)) throw new FormatException($"{path}: invalid machine name '{name}'");
            if (entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new FormatException($"{path}: duplicate machine '{name}'");
            if (obj["args"] is not JsonArray args || obj["env"] is not JsonArray env)
                throw new FormatException($"{path}: '{name}' needs args and env arrays");
            var arguments = args.Select(a => String(a) ?? throw new FormatException($"{path}: arguments must be strings")).ToArray();
            var variables = new List<KeyValuePair<string, string>>();
            foreach (var variable in env)
            {
                if (variable is not JsonObject pair || Text(pair["name"]) is not { } key || String(pair["value"]) is not { } value || key.Contains('='))
                    throw new FormatException($"{path}: invalid environment variable");
                if (variables.Any(v => string.Equals(v.Key, key, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                    throw new FormatException($"{path}: duplicate environment variable '{key}'");
                variables.Add(new(key, value));
            }
            entries.Add(new(name, command, arguments, variables));
        }
        return entries;
    }

    public static void Write(string path, IEnumerable<PeerEntry> entries)
    {
        var array = new JsonArray();
        foreach (var entry in entries)
            array.Add((JsonNode)new JsonObject
            {
                ["name"] = entry.Name, ["command"] = entry.Command,
                ["args"] = new JsonArray(entry.Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
                ["env"] = new JsonArray(entry.Env.Select(v => (JsonNode?)new JsonObject { ["name"] = v.Key, ["value"] = v.Value }).ToArray()),
            });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, array.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    static string? String(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static string? Text(JsonNode? node) => String(node) is { Length: > 0 } text ? text : null;
    internal static bool ValidName(string name) => name.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
