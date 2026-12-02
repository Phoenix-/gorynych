using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using static Gorynych.Adapters.Omp.OmpLines;
namespace Gorynych.Adapters.Omp;
internal sealed record OmpMode(string Id, string Name);
internal static class OmpModes
{
    public const string OptionId = "gorynych/permissionMode";
    public static readonly OmpMode ReadOnly = new("default", "Ask");
    public static readonly OmpMode FullAccess = new("full-access", "Full access");
    public static readonly OmpMode[] All = [ReadOnly, FullAccess];
    public static OmpMode? ById(string? id) => All.FirstOrDefault(m => m.Id == id);
    public static void AddTo(JsonObject holder, OmpMode mode)
    {
        if (holder["configOptions"] is not JsonArray options) holder["configOptions"] = options = [];
        for (var i = options.Count - 1; i >= 0; i--)
            if (Str(options[i]?["id"]) == OptionId) options.RemoveAt(i);
            else if (options[i] is JsonObject native && Str(native["id"]) == "mode")
                native.Remove("category"); // omp default/plan is a workflow, not a permission mode
        var values = new JsonArray();
        foreach (var m in All) values.Add(AcpJson.ToNode(new SessionConfigSelectOption {
            Value = m.Id, Name = m.Name,
            Meta = m == FullAccess ? new JsonObject { [GorynychProtocol.MetaFullAccess] = true } : null
        }));
        options.Insert(0, AcpJson.ToNode<SessionConfigOption>(new SessionConfigSelect {
            Id = OptionId, Name = "Permissions", Category = SessionConfigOptionCategory.Mode,
            CurrentValue = mode.Id, Options = values
        }));
    }
}
internal sealed class OmpModeStore(string path, Action<string>? log)
{
    readonly Lock gate = new();
    Dictionary<string, string> modes = new(StringComparer.Ordinal);
    string? readText;
    bool read;

    Dictionary<string, string> Parse(string? text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (text is null) return result;
        if (JsonNode.Parse(text) is not JsonObject saved) throw new JsonException("Expected a modes object.");
        foreach (var (id, value) in saved)
            if (value is JsonValue v && v.TryGetValue<string>(out var mode) && OmpModes.ById(mode) is not null)
                result[id] = mode;
        return result;
    }

    public OmpMode Get(string sessionId)
    {
        lock (gate)
        {
            try
            {
                var text = SharedFile.ReadText(path);
                if (!read || !string.Equals(text, readText, StringComparison.Ordinal))
                {
                    modes = Parse(text);
                    readText = text;
                    read = true;
                }
                return OmpModes.ById(modes.GetValueOrDefault(sessionId)) ?? OmpModes.ReadOnly;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                log?.Invoke($"omp: modes could not be read; using default: {e.Message}");
                return OmpModes.ReadOnly;
            }
        }
    }

    public void Set(string sessionId, OmpMode mode)
    {
        lock (gate)
        {
            try
            {
                using var held = SharedFileLock.Acquire(path);
                var current = Parse(SharedFile.ReadText(path));
                if (mode == OmpModes.ReadOnly) current.Remove(sessionId);
                else current[sessionId] = mode.Id;
                var json = new JsonObject();
                foreach (var (id, value) in current.OrderBy(kv => kv.Key, StringComparer.Ordinal)) json[id] = value;
                var text = json.ToJsonString();
                AtomicFile.WriteAllText(path, text);
                modes = current;
                readText = text;
                read = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new IOException($"The omp session modes could not be saved: {e.Message}", e);
            }
        }
    }
}
