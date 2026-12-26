using Gorynych.Service.Hosts;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteNativeIngressStore
{
    // One segment per successful replay on this connection. The high-water
    // mark belongs only to that segment, including across conductor restarts.
    static long? TailEnd(SqliteConnection db, SqliteTransaction? tx, NativeScope scope,
        NativeIngress.Cursor boundary)
    {
        if (scope.Root != boundary.Root || boundary.Position <= 0 || boundary.Connection == Guid.Empty)
            throw new ArgumentException("Invalid diagnostic boundary");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT max(next_position) FROM native_diagnostic_tail
            WHERE adapter=$a AND root=$r AND connection=$c AND resume_position=$b
            """;
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        cmd.Parameters.AddWithValue("$c", boundary.Connection.ToString("D"));
        cmd.Parameters.AddWithValue("$b", boundary.Position);
        return cmd.ExecuteScalar() is long end ? end : null;
    }

    internal long? ReadTailEnd(NativeScope scope, NativeIngress.Cursor boundary)
    {
        using var db = StorageDatabase.OpenReadOnly(path);
        return TailEnd(db, null, scope, boundary);
    }

    internal NativeCommitResult AppendTail(NativeScope scope, Guid token, NativeIngress.Cursor boundary,
        long? expected, NativeIngress.Batch batch, string hostId)
    {
        var after = expected ?? boundary.Position;
        if (batch.Gap || batch.DiagnosticAfter != boundary.Position || batch.Next.Connection != boundary.Connection ||
            batch.Next.Root != scope.Root || after < boundary.Position || batch.Next.Position < after ||
            batch.Next.Position - after < batch.Updates.Count ||
            batch.Updates.Any(row => (row.OwnerSessionId ?? row.SessionId) != scope.Root))
            return NativeCommitResult.Gap;

        var json = NativeHostRead.EncodeRows(batch, clone: true).ToJsonString();
        using var db = StorageDatabase.Open(path);
        using var tx = db.BeginTransaction(deferred: false);
        if (!MayWrite(db, tx, scope, token, boundary.Connection) || TailEnd(db, tx, scope, boundary) != expected)
            return NativeCommitResult.Conflict;
        if (expected == batch.Next.Position) return NativeCommitResult.Unchanged;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO native_diagnostic_tail(adapter,root,connection,resume_position,after_position,
                next_position,host,incomplete,rows_json) VALUES($a,$r,$c,$b,$p,$n,$h,1,$j)
            """;
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        cmd.Parameters.AddWithValue("$c", boundary.Connection.ToString("D"));
        cmd.Parameters.AddWithValue("$b", boundary.Position);
        cmd.Parameters.AddWithValue("$p", after);
        cmd.Parameters.AddWithValue("$n", batch.Next.Position);
        cmd.Parameters.AddWithValue("$h", hostId);
        cmd.Parameters.AddWithValue("$j", json);
        var before = BeforeGrowth(db, tx);
        cmd.ExecuteNonQuery();
        FinishGrowth(db, tx, scope, before);
        tx.Commit();
        return NativeCommitResult.Committed;
    }
}
