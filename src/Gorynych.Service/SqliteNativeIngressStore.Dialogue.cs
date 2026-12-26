using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Explicit experiment. At most one historical input snapshot per scope.
// It never grants a route, reserves an input or advances the native cursor.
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
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='native_dialogue_v1'";
            if (cmd.ExecuteScalar() is null) return null;
            cmd.CommandText = "SELECT inputs,digest FROM native_dialogue_v1 WHERE adapter=$a AND root=$r";
            using var row = cmd.ExecuteReader();
            return row.Read() ? new(row.GetString(0), row.GetString(1)) : null;
        }
        catch (SqliteException e) { throw new IOException("Cannot read dialogue inputs", e); }
    }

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
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS native_dialogue_v1(
                    adapter TEXT NOT NULL, root TEXT NOT NULL, inputs TEXT NOT NULL, digest TEXT NOT NULL,
                    PRIMARY KEY(adapter,root))
                """;
            cmd.ExecuteNonQuery();
            // The native checkpoint alone cannot order simultaneous service-only updates.
            cmd.CommandText = "SELECT digest FROM native_dialogue_v1 WHERE adapter=$a AND root=$r";
            var previous = cmd.ExecuteScalar() as string;
            if (previous != expected && previous != data.Digest) return false;
            cmd.Parameters.AddWithValue("$i", data.Json);
            cmd.Parameters.AddWithValue("$d", data.Digest);
            cmd.CommandText = """
                INSERT INTO native_dialogue_v1(adapter,root,inputs,digest) VALUES($a,$r,$i,$d)
                ON CONFLICT(adapter,root) DO UPDATE SET inputs=$i,digest=$d
                """;
            cmd.ExecuteNonQuery();
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return true;
        }
        catch (SqliteException e) { throw new IOException("Cannot save dialogue inputs", e); }
    }
}
