using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// One copy-on-write document keeps group deletion and attribute updates atomic.
internal sealed class UiMetadataStore
{
    readonly string path;
    readonly SqliteUiMetadataBackend? sqlite;
    internal SqliteUiMetadataBackend? SqliteForTests => sqlite;
    readonly Lock gate = new();
    JsonObject stateValue = new();
    JsonObject state { get { sqlite?.EnsureCertain(); return stateValue; } set => stateValue = value; }
    string? migrationError;
    internal string? MigrationError => migrationError;
    internal bool MigratedLegacyOnOpen { get; private set; }
    internal Action<string, string> WriteFile { get; set; } = static (path, text) => AtomicFile.WriteAllText(path, text);
    const int MaxDocument = 16 * 1024 * 1024;
    const int MaxAttributes = 64 * 1024;
    const int MaxField = 1024;
    const string Group = GorynychProtocol.MetaGroup;

    internal UiMetadataStore(string path, Action<string, string>? writeFile = null, string? sqliteDatabase = null)
    {
        this.path = path + ".v2";
        if (writeFile is not null) WriteFile = writeFile;
        if (sqliteDatabase is not null)
        {
            sqlite = new SqliteUiMetadataBackend(sqliteDatabase);
            state = sqlite.Load();
            _ = Sessions(state); _ = Groups(state);
            return;
        }
        var source = File.Exists(this.path) ? this.path : path;
        state = File.Exists(source) ? JsonNode.Parse(File.ReadAllText(source))?.AsObject() ?? throw new FormatException("Empty UI metadata") : new JsonObject();
        state["sessions"] ??= new JsonObject();
        _ = state["sessions"]!.AsObject();
        if (source == this.path)
        {
            if ((int?)state["version"] != 2) throw new InvalidDataException("Invalid UI metadata version");
        }
        else
        {
            try
            {
                var next = state.DeepClone().AsObject();
                Migrate(next);
                foreach (var (_, value) in Sessions(next))
                    if (value is JsonObject attrs && attrs.ToJsonString().Length > MaxAttributes)
                        throw new MigrationLimitException("migrated session attributes exceed 64 KiB");
                if (next.ToJsonString().Length > MaxDocument) throw new MigrationLimitException("migrated document exceeds 16 MiB");
                if (File.Exists(source)) { Commit(next); MigratedLegacyOnOpen = true; } else state = next;
            }
            catch (MigrationLimitException e)
            {
                migrationError = "UI metadata migration failed: " + e.Message + "; legacy file was preserved";
                ServiceLog.Warn(migrationError);
                state["groups"] = new JsonObject();
                state["legacyGroups"] = new JsonObject();
            }
        }
        _ = Groups(state);
    }

