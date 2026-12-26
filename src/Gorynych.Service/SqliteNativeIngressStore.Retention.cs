using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteNativeIngressStore
{
    // Nonzero only on disposable capture databases whose owners allow eviction.
    readonly long replacementReserveBytes;

    static long UsedPages(SqliteConnection db, SqliteTransaction tx) =>
        (long)StorageDatabase.Scalar(db, "PRAGMA page_count", tx)! -
        (long)StorageDatabase.Scalar(db, "PRAGMA freelist_count", tx)!;

    static bool EvictOldest(SqliteConnection db, SqliteTransaction tx)
    {
        if (StorageDatabase.Scalar(db, "SELECT id FROM native_retired_views ORDER BY id LIMIT 1", tx)
            is not long id) return false;
        if (id <= 0) throw new InvalidDataException("Invalid retired view id");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = """
            DELETE FROM native_ranges WHERE retired_view=$id;
            DELETE FROM native_retired_patches WHERE view_id=$id;
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "DELETE FROM native_retired_views WHERE id=$id";
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Retired view was not removed");
        return true;
    }

    void FinishWrite(SqliteConnection db, SqliteTransaction tx, bool install = false)
    {
        CheckCapacity(db, tx);
        if (replacementReserveBytes == 0) return;
        long size = PageSize(db, tx);
        long reserved = ReservedPages(db, tx);
        long target = (maxBytes - replacementReserveBytes) / size - reserved;
        while (UsedPages(db, tx) > target)
        {
            if (EvictOldest(db, tx)) continue;
            if (install && UsedPages(db, tx) <= maxBytes / size - reserved) return;
            throw new CapacityExceededException();
        }
    }

    // Deleting rows after an overshoot cannot reduce page_count. Undo the
    // prospective image first, then free reusable pages before trying again.
    void ReplaceView(SqliteCommand cmd, SqliteConnection db, SqliteTransaction tx, bool hasPrevious)
    {
        bool archive = hasPrevious;
        while (true)
        {
            if (replacementReserveBytes != 0) tx.Save("replacement");
            if (archive) Retire(cmd);
            else if (hasPrevious)
            {
                cmd.CommandText = """
                    DELETE FROM native_patches WHERE adapter=$a AND root=$r;
                    DELETE FROM native_ranges WHERE adapter=$a AND root=$r AND retired_view=0;
                    DELETE FROM native_bases WHERE adapter=$a AND root=$r;
                    """;
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = """
                INSERT INTO native_bases(adapter,root,connection,position,host,snapshot)
                VALUES($a,$r,$c,$n,$h,$snapshot)
                ON CONFLICT(adapter,root) DO UPDATE SET connection=$c,position=$n,host=$h,snapshot=$snapshot
                """;
            cmd.ExecuteNonQuery();
            WriteCheckpoint(cmd);
            try
            {
                FinishWrite(db, tx, install: true);
                if (replacementReserveBytes != 0) tx.Release("replacement");
                return;
            }
            catch (CapacityExceededException) when (replacementReserveBytes != 0)
            {
                long excess = (long)StorageDatabase.Scalar(db, "PRAGMA page_count", tx)! -
                    maxBytes / (long)StorageDatabase.Scalar(db, "PRAGMA page_size", tx)!;
                // If only the promised pages are missing, FinishWrite has
                // already reclaimed every archive, including the predecessor.
                if (excess <= 0) throw;
                tx.Rollback("replacement");
                tx.Release("replacement");
                if (archive) cmd.Parameters.RemoveAt("$view");
                var target = UsedPages(db, tx) - excess;
                while (UsedPages(db, tx) > target)
                {
                    if (EvictOldest(db, tx)) continue;
                    if (!archive) throw;
                    archive = false;
                    break;
                }
            }
        }
    }
}
