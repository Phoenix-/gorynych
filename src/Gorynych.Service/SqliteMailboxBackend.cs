using Gorynych.Acp;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// The conductor owns mailbox writes. The write identity detects stale snapshots and resolves
// an uncertain COMMIT on a fresh connection without publishing an uncommitted in-memory state.
internal sealed class SqliteMailboxBackend(string path, TimeProvider? clock = null)
{
    readonly TimeProvider clock = clock ?? TimeProvider.System;
    string? writeId;
    bool uncertain;
    internal Action? BeforeCommitForTests { get; set; }
    internal Action? BeforeHoldNoticeCommitForTests { get; set; }
    internal Action? AfterCommitForTests { get; set; }
    internal Func<string?>? ReadCommitIdentityForTests { get; set; }

    internal void EnsureCertain()
    {
        if (uncertain) throw new IOException("Mailbox commit outcome is unknown; restart to recover");
    }
    internal void Invalidate() => uncertain = true;

    internal JsonObject Load()
    {
        using var db = StorageDatabase.Open(path);
        using var tx = db.BeginTransaction(deferred: true);
        using var state = db.CreateCommand(); state.Transaction = tx;
        state.CommandText = "SELECT next_sequence,trimmed_through,peer_incarnation,write_id FROM mailbox_state WHERE id=1";
        using var reader = state.ExecuteReader();
        var root = new JsonObject();
        if (reader.Read())
        {
            root["next"] = reader.GetInt64(0); root["trimmedThrough"] = reader.GetInt64(1);
            if (!reader.IsDBNull(2)) root["peerMailboxIncarnation"] = reader.GetString(2);
            writeId = reader.GetString(3);
        }
        else { root["next"] = 0L; root["trimmedThrough"] = 0L; writeId = null; }
        reader.Close();
        root["entries"] = ReadEntries(db, tx);
        root["assignments"] = ReadMap(db, tx, "mailbox_assignments", "assignment_id");
        root["machineReceipts"] = ReadMap(db, tx, "machine_receipts", "key");
        root["machineOutbounds"] = ReadMap(db, tx, "machine_outbounds", "key");
        root["holdNoticeLedger"] = ReadMap(db, tx, "hold_notice_ledger", "key");
        using var operations = db.CreateCommand(); operations.Transaction = tx;
        operations.CommandText = "SELECT assignment_id,operation_id,receipt_json FROM assignment_operations WHERE source='delegation' ORDER BY expected_revision,operation_id";
        using var rows = operations.ExecuteReader();
        while (rows.Read())
        {
            var assignment = root["assignments"]![rows.GetString(0)]?.AsObject() ?? throw new InvalidDataException("Orphan mailbox assignment operation");
            (assignment["operations"] ??= new JsonObject()).AsObject()[rows.GetString(1)] = JsonNode.Parse(rows.GetString(2));
        }
        rows.Close(); tx.Commit(); return root;
    }

    static JsonArray ReadEntries(SqliteConnection db, SqliteTransaction tx)
    {
        var result = new JsonArray(); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT payload_json FROM mailbox_entries ORDER BY sequence";
        using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Add(JsonNode.Parse(reader.GetString(0)));
        return result;
    }

    static JsonObject ReadMap(SqliteConnection db, SqliteTransaction tx, string table, string key)
    {
        var result = new JsonObject(); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {key},payload_json FROM {table}";
        using var reader = cmd.ExecuteReader(); while (reader.Read()) result[reader.GetString(0)] = JsonNode.Parse(reader.GetString(1));
        return result;
    }

    internal bool IsCurrent()
    {
        if (uncertain) return false;
        using var db = StorageDatabase.Open(path);
        return (StorageDatabase.Scalar(db, "SELECT write_id FROM mailbox_state WHERE id=1") as string) == writeId;
    }

