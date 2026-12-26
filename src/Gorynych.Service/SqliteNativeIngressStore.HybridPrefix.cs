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
    internal sealed record HybridPrefix(Preview Preview, HybridTurn[] Turns, string Digest)
    {
        internal Preview LatestPreview { get; init; } = Preview;
    }

    // Hash the stored bytes, including the previous hash. Only the first
    // entry of each segment needs to carry the complete overlap with the original dialogue.
    internal sealed record HybridEntry(NativeScope Scope, Guid Attachment, Cursor Checkpoint,
        string Digest, NativeHostRead.ResumeSample? Sample, string? Previous, HybridTurn Turn, Cursor? PreviousEnd = null);

    sealed record CheckedPrefix(HybridPrefix Prefix, Guid Attachment, string? Previous, HashSet<string> Ids, HashSet<Guid> Owners);

    // One writer-local hint. Keep IDs and hashes only, never frames or caller-owned
    // JSON. A hit still requires the exact bytes of every row in the transaction.
    sealed record VerifiedAppend(NativeScope Scope, Guid Token, Cursor Checkpoint, string Dialogue,
        string Sample, Cursor End, string[] Hashes, HashSet<string> Ids);

    volatile VerifiedAppend? verifiedAppend;

    static string SampleHash(NativeHostRead.ResumeSample sample) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(sample, HybridJson.Default.ResumeSample)));

    static bool StillVerified(SqliteCommand cmd, string[] hashes)
    {
        cmd.CommandText = "SELECT ordinal,digest FROM native_hybrid_heads WHERE adapter=$a AND root=$r";
        using (var head = cmd.ExecuteReader())
            if (!head.Read() || head.GetInt64(0) != hashes.Length || head.GetString(1) != hashes[^1])
                return false;
        cmd.CommandText = """
            SELECT ordinal,payload FROM native_hybrid_turns WHERE adapter=$a AND root=$r ORDER BY ordinal
            """;
        using var rows = cmd.ExecuteReader();
        foreach (var (index, hash) in hashes.Index())
            if (!rows.Read() || rows.GetInt64(0) != index + 1L || rows[1] is not byte[] bytes ||
                Convert.ToHexString(SHA256.HashData(bytes)) != hash)
                return false;
        return !rows.Read();
    }

    static CheckedPrefix? LoadPrefix(SqliteCommand cmd, NativeScope scope, SessionFeed.HistoricalDialogue old,
        List<string>? hashes = null)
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
        Preview? latest = null;
        Guid token = default;
        var owners = new HashSet<Guid>();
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
                if (entry.PreviousEnd != null || entry.Sample is not { Replay.History.Count: > 0, Tail.Count: > 0 } sample ||
                    !ValidInitialSample(old, sample)) throw new InvalidDataException("Invalid hybrid overlap");
                preview = latest = new(old, sample);
                owners.Add(token = entry.Attachment);
            }
            else if (entry.Sample is { } restart)
            {
                if (entry.PreviousEnd != turns[^1].End || !owners.Add(entry.Attachment) ||
                    !VerifiedRestart(new(preview, turns.ToArray(), current!) { LatestPreview = latest! }, restart))
                    throw new InvalidDataException("Invalid hybrid segment");
                latest = new(old, restart);
                token = entry.Attachment;
            }
            else if (entry.PreviousEnd != null || entry.Attachment != token)
                throw new InvalidDataException("Unexpected hybrid attachment");

            var after = entry.Sample?.Next ?? turns[^1].End;
            if (!ValidateHybridTurn(turn, after, seen, scope.Root))
                throw new InvalidDataException("Invalid hybrid turn");
            turns.Add(turn);
            previous = current;
            current = Convert.ToHexString(SHA256.HashData(bytes));
            hashes?.Add(current);
        }
        if (count != turns.Count || current != digest) throw new InvalidDataException("Incomplete hybrid prefix");
        return preview == null ? null : new(new(preview, turns.ToArray(), current!) { LatestPreview = latest! }, token, previous, seen, owners);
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
        string? expectedDigest, HybridTurn turn) =>
        AppendHybrid(scope, attachment, preview, expectedDigest, null, turn, out _);

    internal NativeCommitResult AppendHybridSegment(NativeScope scope, Guid attachment, Preview preview,
        string expectedDigest, Cursor previousEnd, HybridTurn turn) =>
        AppendHybrid(scope, attachment, preview, expectedDigest, previousEnd, turn, out _);

    static bool VerifiedRestart(HybridPrefix saved, NativeHostRead.ResumeSample sample) =>
        sample is { Replay.History.Count: > 0, Tail.Count: > 0 } &&
        sample.Next.Connection != Guid.Empty && sample.Replay.End.Position > 0 &&
        sample.Next.Position >= sample.Replay.End.Position &&
        sample.Next.Position - sample.Replay.End.Position >= sample.Tail.Count &&
        sample.Replay.History.All(x => x.Update != null) && sample.Tail.All(x => x.Update != null) &&
        saved.Preview.Previous.Checkpoint.Connection != sample.Next.Connection &&
        saved.Turns.All(x => x.End.Connection != sample.Next.Connection) &&
        NativeHybridPreview.MatchesRestart(saved, sample);

    // The returned digest identifies this exact write, never a later writer's head.
    internal NativeCommitResult AppendHybrid(NativeScope scope, Guid attachment, Preview preview,
        string? expectedDigest, Cursor? previousEnd, HybridTurn turn, out string? committedDigest)
    {
        committedDigest = null;
        if (scope.Adapter != "codex-acp" || attachment == Guid.Empty) return NativeCommitResult.Conflict;
        var prior = preview.Previous;
        var entry = new HybridEntry(scope, attachment, prior.Checkpoint, prior.Digest,
            expectedDigest == null || previousEnd != null ? preview.Sample : null, expectedDigest, turn, previousEnd);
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
            var frozen = JsonSerializer.Deserialize(bytes, HybridJson.Default.HybridEntry)!;
            var hint = verifiedAppend;
            var hashes = new List<string>();
            Cursor after;
            HashSet<string> ids;
            string sampleHash;
            if (previousEnd == null && hint != null && hint.Scope == scope && hint.Token == attachment &&
                hint.Checkpoint == old.Checkpoint && hint.Dialogue == old.Digest && hint.Hashes[^1] == expectedDigest &&
                hint.Sample == SampleHash(preview.Sample) && StillVerified(cmd, hint.Hashes))
            {
                after = hint.End;
                ids = new(hint.Ids, StringComparer.Ordinal);
                hashes.AddRange(hint.Hashes);
                sampleHash = hint.Sample;
            }
            else
            {
                var saved = LoadPrefix(cmd, scope, old, hashes);
                // The identical first append on a new segment is a valid retry.
                // Check it before rejecting reuse of a connection or attachment.
                if (saved != null && saved.Attachment == attachment && saved.Previous == expectedDigest &&
                    saved.Prefix.Digest == digest && saved.Prefix.LatestPreview.SameAs(preview))
                {
                    committedDigest = saved.Prefix.Digest;
                    return NativeCommitResult.Unchanged;
                }
                if (saved?.Prefix.Digest != expectedDigest) return NativeCommitResult.Conflict;

                if (previousEnd != null)
                {
                    if (saved == null || saved.Owners.Contains(attachment) || saved.Prefix.Turns[^1].End != previousEnd ||
                        !VerifiedRestart(saved.Prefix, frozen.Sample!)) return NativeCommitResult.Conflict;
                }
                else if (saved != null)
                {
                    if (saved.Attachment != attachment || !saved.Prefix.LatestPreview.SameAs(preview))
                        return NativeCommitResult.Conflict;
                }
                else if (frozen.Sample is not { Replay.History.Count: > 0, Tail.Count: > 0 } sample ||
                    !ValidInitialSample(old, sample)) return NativeCommitResult.Conflict;
                after = frozen.Sample?.Next ?? saved!.Prefix.Turns[^1].End;
                ids = saved?.Ids ?? HybridIdentities(old);
                sampleHash = SampleHash(frozen.Sample ?? saved!.Prefix.LatestPreview.Sample);
            }
            if (!ValidateHybridTurn(frozen.Turn, after, ids, scope.Root))
                return NativeCommitResult.Conflict;

            var before = BeforeGrowth(db, tx);
            if (hashes.Count == 0)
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
            // The verified prefix must survive the two writes unchanged. Reject
            // trigger side effects before accounting for unrelated archive eviction.
            cmd.CommandText = "SELECT total_changes()";
            var changes = (long)cmd.ExecuteScalar()!;
            cmd.Parameters.AddWithValue("$i", hashes.Count + 1);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.CommandText = "INSERT INTO native_hybrid_turns(adapter,root,ordinal,payload) VALUES($a,$r,$i,$bytes)";
            WriteSingleRow(cmd);
            cmd.Parameters.AddWithValue("$digest", digest);
            cmd.CommandText = """
                INSERT INTO native_hybrid_heads(adapter,root,ordinal,digest) VALUES($a,$r,$i,$digest)
                ON CONFLICT(adapter,root) DO UPDATE SET ordinal=$i,digest=$digest
                """;
            WriteSingleRow(cmd);
            cmd.CommandText = "SELECT total_changes()";
            if ((long)cmd.ExecuteScalar()! - changes != 2)
                throw new InvalidDataException("Unexpected change while appending hybrid turn");
            FinishGrowth(db, tx, scope, before);
            hashes.Add(digest);
            var nextHint = hashes.Count <= 4096 && ids.All(id => id is { Length: <= 256 })
                ? new VerifiedAppend(scope, attachment, old.Checkpoint, old.Digest, sampleHash, frozen.Turn.End,
                    hashes.ToArray(), ids) : null;
            tx.Commit();
            verifiedAppend = nextHint;
            committedDigest = digest;
            return NativeCommitResult.Committed;
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid hybrid entry", e); }
        catch (SqliteException e) { throw new IOException("Cannot append hybrid turn", e); }
    }
}
