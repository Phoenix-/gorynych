using Gorynych.Acp;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed class SqliteUiMetadataBackend(string path)
{
    string? writeId;
    bool uncertain;
    internal Action? BeforeCommitForTests { get; set; }

    internal void EnsureCertain()
    {
        if (uncertain) throw new IOException("UI metadata commit outcome is unknown; restart to recover");
    }

    internal bool IsCurrent()
    {
        EnsureCertain();
        using var db = StorageDatabase.Open(path);
        return (StorageDatabase.Scalar(db, "SELECT write_id FROM ui_state WHERE id=1") as string) == writeId;
    }

    internal JsonObject Load()
    {
        using var db = StorageDatabase.Open(path); using var tx = db.BeginTransaction(deferred: true);
        using var state = db.CreateCommand(); state.Transaction = tx;
        state.CommandText = "SELECT payload_json,write_id FROM ui_state WHERE id=1";
        using var reader = state.ExecuteReader();
        JsonObject doc;
        if (reader.Read()) { doc = JsonNode.Parse(reader.GetString(0))!.AsObject(); writeId = reader.GetString(1); }
        else { doc = new JsonObject { ["version"] = 2, ["migrationAliasesCaptured"] = true }; writeId = null; }
        reader.Close();
        doc["sessions"] = ReadMap(db, tx, "ui_sessions", "session_id");
        doc["groups"] = ReadMap(db, tx, "ui_groups", "group_id");
        var projects = doc["legacyGroups"] as JsonObject ?? new JsonObject();
        if (projects.Parent is null) doc["legacyGroups"] = projects;
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT project,legacy_id,payload_json FROM ui_legacy_aliases ORDER BY project,legacy_id";
        using var aliases = cmd.ExecuteReader();
        while (aliases.Read())
        {
            var project = aliases.GetString(0); projects[project] ??= new JsonObject();
            projects[project]![aliases.GetString(1)] = JsonNode.Parse(aliases.GetString(2));
        }
        aliases.Close(); tx.Commit(); return doc;
    }

    static JsonObject ReadMap(SqliteConnection db, SqliteTransaction tx, string table, string key)
    {
        var result = new JsonObject(); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {key},payload_json FROM {table}";
        using var rows = cmd.ExecuteReader(); while (rows.Read()) result[rows.GetString(0)] = JsonNode.Parse(rows.GetString(1));
        return result;
    }

    internal void Save(JsonObject before, JsonObject after, Action<SqliteConnection, SqliteTransaction>? beforeCommit = null)
    {
        using var timing = new StorageTiming("ui.save");
        try
        {
            if (uncertain) throw new IOException("UI metadata commit outcome is unknown; restart to recover");
            var candidate = Guid.NewGuid().ToString("N");
            var db = StorageDatabase.Open(path, timing: timing); using var tx = db.BeginTransaction(deferred: false); timing.Mark("begin");
            if ((StorageDatabase.Scalar(db, "SELECT write_id FROM ui_state WHERE id=1", tx) as string) != writeId)
                throw new InvalidOperationException("UI metadata changed outside this store; restart to reload");
            SyncMap(db, tx, "ui_sessions", "session_id", before["sessions"]!.AsObject(), after["sessions"]!.AsObject());
            SyncMap(db, tx, "ui_groups", "group_id", before["groups"]!.AsObject(), after["groups"]!.AsObject());
            var oldAliases = before["legacyGroups"] as JsonObject ?? new JsonObject();
            var newAliases = after["legacyGroups"] as JsonObject ?? new JsonObject();
            foreach (var project in oldAliases.Select(p => p.Key).Union(newAliases.Select(p => p.Key), StringComparer.Ordinal))
                SyncAliases(db, tx, project, oldAliases[project] as JsonObject ?? new JsonObject(), newAliases[project] as JsonObject ?? new JsonObject());
            var header = after.DeepClone().AsObject(); header.Remove("sessions"); header.Remove("groups");
            var projectNames = new JsonObject(); foreach (var (project, _) in newAliases) projectNames[project] = new JsonObject();
            header["legacyGroups"] = projectNames;
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx; cmd.CommandText = "INSERT INTO ui_state VALUES(1,$json,$write) ON CONFLICT(id) DO UPDATE SET payload_json=excluded.payload_json,write_id=excluded.write_id";
                cmd.Parameters.AddWithValue("$json", header.ToJsonString(AcpJson.TextOptions)); cmd.Parameters.AddWithValue("$write", candidate); cmd.ExecuteNonQuery();
            }
            beforeCommit?.Invoke(db, tx); BeforeCommitForTests?.Invoke();
            try { timing.Mark("work"); tx.Commit(); timing.Mark("commit"); writeId = candidate; }
            catch (Exception error)
            {
                timing.Failed(error);
                uncertain = true;
                try
                {
                    tx.Dispose(); timing.Close(); using var fresh = StorageDatabase.Open(path);
                    var observed = StorageDatabase.Scalar(fresh, "SELECT write_id FROM ui_state WHERE id=1") as string;
                    if (observed == candidate) { writeId = candidate; uncertain = false; return; }
                    if (observed == writeId) uncertain = false;
                }
                catch { }
                throw;
            }
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    static void SyncMap(SqliteConnection db, SqliteTransaction tx, string table, string column, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(p => p.Key).Except(after.Select(p => p.Key), StringComparer.Ordinal))
        {
            using var del = db.CreateCommand(); del.Transaction = tx; del.CommandText = $"DELETE FROM {table} WHERE {column}=$id";
            del.Parameters.AddWithValue("$id", key); del.ExecuteNonQuery();
        }
        foreach (var (key, value) in after)
        {
            if (before.ContainsKey(key) && JsonNode.DeepEquals(before[key], value)) continue;
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = table == "ui_groups"
                ? "INSERT INTO ui_groups VALUES($id,$instance,$json) ON CONFLICT(group_id) DO UPDATE SET instance_id=excluded.instance_id,payload_json=excluded.payload_json"
                : "INSERT INTO ui_sessions VALUES($id,$json) ON CONFLICT(session_id) DO UPDATE SET payload_json=excluded.payload_json";
            cmd.Parameters.AddWithValue("$id", key); cmd.Parameters.AddWithValue("$json", value?.ToJsonString(AcpJson.TextOptions) ?? "null");
            if (table == "ui_groups") cmd.Parameters.AddWithValue("$instance", (object?)(string?)value?["instanceId"] ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    static void SyncAliases(SqliteConnection db, SqliteTransaction tx, string project, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(p => p.Key).Except(after.Select(p => p.Key), StringComparer.Ordinal))
        {
            using var del = db.CreateCommand(); del.Transaction = tx;
            del.CommandText = "DELETE FROM ui_legacy_aliases WHERE project=$project AND legacy_id=$id";
            del.Parameters.AddWithValue("$project", project); del.Parameters.AddWithValue("$id", key); del.ExecuteNonQuery();
        }
        foreach (var (key, value) in after)
        {
            if (before.ContainsKey(key) && JsonNode.DeepEquals(before[key], value)) continue;
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO ui_legacy_aliases VALUES($project,$id,$json) ON CONFLICT(project,legacy_id) DO UPDATE SET payload_json=excluded.payload_json";
            cmd.Parameters.AddWithValue("$project", project); cmd.Parameters.AddWithValue("$id", key);
            cmd.Parameters.AddWithValue("$json", value?.ToJsonString(AcpJson.TextOptions) ?? "null"); cmd.ExecuteNonQuery();
        }
    }
}
