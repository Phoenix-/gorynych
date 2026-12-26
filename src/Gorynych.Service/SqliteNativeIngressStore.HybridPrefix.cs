using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gorynych.Service.Hosts;
using Microsoft.Data.Sqlite;
using Cursor = Gorynych.Service.NativeIngress.Cursor;
using Preview = Gorynych.Service.AgentHost.NativeWriter.Preview;

namespace Gorynych.Service;

[JsonSerializable(typeof(SqliteNativeIngressStore.HybridEntry))]
internal partial class HybridJson;

internal sealed partial class SqliteNativeIngressStore
{
    internal sealed record HybridPrefix(Preview Preview, HybridTurn[] Turns, string Digest);

    // Hash the stored bytes, including the previous hash. Only the first
    // entry needs to carry the complete overlap with the original dialogue.
    internal sealed record HybridEntry(NativeScope Scope, Guid Attachment, Cursor Checkpoint,
        string Digest, NativeHostRead.ResumeSample? Sample, string? Previous, HybridTurn Turn);

    sealed record CheckedPrefix(HybridPrefix Prefix, Guid Attachment, string? Previous, HashSet<string> Ids);

    static CheckedPrefix? LoadPrefix(SqliteCommand cmd, NativeScope scope, SessionFeed.HistoricalDialogue old)
    {
        cmd.CommandText = """
            SELECT count(*) FROM sqlite_master WHERE type='table'
            AND name IN ('native_hybrid_heads','native_hybrid_turns')
            """;
        var tables = (long)cmd.ExecuteScalar()!;
        if (tables == 0) return null;
        if (tables != 2) throw new InvalidDataException("Partial hybrid schema");

        cmd.CommandText = "SELECT ordinal,digest FROM native_hybrid_heads WHERE adapter=$a AND root=$r";
        long count = 0;
        string? digest = null;
        using (var head = cmd.ExecuteReader())
        {
            if (head.Read())
            {
                count = head.GetInt64(0);
                digest = head.GetString(1);
                if (count < 1) throw new InvalidDataException("Invalid hybrid head");
            }
        }

        cmd.CommandText = """
            SELECT ordinal,payload FROM native_hybrid_turns WHERE adapter=$a AND root=$r ORDER BY ordinal
            """;
        using var rows = cmd.ExecuteReader();
        var turns = new List<HybridTurn>();
        var seen = HybridIdentities(old);
        Preview? preview = null;
        Guid token = default;
        string? previous = null, current = null;
        while (rows.Read())
        {
            if (rows.GetInt64(0) != turns.Count + 1L || turns.Count >= count || rows[1] is not byte[] bytes ||
                JsonSerializer.Deserialize(bytes, HybridJson.Default.HybridEntry) is not { Turn: { } turn } entry ||
                entry.Scope != scope || entry.Checkpoint != old.Checkpoint || entry.Digest != old.Digest ||
                entry.Previous != current || entry.Attachment == Guid.Empty)
                throw new InvalidDataException("Invalid hybrid predecessor");
            if (preview == null)
            {
                if (entry.Sample is not { Replay.History.Count: > 0, Tail.Count: > 0 } sample ||
                    !ValidInitialSample(old, sample)) throw new InvalidDataException("Invalid hybrid overlap");
                preview = new(old, sample);
                token = entry.Attachment;
            }
            else if (entry.Sample != null || entry.Attachment != token)
                throw new InvalidDataException("Unexpected hybrid attachment");

            var after = turns.Count == 0 ? preview.Sample.Next : turns[^1].End;
            if (!ValidateHybridTurn(turn, after, seen, scope.Root))
                throw new InvalidDataException("Invalid hybrid turn");
            turns.Add(turn);
            previous = current;
            current = Convert.ToHexString(SHA256.HashData(bytes));
        }
        if (count != turns.Count || current != digest) throw new InvalidDataException("Incomplete hybrid prefix");
        return preview == null ? null : new(new(preview, turns.ToArray(), current!), token, previous, seen);
    }