    internal Dictionary<string, (long Bytes, DateTimeOffset? Terminal)> ReadAccounting()
    {
        using var db = StorageDatabase.Open(path); using var command = db.CreateCommand();
        command.CommandText = "SELECT message_id,logical_bytes,terminal_at FROM mailbox_entries";
        var result = new Dictionary<string, (long, DateTimeOffset?)>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0), (reader.GetInt64(1), reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture)));
        return result;
    }

    internal IReadOnlyList<JsonObject> ReadRecipient(string recipient, long after, int limit, bool pendingOnly)
    {
        EnsureCertain();
        using var db = StorageDatabase.Open(path); using var cmd = db.CreateCommand();
        cmd.CommandText = pendingOnly
            ? "SELECT payload_json FROM mailbox_entries WHERE recipient=$recipient AND sequence>$after AND delivered=0 ORDER BY sequence LIMIT $limit"
            : "SELECT payload_json FROM mailbox_entries WHERE recipient=$recipient AND sequence>$after ORDER BY sequence LIMIT $limit";
        cmd.Parameters.AddWithValue("$recipient", recipient); cmd.Parameters.AddWithValue("$after", after); cmd.Parameters.AddWithValue("$limit", limit);
        var result = new List<JsonObject>(); using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(JsonNode.Parse(reader.GetString(0))?.AsObject() ?? throw new InvalidDataException("Invalid mailbox entry"));
        return result;
    }

    internal void Save(JsonObject before, JsonObject after, Action<SqliteConnection, SqliteTransaction>? beforeCommit = null)
    {
        using var timing = new StorageTiming("mailbox.save");
        try
        {
            if (uncertain) throw new IOException("Mailbox commit outcome is unknown; restart to recover");
            var candidate = Guid.NewGuid().ToString("N");
            var db = StorageDatabase.Open(path, timing: timing);
            using var tx = db.BeginTransaction(deferred: false); timing.Mark("begin");
            var current = StorageDatabase.Scalar(db, "SELECT write_id FROM mailbox_state WHERE id=1", tx) as string;
            if (current != writeId) throw new InvalidOperationException("Mailbox state changed outside this store; restart to reload");
            SyncEntries(db, tx, before["entries"]!.AsArray(), after["entries"]!.AsArray(), clock.GetUtcNow());
            SyncAssignments(db, tx, before["assignments"]!.AsObject(), after["assignments"]!.AsObject());
            SyncMap(db, tx, "machine_receipts", before["machineReceipts"]!.AsObject(), after["machineReceipts"]!.AsObject());
            SyncMap(db, tx, "machine_outbounds", before["machineOutbounds"]!.AsObject(), after["machineOutbounds"]!.AsObject());
            SyncMap(db, tx, "hold_notice_ledger", before["holdNoticeLedger"]!.AsObject(), after["holdNoticeLedger"]!.AsObject());
            using (var state = db.CreateCommand())
            {
                state.Transaction = tx;
                state.CommandText = "INSERT INTO mailbox_state VALUES(1,$next,$trim,$peer,$write) ON CONFLICT(id) DO UPDATE SET next_sequence=excluded.next_sequence,trimmed_through=excluded.trimmed_through,peer_incarnation=excluded.peer_incarnation,write_id=excluded.write_id";
                state.Parameters.AddWithValue("$next", (long)after["next"]!); state.Parameters.AddWithValue("$trim", (long)after["trimmedThrough"]!);
                state.Parameters.AddWithValue("$peer", (object?)(string?)after["peerMailboxIncarnation"] ?? DBNull.Value);
                state.Parameters.AddWithValue("$write", candidate); state.ExecuteNonQuery();
            }
            beforeCommit?.Invoke(db, tx);
            if (BeforeHoldNoticeCommitForTests is { } inject && after["holdNoticeLedger"]!.AsObject().Count != 0) inject();
            BeforeCommitForTests?.Invoke();
            try { timing.Mark("work"); tx.Commit(); timing.Mark("commit"); AfterCommitForTests?.Invoke(); writeId = candidate; }
            catch (Exception error)
            {
                timing.Failed(error);
                // End the old transaction/connection before asking SQLite which commit survived.
                uncertain = true;
                try
                {
                    tx.Dispose(); timing.Close();
                    string? observed;
                    if (ReadCommitIdentityForTests is not null) observed = ReadCommitIdentityForTests();
                    else
                    {
                        using var fresh = StorageDatabase.Open(path);
                        observed = StorageDatabase.Scalar(fresh, "SELECT write_id FROM mailbox_state WHERE id=1") as string;
                    }
                    if (observed == candidate) { writeId = candidate; uncertain = false; return; }
                    if (observed == writeId) uncertain = false;
                }
                catch { }
                throw;
            }
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    static void SyncEntries(SqliteConnection db, SqliteTransaction tx, JsonArray before, JsonArray after, DateTimeOffset nowUtc)
    {
        var old = before.OfType<JsonObject>().ToDictionary(e => (string)e["id"]!, StringComparer.Ordinal);
        var now = after.OfType<JsonObject>().ToDictionary(e => (string)e["id"]!, StringComparer.Ordinal);
        foreach (var id in old.Keys.Except(now.Keys, StringComparer.Ordinal)) Delete(db, tx, "mailbox_entries", "message_id", id);
        foreach (var (id, row) in now)
        {
            if (old.TryGetValue(id, out var previous) && JsonNode.DeepEquals(previous, row)) continue;
            var json = row.ToJsonString(AcpJson.TextOptions); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO mailbox_entries VALUES($seq,$id,$sender,$recipient,$delivered,$bytes,$json,$now,$terminal) ON CONFLICT(message_id) DO UPDATE SET sequence=excluded.sequence,sender=excluded.sender,recipient=excluded.recipient,delivered=excluded.delivered,logical_bytes=excluded.logical_bytes,payload_json=excluded.payload_json,terminal_at=CASE WHEN excluded.terminal_at IS NULL THEN NULL ELSE coalesce(mailbox_entries.terminal_at,excluded.terminal_at) END";
            cmd.Parameters.AddWithValue("$seq", (long)row["sequence"]!); cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$sender", (string)row["sender"]!); cmd.Parameters.AddWithValue("$recipient", (string)row["recipient"]!);
            cmd.Parameters.AddWithValue("$delivered", (bool?)row["delivered"] == true ? 1 : 0);
            cmd.Parameters.AddWithValue("$bytes", Encoding.UTF8.GetByteCount(json)); cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$now", nowUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$terminal", MailboxStore.PeerTurnEvictable(row) ? nowUtc.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    static void SyncAssignments(SqliteConnection db, SqliteTransaction tx, JsonObject before, JsonObject after)
    {
        foreach (var id in before.Select(p => p.Key).Except(after.Select(p => p.Key), StringComparer.Ordinal))
        {
            Delete(db, tx, "mailbox_assignments", "assignment_id", id);
            DeleteOperations(db, tx, id);
        }
        foreach (var (id, value) in after)
        {
            if (JsonNode.DeepEquals(before[id], value)) continue;
            var row = value!.AsObject(); var payload = row.DeepClone().AsObject(); var operations = payload["operations"] as JsonObject;
            if (operations is not null) payload["operations"] = new JsonObject();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO mailbox_assignments VALUES($id,$parent,$child,$generation,$status,$delivery,$revision,$sequence,$fingerprint,$json) ON CONFLICT(assignment_id) DO UPDATE SET parent_id=excluded.parent_id,child_id=excluded.child_id,generation=excluded.generation,status=excluded.status,delivery=excluded.delivery,revision=excluded.revision,sequence=excluded.sequence,fingerprint=excluded.fingerprint,payload_json=excluded.payload_json";
            cmd.Parameters.AddWithValue("$id", id);
            foreach (var field in new[] { "parent", "child", "generation", "status", "delivery", "fingerprint" }) cmd.Parameters.AddWithValue("$" + field, (object?)(string?)row[field] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$revision", (object?)(long?)row["revision"] ?? DBNull.Value); cmd.Parameters.AddWithValue("$sequence", (object?)(long?)row["sequence"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$json", payload.ToJsonString(AcpJson.TextOptions)); cmd.ExecuteNonQuery();
            DeleteOperations(db, tx, id);
            if (operations is null) continue;
            foreach (var (op, receipt) in operations)
            {
                using var insert = db.CreateCommand(); insert.Transaction = tx;
                insert.CommandText = "INSERT INTO assignment_operations VALUES('delegation',$id,$op,$generation,$revision,$json)";
                insert.Parameters.AddWithValue("$id", id); insert.Parameters.AddWithValue("$op", op);
                insert.Parameters.AddWithValue("$generation", (object?)(string?)receipt?["generation"] ?? DBNull.Value);
                insert.Parameters.AddWithValue("$revision", (long?)receipt?["expectedRevision"] ?? throw new InvalidDataException("Assignment operation has no revision"));
                insert.Parameters.AddWithValue("$json", receipt!.ToJsonString(AcpJson.TextOptions)); insert.ExecuteNonQuery();
            }
        }
    }

    static void DeleteOperations(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM assignment_operations WHERE source='delegation' AND assignment_id=$id";
        cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
    }

    static void SyncMap(SqliteConnection db, SqliteTransaction tx, string table, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(p => p.Key).Except(after.Select(p => p.Key), StringComparer.Ordinal)) Delete(db, tx, table, "key", key);
        foreach (var (key, value) in after)
        {
            if (JsonNode.DeepEquals(before[key], value)) continue;
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = table == "hold_notice_ledger"
                ? $"INSERT INTO {table}(key,payload_json) VALUES($key,$json) ON CONFLICT(key) DO UPDATE SET payload_json=excluded.payload_json"
                : $"INSERT INTO {table}(key,peer,payload_json) VALUES($key,$peer,$json) ON CONFLICT(key) DO UPDATE SET peer=excluded.peer,payload_json=excluded.payload_json";
            cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$json", value?.ToJsonString(AcpJson.TextOptions) ?? "null");
            if (table != "hold_notice_ledger") cmd.Parameters.AddWithValue("$peer", (object?)(string?)value?["machine"] ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    static void Delete(SqliteConnection db, SqliteTransaction tx, string table, string column, string key)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = $"DELETE FROM {table} WHERE {column}=$key";
        cmd.Parameters.AddWithValue("$key", key); cmd.ExecuteNonQuery();
    }
}
