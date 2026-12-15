using System.Collections;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Copy only map values that a mutation touches; publish the delta after commit.
internal sealed class MailboxMapChanges(JsonObject source) : IEnumerable<KeyValuePair<string, JsonNode?>>
{
    readonly Dictionary<string, JsonNode?> changed = new(StringComparer.Ordinal);
    readonly HashSet<string> removed = new(StringComparer.Ordinal);

    internal int Count => source.Count - removed.Count + changed.Keys.Count(key => !source.ContainsKey(key));
    internal IEnumerable<string> TouchedKeys => removed.Concat(changed.Keys);

    internal JsonNode? this[string key]
    {
        get
        {
            if (removed.Contains(key)) return null;
            if (changed.TryGetValue(key, out var value)) return value;
            if (!source.TryGetPropertyValue(key, out var before)) return null;
            var copy = before?.DeepClone(); changed[key] = copy; return copy;
        }
        set
        {
            removed.Remove(key); changed[key] = value;
        }
    }

    internal bool ContainsKey(string key) => !removed.Contains(key) && (changed.ContainsKey(key) || source.ContainsKey(key));
    internal void Remove(string key)
    {
        changed.Remove(key); if (source.ContainsKey(key)) removed.Add(key);
    }

    internal (JsonObject Before, JsonObject After) Delta()
    {
        var before = new JsonObject(); var after = new JsonObject();
        foreach (var key in removed.Concat(changed.Keys))
            if (source.TryGetPropertyValue(key, out var value)) before[key] = value?.DeepClone();
        foreach (var (key, value) in changed) after[key] = value?.DeepClone();
        return (before, after);
    }

    internal void Publish()
    {
        foreach (var key in removed) source.Remove(key);
        foreach (var (key, value) in changed) source[key] = value;
    }

    public IEnumerator<KeyValuePair<string, JsonNode?>> GetEnumerator()
    {
        foreach (var (key, value) in source)
        {
            if (removed.Contains(key)) continue;
            yield return new(key, changed.TryGetValue(key, out var replacement) ? replacement : value);
        }
        foreach (var (key, value) in changed)
            if (!source.ContainsKey(key)) yield return new(key, value);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
