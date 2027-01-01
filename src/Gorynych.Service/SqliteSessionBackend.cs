using Gorynych.Acp;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Persistence only. SessionStore owns the state machine and its in-process ordering.
internal sealed partial class SqliteSessionBackend(string path)
{
    readonly Lock writeGate = new();
    volatile bool uncertain;
    internal Action? AfterCommitForTests { get; set; }
    internal Func<string?>? ReadMarkerForTests { get; set; }

    internal void EnsureCertain()
    {
        if (uncertain) throw new IOException("SQLite sessions commit outcome is uncertain; restart the service to recover");
    }

    internal static bool HasImportMarker(string path) => DomainImport.HasMarker(path, "sessions");

    // Called with the conductor's migration/host gate held, before accepting requests.
    internal static SqliteSessionBackend Import(string database, string source, Action? afterCommit = null, Action? beforeCommit = null, Action? afterPrepare = null)
    {
        using var db = StorageDatabase.Open(database);
        // Parse and validate the legacy file before taking SQLite's single-writer lock.
        // Recheck the marker in the transaction in case another importer finished first.
        var marked = Convert.ToInt64(StorageDatabase.Scalar(db, "SELECT count(*) FROM storage_imports WHERE domain='sessions'")) != 0;
        (string? Hash, List<SessionRecord> Records)? prepared = marked ? null : PrepareImport(source);
        afterPrepare?.Invoke();
        string? expectedHash;
        using (var transaction = db.BeginTransaction(deferred: false))
        {
            using var lookup = db.CreateCommand(); lookup.Transaction = transaction;
            lookup.CommandText = "SELECT source_sha256 FROM storage_imports WHERE domain='sessions'";
            using var row = lookup.ExecuteReader();
            if (row.Read())
            {
                expectedHash = row.IsDBNull(0) ? null : row.GetString(0);
                row.Close();
            }
            else
            {
                row.Close();
                if (Convert.ToInt64(StorageDatabase.Scalar(db, "SELECT count(*) FROM sessions", transaction)) != 0)
                    throw new InvalidDataException("Sessions exist without an import marker");
                if (prepared is null) throw new InvalidDataException("Sessions import marker disappeared during startup");
                expectedHash = prepared.Value.Hash;
                foreach (var record in prepared.Value.Records)
                {
                    record.SpawnAssignment?.Remove("continuation");
                    Put(db, transaction, record, importing: true);
                }
                using var insert = db.CreateCommand(); insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO storage_imports(domain,source_name,source_sha256,generation) VALUES('sessions',$name,$hash,$generation)";
                insert.Parameters.AddWithValue("$name", Path.GetFileName(source));
                insert.Parameters.AddWithValue("$hash", (object?)expectedHash ?? DBNull.Value);
                insert.Parameters.AddWithValue("$generation", Guid.NewGuid().ToString("N"));
                insert.ExecuteNonQuery();
            }
            beforeCommit?.Invoke();
            transaction.Commit();
        }
        afterCommit?.Invoke();
        FinishImport(source, expectedHash);
        return new SqliteSessionBackend(database);
    }

