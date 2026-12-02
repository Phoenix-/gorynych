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
internal sealed class OmpModeStore
{
    readonly string path;
    readonly Lock gate = new();
    readonly Dictionary<string, string> modes = new(StringComparer.Ordinal);

    public OmpModeStore(string path, Action<string>? log)
    {
        this.path = path;
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject saved)
                foreach (var (id, mode) in saved)
                    if (mode is JsonValue v && v.TryGetValue<string>(out var m) && OmpModes.ById(m) is not null)
                        modes[id] = m;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Invoke($"omp: {path} unreadable, every session starts default: {e.Message}");
        }
    }

    public OmpMode Get(string sessionId)
    {
        lock (gate) return OmpModes.ById(modes.GetValueOrDefault(sessionId)) ?? OmpModes.ReadOnly;
    }

    /// <summary>Records a session's mode and saves the file.</summary>
    /// <exception cref="IOException">The file could not be written; the mode is not changed.</exception>
    public void Set(string sessionId, OmpMode mode)
    {
        lock (gate)
        {
            var before = modes.GetValueOrDefault(sessionId);
            if (mode == OmpModes.ReadOnly) modes.Remove(sessionId);
            else modes[sessionId] = mode.Id;
            var json = new JsonObject();
            foreach (var (id, m) in modes.OrderBy(kv => kv.Key, StringComparer.Ordinal)) json[id] = m;
            try
            {
                AtomicFile.WriteAllText(path, json.ToJsonString());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (before is null) modes.Remove(sessionId);
                else modes[sessionId] = before;
                throw new IOException($"The omp session modes could not be saved: {e.Message}", e);
            }
        }
    }
}
