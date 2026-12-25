using System.Text;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Experimental Coordination boundary. The caller verifies the actor and supplies
// a stable local chat incarnation and a self-contained envelope (including options).
internal sealed record InputChat(string Root, string Session, string Incarnation);
internal enum InputKind { Queued, Steering }
internal enum InputState { Editable, Claimed, Handed, Consumed, Dropped }
internal sealed record InputClaim(string Attempt, string ServiceMessageId, string? RetryDigest);
internal enum InputProofKind { QueuedTurn, ProviderConsumption }
internal sealed record InputProof(InputProofKind Kind, string Id);
internal sealed record HostedInput(long Revision, string Id, string Actor, InputKind Kind, string Envelope,
    InputState State, InputClaim? Claim, string? NativeId, string? RetryAfter = null, InputProof? Proof = null, Guid? Source = null,
    bool Dismissed = false)
{
    internal bool Visible => !Terminal && !Dismissed;
    internal bool Terminal => State is InputState.Consumed or InputState.Dropped;
}

internal sealed partial class SqliteInputQueue
{
    readonly string path;
    readonly Budget global, perChat;
    readonly TimeProvider clock;

    internal SqliteInputQueue(string path, int maxEntries = 4096, long maxBytes = 32 * 1024 * 1024,
        TimeProvider? clock = null, int maxReceipts = 8192, int chatEntries = 1024,
        long chatBytes = 8 * 1024 * 1024, int chatReceipts = 2048)
    {
        this.path = Path.GetFullPath(path);
        global = Budget.Create(maxEntries, maxBytes, maxReceipts);
        perChat = Budget.Create(chatEntries, chatBytes, chatReceipts);
        this.clock = clock ?? TimeProvider.System;
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, """
            CREATE TABLE IF NOT EXISTS hosted_inputs(
                revision INTEGER PRIMARY KEY AUTOINCREMENT,
                root TEXT NOT NULL, session TEXT NOT NULL, incarnation TEXT NOT NULL,
                pending TEXT NOT NULL, actor TEXT NOT NULL, kind TEXT NOT NULL,
                envelope TEXT NOT NULL, ordinal INTEGER NOT NULL,
                state TEXT NOT NULL, attempt TEXT UNIQUE, service_id TEXT UNIQUE,
                digest TEXT, native_id TEXT, expires INTEGER, retry_after TEXT,
                UNIQUE(root,session,incarnation,pending),
                CHECK((state='Editable') = (attempt IS NULL)),
                CHECK((attempt IS NULL) = (service_id IS NULL)),
                CHECK((state IN ('Consumed','Dropped')) = (expires IS NOT NULL))
            );
            CREATE TABLE IF NOT EXISTS hosted_input_proofs(
                revision INTEGER PRIMARY KEY REFERENCES hosted_inputs(revision) ON DELETE CASCADE,
                source TEXT NOT NULL, proof_id TEXT NOT NULL
            );
            """);
        InitializeSources(db);
        InitializeRetention(db);
        InitializeDrain(db);
    }

    const string Scope = "root=$root AND session=$session AND incarnation=$incarnation";
    static readonly UTF8Encoding Utf8 = new(false, true);
    static string Key(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Contains('\0') || Utf8.GetByteCount(value) > 1024)
            throw new ArgumentException("Invalid input identifier");
        return value;
    }

    // One immediate transaction serializes competing services, including budget
    // checks. No external I/O or callbacks to producers inside this transaction.
    T Transaction<T>(InputChat chat, bool write, Func<SqliteCommand, T> action)
    {
        using var db = write ? StorageDatabase.Open(path) : StorageDatabase.OpenReadOnly(path);
        using var tx = db.BeginTransaction(deferred: !write);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeMilliseconds());
        if (write)
        {
            cmd.CommandText = "DELETE FROM hosted_inputs WHERE expires <= $now";
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.AddWithValue("$root", Key(chat.Root));
        cmd.Parameters.AddWithValue("$session", Key(chat.Session));
        cmd.Parameters.AddWithValue("$incarnation", Key(chat.Incarnation));
        var result = action(cmd);
        tx.Commit();
        return result;
    }

    T Access<T>(InputChat chat, bool write, Func<SqliteCommand, List<HostedInput>, T> action) =>
        Transaction(chat, write, cmd =>
    {
        cmd.CommandText = $"""
            SELECT revision,pending,actor,kind,envelope,state,attempt,service_id,digest,native_id,retry_after,
                   source,proof_id,route,hidden.revision IS NOT NULL
            FROM hosted_inputs LEFT JOIN hosted_input_proofs USING(revision)
            LEFT JOIN hosted_input_sources USING(revision)
            LEFT JOIN hosted_input_dismissals hidden USING(revision)
            WHERE {Scope} AND (expires IS NULL OR expires > $now) ORDER BY ordinal,revision
            """;
        List<HostedInput> rows = [];
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), Enum.Parse<InputKind>(r.GetString(3)),
                    r.GetString(4), Enum.Parse<InputState>(r.GetString(5)),
                    r.IsDBNull(6) ? null : new(r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8)),
                    r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
                    r.IsDBNull(11) ? null : new(Enum.Parse<InputProofKind>(r.GetString(11)), r.GetString(12)),
                    r.IsDBNull(13) ? null : Guid.ParseExact(r.GetString(13), "D"), r.GetBoolean(14)));
        }
        return action(cmd, rows);
    });

    // Read includes dismissed and terminal receipts only when explicitly requested.
    internal HostedInput[] Read(InputChat chat, bool receipts = false) =>
        Access(chat, false, (_, rows) => rows.Where(r => receipts || r.Visible).ToArray());

    // Null expected creates only. An exact repeated set is harmless. A new
    // revision also records recency for the steering mirror independently of order.
    internal HostedInput? Set(InputChat chat, string id, string actor, InputKind kind, string envelope, long? expected = null)
    {
        Key(id);
        Key(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope);
        if (!Enum.IsDefined(kind) || envelope.Contains('\0')) throw new ArgumentException("Invalid hosted input");
        if (Utf8.GetByteCount(envelope) > Math.Min(global.Bytes, perChat.Bytes)) throw new IOException("Input exceeds queue budget");
        return Access<HostedInput?>(chat, true, (cmd, rows) =>
        {
            if (Closing(cmd)) return null;
            var old = rows.SingleOrDefault(r => r.Id == id);
            if (old is not null)
            {
                if (old.Actor != actor || !old.Visible) return null;
                if (old.Kind == kind && old.Envelope == envelope) return old;
                if (old.State != InputState.Editable || old.Revision != expected) return null;
            }
            else if (expected is not null) return null;

            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$actor", actor);
            cmd.Parameters.AddWithValue("$kind", kind.ToString());
            cmd.Parameters.AddWithValue("$payload", envelope);
            cmd.CommandText = $"""
                INSERT OR REPLACE INTO hosted_inputs(root,session,incarnation,pending,actor,kind,envelope,ordinal,state)
                VALUES($root,$session,$incarnation,$id,$actor,$kind,$payload,
                    COALESCE((SELECT ordinal FROM hosted_inputs WHERE {Scope} AND pending=$id),
                             (SELECT COALESCE(MAX(ordinal),0)+1 FROM hosted_inputs WHERE {Scope})), 'Editable')
                RETURNING revision
                """;
            var revision = (long)cmd.ExecuteScalar()!;
            CheckBudget(cmd, perChat, chatOnly: true);
            CheckBudget(cmd, global, chatOnly: false);
            return new(revision, id, actor, kind, envelope, InputState.Editable, null, null);
        });
    }

    internal bool Remove(InputChat chat, long revision) => Access(chat, true, (cmd, _) =>
    {
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.CommandText = $"DELETE FROM hosted_inputs WHERE {Scope} AND revision=$rev AND state='Editable'";
        return cmd.ExecuteNonQuery() == 1;
    });

    internal bool Reorder(InputChat chat, long[] expected, long[] order) => Access(chat, true, (cmd, rows) =>
    {
        var active = rows.Where(r => r.Visible).ToArray();
        if (!active.Select(r => r.Revision).SequenceEqual(expected) || !expected.Order().SequenceEqual(order.Order()))
            return false;
        for (int i = 0; i < order.Length; i++)
            if (active[i].State != InputState.Editable && active[i].Revision != order[i]) return false;
        cmd.CommandText = $"UPDATE hosted_inputs SET ordinal=$pos WHERE {Scope} AND revision=$rev";
        var pos = cmd.Parameters.Add("$pos", SqliteType.Integer);
        var rev = cmd.Parameters.Add("$rev", SqliteType.Integer);
        for (int i = 0; i < order.Length; i++)
        {
            pos.Value = i;
            rev.Value = order[i];
            cmd.ExecuteNonQuery();
        }
        return true;
    });

    // Only the caller receiving a fresh claim may dispatch. A recovered claim
    // means unknown, even if the previous process died before the actual send.
    internal HostedInput? TryClaim(InputChat chat, long revision, InputKind operation, string? retryDigest = null,
        string? retryAfter = null) =>
        Access<HostedInput?>(chat, true, (cmd, rows) =>
        {
            if (Closing(cmd)) return null;
            var row = rows.SingleOrDefault(r => r.Revision == revision);
            if (row is not { State: InputState.Editable } || row.Kind != operation ||
                row.RetryAfter != retryAfter) return null;
            if (operation == InputKind.Queued &&
                (rows.Any(r => !r.Terminal && r.Kind == operation && r.State != InputState.Editable) ||
                 rows.First(r => !r.Terminal && r.Kind == operation) != row)) return null;
            if (retryDigest != null && rows.Any(r => r.Kind == operation && r.Claim?.RetryDigest == retryDigest))
                return null;
            var claim = new InputClaim(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
                retryDigest is null ? null : Key(retryDigest));
            cmd.Parameters.AddWithValue("$rev", revision);
            cmd.Parameters.AddWithValue("$attempt", claim.Attempt);
            cmd.Parameters.AddWithValue("$service", claim.ServiceMessageId);
            cmd.Parameters.AddWithValue("$digest", (object?)claim.RetryDigest ?? DBNull.Value);
            cmd.CommandText = $"""
                UPDATE hosted_inputs SET state='Claimed',attempt=$attempt,service_id=$service,digest=$digest
                WHERE {Scope} AND revision=$rev AND state='Editable'
                """;
            return cmd.ExecuteNonQuery() == 1 ? row with { State = InputState.Claimed, Claim = claim } : null;
        });

    // Only a definitive non-injection permits another attempt. The attempt
    // token fences late responses. RetryAfter also fences delayed claimants
    // without changing the user edit order or the latest steering mirror.
    internal bool PromptRequired(InputChat chat, string attempt) => Access(chat, true, (cmd, rows) =>
    {
        // A definitive non-injection after dismissal ends the attempt. There
        // is no pending body to restore and dismissal alone never gets here.
        if (rows.Any(r => r.Dismissed && r.State == InputState.Claimed && r.Claim?.Attempt == attempt))
            return RecordCore(cmd, rows, attempt, InputState.Dropped, null, null, null, null);
        cmd.Parameters.AddWithValue("$attempt", Key(attempt));
        cmd.CommandText = $"""
            UPDATE hosted_inputs SET state='Editable',retry_after=attempt,attempt=NULL,service_id=NULL,digest=NULL
            WHERE {Scope} AND attempt=$attempt AND kind='Steering' AND state='Claimed'
            """;
        return cmd.ExecuteNonQuery() == 1;
    });

    internal bool Handed(InputChat chat, string attempt, string? nativeId = null) =>
        Record(chat, attempt, InputState.Handed, nativeId);

    internal bool Drop(InputChat chat, string attempt) => Record(chat, attempt, InputState.Dropped);

    // A queued entry leaves the scheduler when its own turn starts. This says
    // nothing about whether the model has seen the content.
    internal bool StartedQueuedTurn(InputChat chat, string attempt, string queuedMessageId, string turnId) =>
        Record(chat, attempt, InputState.Consumed, proof: new(InputProofKind.QueuedTurn, Key(turnId)),
            pending: Key(queuedMessageId));

    // Only a trusted producer observation correlated by Runtime to this exact
    // attempt and service message qualifies. No existing ACP echo implies this.
    internal bool ProviderConsumed(InputChat chat, string attempt, string serviceMessageId,
        string receiptId, string? nativeId = null) =>
        Record(chat, attempt, InputState.Consumed, nativeId,
            new(InputProofKind.ProviderConsumption, Key(receiptId)), service: Key(serviceMessageId));

    bool Record(InputChat chat, string attempt, InputState evidence, string? nativeId = null,
        InputProof? proof = null, string? pending = null, string? service = null) =>
        Access(chat, true, (cmd, rows) => RecordCore(cmd, rows, attempt, evidence, nativeId, proof, pending, service));

    static bool RecordCore(SqliteCommand cmd, List<HostedInput> rows, string attempt, InputState evidence,
        string? nativeId, InputProof? proof, string? pending, string? service, Guid? route = null)
    {
        Key(attempt);
        var row = rows.SingleOrDefault(r => r.Claim?.Attempt == attempt);
        if (row is null ||
            (row.Source != route && (nativeId != null || proof != null)) ||
            (row.NativeId != null && nativeId != null && row.NativeId != nativeId) ||
            (row.Terminal && row.State != evidence && evidence != InputState.Handed)) return false;
        if (proof != null)
        {
            if (proof.Kind == InputProofKind.QueuedTurn &&
                (row.Kind != InputKind.Queued || row.Id != pending ||
                 row.State is not (InputState.Handed or InputState.Consumed))) return false;
            if (proof.Kind == InputProofKind.ProviderConsumption &&
                (row.Kind != InputKind.Steering || row.Claim!.ServiceMessageId != service)) return false;
            // Old terminal receipts without evidence stay unclassified.
            if (row.Terminal) return row.Proof == proof && (nativeId == null || nativeId == row.NativeId);
            if (rows.Any(r => r.Proof == proof)) return false;
            cmd.Parameters.AddWithValue("$rev", row.Revision);
            cmd.Parameters.AddWithValue("$source", proof.Kind.ToString());
            cmd.Parameters.AddWithValue("$proof", proof.Id);
            cmd.CommandText = "INSERT INTO hosted_input_proofs(revision,source,proof_id) VALUES($rev,$source,$proof)";
            cmd.ExecuteNonQuery();
        }
        var state = row.Terminal ? row.State : evidence;
        cmd.Parameters.AddWithValue("$attempt", attempt);
        cmd.Parameters.AddWithValue("$state", state.ToString());
        cmd.Parameters.AddWithValue("$native", nativeId == null ? DBNull.Value : Key(nativeId));
        cmd.Parameters.AddWithValue("$ttl", (long)SessionJournal.PromptReceiptRetention.TotalMilliseconds);
        cmd.CommandText = $"""
            UPDATE hosted_inputs SET state=$state,native_id=COALESCE(native_id,$native),
                envelope=CASE WHEN $state='Handed' THEN envelope ELSE '' END,
                expires=CASE WHEN $state='Handed' THEN NULL ELSE COALESCE(expires,$now+$ttl) END
            WHERE {Scope} AND attempt=$attempt
            """;
        if (cmd.ExecuteNonQuery() != 1) throw new IOException("Input claim changed during settlement");
        return true;
    }
}
