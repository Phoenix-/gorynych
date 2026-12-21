using Gorynych.Acp;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// ReportStore's existing cross-process lease surrounds each read/modify/write operation.
// Bodies and capture spools stay on disk; only their index and ID allocator move here.
internal sealed class SqliteReportBackend(string path, int bodyLimit, long totalLimit, int recordLimit, int pinnedLimit)
{
    // Keep each SQLite lock wait shorter than the five-second report file lease timeout.
    internal const int TimeoutSeconds = 2;
    string? writeId;
    JsonArray baseline = [];
    // The write_id whose rows `baseline` mirrors. Every writer of the report index, in any
    // process, stores a fresh write_id, so an unchanged write_id means unchanged rows and
    // Load can skip reading and parsing every payload (inventory pages call it repeatedly).
    string? baselineRevision;
    bool uncertain;
    internal Action? BeforeCommitForTests { get; set; }
    internal string? Revision => writeId;
    /// <summary>How many times Load read and parsed every row; for tests.</summary>
    internal int ParseCount { get; private set; }

    void EnsureCertain()
    {
        if (uncertain) throw new IOException("Report index commit outcome is unknown; restart to recover");
    }

    internal JsonArray Load()
    {
        using var timing = new StorageTiming("reports.load");
        try
        {
            EnsureCertain();
            var db = StorageDatabase.Open(path, TimeoutSeconds, timing: timing); using var tx = db.BeginTransaction(deferred: true); timing.Mark("begin");
            using var state = db.CreateCommand(); state.Transaction = tx;
            state.CommandText = "SELECT body_limit,total_limit,record_limit,pinned_limit,write_id FROM report_state WHERE id=1";
            using var reader = state.ExecuteReader();
            if (reader.Read())
            {
                if (reader.GetInt32(0) != bodyLimit || reader.GetInt64(1) != totalLimit || reader.GetInt32(2) != recordLimit || reader.GetInt32(3) != pinnedLimit)
                    throw new InvalidDataException("Report store limits differ from its persisted configuration");
                writeId = reader.GetString(4);
            }
            else writeId = null;
            reader.Close();
            if (writeId is not null && writeId == baselineRevision) { timing.Mark("work"); tx.Commit(); timing.Mark("commit"); return baseline.DeepClone().AsArray(); }
            ParseCount++;
            var entries = new JsonArray(); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT payload_json FROM reports ORDER BY report_id";
            using var rows = cmd.ExecuteReader(); while (rows.Read()) entries.Add(JsonNode.Parse(rows.GetString(0)));
            rows.Close(); timing.Mark("work"); tx.Commit(); timing.Mark("commit"); baseline = entries.DeepClone().AsArray(); baselineRevision = writeId; return entries;
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    internal (string? Prefix, long? Next) Sequence()
    {
        EnsureCertain(); using var db = StorageDatabase.Open(path, TimeoutSeconds); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id_prefix,next_id FROM report_state WHERE id=1";
        using var row = cmd.ExecuteReader();
        return row.Read() ? (row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetInt64(1)) : (null, null);
    }

    internal string AllocateId()
    {
        using var timing = new StorageTiming("reports.allocateid");
        try
        {
            EnsureCertain(); var db = StorageDatabase.Open(path, TimeoutSeconds, timing: timing); using var tx = BeginWrite(db); timing.Mark("begin");
            CheckVersion(db, tx);
            using var lookup = db.CreateCommand(); lookup.Transaction = tx;
            lookup.CommandText = "SELECT id_prefix,next_id FROM report_state WHERE id=1";
            using var row = lookup.ExecuteReader();
            string prefix; long next;
            if (row.Read() && !row.IsDBNull(0)) { prefix = row.GetString(0); next = row.GetInt64(1); }
            else { prefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(); next = 1; }
            row.Close();
            if (prefix.Length != 16 || !prefix.All(Uri.IsHexDigit) || next < 1 || next == long.MaxValue)
                throw new InvalidDataException("Invalid or exhausted report ID sequence");
            var candidate = Guid.NewGuid().ToString("N");
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO report_state VALUES(1,$body,$total,$records,$pinned,$prefix,$next,$write) ON CONFLICT(id) DO UPDATE SET id_prefix=excluded.id_prefix,next_id=excluded.next_id,write_id=excluded.write_id";
                cmd.Parameters.AddWithValue("$body", bodyLimit); cmd.Parameters.AddWithValue("$total", totalLimit);
                cmd.Parameters.AddWithValue("$records", recordLimit); cmd.Parameters.AddWithValue("$pinned", pinnedLimit);
                cmd.Parameters.AddWithValue("$prefix", prefix); cmd.Parameters.AddWithValue("$next", next + 1); cmd.Parameters.AddWithValue("$write", candidate);
                cmd.ExecuteNonQuery();
            }
            var rowsCurrent = baselineRevision is not null && baselineRevision == writeId;
            Commit(db, tx, candidate, timing);
            // Allocation changes only report_state, not the rows baseline mirrors.
            baselineRevision = rowsCurrent && writeId == candidate ? candidate : null;
            return prefix + next.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    internal void Save(JsonArray entries, Action<SqliteConnection, SqliteTransaction>? beforeCommit = null)
    {
        using var timing = new StorageTiming("reports.save");
        try
        {
            EnsureCertain(); var db = StorageDatabase.Open(path, TimeoutSeconds, timing: timing); using var tx = BeginWrite(db); timing.Mark("begin");
            CheckVersion(db, tx);
            var before = baseline.OfType<JsonObject>().ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);
            var after = entries.OfType<JsonObject>().ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);
            foreach (var id in before.Keys.Except(after.Keys, StringComparer.Ordinal))
            {
                using var del = db.CreateCommand(); del.Transaction = tx; del.CommandText = "DELETE FROM reports WHERE report_id=$id";
                del.Parameters.AddWithValue("$id", id); del.ExecuteNonQuery();
            }
            // The next baseline mirrors the rows as read back from the database: a row's
            // serialized form reparsed, since constructed JsonValue numbers convert differently.
            var next = new JsonArray();
            foreach (var (id, value) in after)
            {
                if (before.TryGetValue(id, out var old) && JsonNode.DeepEquals(old, value)) { next.Add(old.DeepClone()); continue; }
                var json = value.ToJsonString(AcpJson.TextOptions); next.Add(JsonNode.Parse(json));
                using var cmd = db.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO reports VALUES($id,$turn,$child,$parent,$status,$ack,$lease,$created,$json) ON CONFLICT(report_id) DO UPDATE SET turn_key=excluded.turn_key,child_id=excluded.child_id,parent_id=excluded.parent_id,status=excluded.status,producer_ack=excluded.producer_ack,lease_slot=excluded.lease_slot,created=excluded.created,payload_json=excluded.payload_json";
                cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$turn", (string)value["identity"]!["turnKey"]!);
                cmd.Parameters.AddWithValue("$child", (string)value["identity"]!["child"]!); cmd.Parameters.AddWithValue("$parent", (object?)(string?)value["identity"]?["parent"] ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$status", (string)value["status"]!); cmd.Parameters.AddWithValue("$ack", (bool?)value["producerAck"] == true ? 1 : 0);
                cmd.Parameters.AddWithValue("$lease", (int)value["leaseSlot"]!); cmd.Parameters.AddWithValue("$created", (long)value["created"]!);
                cmd.Parameters.AddWithValue("$json", json); cmd.ExecuteNonQuery();
            }
            var candidate = Guid.NewGuid().ToString("N");
            using (var state = db.CreateCommand())
            {
                state.Transaction = tx;
                state.CommandText = "INSERT INTO report_state(id,body_limit,total_limit,record_limit,pinned_limit,write_id) VALUES(1,$body,$total,$records,$pinned,$write) ON CONFLICT(id) DO UPDATE SET write_id=excluded.write_id";
                state.Parameters.AddWithValue("$body", bodyLimit); state.Parameters.AddWithValue("$total", totalLimit);
                state.Parameters.AddWithValue("$records", recordLimit); state.Parameters.AddWithValue("$pinned", pinnedLimit);
                state.Parameters.AddWithValue("$write", candidate); state.ExecuteNonQuery();
            }
            beforeCommit?.Invoke(db, tx); BeforeCommitForTests?.Invoke(); baselineRevision = null; Commit(db, tx, candidate, timing);
            // Same order as Load reads them.
            baseline = new JsonArray(next.OfType<JsonObject>().OrderBy(row => (string)row["id"]!, StringComparer.Ordinal).Select(row => (JsonNode)row.DeepClone()).ToArray());
            baselineRevision = writeId == candidate ? candidate : null;
        }
        catch (Exception error) { timing.Failed(error); throw; }
    }

    void CheckVersion(SqliteConnection db, SqliteTransaction tx)
    {
        if ((StorageDatabase.Scalar(db, "SELECT write_id FROM report_state WHERE id=1", tx) as string) != writeId)
            throw new InvalidOperationException("Report index changed outside this store's lease");
    }

    static SqliteTransaction BeginWrite(SqliteConnection db)
    {
        try { return db.BeginTransaction(deferred: false); }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        {
            throw new IOException("Report index is busy because another database writer holds the lock", error);
        }
    }

    void Commit(SqliteConnection db, SqliteTransaction tx, string candidate, StorageTiming timing)
    {
        try { timing.Mark("work"); tx.Commit(); timing.Mark("commit"); writeId = candidate; }
        catch (Exception error)
        {
            timing.Failed(error);
            uncertain = true;
            try
            {
                tx.Dispose(); timing.Close(); using var fresh = StorageDatabase.Open(path, TimeoutSeconds);
                var observed = StorageDatabase.Scalar(fresh, "SELECT write_id FROM report_state WHERE id=1") as string;
                if (observed == candidate) { writeId = candidate; uncertain = false; return; }
                if (observed == writeId) uncertain = false;
            }
            catch { }
            throw;
        }
    }
}
