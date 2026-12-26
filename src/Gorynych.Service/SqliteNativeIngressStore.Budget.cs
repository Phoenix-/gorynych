using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteNativeIngressStore
{
    readonly long rootReserveBytes;

    static long PageSize(SqliteConnection db, SqliteTransaction tx) =>
        (long)StorageDatabase.Scalar(db, "PRAGMA page_size", tx)!;

    long ReservedPages(SqliteConnection db, SqliteTransaction tx) => rootReserveBytes == 0 ? 0 :
        (long)StorageDatabase.Scalar(db, "SELECT coalesce(sum(pages),0) FROM native_root_reserves", tx)!;

    // One admission per active (adapter, root). A change of connection or
    // token cannot refill the balance. A fenced revocation releases it.
    void UpdateReservation(SqliteConnection db, SqliteTransaction tx, NativeRouteChange change)
    {
        if (rootReserveBytes == 0)
        {
            if (change.Connection is not null) CheckCapacity(db, tx);
            return;
        }
        using var cmd = ScopedCommand(db, tx, change.Scope);
        if (change.Connection is null)
        {
            cmd.CommandText = "DELETE FROM native_root_reserves WHERE adapter=$a AND root=$r";
            cmd.ExecuteNonQuery();
            return;
        }
        var size = PageSize(db, tx);
        cmd.CommandText = """
            INSERT INTO native_root_reserves(adapter,root,pages) VALUES($a,$r,$pages)
            ON CONFLICT(adapter,root) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$pages", 1 + (rootReserveBytes - 1) / size);
        if (cmd.ExecuteNonQuery() == 1) FinishWrite(db, tx);
        else FinishWrite(db, tx, install: true);
    }

    long BeforeGrowth(SqliteConnection db, SqliteTransaction tx) =>
        rootReserveBytes == 0 ? 0 : UsedPages(db, tx);

    // Spend shared space first, including space reclaimable from archives.
    // Charge only the part of this write that still needs a private page.
    void FinishGrowth(SqliteConnection db, SqliteTransaction tx, NativeScope scope, long before)
    {
        if (rootReserveBytes == 0)
        {
            FinishWrite(db, tx);
            return;
        }
        CheckCapacity(db, tx);
        var sharedLimit = (maxBytes - replacementReserveBytes) / PageSize(db, tx) - ReservedPages(db, tx);
        // An installation may have used replacement space. Its debt cannot
        // consume an existing promise or be increased by an unfunded write.
        long target = Math.Max(before, sharedLimit);
        while (UsedPages(db, tx) > target)
        {
            if (EvictOldest(db, tx)) continue;
            var needed = UsedPages(db, tx) - target;
            using var cmd = ScopedCommand(db, tx, scope);
            cmd.CommandText = """
                UPDATE native_root_reserves SET pages=pages-$n
                WHERE adapter=$a AND root=$r AND pages >= $n
                """;
            cmd.Parameters.AddWithValue("$n", needed);
            if (cmd.ExecuteNonQuery() != 1) throw new CapacityExceededException();
            CheckCapacity(db, tx);
            if (UsedPages(db, tx) > target + needed) throw new CapacityExceededException();
            return;
        }
    }
}
