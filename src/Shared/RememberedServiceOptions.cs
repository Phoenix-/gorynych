using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Explicit service options from the last start, replayed by a starter.</summary>
internal static class RememberedServiceOptions
{
    const string FileName = "service-options.json";
    public static string PathIn(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    internal static Dictionary<string, JsonNode> PersistentValues(CommandLine command)
    {
        var values = ServiceSettings.FlagValues(command);
        foreach (var option in ServiceSettings.Excluded) values.Remove(ServiceSettings.Key(option));
        return values;
    }

    public static void Write(string dataDirectory, IReadOnlyList<string> arguments) =>
        WriteValues(dataDirectory, PersistentValues(CommandLine.Parse([.. arguments])));

    internal static void WriteValues(string dataDirectory, IReadOnlyDictionary<string, JsonNode> values)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = PathIn(dataDirectory);
            using var held = SharedFileLock.Acquire(path);
            WriteLocked(path, values);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void WriteLocked(string path, IReadOnlyDictionary<string, JsonNode> values)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 2);
                writer.WriteStartObject("options");
                foreach (var (key, value) in values)
                {
                    writer.WritePropertyName(key);
                    value.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static Dictionary<string, JsonNode> ReadValues(string dataDirectory, bool migrate = true)
    {
        var path = PathIn(dataDirectory);
        try
        {
            if (!File.Exists(path)) return [];
            using var held = migrate ? SharedFileLock.Acquire(path) : null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version) ||
                (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema))) return [];
            if (schema == 1)
            {
                if (!root.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Array) return [];
                var list = new List<string>();
                foreach (var item in arguments.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text) return [];
                    list.Add(text);
                }
                Dictionary<string, JsonNode> values;
                try { values = PersistentValues(CommandLine.Parse(["serve", .. list])); }
                catch (UsageException) { return []; }
                stream.Dispose();
                if (migrate)
                    try { WriteLocked(path, values); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return values;
            }
            if (schema != 2 || !root.TryGetProperty("options", out var obj) || obj.ValueKind != JsonValueKind.Object) return [];
            var result = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            foreach (var property in obj.EnumerateObject())
            {
                try
                {
                    if (!ServiceSettings.Keys.TryGetValue(property.Name, out var option))
                        throw new FormatException("unknown key");
                    if (result.ContainsKey(property.Name)) throw new FormatException("duplicate key");
                    ServiceSettings.ValidateValue(option, property.Value);
                    result.Add(property.Name, JsonNode.Parse(property.Value.GetRawText())!);
                }
                catch (Exception e) when (e is FormatException or UsageException)
                {
                    throw new InvalidDataException($"{path} ({property.Name}): {e.Message}", e);
                }
            }
            return result;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception e) when (migrate && (e is IOException or UnauthorizedAccessException))
        {
            return ReadValues(dataDirectory, migrate: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return [];
        }
    }

    /// <summary>Compatibility arguments for an older binary restored by update rollback.</summary>
    public static IReadOnlyList<string> Read(string dataDirectory, bool migrate = true)
    {
        var args = new List<string>();
        foreach (var (key, value) in ReadValues(dataDirectory, migrate))
        {
            var name = ServiceSettings.Keys[key];
            if (value is JsonArray array)
            {
                args.Add(name);
                args.Add(string.Join(",", array.Select(n => n!.GetValue<string>())));
            }
            else if (value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                if (key == "peerTurnReplies") args.Add(value.GetValue<bool>() ? "--peer-turn-replies" : "--no-peer-turn-replies");
                else if (value.GetValue<bool>()) args.Add(name);
            }
            else
            {
                args.Add(name);
                args.Add(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>()
                    : key == "ahp" ? value.GetValue<decimal>().ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    : value.ToJsonString());
            }
        }
        return args;
    }
}