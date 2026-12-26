using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Dedicated experimental database. The live diagnostic loop never installs a base.
internal sealed partial class SqliteNativeIngressStore : INativeIngressStore
{
    readonly string path;
    readonly long maxBytes;

    internal sealed class CapacityExceededException : IOException
    {
        internal CapacityExceededException() : base("Native diagnostic database budget exceeded.") { }
    }

    // Include indexes and schema, across all roots. Check the prospective
    // database inside the same immediate transaction as the checkpoint.
    void CheckCapacity(SqliteConnection db, SqliteTransaction tx)
    {
        long pages = Convert.ToInt64(StorageDatabase.Scalar(db, "PRAGMA page_count", tx));
        long size = Convert.ToInt64(StorageDatabase.Scalar(db, "PRAGMA page_size", tx));
        if (pages <= 0 || size <= 0) throw new InvalidDataException("Invalid SQLite page accounting");
        if (pages > maxBytes / size) throw new CapacityExceededException();
    }

    internal SqliteNativeIngressStore(string path, long maxBytes = 256L * 1024 * 1024, long replacementReserveBytes = 0,
        long rootReserveBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(replacementReserveBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(replacementReserveBytes, maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(rootReserveBytes);
        if (rootReserveBytes > 0 && (replacementReserveBytes == 0 || rootReserveBytes > maxBytes - replacementReserveBytes))
            throw new ArgumentOutOfRangeException(nameof(rootReserveBytes));
        this.rootReserveBytes = rootReserveBytes;
        this.replacementReserveBytes = replacementReserveBytes;
        this.maxBytes = maxBytes;
        this.path = path;
        using var db = StorageDatabase.Open(path);
        using var tx = db.BeginTransaction(deferred: false);
        StorageDatabase.Execute(db, """
            CREATE TABLE IF NOT EXISTS native_routes(
                adapter TEXT NOT NULL, root TEXT NOT NULL, token TEXT NOT NULL, connection TEXT,
                PRIMARY KEY(adapter,root));
            CREATE TABLE IF NOT EXISTS native_checkpoints(
                adapter TEXT NOT NULL, root TEXT NOT NULL, connection TEXT NOT NULL,
                position INTEGER NOT NULL CHECK(position >= 0), host TEXT NOT NULL,
                PRIMARY KEY(adapter,root));
            CREATE TABLE IF NOT EXISTS native_bases(
                adapter TEXT NOT NULL, root TEXT NOT NULL, connection TEXT NOT NULL,
                position INTEGER NOT NULL CHECK(position >= 0), host TEXT NOT NULL, snapshot TEXT NOT NULL,
                PRIMARY KEY(adapter,root));
            CREATE TABLE IF NOT EXISTS native_retired_views(
                id INTEGER PRIMARY KEY, adapter TEXT NOT NULL, root TEXT NOT NULL,
                connection TEXT NOT NULL, position INTEGER NOT NULL, host TEXT NOT NULL,
                base_position INTEGER, base_host TEXT, snapshot TEXT);
            CREATE TABLE IF NOT EXISTS native_retired_patches(
                view_id INTEGER NOT NULL REFERENCES native_retired_views(id),
                after_position INTEGER NOT NULL, next_position INTEGER NOT NULL, ordinal INTEGER NOT NULL,
                host TEXT NOT NULL, session_id TEXT NOT NULL, owner TEXT, history INTEGER NOT NULL,
                interval TEXT, patch TEXT NOT NULL, PRIMARY KEY(view_id,next_position,ordinal));
            CREATE TABLE IF NOT EXISTS native_diagnostic_tail(
                adapter TEXT NOT NULL, root TEXT NOT NULL, connection TEXT NOT NULL,
                resume_position INTEGER NOT NULL CHECK(resume_position > 0),
                after_position INTEGER NOT NULL CHECK(after_position >= resume_position),
                next_position INTEGER NOT NULL CHECK(next_position >= after_position),
                host TEXT NOT NULL, incomplete INTEGER NOT NULL CHECK(incomplete = 1),
                rows_json TEXT NOT NULL,
                PRIMARY KEY(adapter,root,connection,resume_position,next_position));
            CREATE TABLE IF NOT EXISTS native_ranges(
                adapter TEXT NOT NULL, root TEXT NOT NULL, connection TEXT NOT NULL,
                after_position INTEGER NOT NULL, next_position INTEGER NOT NULL, row_count INTEGER NOT NULL,
                digest TEXT NOT NULL, retired_view INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(adapter,root,retired_view,next_position));
            CREATE TABLE IF NOT EXISTS native_patches(
                adapter TEXT NOT NULL, root TEXT NOT NULL, connection TEXT NOT NULL,
                after_position INTEGER NOT NULL, next_position INTEGER NOT NULL,
                ordinal INTEGER NOT NULL, host TEXT NOT NULL, session_id TEXT NOT NULL,
                owner TEXT, history INTEGER NOT NULL, interval TEXT, patch TEXT NOT NULL,
                PRIMARY KEY(adapter,root,connection,next_position,ordinal));
            """, tx);
        if (rootReserveBytes != 0)
            StorageDatabase.Execute(db, """
                CREATE TABLE IF NOT EXISTS native_root_reserves(
                    adapter TEXT NOT NULL, root TEXT NOT NULL, pages INTEGER NOT NULL CHECK(pages >= 0),
                    PRIMARY KEY(adapter,root));
                """, tx);
        tx.Commit();
    }

    static NativeIngress.Cursor? Read(SqliteConnection db, SqliteTransaction? tx, NativeScope scope)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT connection,position FROM native_checkpoints WHERE adapter=$a AND root=$r";
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (!Guid.TryParseExact(row.GetString(0), "D", out var connection) || connection == Guid.Empty || row.GetInt64(1) < 0)
            throw new InvalidDataException("Invalid native checkpoint");
        return new(connection, scope.Root, row.GetInt64(1));
    }

    static void WriteSingleRow(SqliteCommand cmd)
    {
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Expected one native row to be written");
    }

    // The command already carries the scope, connection, position and host.
    static void WriteCheckpoint(SqliteCommand cmd)
    {
        cmd.CommandText = """
            INSERT INTO native_checkpoints(adapter,root,connection,position,host) VALUES($a,$r,$c,$n,$h)
            ON CONFLICT(adapter,root) DO UPDATE SET connection=$c,position=$n,host=$h
            """;
        WriteSingleRow(cmd);
    }

    public NativeIngress.Cursor? ReadCheckpoint(NativeScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Root);
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            return Read(db, null, scope);
        }
        catch (SqliteException e) { throw new IOException("Cannot read native checkpoint", e); }
    }

    public NativeCommitResult TryCommit(NativeScope scope, NativeIngress.Cursor? expected,
        NativeIngress.Batch batch, string hostId) => Commit(scope, expected, batch, hostId, null);

    NativeCommitResult Commit(NativeScope scope, NativeIngress.Cursor? expected,
        NativeIngress.Batch batch, string hostId, Guid? token, DialogueWrite? dialogue = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Root);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        var next = batch.Next;
        var start = expected?.Position ?? 0;
        if (next.Root != scope.Root || next.Connection == Guid.Empty || next.Position < 0 ||
            expected is { } cursor && (cursor.Root != scope.Root || cursor.Connection == Guid.Empty || start < 0))
            throw new ArgumentException("Invalid native cursor");
        if (batch.Gap && batch.Updates.Count != 0) throw new ArgumentException("Unexpected patches after gap");
        if (!batch.Gap && (expected is { } prior && prior.Connection != next.Connection ||
            next.Position - start < batch.Updates.Count)) throw new ArgumentException("Invalid native range");

        // Freeze before taking SQLite's writer lock. Positions count all roots on this connection.
        var rows = batch.Updates.Select(row =>
        {
            if ((row.OwnerSessionId ?? row.SessionId) != scope.Root || string.IsNullOrWhiteSpace(row.SessionId) ||
                string.IsNullOrWhiteSpace(UpdateMetadata.Text(row.Update["sessionUpdate"])))
                throw new ArgumentException("Invalid native patch");
            return batch.Proof == null ? row : row with { Update = row.Update.DeepClone().AsObject() };
        }).ToArray();
        if (batch.Proof != null && batch.Proof != NativeRangeProof.Create(start, next, rows))
            throw new InvalidDataException("Native range changed after host read");
        var patches = rows.Select(row => row.Update.ToJsonString()).ToArray();

        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            if (!MayWrite(db, tx, scope, token, next.Connection)) return NativeCommitResult.Conflict;
            if (Read(db, tx, scope) != expected) return NativeCommitResult.Conflict;
            // A successful post-resume read is still partial. Even a caller
            // that accidentally pairs it with an empty checkpoint cannot
            // promote this suffix into the ordinary patch stream.
            if (batch.Gap || batch.DiagnosticAfter != null) return NativeCommitResult.Gap;
            var before = BeforeGrowth(db, tx);
            DialogueData? changed = null;
            if (dialogue != null)
            {
                using var input = ScopedCommand(db, tx, scope);
                if (dialogue.Expected != null && (dialogue.Data == null ||
                    next != expected && dialogue.Expected == dialogue.Data.Digest) ||
                    !MatchesInputs(input, dialogue))
                    return NativeCommitResult.Conflict;
                if (dialogue.Expected != dialogue.Data?.Digest) changed = dialogue.Data;
            }
            if (next == expected)
            {
                if (changed == null) return NativeCommitResult.Unchanged;
                using var input = ScopedCommand(db, tx, scope);
                WriteInputs(input, changed);
                FinishGrowth(db, tx, scope, before);
                tx.Commit();
                return NativeCommitResult.Committed;
            }

            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$a", scope.Adapter);
            cmd.Parameters.AddWithValue("$r", scope.Root);
            cmd.Parameters.AddWithValue("$c", next.Connection.ToString("D"));
            cmd.Parameters.AddWithValue("$n", next.Position);
            cmd.Parameters.AddWithValue("$h", hostId);
            WriteCheckpoint(cmd);
            cmd.Parameters.AddWithValue("$b", start);
            if (batch.Proof is { } proof)
            {
                cmd.CommandText = """
                    INSERT INTO native_ranges(adapter,root,connection,after_position,next_position,row_count,digest)
                    VALUES($a,$r,$c,$b,$n,$count,$digest)
                    """;
                cmd.Parameters.AddWithValue("$count", proof.Count);
                cmd.Parameters.AddWithValue("$digest", proof.Digest);
                WriteSingleRow(cmd);
            }
            cmd.CommandText = """
                INSERT INTO native_patches(adapter,root,connection,after_position,next_position,ordinal,
                    host,session_id,owner,history,interval,patch)
                VALUES($a,$r,$c,$b,$n,$i,$h,$s,$o,$y,$f,$p)
                """;
            var ordinal = cmd.Parameters.Add("$i", SqliteType.Integer);
            var session = cmd.Parameters.Add("$s", SqliteType.Text);
            var owner = cmd.Parameters.Add("$o", SqliteType.Text);
            var history = cmd.Parameters.Add("$y", SqliteType.Integer);
            var interval = cmd.Parameters.Add("$f", SqliteType.Text);
            var patch = cmd.Parameters.Add("$p", SqliteType.Text);
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                ordinal.Value = i;
                session.Value = row.SessionId;
                owner.Value = (object?)row.OwnerSessionId ?? DBNull.Value;
                history.Value = row.History ? 1 : 0;
                interval.Value = (object?)row.ForegroundInterval?.ToString("D") ?? DBNull.Value;
                patch.Value = patches[i];
                WriteSingleRow(cmd);
            }
            if (changed != null)
            {
                using var input = ScopedCommand(db, tx, scope);
                WriteInputs(input, changed);
            }
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (SqliteException e) { throw new IOException("Native commit failed. Recheck checkpoint before retry.", e); }
    }
}