    internal HybridPrefix? ReadHybridPrefix(NativeScope scope)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = ScopedCommand(db, tx, scope);
            var view = ReadSnapshot(db, tx, scope, true, null, true, null);
            return SessionFeed.DecodeDialogue(scope, view) is { } old ? LoadPrefix(cmd, scope, old)?.Prefix : null;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return null; }
        catch (SqliteException e) { throw new IOException("Cannot read hybrid prefix", e); }
    }

    internal NativeCommitResult AppendHybrid(NativeScope scope, Guid attachment, Preview preview,
        string? expectedDigest, HybridTurn turn)
    {
        if (scope.Adapter != "codex-acp" || attachment == Guid.Empty) return NativeCommitResult.Conflict;
        var prior = preview.Previous;
        var entry = new HybridEntry(scope, attachment, prior.Checkpoint, prior.Digest,
            expectedDigest == null ? preview.Sample : null, expectedDigest, turn);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, HybridJson.Default.HybridEntry);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            var view = ReadSnapshot(db, tx, scope, true, attachment, true, preview.Sample.Next.Connection);
            if (SessionFeed.DecodeDialogue(scope, view) is not { } old || old.Checkpoint != prior.Checkpoint ||
                old.Digest != prior.Digest) return NativeCommitResult.Conflict;
            using var cmd = ScopedCommand(db, tx, scope);
            var saved = LoadPrefix(cmd, scope, old);
            if (saved != null)
            {
                if (saved.Attachment != attachment || !saved.Prefix.Preview.SameAs(preview))
                    return NativeCommitResult.Conflict;
                if (saved.Previous == expectedDigest && saved.Prefix.Digest == digest)
                    return NativeCommitResult.Unchanged;
            }
            if (saved?.Prefix.Digest != expectedDigest) return NativeCommitResult.Conflict;

            // Validate the same frozen representation that will be read back.
            var frozen = JsonSerializer.Deserialize(bytes, HybridJson.Default.HybridEntry)!;
            if (saved == null && (frozen.Sample is not { Replay.History.Count: > 0, Tail.Count: > 0 } sample ||
                !ValidInitialSample(old, sample))) return NativeCommitResult.Conflict;
            var after = saved?.Prefix.Turns[^1].End ?? frozen.Sample!.Next;
            if (!ValidateHybridTurn(frozen.Turn, after, saved?.Ids ?? HybridIdentities(old), scope.Root))
                return NativeCommitResult.Conflict;

            var before = BeforeGrowth(db, tx);
            if (saved == null)
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS native_hybrid_turns(
                        adapter TEXT NOT NULL, root TEXT NOT NULL, ordinal INTEGER NOT NULL, payload BLOB NOT NULL,
                        PRIMARY KEY(adapter,root,ordinal));
                    CREATE TABLE IF NOT EXISTS native_hybrid_heads(
                        adapter TEXT NOT NULL, root TEXT NOT NULL, ordinal INTEGER NOT NULL, digest TEXT NOT NULL,
                        PRIMARY KEY(adapter,root))
                    """;
                cmd.ExecuteNonQuery();
            }
            cmd.Parameters.AddWithValue("$i", (saved?.Prefix.Turns.Length ?? 0) + 1);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.CommandText = "INSERT INTO native_hybrid_turns(adapter,root,ordinal,payload) VALUES($a,$r,$i,$bytes)";
            WriteSingleRow(cmd);
            cmd.Parameters.AddWithValue("$digest", digest);
            cmd.CommandText = """
                INSERT INTO native_hybrid_heads(adapter,root,ordinal,digest) VALUES($a,$r,$i,$digest)
                ON CONFLICT(adapter,root) DO UPDATE SET ordinal=$i,digest=$digest
                """;
            WriteSingleRow(cmd);
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid hybrid entry", e); }
        catch (SqliteException e) { throw new IOException("Cannot append hybrid turn", e); }
    }
}
