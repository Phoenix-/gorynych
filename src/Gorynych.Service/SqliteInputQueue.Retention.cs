using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteInputQueue
{
    readonly record struct Budget(int Entries, long Bytes, int Receipts)
    {
        internal static Budget Create(int entries, long bytes, int receipts)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entries);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(receipts);
            return new(entries, bytes, receipts);
        }
    }

    // Every admitted entry reserves a receipt slot. Settlement can only
    // release capacity and never has to compete for the last slot.
    static void CheckBudget(SqliteCommand cmd, Budget limit, bool chatOnly)
    {
        cmd.CommandText = $"""
            SELECT COUNT(*), COUNT(*) FILTER (WHERE envelope <> ''),
                   COALESCE(SUM(length(CAST(envelope AS BLOB))),0)
            FROM hosted_inputs {(chatOnly ? "WHERE " + Scope : "")}
            """;
        using var totals = cmd.ExecuteReader();
        if (!totals.Read()) throw new IOException("Missing hosted input totals");
        var scope = chatOnly ? "chat" : "database";
        if (totals.GetInt64(0) > limit.Receipts)
            throw new IOException($"Hosted input {scope} receipt capacity exceeded");
        if (totals.GetInt64(1) > limit.Entries || totals.GetInt64(2) > limit.Bytes)
            throw new IOException($"Hosted input {scope} payload capacity exceeded");
    }

    static void InitializeRetention(SqliteConnection db) => StorageDatabase.Execute(db, """
        CREATE TABLE IF NOT EXISTS hosted_input_dismissals(
            revision INTEGER PRIMARY KEY REFERENCES hosted_inputs(revision) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS hosted_retired_chats(
            root TEXT NOT NULL, session TEXT NOT NULL, incarnation TEXT NOT NULL,
            PRIMARY KEY(root,session,incarnation)
        );
        CREATE TABLE IF NOT EXISTS hosted_steering_heads(
            root TEXT NOT NULL, session TEXT NOT NULL, incarnation TEXT NOT NULL,
            revision INTEGER NOT NULL, PRIMARY KEY(root,session,incarnation)
        );
        CREATE TRIGGER IF NOT EXISTS hosted_remember_steer AFTER INSERT ON hosted_inputs
        WHEN NEW.kind='Steering' BEGIN
            INSERT INTO hosted_steering_heads VALUES(NEW.root,NEW.session,NEW.incarnation,NEW.revision)
            ON CONFLICT(root,session,incarnation) DO UPDATE SET revision=excluded.revision;
        END;
        CREATE TRIGGER IF NOT EXISTS hosted_block_retired BEFORE INSERT ON hosted_inputs
        WHEN EXISTS(SELECT 1 FROM hosted_retired_chats WHERE root=NEW.root
            AND session=NEW.session AND incarnation=NEW.incarnation) BEGIN
            SELECT RAISE(ABORT,'Retired hosted input chat');
        END;
        CREATE TRIGGER IF NOT EXISTS hosted_block_empty_retry BEFORE UPDATE OF state ON hosted_inputs
        WHEN NEW.state='Editable' AND NEW.envelope='' BEGIN
            SELECT RAISE(ABORT,'Dismissed input has no editable body');
        END;
        """);

    // A single-slot mirror must never fall back to an older pending Steer.
    // Unknown on pre-upgrade data until a new steering revision is written.
    internal HostedInput[] Read(InputChat chat, out long? latestSteeringRevision)
    {
        var snapshot = Access(chat, false, (cmd, rows) =>
        {
            cmd.CommandText = $"SELECT revision FROM hosted_steering_heads WHERE {Scope}";
            return (Visible: rows.Where(r => r.Visible).ToArray(), Head: cmd.ExecuteScalar() as long?);
        });
        latestSteeringRevision = snapshot.Head;
        return snapshot.Visible;
    }

    // Caller authorizes explicit dismissal. This releases the presentation
    // obligation only. The attempt, source, digest and early evidence survive.
    internal bool Dismiss(InputChat chat, string actor, long revision, string attempt) =>
        Access(chat, true, (cmd, rows) =>
        {
            var row = rows.SingleOrDefault(r => r.Revision == revision);
            if (row is not { Kind: InputKind.Steering, Claim: { } claim } ||
                row.Actor != actor || claim.Attempt != attempt) return false;
            if (row.Dismissed) return true;
            if (row.Terminal) return false;
            cmd.Parameters.AddWithValue("$revision", revision);
            cmd.CommandText = "INSERT INTO hosted_input_dismissals(revision) VALUES($revision)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "UPDATE hosted_inputs SET envelope='' WHERE revision=$revision";
            if (cmd.ExecuteNonQuery() != 1) throw new IOException("Hosted input dismissal failed");
            return true;
        });

    // Owner has drained dispatch and permanently closed this incarnation's
    // obligations. Fence stale writers even if no input was ever recorded.
    internal bool Retire(InputChat chat) => Transaction(chat, true, cmd =>
    {
        cmd.CommandText = $"DELETE FROM hosted_input_drains WHERE {Scope} AND drained=1";
        if (cmd.ExecuteNonQuery() == 0) return false;
        cmd.CommandText = """
            INSERT INTO hosted_retired_chats(root,session,incarnation) VALUES($root,$session,$incarnation)
            ON CONFLICT(root,session,incarnation) DO NOTHING
            """;
        if (cmd.ExecuteNonQuery() == 0) return false;
        cmd.CommandText = $"DELETE FROM hosted_steering_heads WHERE {Scope}";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"DELETE FROM hosted_inputs WHERE {Scope}";
        cmd.ExecuteNonQuery();
        return true;
    });
}
