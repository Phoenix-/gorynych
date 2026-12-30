using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// Neither ACP adapter exposes a reversible hide flag. Keep the two namespaces
// separate and apply this metadata only to addresses the adapter has listed.
internal sealed class NativeArchiveOverlay(string directory)
{
    readonly NativeRootFlags flags = new(directory, "archive");

    internal bool IsArchived(string agent, string root) => flags.Contains(new(agent, root));

    internal bool SetArchived(string agent, string root, bool archived) => flags.Set(new(agent, root), archived);
}

// One small JSON file per purpose, each owned by one service process.
// Publish a new immutable set only after the atomic replace. A stale service
// must not write over a more recent change made by a replacement.
internal sealed class NativeRootFlags
{
    const int MaxBytes = 16 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly Lock write = new();
    readonly string file;
    // A parent stop can survive a profile change without conferring any
    // parent privileges. A user stop always takes precedence.
    readonly bool holds;
    volatile Dictionary<NativePeerAddress, bool> current;
    string? saved;

    internal NativeRootFlags(string directory, string name)
    {
        if (!Path.IsPathFullyQualified(directory) || name is not ("archive" or "holds"))
            throw new ArgumentException("Expected a private native data directory.");
        holds = name == "holds";
        file = Path.Combine(directory, name + ".json");
        saved = Read();
        current = saved is null ? [] : Parse(saved);
    }

    internal static bool Valid(NativePeerAddress key) =>
        key.Agent is "codex-acp" or "claude-acp" && key.Root is { Length: > 0 and <= 512 } &&
        key.Root.Trim() == key.Root && !key.Root.Any(char.IsControl);

    internal bool Contains(NativePeerAddress key) => current.ContainsKey(key);
    internal string? HeldBy(NativePeerAddress key) =>
        holds && current.TryGetValue(key, out var parent) ? parent ? "parent" : "user" : null;
    internal int Count => current.Count;

    internal bool Set(NativePeerAddress key, bool value)
    {
        if (!Valid(key)) throw new ArgumentException("Invalid native root address.");
        lock (write)
        {
            if (current.TryGetValue(key, out var parent) == value && !parent) return false;
            var next = new Dictionary<NativePeerAddress, bool>(current);
            if (value) next[key] = false;
            else next.Remove(key);
            var roots = new JsonArray();
            foreach (var item in next.Keys.OrderBy(k => k.Agent, StringComparer.Ordinal).ThenBy(k => k.Root, StringComparer.Ordinal))
            {
                JsonNode row = next[item] ? new JsonArray(item.Agent, item.Root, "parent") : new JsonArray(item.Agent, item.Root);
                roots.Add(row);
            }
            var text = new JsonObject { ["version"] = 1, ["roots"] = roots }.ToJsonString();
            if (Utf8.GetByteCount(text) > MaxBytes) throw new IOException("Too many native root flags.");
            var folder = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(folder);
            if (DataFolder.Protect(folder) is { Failed: true }) throw new IOException("Cannot protect native metadata.");
            using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (Read() != saved) throw new IOException("Native metadata changed in another service.");
            AtomicFile.WriteAllText(file, text, Utf8);
            saved = text;
            current = next;
            return true;
        }
    }

    string? Read()
    {
        try
        {
            using var data = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (data.Length > MaxBytes) throw new InvalidDataException("Native metadata is too large.");
            using var reader = new StreamReader(data, Utf8, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    Dictionary<NativePeerAddress, bool> Parse(string text)
    {
        try
        {
            if (JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }) is not JsonObject { Count: 2 } doc ||
                doc["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != 1 ||
                doc["roots"] is not JsonArray rows) throw new InvalidDataException("Invalid native metadata.");
            var keys = new Dictionary<NativePeerAddress, bool>();
            foreach (var row in rows)
            {
                if (row is not JsonArray { Count: 2 or 3 } pair ||
                    pair.Count == 3 && (!holds || UpdateMetadata.Text(pair[2]) != "parent") ||
                    UpdateMetadata.Text(pair[0]) is not { } agent || UpdateMetadata.Text(pair[1]) is not { } root ||
                    !Valid(new(agent, root)) || !keys.TryAdd(new(agent, root), pair.Count == 3))
                    throw new InvalidDataException("Invalid native metadata entry.");
            }
            return keys;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid native metadata.", ex); }
    }
}
