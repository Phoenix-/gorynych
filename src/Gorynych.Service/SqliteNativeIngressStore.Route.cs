using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Experiment: the route owner prepares a change once and retains its token
// across uncertain I/O. Only a new decision can use a different predecessor.
internal sealed class NativeRouteChange(NativeScope scope, Guid? expected, Guid? connection)
{
    internal NativeScope Scope { get; } = scope;
    internal Guid? Expected { get; } = expected;
    internal Guid? Connection { get; } = connection;
    internal Guid Token { get; } = Guid.NewGuid();
}

internal sealed partial class SqliteNativeIngressStore
{
    internal readonly record struct Route(Guid Token, Guid? Connection);

    // Diagnostic handoff only. BEGIN IMMEDIATE excludes route changes even
    // from another process. The callback must never await, write to the wire
    // or wait for the feed gate. No durable state is changed here.
    internal bool AdmitSubscriber(NativeScope scope, Guid attachment, Guid connection,
        SessionFeed.HistoricalDialogue previous, Func<bool> admit)
    {
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            using var cmd = ScopedCommand(db, tx, scope);
            return MayWrite(db, tx, scope, attachment, connection) &&
                Read(db, tx, scope) == previous.Checkpoint &&
                MatchesInputs(cmd, new(previous.Digest, null)) && admit();
        }
        catch (SqliteException e) { throw new IOException("Cannot verify subscriber route", e); }
    }

    internal Route? ReadRoute(NativeScope scope)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            return ReadRoute(db, null, scope);
        }
        catch (SqliteException e) { throw new IOException("Cannot read native route", e); }
    }

    static Route? ReadRoute(SqliteConnection db, SqliteTransaction? tx, NativeScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Root);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT token,connection FROM native_routes WHERE adapter=$a AND root=$r";
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        static Guid Parse(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? id : throw new InvalidDataException("Invalid route binding");
        return new(Parse(row.GetString(0)), row.IsDBNull(1) ? null : Parse(row.GetString(1)));
    }

    // Revocation keeps a fresh token with no connection. It never restores
    // the absent state that would allow a delayed first registration to win.
    internal NativeCommitResult ChangeRoute(NativeRouteChange change)
    {
        if (change.Connection == Guid.Empty || change.Expected == Guid.Empty)
            throw new ArgumentException("Invalid route change");
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            var prior = ReadRoute(db, tx, change.Scope);
            if (prior == new Route(change.Token, change.Connection)) return NativeCommitResult.Unchanged;
            if (prior?.Token != change.Expected) return NativeCommitResult.Conflict;
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO native_routes(adapter,root,token,connection) VALUES($a,$r,$t,$c)
                ON CONFLICT(adapter,root) DO UPDATE SET token=$t,connection=$c
                """;
            cmd.Parameters.AddWithValue("$a", change.Scope.Adapter);
            cmd.Parameters.AddWithValue("$r", change.Scope.Root);
            cmd.Parameters.AddWithValue("$t", change.Token.ToString("D"));
            cmd.Parameters.AddWithValue("$c", (object?)change.Connection?.ToString("D") ?? DBNull.Value);
            WriteSingleRow(cmd);
            // Always allow revocation, including after a budget reduction.
            UpdateReservation(db, tx, change);
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (SqliteException e) { throw new IOException("Route change failed. Recheck binding before retry.", e); }
    }

    internal static bool MayWrite(SqliteConnection db, SqliteTransaction tx, NativeScope scope,
        Guid? token, Guid connection)
    {
        var current = ReadRoute(db, tx, scope);
        // Original unbound experiments only work until the first registration.
        return current is { } route ? route.Connection == connection && route.Token == token : token is null;
    }

    // Capture before the pull. Never look up a newer token to commit an old batch.
    internal INativeIngressStore Bind(NativeScope scope, Guid token) => new Writer(this, scope, token);

    sealed class Writer(SqliteNativeIngressStore store, NativeScope bound, Guid token) : INativeIngressStore
    {
        public NativeIngress.Cursor? ReadCheckpoint(NativeScope scope) =>
            scope == bound ? store.ReadCheckpoint(scope) : throw new ArgumentException("Wrong route");

        public NativeCommitResult TryCommit(NativeScope scope, NativeIngress.Cursor? expected,
            NativeIngress.Batch batch, string hostId) => scope == bound
                ? store.Commit(scope, expected, batch, hostId, token) : NativeCommitResult.Conflict;
    }
}