    sealed class MigrationLimitException(string message) : Exception(message);
    internal static JsonObject PrepareImport(byte[]? bytes, bool v2)
    {
        JsonObject doc;
        if (bytes is null) doc = new JsonObject();
        else
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            doc = JsonNode.Parse(reader.ReadToEnd())?.AsObject() ?? throw new InvalidDataException("Invalid UI metadata");
            ValidateImportNodes(doc);
        }
        doc["sessions"] ??= new JsonObject(); _ = doc["sessions"]!.AsObject();
        if (v2) { if ((int?)doc["version"] != 2) throw new InvalidDataException("Invalid UI metadata version"); }
        else Migrate(doc);
        _ = Groups(doc);
        foreach (var (_, value) in Sessions(doc))
            if (value is JsonObject attrs && attrs.ToJsonString().Length > MaxAttributes)
                throw new InvalidDataException("UI metadata session attributes exceed 64 KiB");
        if (doc.ToJsonString().Length > MaxDocument) throw new InvalidDataException("UI metadata exceeds 16 MiB");
        return doc;
    }
    static void ValidateImportNodes(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var (_, value) in obj) ValidateImportNodes(value);
        else if (node is JsonArray array) foreach (var value in array) ValidateImportNodes(value);
    }
    void RequireWritable() { if (migrationError is not null) throw new InvalidOperationException(migrationError); }

    static string Field(JsonNode? value, string name)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrEmpty(s) || s.Length > MaxField)
            throw new ArgumentException($"Invalid {name}");
        return s;
    }

    static JsonObject Sessions(JsonObject doc) => doc["sessions"]!.AsObject();
    static JsonObject Groups(JsonObject doc) => doc["groups"]!.AsObject();
    static string? LegacyId(JsonObject doc, string project, string id)
    {
        var alias = doc["legacyGroups"]?[project]?[id];
        var mapped = (string?)alias?["groupId"];
        return mapped is not null && (string?)Groups(doc)[mapped]?["instanceId"] == (string?)alias?["instanceId"] ? mapped : null;
    }
    internal string? ResolveLegacyGroup(string project, string id) { lock (gate) return LegacyId(state, project, id); }
    // Only aliases recorded at the v1-to-v2 migration boundary may bind an old wait.
    // Old v2 documents without this marker have unknown provenance and fail closed.
    internal string? MigrationInstance(string project, string id)
    {
        lock (gate)
        {
            if ((bool?)state["migrationAliasesCaptured"] != true) return null;
            var alias = state["legacyGroups"]?[project]?[id];
            return (bool?)alias?["migration"] == true ? (string?)alias?["instanceId"] : null;
        }
    }
    internal string[] LegacyProjectsFor(string id)
    {
        lock (gate)
            return state["legacyGroups"] is JsonObject projects
                ? projects.Where(p => p.Value is JsonObject entries && entries.Any(e => LegacyId(state, p.Key, e.Key) == id))
                    .Select(p => p.Key).Order(StringComparer.Ordinal).ToArray()
                : [];
    }
    internal string? GroupForInstance(string instance)
    {
        lock (gate)
        {
            var matches = Groups(state).Where(x => (string?)x.Value?["instanceId"] == instance).Take(2).ToArray();
            return matches.Length == 1 ? matches[0].Key : null;
        }
    }
    internal string? InstanceForGroup(string id) { lock (gate) return (string?)Groups(state)[id]?["instanceId"]; }
    internal bool MemberOfInstance(string session, string instance)
    {
        lock (gate) return GroupForInstance(instance) is { } id && (string?)Sessions(state)[session]?[Group]?["groupId"] == id;
    }

    internal JsonObject LegacyAttributes(JsonObject attrs)
    {
        lock (gate)
        {
            var result = attrs.DeepClone().AsObject();
            if (result[Group] is not JsonObject group || (string?)group["groupId"] is not { } id) return result;
            if (state["legacyGroups"] is JsonObject projects)
                foreach (var (project, entries) in projects.OrderBy(x => x.Key, StringComparer.Ordinal))
                    foreach (var (oldId, _) in entries!.AsObject().OrderBy(x => x.Key, StringComparer.Ordinal))
                        if (LegacyId(state, project, oldId) == id)
                        { result[Group] = new JsonObject { ["projectKey"] = project, ["groupId"] = oldId }; return result; }
            result.Remove(Group);
            return result;
        }
    }

    internal JsonArray LegacyList(string project)
    {
        lock (gate)
        {
            var result = new JsonArray();
            if (state["legacyGroups"]?[project] is not JsonObject entries) return result;
            foreach (var (oldId, _) in entries.OrderBy(e => LegacyId(state, project, e.Key) is { } id ? (int?)Groups(state)[id]?["order"] ?? int.MaxValue : int.MaxValue))
                if (LegacyId(state, project, oldId) is { } id && Groups(state)[id] is JsonObject group)
                { var item = group.DeepClone().AsObject(); item["groupId"] = oldId; result.Add((JsonNode)item); }
            return result;
        }
    }

    internal bool LegacySet(string project, string oldId, string name)
    {
        RequireWritable();
        Field(JsonValue.Create(project), "projectKey"); Field(JsonValue.Create(oldId), "groupId"); Field(JsonValue.Create(name), "name");
        lock (gate)
        {
            var next = state.DeepClone().AsObject(); var groups = Groups(next);
            var id = LegacyId(next, project, oldId);
            if (id is not null)
            {
                if ((string?)groups[id]!["name"] == name) return false;
                groups[id]!["name"] = name;
            }
            else
            {
                if (next["legacyGroups"]?[project]?[oldId] is not null)
                    throw new ArgumentException("Deleted legacy group identity cannot be reused");
                id = oldId;
                if (groups.ContainsKey(id)) do { id = Guid.NewGuid().ToString("N"); } while (groups.ContainsKey(id));
                var instance = Guid.NewGuid().ToString("N");
                groups[id] = new JsonObject { ["name"] = name, ["instanceId"] = instance, ["order"] = groups.Count };
                next["legacyGroups"] ??= new JsonObject(); next["legacyGroups"]![project] ??= new JsonObject();
                next["legacyGroups"]![project]![oldId] = new JsonObject { ["groupId"] = id, ["instanceId"] = instance };
            }
            Commit(next); return true;
        }
    }

    static void Migrate(JsonObject doc)
    {
        var old = doc["projects"] as JsonObject ?? new JsonObject();
        var rows = new List<(string Project, string Id, string Name)>();
        foreach (var (project, value) in old)
            foreach (var (id, name) in value!.AsObject())
                rows.Add((project, id, Field(name, "name")));
        rows.Sort((a, b) => { var c = StringComparer.Ordinal.Compare(a.Name, b.Name); if (c != 0) return c; c = StringComparer.Ordinal.Compare(a.Project, b.Project); return c != 0 ? c : StringComparer.Ordinal.Compare(a.Id, b.Id); });
        var reserved = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var groups = new JsonObject(); var aliases = new JsonObject();
        int serial = 0;
        foreach (var row in rows)
        {
            var id = row.Id;
            if (groups.ContainsKey(id))
                do { id = ShortId(serial++); } while (reserved.Contains(id) || groups.ContainsKey(id));
            var instance = (string?)doc["groupInstances"]?[row.Project]?[row.Id] ?? Guid.NewGuid().ToString("N");
            if (!Guid.TryParseExact(instance, "N", out _) || instance != instance.ToLowerInvariant()) throw new InvalidDataException("Invalid group instance");
            groups[id] = new JsonObject { ["name"] = row.Name, ["instanceId"] = instance, ["order"] = groups.Count };
            aliases[row.Project] ??= new JsonObject(); aliases[row.Project]![row.Id] = new JsonObject { ["groupId"] = id, ["instanceId"] = instance, ["migration"] = true };
        }
        doc["groups"] = groups; doc["legacyGroups"] = aliases;
        foreach (var (_, value) in Sessions(doc))
            if (value is JsonObject attrs && attrs[Group] is JsonObject group)
            {
                var project = Field(group["projectKey"], "projectKey"); var id = Field(group["groupId"], "groupId");
                var mapped = LegacyId(doc, project, id) ?? throw new InvalidDataException("Unknown legacy group reference");
                attrs[Group] = new JsonObject { ["groupId"] = mapped };
            }
        doc.Remove("projects"); doc.Remove("groupInstances"); doc["version"] = 2; doc["migrationAliasesCaptured"] = true;
    }
    static string ShortId(int number)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
        var result = "";
        do { result = alphabet[number % alphabet.Length] + result; number /= alphabet.Length; } while (number > 0);
        return result;
    }
    static JsonObject Attributes(JsonObject doc, string id) => Sessions(doc)[id] is JsonObject a ? a.DeepClone().AsObject() : new();
    internal JsonObject Get(string id) { lock (gate) { var attrs = Attributes(state, id); if (migrationError is not null) attrs.Remove(Group); return attrs; } }

    internal void Remove(string id)
    {
        if (migrationError is not null) return;
        lock (gate)
        {
            if (!Sessions(state).ContainsKey(id)) return;
            var next = state.DeepClone().AsObject();
            Sessions(next).Remove(id);
            Commit(next);
        }
    }

    internal static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (key.Length > MaxField) throw new ArgumentException("Attribute key too long");
            if (value is null) target.Remove(key);
            else if (value is JsonObject obj)
            {
                var nested = target[key] is JsonObject existing ? existing.DeepClone().AsObject() : new JsonObject();
                Merge(nested, obj);
                target[key] = nested;
            }
            else target[key] = value.DeepClone();
        }
    }

    static void ValidateGroup(JsonObject doc, JsonObject attrs)
    {
        if (!attrs.TryGetPropertyValue(Group, out var value)) return;
        if (value is not JsonObject group || group.Count is < 1 or > 2 || (group.Count == 2 && !group.ContainsKey("projectKey"))) throw new ArgumentException("Invalid group reference");
        var id = Field(group["groupId"], "groupId");
        if (group["projectKey"] is not null)
        {
            var project = Field(group["projectKey"], "projectKey");
            if (doc["legacyGroups"]?[project]?[id] is not null) id = LegacyId(doc, project, id) ?? throw new ArgumentException("Legacy group no longer exists");
        }
        if (!Groups(doc).ContainsKey(id)) throw new ArgumentException("Group does not exist");
        attrs[Group] = new JsonObject { ["groupId"] = id };
    }

    void Commit(JsonObject next)
    {
        var text = next.ToJsonString();
        if (text.Length > MaxDocument) throw new ArgumentException("UI metadata too large");
        if (sqlite is null) WriteFile(path, text);
        else sqlite.Save(state, next);
        state = next;
    }

    internal JsonObject Patch(string id, JsonObject patch)
    {
        RequireWritable();
        Field(JsonValue.Create(id), "sessionId");
        lock (gate)
        {
            var attrs = Attributes(state, id);
            Merge(attrs, patch);
            ValidateGroup(state, attrs);
            if (attrs.ToJsonString().Length > MaxAttributes) throw new ArgumentException("Attributes too large");
            if (sqlite is not null && JsonNode.DeepEquals(Sessions(state)[id], attrs) && sqlite.IsCurrent()) return attrs;
            var next = state.DeepClone().AsObject();
            Sessions(next)[id] = attrs;
            Commit(next);
            return attrs.DeepClone().AsObject();
        }
    }

    internal void SetInitial(string id, JsonObject attributes)
    {
        RequireWritable();
        Field(JsonValue.Create(id), "sessionId");
        lock (gate)
        {
            var next = state.DeepClone().AsObject();
            var attrs = attributes.DeepClone().AsObject();
            ValidateGroup(next, attrs);
            if (attrs.ToJsonString().Length > MaxAttributes) throw new ArgumentException("Attributes too large");
            Sessions(next)[id] = attrs;
            Commit(next);
        }
    }

    internal JsonArray List(string project)
    {
        lock (gate)
        {
            var result = new JsonArray();
            foreach (var (id, value) in Groups(state).OrderBy(g => (int)g.Value!["order"]!))
            { var item = value!.DeepClone().AsObject(); item["groupId"] = id; result.Add((JsonNode)item); }
            return result;
        }
    }

    internal bool Set(string project, string id, string name)
    {
        RequireWritable();
        Field(JsonValue.Create(id), "groupId"); Field(JsonValue.Create(name), "name");
        lock (gate)
        {
            var next = state.DeepClone().AsObject();
            var groups = Groups(next);
            if (groups[id] is JsonObject existing) { if ((string?)existing["name"] == name) return false; existing["name"] = name; }
            else groups[id] = new JsonObject { ["name"] = name, ["instanceId"] = Guid.NewGuid().ToString("N"), ["order"] = groups.Count };
            Commit(next);
            return true;
        }
    }

    // A consent binding names this instance, not only its reusable public group key.
    // Creating the token and deleting the group use the same COW document.
    internal string? EnsureGroupInstance(string project, string id)
    {
        Field(JsonValue.Create(id), "groupId");
        lock (gate) return (string?)Groups(state)[LegacyId(state, project, id) ?? id]?["instanceId"];
    }

    internal bool IsCurrentGroupInstance(string project, string id, string instance)
    {
        lock (gate) return (string?)Groups(state)[LegacyId(state, project, id) ?? id]?["instanceId"] == instance;
    }

    internal List<string> Delete(string project, string id, out bool changed)
    {
        RequireWritable();
        Field(JsonValue.Create(id), "groupId");
        lock (gate)
        {
            var next = state.DeepClone().AsObject();
            var groups = Groups(next);
            changed = groups.Remove(id);
            var affected = new List<string>();
            if (!changed) return affected;
            var ordered = groups.OrderBy(g => (int)g.Value!["order"]!).ToArray();
            for (int i = 0; i < ordered.Length; i++) ordered[i].Value!["order"] = i;
            foreach (var (sid, value) in Sessions(next))
                if (value is JsonObject attrs && attrs[Group] is JsonObject group && (string?)group["groupId"] == id)
                { attrs.Remove(Group); affected.Add(sid); }
            Commit(next);
            return affected;
        }
    }

    internal bool Move(string id, string direction)
    {
        RequireWritable();
        Field(JsonValue.Create(id), "groupId");
        if (direction is not ("up" or "down")) throw new ArgumentException("Invalid direction");
        lock (gate)
        {
            var next = state.DeepClone().AsObject(); var groups = Groups(next);
            if (groups[id] is not JsonObject item) throw new ArgumentException("Group does not exist");
            var order = (int)item["order"]!; var target = order + (direction == "up" ? -1 : 1);
            if (target < 0 || target >= groups.Count) return false;
            var other = groups.Single(g => (int)g.Value!["order"]! == target).Value!;
            other["order"] = order; item["order"] = target; Commit(next); return true;
        }
    }
}
