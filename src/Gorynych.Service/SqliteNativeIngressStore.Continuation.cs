using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;
using Microsoft.Data.Sqlite;
using Cursor = Gorynych.Service.NativeIngress.Cursor;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Service;

internal sealed partial class SqliteNativeIngressStore
{
    // One bounded, historical observation per scope. The marker and end
    // are not recovery checkpoints and this type grants no live authority.
    internal sealed record HistoricalContinuation(SessionFeed.HistoricalDialogue Previous,
        Cursor Marker, Cursor End, IReadOnlyList<NativeSessionUpdate> Rows, JsonObject LastState);

    sealed record SavedSuffix(Guid Attachment, Cursor Marker, NativeIngress.Batch Batch, JsonObject RootState);

    static SavedSuffix? LoadSuffix(SqliteCommand cmd, Cursor previous, string digest)
    {
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='native_continuations'";
        if (cmd.ExecuteScalar() is null) return null;
        cmd.CommandText = """
            SELECT predecessor,position,digest,attachment,connection,marker,suffix
            FROM native_continuations WHERE adapter=$a AND root=$r
            """;
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(0) != previous.Connection.ToString("D") || row.GetInt64(1) != previous.Position ||
            row.GetString(2) != digest ||
            !Guid.TryParseExact(row.GetString(3), "D", out var attachment) || attachment == Guid.Empty ||
            !Guid.TryParseExact(row.GetString(4), "D", out var connection) || connection == Guid.Empty ||
            connection == previous.Connection || row.GetInt64(5) <= 0)
            throw new InvalidDataException("Invalid continuation binding");
        var marker = new Cursor(connection, previous.Root, row.GetInt64(5));
        var batch = NativeHostRead.DecodeSuffix(JsonNode.Parse(row.GetString(6)), marker);
        if (batch?.Proof == null || LastState(batch.Updates, previous.Root) is not { } state)
            throw new InvalidDataException("Invalid continuation suffix");
        return new(attachment, marker, batch, state);
    }

    static JsonObject? LastState(IReadOnlyList<NativeSessionUpdate> rows, string root)
    {
        JsonObject? last = null;
        foreach (var row in rows)
        {
            bool isRoot = row.SessionId == root;
            if (row.History || string.IsNullOrWhiteSpace(row.SessionId) ||
                row.OwnerSessionId != (isRoot ? null : root)) return null;
            var kind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
            if (string.IsNullOrWhiteSpace(kind) || kind == "replay_complete") return null;
            if (isRoot && kind == "state_update") last = row.Update;
        }
        return last;
    }

    internal HistoricalContinuation? ReadContinuation(NativeScope scope) => ReadSaved(scope, null);

    // Check an observation at the SQLite snapshot only. Runtime must still
    // fence the live route and publication frontier at registration.
    internal HistoricalContinuation? ReadContinuation(NativeScope scope, Observation expected) =>
        ReadSaved(scope, expected ?? throw new ArgumentNullException(nameof(expected)));

    HistoricalContinuation? ReadSaved(NativeScope scope, Observation? expected)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var tx = db.BeginTransaction(deferred: true);
            var view = ReadSnapshot(db, tx, scope, true, expected?.Attachment, true, expected?.Next.Connection);
            if (SessionFeed.DecodeDialogue(scope, view) is not { } previous) return null;
            using var cmd = ScopedCommand(db, tx, scope);
            if (LoadSuffix(cmd, previous.Checkpoint, previous.Digest) is not { } old) return null;
            if (expected != null && (old.Attachment != expected.Attachment ||
                previous.Checkpoint != expected.Previous.Checkpoint || previous.Digest != expected.Previous.Digest ||
                old.Marker != expected.Marker || old.Batch.Next != expected.Next || old.Batch.Proof != expected.Prefix ||
                !JsonNode.DeepEquals(old.RootState, expected.CurrentState))) return null;
            return new(previous, old.Marker, old.Batch.Next, old.Batch.Updates, old.RootState);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return null; }
        catch (SqliteException e) { throw new IOException("Cannot read native continuation", e); }
    }

    // Only Runtime can attest the replay overlap. It supplies either the
    // entire observation or a delta plus the proof of the complete suffix.
    internal NativeCommitResult CommitContinuation(NativeScope scope, Observation sample)
    {
        var previous = sample.Previous.Checkpoint;
        var marker = sample.Marker;
        var next = sample.Next;
        var proof = sample.Prefix;
        if (sample.Attachment == Guid.Empty || previous.Root != scope.Root || marker.Root != scope.Root ||
            next.Root != scope.Root || marker.Connection == previous.Connection || marker.Connection == Guid.Empty ||
            next.Connection != marker.Connection || marker.Position <= 0 || proof.After != marker.Position ||
            next.Position < marker.Position || next.Position - marker.Position < proof.Count ||
            proof.Count < sample.Delta.Count)
            return NativeCommitResult.Conflict;
        int skip = proof.Count - sample.Delta.Count;
        if (skip == 0)
        {
            if (sample.PreviousEnd != null || sample.PreviousPrefix != null)
                return NativeCommitResult.Conflict;
        }
        else if (sample.PreviousEnd is not { } end || sample.PreviousPrefix?.Count != skip ||
            end.Connection != next.Connection || end.Root != next.Root || end.Position < marker.Position ||
            end.Position - marker.Position < skip || next.Position - end.Position < sample.Delta.Count)
            return NativeCommitResult.Conflict;

        var delta = sample.Delta.Select(r => r with { Update = r.Update.DeepClone().AsObject() }).ToArray();
        var state = sample.CurrentState.DeepClone();
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            if (!MayWrite(db, tx, scope, sample.Attachment, next.Connection) || Read(db, tx, scope) != previous)
                return NativeCommitResult.Conflict;
            using var cmd = ScopedCommand(db, tx, scope);
            if (!MatchesInputs(cmd, new(sample.Previous.Digest, null))) return NativeCommitResult.Conflict;
            var old = LoadSuffix(cmd, previous, sample.Previous.Digest);
            if (old != null && (old.Marker != marker || old.Batch.Next.Position > next.Position ||
                old.Batch.Updates.Count > proof.Count || old.Attachment != sample.Attachment && skip != 0))
                return NativeCommitResult.Conflict;
            if (skip != 0)
            {
                if (old == null) return NativeCommitResult.Gap;
                // Empty advances change the end even when every row is identical.
                // A lost reply can only be acknowledged after checking both the
                // claimed starting prefix and the entire result below.
                if (next == old.Batch.Next)
                {
                    if (skip > old.Batch.Updates.Count ||
                        NativeRangeProof.Create(marker.Position, sample.PreviousEnd!.Value,
                            old.Batch.Updates.Take(skip).ToArray()) != sample.PreviousPrefix)
                        return NativeCommitResult.Conflict;
                }
                else if (sample.PreviousEnd != old.Batch.Next || sample.PreviousPrefix != old.Batch.Proof)
                    return NativeCommitResult.Conflict;
            }

            // Replaying the same delta after a lost response must also
            // reproduce the saved prefix. Preserve repeated equal chunks.
            NativeSessionUpdate[] rows = skip == 0 ? delta : [.. old!.Batch.Updates.Take(skip), .. delta];
            if (LastState(rows, scope.Root) is not { } last || !JsonNode.DeepEquals(last, state) ||
                NativeRangeProof.Create(marker.Position, next, rows) != proof)
                return NativeCommitResult.Conflict;
            if (old != null)
            {
                var count = old.Batch.Updates.Count;
                if (next == old.Batch.Next)
                {
                    if (proof != old.Batch.Proof) return NativeCommitResult.Conflict;
                    if (old.Attachment == sample.Attachment) return NativeCommitResult.Unchanged;
                }
                // A growing delta uses the verified stored rows directly.
                // A full sample must independently reproduce that prefix.
                else if (skip == 0 && (proof.Count - count > next.Position - old.Batch.Next.Position ||
                    NativeRangeProof.Create(marker.Position, old.Batch.Next, rows[..count]) != old.Batch.Proof))
                    return NativeCommitResult.Conflict;
            }

            var before = BeforeGrowth(db, tx);
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS native_continuations(
                    adapter TEXT NOT NULL, root TEXT NOT NULL, predecessor TEXT NOT NULL,
                    position INTEGER NOT NULL, digest TEXT NOT NULL, attachment TEXT NOT NULL,
                    connection TEXT NOT NULL, marker INTEGER NOT NULL, suffix TEXT NOT NULL,
                    PRIMARY KEY(adapter,root))
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO native_continuations(adapter,root,predecessor,position,digest,attachment,connection,marker,suffix)
                VALUES($a,$r,$p,$n,$d,$t,$c,$m,$s)
                ON CONFLICT(adapter,root) DO UPDATE SET attachment=$t,suffix=$s
                """;
            cmd.Parameters.AddWithValue("$p", previous.Connection.ToString("D"));
            cmd.Parameters.AddWithValue("$n", previous.Position);
            cmd.Parameters.AddWithValue("$d", sample.Previous.Digest);
            cmd.Parameters.AddWithValue("$t", sample.Attachment.ToString("D"));
            cmd.Parameters.AddWithValue("$c", next.Connection.ToString("D"));
            cmd.Parameters.AddWithValue("$m", marker.Position);
            cmd.Parameters.AddWithValue("$s", NativeHostRead.EncodeSuffix(new(next, false, rows) { Proof = proof }));
            WriteSingleRow(cmd);
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid stored continuation", e); }
        catch (SqliteException e) { throw new IOException("Cannot save native continuation", e); }
    }
}
