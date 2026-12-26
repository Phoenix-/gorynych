using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteNativeIngressStore
{
    internal sealed record NativeView(NativeIngress.HostCut? Base,
        IReadOnlyList<NativeSessionUpdate> Tail, NativeIngress.Cursor Checkpoint)
    {
        // The global checkpoint may include later advances solely for other
        // roots. Never infer the last root position inside a sparse batch.
        internal DialogueData? Inputs { get; init; }
        internal string? DialogueChain { get; init; }
        internal NativeIngress.Cursor? BeforeEmptySuffix { get; init; }

        internal bool CoversPublication(NativeIngress.Cursor? published) =>
            BeforeEmptySuffix is { } boundary && (published == Checkpoint || published == boundary);
    }

    static SqliteCommand ScopedCommand(SqliteConnection db, SqliteTransaction tx, NativeScope scope)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        return cmd;
    }

    // Only the explicit host cut path supplies an installer. A resume marker
    // or a gap high-water mark cannot establish the projection at that point.
    internal NativeCommitResult InstallBase(NativeScope scope, Guid attachment,
        NativeIngress.Cursor? expected, NativeIngress.HostCut snapshot, string hostId) =>
        InstallCore(scope, attachment, expected, snapshot, hostId, null);

    NativeCommitResult InstallCore(NativeScope scope, Guid attachment, NativeIngress.Cursor? expected,
        NativeIngress.HostCut snapshot, string hostId, DialogueWrite? dialogue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Root);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        var end = snapshot.End;
        if (end.Root != scope.Root || end.Position < 0 || end.Connection == Guid.Empty ||
            expected is { } prior && (prior.Root != scope.Root || prior.Connection == Guid.Empty || prior.Position < 0))
            throw new ArgumentException("Invalid snapshot cursor");

        var frozen = NativeHostRead.EncodeBase(snapshot);
        if (NativeHostRead.DecodeBase(frozen, end)?.End != end)
            throw new ArgumentException("Invalid native projection", nameof(snapshot));
        var json = frozen.ToJsonString();
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            if (!MayWrite(db, tx, scope, attachment, end.Connection)) return NativeCommitResult.Conflict;
            CheckCapacity(db, tx);
            var actual = Read(db, tx, scope);
            using var cmd = ScopedCommand(db, tx, scope);
            if (dialogue != null && (actual != null || ReadInputs(cmd) != null)) return NativeCommitResult.Conflict;
            cmd.Parameters.AddWithValue("$c", end.Connection.ToString("D"));
            cmd.Parameters.AddWithValue("$n", end.Position);
            cmd.Parameters.AddWithValue("$h", hostId);
            cmd.CommandText = """
                SELECT snapshot FROM native_bases
                WHERE adapter=$a AND root=$r AND connection=$c AND position=$n
                """;
            // A lost installation response can arrive after more patches.
            // Never rewind the checkpoint or consult retired bases for this retry.
            if (cmd.ExecuteScalar() is string previous)
                return actual is { } cursor && cursor.Connection == end.Connection && cursor.Position >= end.Position &&
                    (previous == json || JsonNode.DeepEquals(JsonNode.Parse(previous), frozen))
                    ? NativeCommitResult.Unchanged : NativeCommitResult.Conflict;
            if (actual != expected || actual is { } active &&
                active.Connection == end.Connection && active.Position > end.Position)
                return NativeCommitResult.Conflict;

            // A standalone cut cannot rebind the saved inputs to another
            // graph. Preserve the last paired prefix, including on a new GUID.
            if (dialogue == null && HasInputTable(cmd))
            {
                cmd.CommandText = "SELECT 1 FROM native_dialogue_v1 WHERE adapter=$a AND root=$r";
                if (cmd.ExecuteScalar() != null) return NativeCommitResult.Conflict;
            }
            cmd.Parameters.AddWithValue("$snapshot", json);
            ReplaceView(cmd, db, tx, actual != null);
            if (dialogue?.Data is { } data)
            {
                var before = BeforeGrowth(db, tx);
                using var input = ScopedCommand(db, tx, scope);
                WriteInputs(input, data);
                FinishGrowth(db, tx, scope, before);
            }
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (SqliteException e) { throw new IOException("Native base install failed. Recheck the view before retry.", e); }
    }

    static void Retire(SqliteCommand cmd)
    {
        cmd.CommandText = """
            INSERT INTO native_retired_views(adapter,root,connection,position,host,base_position,base_host,snapshot)
            SELECT c.adapter,c.root,c.connection,c.position,c.host,b.position,b.host,b.snapshot
            FROM native_checkpoints c LEFT JOIN native_bases b USING(adapter,root)
            WHERE c.adapter=$a AND c.root=$r
            """;
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing native checkpoint");
        cmd.CommandText = "SELECT last_insert_rowid()";
        cmd.Parameters.AddWithValue("$view", cmd.ExecuteScalar());
        cmd.CommandText = """
            INSERT INTO native_retired_patches(view_id,after_position,next_position,ordinal,
                host,session_id,owner,history,interval,patch)
            SELECT $view,after_position,next_position,ordinal,host,session_id,owner,history,interval,patch
            FROM native_patches WHERE adapter=$a AND root=$r;
            DELETE FROM native_patches WHERE adapter=$a AND root=$r;
            UPDATE native_ranges SET retired_view=$view
            WHERE adapter=$a AND root=$r AND retired_view=0;
            """;
        cmd.ExecuteNonQuery();
    }

    // Old captures remain available to diagnostics. Only a source-checked
    // base with uninterrupted checked advances is eligible for native replay.
    internal NativeView? ReadVerifiedView(NativeScope scope) => Verified(scope, null);

    // Check route ownership at the same snapshot as the view. The caller
    // must still validate the live attachment when registering the replay.
    internal NativeView? ReadVerifiedView(NativeScope scope, Guid attachment) =>
        attachment == Guid.Empty ? null : Verified(scope, attachment);

    NativeView? Verified(NativeScope scope, Guid? attachment)
    {
        try { return ReadSnapshot(scope, verify: true, attachment); }
        catch (InvalidDataException) { return null; }
    }

    internal NativeView? ReadView(NativeScope scope) => ReadSnapshot(scope, verify: false, null);

    internal NativeView? ReadDialogueView(NativeScope scope)
    {
        try { return ReadSnapshot(scope, true, null, dialogue: true); }
        catch (InvalidDataException) { return null; }
    }

    // The returned graph belongs to the predecessor. Check its successor
    // in the same SQLite snapshot, without making the old cursor live.
    internal NativeView? ReadReplacementView(NativeScope scope, Guid attachment, Guid connection)
    {
        if (attachment == Guid.Empty || connection == Guid.Empty) return null;
        try { return ReadSnapshot(scope, true, attachment, dialogue: true, successor: connection); }
        catch (InvalidDataException) { return null; }
    }

    NativeView? ReadSnapshot(NativeScope scope, bool verify, Guid? attachment, bool dialogue = false,
        Guid? successor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Root);
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var tx = db.BeginTransaction(deferred: true);
            return ReadSnapshot(db, tx, scope, verify, attachment, dialogue, successor);
        }
        catch (SqliteException e) { throw new IOException("Cannot read native view", e); }
        catch (JsonException e) { throw new InvalidDataException("Invalid native view JSON", e); }
    }

    static NativeView? ReadSnapshot(SqliteConnection db, SqliteTransaction tx, NativeScope scope,
        bool verify, Guid? attachment, bool dialogue, Guid? successor)
    {
        if (Read(db, tx, scope) is not { } checkpoint) return null;
        if (successor == checkpoint.Connection) return null;
        if (attachment is { } token && !MayWrite(db, tx, scope, token, successor ?? checkpoint.Connection))
            return null;
        using var cmd = ScopedCommand(db, tx, scope);
        var inputs = dialogue ? ReadInputs(cmd) : null;
        if (dialogue && inputs == null) return null;
        var snapshot = ReadBase(cmd, checkpoint);
        if (verify && snapshot?.Proof == null) return null;
        List<(long After, long Next)>? bounds = verify ? [] : null;
        var tail = ReadPatches(cmd, checkpoint, snapshot?.End.Position ?? 0, bounds);
        string? chain = dialogue ? snapshot!.Proof!.Digest : null;
        if (verify && !Covered(cmd, snapshot!.End, checkpoint, tail, bounds!, ref chain)) return null;
        return new(snapshot, tail, checkpoint)
        {
            Inputs = inputs, DialogueChain = chain,
            BeforeEmptySuffix = bounds == null ? null : bounds.Count == 0 ? snapshot!.End :
                checkpoint with { Position = bounds[^1].Next }
        };
    }

    static NativeIngress.HostCut? ReadBase(SqliteCommand cmd, NativeIngress.Cursor checkpoint)
    {
        cmd.CommandText = "SELECT connection,position,snapshot FROM native_bases WHERE adapter=$a AND root=$r";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        var end = checkpoint with { Position = row.GetInt64(1) };
        if (row.GetString(0) != checkpoint.Connection.ToString("D") || end.Position < 0 ||
            end.Position > checkpoint.Position ||
            NativeHostRead.DecodeBase(JsonNode.Parse(row.GetString(2)), end) is not { } snapshot || snapshot.End != end)
            throw new InvalidDataException("Invalid stored native base");
        return snapshot;
    }

    static bool Covered(SqliteCommand cmd, NativeIngress.Cursor cut, NativeIngress.Cursor checkpoint,
        List<NativeSessionUpdate> tail, List<(long After, long Next)> bounds, ref string? chain)
    {
        cmd.CommandText = """
            SELECT connection,after_position,next_position,row_count,digest FROM native_ranges
            WHERE adapter=$a AND root=$r AND retired_view=0 ORDER BY next_position
            """;
        using var rows = cmd.ExecuteReader();
        var position = cut.Position;
        int offset = 0;
        while (rows.Read())
        {
            long after = rows.GetInt64(1), next = rows.GetInt64(2), count = rows.GetInt64(3);
            if (rows.GetString(0) != checkpoint.Connection.ToString("D") ||
                after != position || next <= after || next > checkpoint.Position ||
                count < 0 || count > next - after || count > tail.Count - offset) return false;
            for (int i = 0; i < count; i++)
                if (bounds[offset + i] != (after, next)) return false;
            var proof = NativeRangeProof.Create(after, checkpoint with { Position = next },
                tail.GetRange(offset, (int)count));
            if (proof.Digest != rows.GetString(4)) return false;
            if (chain != null) chain = proof.Extend(chain);
            offset += (int)count;
            position = next;
        }
        return position == checkpoint.Position && offset == tail.Count;
    }

    static List<NativeSessionUpdate> ReadPatches(SqliteCommand cmd, NativeIngress.Cursor checkpoint, long floor,
        List<(long After, long Next)>? bounds)
    {
        cmd.CommandText = """
            SELECT connection,after_position,next_position,ordinal,session_id,owner,history,interval,patch
            FROM native_patches WHERE adapter=$a AND root=$r ORDER BY next_position,ordinal
            """;
        using var rows = cmd.ExecuteReader();
        List<NativeSessionUpdate> tail = [];
        var connection = checkpoint.Connection.ToString("D");
        long start = floor, end = floor, ordinal = 0;
        while (rows.Read())
        {
            var after = rows.GetInt64(1);
            var next = rows.GetInt64(2);
            if (next != end)
            {
                // Empty filtered ranges advance the checkpoint without rows.
                if (after < end) throw new InvalidDataException("Overlapping native batches");
                start = after;
                end = next;
                ordinal = 0;
            }
            var id = rows.GetString(4);
            var owner = rows.IsDBNull(5) ? null : rows.GetString(5);
            var history = rows.GetInt64(6);
            Guid? interval = null;
            if (!rows.IsDBNull(7))
            {
                if (!Guid.TryParseExact(rows.GetString(7), "D", out var value))
                    throw new InvalidDataException("Invalid stored foreground interval");
                interval = value;
            }
            if (rows.GetString(0) != connection || after != start || end <= start || end > checkpoint.Position ||
                ordinal >= end - start || rows.GetInt64(3) != ordinal || string.IsNullOrWhiteSpace(id) ||
                (owner ?? id) != checkpoint.Root || history is not (0 or 1) ||
                JsonNode.Parse(rows.GetString(8)) is not JsonObject patch ||
                string.IsNullOrWhiteSpace(UpdateMetadata.Text(patch["sessionUpdate"])))
                throw new InvalidDataException("Invalid stored native patch");
            bounds?.Add((after, next));
            tail.Add(new(id, owner, patch) { History = history == 1, ForegroundInterval = interval });
            ordinal++;
        }
        return tail;
    }
}