    internal static (string? Hash, List<SessionRecord> Records) PrepareImport(string source)
    {
        byte[]? bytes;
        try { bytes = File.ReadAllBytes(source); } catch (FileNotFoundException) { bytes = null; }
        if (File.Exists(source + ".migrated")) throw new IOException("Sessions migration backup already exists without an import marker");
        if (bytes is null) return (null, []);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var root = JsonNode.Parse(text)?.AsArray() ?? throw new InvalidDataException("Invalid sessions document");
        ValidateJson(root);
        var records = JsonSerializer.Deserialize(text, ServiceJsonContext.Default.ListSessionRecord)
            ?? throw new InvalidDataException("Invalid sessions document");
        var ids = new HashSet<string>(StringComparer.Ordinal); var assignmentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record is null || string.IsNullOrEmpty(record.SessionId) || !ids.Add(record.SessionId))
                throw new InvalidDataException("Invalid or duplicate session ID");
            if (record.SpawnAssignment is { } assignment)
            {
                var id = (string?)assignment["assignmentId"];
                if (string.IsNullOrWhiteSpace(id) || !assignmentIds.Add(id))
                    throw new InvalidDataException("Invalid or duplicate spawn assignment ID");
            }
        }
        return (hash, records);
    }

    static void ValidateJson(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var pair in obj) ValidateJson(pair.Value);
        else if (node is JsonArray array) foreach (var value in array) ValidateJson(value);
    }

    static void FinishImport(string source, string? hash)
    {
        var backup = source + ".migrated";
        if (hash is null)
        {
            if (File.Exists(source) || File.Exists(backup)) throw new IOException("Unexpected sessions file after empty import");
            return;
        }
        if (File.Exists(backup))
        {
            if (File.Exists(source) || !Matches(backup, hash)) throw new IOException("Sessions migration backup conflicts with import marker");
            return;
        }
        if (!File.Exists(source) || !Matches(source, hash)) throw new IOException("Sessions source differs from import marker");
        File.Move(source, backup, overwrite: false);
    }

    static bool Matches(string path, string hash) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) == hash;

    internal List<SessionRecord> ReadAll(string? sessionId = null, bool readOnly = false)
    {
        using var timing = new StorageTiming("sessions.read");
        try
        {
            var db = readOnly ? StorageDatabase.OpenReadOnly(path, timing: timing) : StorageDatabase.Open(path, timing: timing);
            using var tx = db.BeginTransaction(deferred: true); timing.Mark("begin");
            var records = new List<SessionRecord>();
            using (var command = db.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = sessionId is null ? "SELECT record_json FROM sessions ORDER BY rowid" :
                    "SELECT record_json FROM sessions WHERE session_id=$id";
                if (sessionId is not null) command.Parameters.AddWithValue("$id", sessionId);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    records.Add(JsonSerializer.Deserialize(reader.GetString(0), ServiceJsonContext.Default.SessionRecord)
                        ?? throw new InvalidDataException("Invalid SQLite session record"));
            }
            foreach (var record in records)
            {
                using var assignment = db.CreateCommand(); assignment.Transaction = tx;
                assignment.CommandText = "SELECT assignment_id, payload_json FROM spawn_assignments WHERE child_id=$child";
                assignment.Parameters.AddWithValue("$child", record.SessionId);
                using var reader = assignment.ExecuteReader();
                if (!reader.Read()) continue;
                var id = reader.GetString(0);
                var payload = JsonNode.Parse(reader.GetString(1))?.AsObject() ?? throw new InvalidDataException("Invalid spawn assignment");
                reader.Close();
                var operations = new JsonObject();
                using var ops = db.CreateCommand(); ops.Transaction = tx;
                ops.CommandText = "SELECT operation_id, receipt_json FROM assignment_operations WHERE source='spawn' AND assignment_id=$id ORDER BY expected_revision,operation_id";
                ops.Parameters.AddWithValue("$id", id);
                using var rows = ops.ExecuteReader();
                while (rows.Read()) operations.Add(rows.GetString(0), JsonNode.Parse(rows.GetString(1)));
                if (payload["operations"] is JsonObject) payload["operations"] = operations;
                record.SpawnAssignment = payload;
            }
            timing.Mark("work"); tx.Commit(); timing.Mark("commit");
            return records.OrderBy(record => record.CreatedAt).ToList();
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    internal void Write(IEnumerable<SessionRecord> records, IEnumerable<string> deleted, SpawnOrigin? origin = null, bool enrich = false)
    {
        lock (writeGate)
        {
            using var timing = new StorageTiming("sessions.write");
            try
            {
                EnsureCertain();
                string? before = null;
                var writeId = Guid.NewGuid().ToString("N");
                var commitAttempted = false;
                try
                {
                    var db = StorageDatabase.Open(path, timing: timing);
                    using var tx = db.BeginTransaction(deferred: false); timing.Mark("begin");
                    before = StorageDatabase.Scalar(db, "SELECT write_id FROM sessions_commit_marker WHERE id=1", tx) as string;
                    foreach (var id in deleted) Delete(db, tx, id);
                    foreach (var record in records) Put(db, tx, record);
                    if (origin is not null) PutOrigin(db, tx, origin, enrich);
                    using (var marker = db.CreateCommand())
                    {
                        marker.Transaction = tx;
                        marker.CommandText = "INSERT INTO sessions_commit_marker(id,write_id) VALUES(1,$id) ON CONFLICT(id) DO UPDATE SET write_id=excluded.write_id";
                        marker.Parameters.AddWithValue("$id", writeId); marker.ExecuteNonQuery();
                    }
                    commitAttempted = true;
                    timing.Mark("work"); tx.Commit(); timing.Mark("commit");
                    AfterCommitForTests?.Invoke();
                    return;
                }
                catch (Exception error) when (error is SqliteException or IOException or InvalidOperationException)
                {
                    timing.Failed(error); timing.Close();
                    if (!commitAttempted) throw new IOException("SQLite sessions could not be saved", error);
                    string? observed;
                    try
                    {
                        if (ReadMarkerForTests is not null) observed = ReadMarkerForTests();
                        else
                        {
                            using var verify = StorageDatabase.Open(path);
                            observed = StorageDatabase.Scalar(verify, "SELECT write_id FROM sessions_commit_marker WHERE id=1") as string;
                        }
                    }
                    catch (Exception check) when (check is SqliteException or IOException or InvalidOperationException)
                    {
                        uncertain = true;
                        throw new IOException("SQLite sessions commit outcome is uncertain; restart the service to recover", check);
                    }
                    if (observed == writeId) return;
                    if (observed == before) throw new IOException("SQLite sessions transaction did not commit", error);
                    uncertain = true;
                    throw new IOException("SQLite sessions commit outcome is uncertain; restart the service to recover", error);
                }
            }
            catch (Exception error) { timing.Failed(error); throw; }
        }
    }

    internal static void Put(SqliteConnection db, SqliteTransaction tx, SessionRecord record, bool importing = false)
    {
        var json = JsonSerializer.SerializeToNode(record, ServiceJsonContext.Default.SessionRecord)!.AsObject();
        json.Remove("spawnAssignment");
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sessions(session_id,agent,created_at,updated_at,parent_id,draft,deleted,archived,record_json)
                VALUES ($id,$agent,$created,$updated,$parent,$draft,$deleted,$archived,$json)
                """ + (importing ? "" : "\n" + """
                ON CONFLICT(session_id) DO UPDATE SET agent=excluded.agent,created_at=excluded.created_at,
                    updated_at=excluded.updated_at,parent_id=excluded.parent_id,draft=excluded.draft,
                    deleted=excluded.deleted,archived=excluded.archived,record_json=excluded.record_json
                """);
            cmd.Parameters.AddWithValue("$id", record.SessionId);
            cmd.Parameters.AddWithValue("$agent", record.Agent);
            cmd.Parameters.AddWithValue("$created", record.CreatedAt.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$updated", record.UpdatedAt.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$parent", (object?)record.ParentSessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$draft", record.Draft ? 1 : 0);
            cmd.Parameters.AddWithValue("$deleted", record.Deleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$archived", record.Archived ? 1 : 0);
            cmd.Parameters.AddWithValue("$json", json.ToJsonString(AcpJson.TextOptions));
            // The commit marker alone cannot confirm a skipped checkpoint row.
            if (cmd.ExecuteNonQuery() != 1 && record.JournalCheckpoint is not null)
                throw new IOException("Session checkpoint was not saved");
        }
        var state = record.SpawnAssignment;
        string? existing;
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx; cmd.CommandText = "SELECT assignment_id FROM spawn_assignments WHERE child_id=$child";
            cmd.Parameters.AddWithValue("$child", record.SessionId);
            existing = cmd.ExecuteScalar() as string;
        }
        var id = (string?)state?["assignmentId"];
        if (existing is not null && existing != id) DeleteAssignment(db, tx, existing);
        if (state is null) return;
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Spawn assignment has no identity");
        var operations = state["operations"] as JsonObject ?? new JsonObject();
        var payload = state.DeepClone().AsObject();
        // An empty object marks the normalized map. Older snapshots may omit it entirely.
        if (state["operations"] is JsonObject) payload["operations"] = new JsonObject();
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO spawn_assignments(assignment_id,child_id,parent_id,generation,status,delivery,revision,payload_json)
                VALUES($id,$child,$parent,$generation,$status,$delivery,$revision,$payload)
                """ + (importing ? "" : "\n" + """
                ON CONFLICT(assignment_id) DO UPDATE SET child_id=excluded.child_id,parent_id=excluded.parent_id,
                  generation=excluded.generation,status=excluded.status,delivery=excluded.delivery,
                  revision=excluded.revision,payload_json=excluded.payload_json
                """);
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$child", record.SessionId);
            cmd.Parameters.AddWithValue("$parent", (object?)(string?)state["parent"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$generation", (object?)(string?)state["generation"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", (object?)(string?)state["status"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$delivery", (object?)(string?)state["delivery"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$revision", (object?)(long?)state["revision"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$payload", payload.ToJsonString(AcpJson.TextOptions)); cmd.ExecuteNonQuery();
        }
        var prior = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx; cmd.CommandText = "SELECT operation_id FROM assignment_operations WHERE source='spawn' AND assignment_id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader(); while (reader.Read()) prior.Add(reader.GetString(0));
        }
        foreach (var (key, value) in operations)
        {
            var receipt = value?.AsObject() ?? throw new InvalidDataException("Invalid assignment receipt");
            prior.Remove(key);
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO assignment_operations(source,assignment_id,operation_id,generation,expected_revision,receipt_json)
                VALUES('spawn',$id,$op,$generation,$revision,$json)
                """ + (importing ? "" : "\n" + """
                ON CONFLICT(source,assignment_id,operation_id) DO UPDATE SET generation=excluded.generation,
                    expected_revision=excluded.expected_revision,receipt_json=excluded.receipt_json
                WHERE receipt_json != excluded.receipt_json OR generation IS NOT excluded.generation
                """);
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$op", key);
            cmd.Parameters.AddWithValue("$generation", (object?)(string?)receipt["generation"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$revision", (long?)receipt["expectedRevision"] ?? throw new InvalidDataException("Receipt revision is missing"));
            cmd.Parameters.AddWithValue("$json", receipt.ToJsonString(AcpJson.TextOptions)); cmd.ExecuteNonQuery();
        }
        foreach (var key in prior)
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM assignment_operations WHERE source='spawn' AND assignment_id=$id AND operation_id=$op";
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$op", key); cmd.ExecuteNonQuery();
        }
    }

    static void DeleteAssignment(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "DELETE FROM assignment_operations WHERE source='spawn' AND assignment_id=$id; DELETE FROM spawn_assignments WHERE assignment_id=$id";
        command.Parameters.AddWithValue("$id", id); command.ExecuteNonQuery();
    }

    static void Delete(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx; command.CommandText = "SELECT assignment_id FROM spawn_assignments WHERE child_id=$id";
            command.Parameters.AddWithValue("$id", id);
            if (command.ExecuteScalar() is string assignment) DeleteAssignment(db, tx, assignment);
        }
        using var delete = db.CreateCommand(); delete.Transaction = tx;
        delete.CommandText = "DELETE FROM sessions WHERE session_id=$id";
        delete.Parameters.AddWithValue("$id", id); delete.ExecuteNonQuery();
    }
}
