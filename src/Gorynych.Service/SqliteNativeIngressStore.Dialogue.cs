using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// At most one historical input snapshot per scope. The snapshot grants
// no dispatch authority. Only the combined writer moves the native cursor.
internal sealed partial class SqliteNativeIngressStore
{
    internal sealed record DialogueData(string Json, string Digest);

    internal DialogueData? ReadDialogueData(NativeScope scope)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = ScopedCommand(db, tx, scope);
            return ReadInputs(cmd);
        }
        catch (SqliteException e) { throw new IOException("Cannot read dialogue inputs", e); }
    }

    static bool HasInputTable(SqliteCommand cmd)
    {
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='native_dialogue_v1'";
        return cmd.ExecuteScalar() != null;
    }

    static bool MatchesInputs(SqliteCommand cmd, DialogueWrite write)
    {
        if (!HasInputTable(cmd)) return write.Expected == null;
        cmd.CommandText = "SELECT digest FROM native_dialogue_v1 WHERE adapter=$a AND root=$r";
        // When the caller reuses a digest, check the exact serialized value
        // inside SQLite before accepting a no-op. No input JSON is read back.
        if (write.Data is { } data && data.Digest == write.Expected)
        {
            cmd.CommandText += " AND inputs=$json";
            cmd.Parameters.AddWithValue("$json", data.Json);
        }
        return (cmd.ExecuteScalar() as string) == write.Expected;
    }

    static DialogueData? ReadInputs(SqliteCommand cmd)
    {
        if (!HasInputTable(cmd)) return null;
        cmd.CommandText = "SELECT inputs,digest FROM native_dialogue_v1 WHERE adapter=$a AND root=$r";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1)) : null;
    }

    static void WriteInputs(SqliteCommand cmd, DialogueData data)
    {
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS native_dialogue_v1(
                adapter TEXT NOT NULL, root TEXT NOT NULL, inputs TEXT NOT NULL, digest TEXT NOT NULL,
                PRIMARY KEY(adapter,root))
            """;
        cmd.ExecuteNonQuery();
        cmd.Parameters.AddWithValue("$i", data.Json);
        cmd.Parameters.AddWithValue("$d", data.Digest);
        cmd.CommandText = """
            INSERT INTO native_dialogue_v1(adapter,root,inputs,digest) VALUES($a,$r,$i,$d)
            ON CONFLICT(adapter,root) DO UPDATE SET inputs=$i,digest=$d
            """;
        WriteSingleRow(cmd);
    }

    sealed record DialogueWrite(string? Expected, DialogueData? Data);

    internal NativeCommitResult CommitDialogue(NativeScope scope, Guid token, NativeIngress.Cursor? expected,
        NativeIngress.Batch batch, string hostId, string? expectedDigest, DialogueData? data) =>
        expected == null || batch.Proof == null ? NativeCommitResult.Conflict :
            Commit(scope, expected, batch, hostId, token, new(expectedDigest, data));

    // The automatic reader starts with a fresh scope only. A replacement
    // needs a separate proof for the transition to another incarnation.
    internal NativeCommitResult InstallDialogue(NativeScope scope, Guid token, NativeIngress.Cursor? expected,
        NativeIngress.HostCut cut, string hostId, string? expectedDigest, DialogueData? data) =>
        expected != null || expectedDigest != null || cut.Proof == null ? NativeCommitResult.Conflict :
            InstallCore(scope, token, null, cut, hostId, new(null, data));

    internal bool SaveDialogueData(NativeScope scope, Guid token, NativeIngress.Cursor checkpoint,
        string? expected, DialogueData data)
    {
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            if (!MayWrite(db, tx, scope, token, checkpoint.Connection) || Read(db, tx, scope) != checkpoint)
                return false;
            var before = BeforeGrowth(db, tx);
            using var cmd = ScopedCommand(db, tx, scope);
            var previous = ReadInputs(cmd);
            if (previous == data) return true;
            if (previous?.Digest != expected || previous?.Digest == data.Digest) return false;
            WriteInputs(cmd, data);
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return true;
        }
        catch (SqliteException e) { throw new IOException("Cannot save dialogue inputs", e); }
    }
}
