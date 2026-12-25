using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteInputQueue
{
    // Runtime supplies a fresh source for every attachment, even on a reused
    // connection. An early observation can only concern attempts already bound
    // at its arrival. Snapshot those candidates, never the chat's future claims.
    internal const int MaxEarlyPerAttempt = 64;
    internal const int MaxEarlyCandidates = 4096;

    static void InitializeSources(SqliteConnection db) => StorageDatabase.Execute(db, """
        CREATE TABLE IF NOT EXISTS hosted_input_sources(
            revision INTEGER PRIMARY KEY REFERENCES hosted_inputs(revision) ON DELETE CASCADE,
            route TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS hosted_input_early(
            revision INTEGER NOT NULL REFERENCES hosted_input_sources(revision) ON DELETE CASCADE,
            native TEXT NOT NULL, result TEXT NOT NULL,
            PRIMARY KEY(revision,native)
        );
        CREATE TRIGGER IF NOT EXISTS hosted_release_source AFTER UPDATE OF attempt ON hosted_inputs
        WHEN OLD.attempt IS NOT NULL AND NEW.attempt IS NULL BEGIN
            DELETE FROM hosted_input_sources WHERE revision=OLD.revision;
        END;
        CREATE TRIGGER IF NOT EXISTS hosted_release_candidates AFTER UPDATE OF state,native_id ON hosted_inputs
        WHEN NEW.native_id IS NOT NULL OR NEW.state IN ('Consumed','Dropped') BEGIN
            DELETE FROM hosted_input_early WHERE revision=OLD.revision;
        END;
        """);

    internal bool BindSource(InputChat chat, string attempt, string serviceMessageId, Guid source) =>
        Access(chat, true, (cmd, rows) =>
        {
            var row = rows.SingleOrDefault(r => r.Claim?.Attempt == attempt);
            if (source == Guid.Empty || row is not { Kind: InputKind.Steering, Claim: { } claim } ||
                claim.ServiceMessageId != serviceMessageId) return false;
            if (row.Source != null) return row.Source == source;
            if (row.State != InputState.Claimed) return false;
            cmd.CommandText = "INSERT INTO hosted_input_sources(revision,route) VALUES($rev,$route)";
            cmd.Parameters.AddWithValue("$rev", row.Revision);
            cmd.Parameters.AddWithValue("$route", source.ToString("D"));
            return cmd.ExecuteNonQuery() == 1;
        });

    static InputProof Processed(string native, string result) =>
        new(InputProofKind.ProviderConsumption, $"{result}/{native}");

    internal bool ObserveProcessed(InputChat chat, Guid source, Guid nativeId, Guid resultId, string? attempt = null) =>
        Access(chat, true, (cmd, rows) =>
        {
            if (source == Guid.Empty || nativeId == Guid.Empty || resultId == Guid.Empty) return false;
            var native = nativeId.ToString("D");
            var result = resultId.ToString("D");
            var bound = rows.Where(r => r.Source == source).ToArray();
            if (bound.SingleOrDefault(r => r.NativeId == native) is { } known)
                return (attempt == null || known.Claim!.Attempt == attempt) &&
                    RecordCore(cmd, rows, known.Claim!.Attempt, InputState.Consumed, native,
                        Processed(native, result), null, known.Claim.ServiceMessageId, source);

            var candidates = bound.Where(r => !r.Terminal && r.NativeId == null &&
                (attempt == null || r.Claim?.Attempt == attempt)).ToArray();
            if (candidates.Length == 0) return false;
            EarlyParameters(cmd, source, native);
            // A duplicate must not widen the original set of eligible attempts.
            if (EarlyResult(cmd) is { } previous)
                return previous == result && (attempt == null || EarlyResult(cmd, candidates.Single().Revision) == result);
            cmd.CommandText = "SELECT COUNT(*) FROM hosted_input_early";
            if ((long)cmd.ExecuteScalar()! + candidates.Length > MaxEarlyCandidates) return false;
            cmd.Parameters.AddWithValue("$attemptFilter", (object?)attempt ?? DBNull.Value);
            cmd.CommandText = $"""
                SELECT MAX(n) FROM (
                    SELECT COUNT(*) AS n FROM hosted_inputs JOIN hosted_input_sources USING(revision)
                    JOIN hosted_input_early USING(revision) WHERE {Scope} AND route=$route
                    AND ($attemptFilter IS NULL OR attempt=$attemptFilter) GROUP BY revision
                )
                """;
            if (cmd.ExecuteScalar() is long count && count >= MaxEarlyPerAttempt) return false;

            cmd.Parameters.AddWithValue("$result", result);
            cmd.CommandText = $"""
                INSERT INTO hosted_input_early(revision,native,result)
                SELECT revision,$early,$result FROM hosted_inputs JOIN hosted_input_sources USING(revision)
                WHERE {Scope} AND route=$route AND native_id IS NULL AND expires IS NULL
                    AND ($attemptFilter IS NULL OR attempt=$attemptFilter)
                """;
            if (cmd.ExecuteNonQuery() != candidates.Length) throw new IOException("Incomplete steering observation");
            return true;
        });

    static void EarlyParameters(SqliteCommand cmd, Guid source, string native)
    {
        cmd.Parameters.AddWithValue("$route", source.ToString("D"));
        cmd.Parameters.AddWithValue("$early", native);
    }

    static string? EarlyResult(SqliteCommand cmd, long? revision = null)
    {
        cmd.CommandText = $"""
            SELECT result FROM hosted_inputs JOIN hosted_input_sources USING(revision)
            JOIN hosted_input_early USING(revision) WHERE {Scope} AND route=$route AND native=$early
            """;
        if (revision != null)
        {
            cmd.Parameters.AddWithValue("$candidate", revision);
            cmd.CommandText += " AND revision=$candidate";
        }
        return cmd.ExecuteScalar() as string;
    }

    internal bool HandedFrom(InputChat chat, string attempt, string serviceMessageId, Guid source, Guid nativeId) =>
        Access(chat, true, (cmd, rows) =>
        {
            if (source == Guid.Empty || nativeId == Guid.Empty) return false;
            var native = nativeId.ToString("D");
            var row = rows.SingleOrDefault(r => r.Claim?.Attempt == attempt);
            if (row?.Source != source || row.Claim!.ServiceMessageId != serviceMessageId ||
                row.State == InputState.Dropped || rows.Any(r => r.Source == source &&
                    r.Revision != row.Revision && r.NativeId == native)) return false;
            EarlyParameters(cmd, source, native);
            var result = EarlyResult(cmd, row.Revision);
            if (result == null && EarlyResult(cmd) != null) return false;
            if (result == null)
                return RecordCore(cmd, rows, attempt, InputState.Handed, native, null, null, null, source);

            if (!RecordCore(cmd, rows, attempt, InputState.Consumed, native,
                Processed(native, result), null, serviceMessageId, source)) return false;
            // Remove speculative copies on other attempts only after success.
            cmd.CommandText = $"""
                DELETE FROM hosted_input_early WHERE native=$early AND revision IN (
                    SELECT revision FROM hosted_inputs JOIN hosted_input_sources USING(revision)
                    WHERE {Scope} AND route=$route)
                """;
            cmd.ExecuteNonQuery();
            return true;
        });
}
