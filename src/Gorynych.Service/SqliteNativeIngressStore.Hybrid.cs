using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gorynych.Service.Hosts;
using Microsoft.Data.Sqlite;
using Cursor = Gorynych.Service.NativeIngress.Cursor;
using Preview = Gorynych.Service.AgentHost.NativeWriter.Preview;

namespace Gorynych.Service;

// Include the three ValueTuple fields of the host binding.
[JsonSourceGenerationOptions(IncludeFields = true)]
[JsonSerializable(typeof(SqliteNativeIngressStore.HybridPayload))]
internal partial class HybridJson : JsonSerializerContext;

internal sealed partial class SqliteNativeIngressStore
{
    internal sealed record HybridTurn(Cursor After, Cursor End, NativeSessionUpdate[] Source,
        JsonObject[] Wire, (Guid Connection, string Service, string Native) Binding);

    internal sealed record HybridSnapshot(Preview Preview, HybridTurn First, HybridTurn Second);

    // One immutable diagnostic record per scope. The original verified view
    // remains the only source for the predecessor, including the Steer.
    internal sealed record HybridPayload(NativeScope Scope, Guid Attachment, Cursor Checkpoint, string Digest,
        NativeHostRead.ResumeSample Sample, HybridTurn First, HybridTurn Second);

    static HybridSnapshot? VerifyHybrid(NativeScope scope, SessionFeed.HistoricalDialogue previous, byte[] bytes)
    {
        if (JsonSerializer.Deserialize(bytes, HybridJson.Default.HybridPayload) is not
            { Sample: { Replay.History.Count: > 0, Tail.Count: > 0 } sample, First: { } first, Second: { } second } data ||
            data.Scope != scope || data.Attachment == Guid.Empty || data.Checkpoint != previous.Checkpoint ||
            data.Digest != previous.Digest || !ValidInitialSample(previous, sample)) return null;
        var seen = HybridIdentities(previous);
        return ValidateHybridTurn(first, sample.Next, seen, scope.Root) &&
            ValidateHybridTurn(second, first.End, seen, scope.Root)
            ? new(new(previous, sample), first, second) : null;
    }

    static bool ValidInitialSample(SessionFeed.HistoricalDialogue previous, NativeHostRead.ResumeSample sample) =>
        sample.Next.Connection != Guid.Empty && sample.Replay.End.Position > 0 &&
        sample.Next.Position >= sample.Replay.End.Position &&
        sample.Next.Position - sample.Replay.End.Position >= sample.Tail.Count &&
        sample.Replay.History.All(x => x.Update != null) && sample.Tail.All(x => x.Update != null) &&
        NativeHybridPreview.Matches(previous, sample);

    static HashSet<string> HybridIdentities(SessionFeed.HistoricalDialogue previous)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in previous.Inputs)
        {
            seen.Add(input.Id);
            seen.Add(input.NativeId!);
        }
        foreach (var row in previous.History)
            if (UpdateMetadata.Text(row.Patch["messageId"]) is { } id) seen.Add(id);

        return seen;
    }

    static bool ValidateHybridTurn(HybridTurn turn, Cursor after, HashSet<string> seen, string root)
    {
        var (connection, service, native) = turn.Binding;
        if (turn.After != after || turn.End.Root != root || connection != after.Connection ||
            turn.End.Connection != connection || turn.End.Position <= after.Position ||
            turn.Source is not { Length: > 0 } || turn.Source.Length > turn.End.Position - after.Position ||
            turn.Wire == null || turn.Wire.Any(x => x == null) || turn.Source.Any(x => x.Update == null) ||
            string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(native) ||
            service.Length > 256 || native.Length > 256 || !seen.Add(service) || !seen.Add(native) ||
            !NativeHybridPreview.Covers(after, turn.Source, turn.Wire, turn.Binding)) return false;
        var reply = turn.Source.First(x => UpdateMetadata.Text(x.Update["sessionUpdate"]) == "agent_message_chunk");
        return seen.Add(UpdateMetadata.Text(reply.Update["messageId"])!);
    }

    static byte[]? LoadHybrid(SqliteCommand cmd)
    {
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='native_hybrid_v1'";
        if (cmd.ExecuteScalar() == null) return null;
        cmd.CommandText = "SELECT payload,checksum FROM native_hybrid_v1 WHERE adapter=$a AND root=$r";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (row[0] is not byte[] bytes || row[1] is not byte[] hash || !SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))
            throw new InvalidDataException("Invalid hybrid snapshot");
        return bytes;
    }

    // Historical only. Changing the attachment cannot promote this to a live cursor.
    internal HybridSnapshot? ReadHybrid(NativeScope scope)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = ScopedCommand(db, tx, scope);
            if (LoadHybrid(cmd) is not { } bytes) return null;
            var view = ReadSnapshot(db, tx, scope, true, null, true, null);
            return SessionFeed.DecodeDialogue(scope, view) is { } old ? VerifyHybrid(scope, old, bytes) : null;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return null; }
        catch (SqliteException e) { throw new IOException("Cannot read hybrid snapshot", e); }
    }

    internal NativeCommitResult CommitHybrid(NativeScope scope, Guid attachment, HybridSnapshot snapshot)
    {
        if (scope.Adapter != "codex-acp" || attachment == Guid.Empty) return NativeCommitResult.Conflict;
        var prior = snapshot.Preview.Previous;
        var sample = snapshot.Preview.Sample;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new HybridPayload(scope, attachment, prior.Checkpoint,
            prior.Digest, sample, snapshot.First, snapshot.Second), HybridJson.Default.HybridPayload);
        try
        {
            using var db = StorageDatabase.Open(path);
            using var tx = db.BeginTransaction(deferred: false);
            var view = ReadSnapshot(db, tx, scope, true, attachment, true, sample.Next.Connection);
            if (SessionFeed.DecodeDialogue(scope, view) is not { } old || VerifyHybrid(scope, old, bytes) == null)
                return NativeCommitResult.Conflict;

            using var cmd = ScopedCommand(db, tx, scope);
            if (LoadHybrid(cmd) is { } existing)
                return bytes.AsSpan().SequenceEqual(existing) ? NativeCommitResult.Unchanged : NativeCommitResult.Conflict;

            var before = BeforeGrowth(db, tx);
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS native_hybrid_v1(
                    adapter TEXT NOT NULL, root TEXT NOT NULL, payload BLOB NOT NULL, checksum BLOB NOT NULL,
                    PRIMARY KEY(adapter,root))
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO native_hybrid_v1(adapter,root,payload,checksum) VALUES($a,$r,$payload,$hash)";
            cmd.Parameters.AddWithValue("$payload", bytes);
            cmd.Parameters.AddWithValue("$hash", SHA256.HashData(bytes));
            WriteSingleRow(cmd);
            FinishGrowth(db, tx, scope, before);
            tx.Commit();
            return NativeCommitResult.Committed;
        }
        catch (SqliteException e) { throw new IOException("Cannot save hybrid snapshot", e); }
    }
}
