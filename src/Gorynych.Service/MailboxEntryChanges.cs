using System.Collections;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Copy-on-write view of mailbox entries. No original row is modified before commit.
internal sealed class MailboxEntryChanges(JsonArray entries, int liveCount, IReadOnlyDictionary<string, int> positions) : IEnumerable<JsonObject>
{
    readonly Dictionary<string, JsonObject> changed = new(StringComparer.Ordinal);
    readonly HashSet<string> removed = new(StringComparer.Ordinal);
    readonly List<JsonObject> added = [];

    internal IReadOnlyDictionary<string, JsonObject> Changed => changed;
    internal IReadOnlySet<string> Removed => removed;
    internal IReadOnlyList<JsonObject> Added => added;
    internal void DiscardUnchanged()
    {
        foreach (var (id, row) in changed)
            if (JsonNode.DeepEquals(entries[positions[id]], row)) changed.Remove(id);
    }
    internal int Count => liveCount - removed.Count + added.Count;

    internal JsonObject? Find(string id)
    {
        if (removed.Contains(id)) return null;
        if (changed.TryGetValue(id, out var updated)) return updated;
        var pending = added.FirstOrDefault(row => (string?)row["id"] == id);
        if (pending is not null) return pending;
        return positions.TryGetValue(id, out var index) ? entries[index] as JsonObject : null;
    }

    internal JsonObject Edit(JsonObject row)
    {
        if (added.Contains(row)) return row;
        var id = (string)row["id"]!;
        if (changed.TryGetValue(id, out var copy)) return copy;
        copy = row.DeepClone().AsObject(); changed.Add(id, copy); return copy;
    }

    internal void Add(JsonObject row) { added.Add(row); }
    internal void Add(JsonNode row) => Add(row.AsObject());

    internal void Remove(JsonObject row)
    {
        if (added.Remove(row)) return;
        var id = (string)row["id"]!; changed.Remove(id); removed.Add(id);
    }

    public IEnumerator<JsonObject> GetEnumerator()
    {
        foreach (var row in entries.OfType<JsonObject>())
        {
            var id = (string)row["id"]!;
            if (!removed.Contains(id)) yield return changed.TryGetValue(id, out var updated) ? updated : row;
        }
        foreach (var row in added) yield return row;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
