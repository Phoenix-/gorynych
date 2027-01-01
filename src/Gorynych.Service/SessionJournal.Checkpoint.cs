using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// Private diagnostic state in the existing session overlay. A stream receipt
// may cover updates that were never journaled. It cannot replace either digest.
internal sealed record HostJournalCheckpoint(long Position, string FileDigest, long InvalidThrough,
    int Messages, string? TextDigest)
{
    internal static HostJournalCheckpoint Unknown { get; } = new(0, "", 0, 0, null);

    // Check an ordered prefix of plain root messages. The saved user IDs must
    // survive ACP v2 replay. Assistant IDs only delimit messages within one read.
    // Keep no message text or per-message binding in the checkpoint.
    internal static (int Count, string? Digest) Text(IEnumerable<JsonNode> rows, HostJournalCheckpoint? prefix = null)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        (string Kind, string Id)? current = null;
        var buffer = new ArrayBufferWriter<byte>();
        using var json = new Utf8JsonWriter(buffer);
        void HashPending()
        {
            json.Flush();
            sha.AppendData(buffer.WrittenSpan);
            buffer.ResetWrittenCount();
        }
        int count = 0;
        bool matched = prefix is null;
        void Finish()
        {
            if (current is null) return;
            json.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
            json.WriteEndArray();
            HashPending();
            json.Reset(buffer);
            if (++count == prefix?.Messages) matched = Convert.ToHexStringLower(sha.GetCurrentHash()) == prefix.TextDigest;
        }
        foreach (var node in rows)
        {
            if (node is not JsonObject row || row["_meta"] is not (null or JsonObject) ||
                SubagentRouting.IsPreview(row)) return default;
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (row["_meta"] is JsonObject meta &&
                (meta[GorynychProtocol.MetaSteered] is not null || meta[GorynychProtocol.MetaLocalCommand] is not null ||
                 meta[GorynychProtocol.MetaBackgroundWork] is not (null or JsonArray { Count: 0 }))) return default;
            if (kind is "session_info_update" or "available_commands_update" or "usage_update" or
                "current_mode_update" or "config_option_update") continue;
            if (kind is not ("user_message_chunk" or "agent_message_chunk") ||
                UpdateMetadata.Text(row["messageId"]) is not { Length: > 0 } id ||
                row["content"] is not JsonObject block || UpdateMetadata.Text(block["type"]) != "text" ||
                block["text"] is not JsonValue value || !value.TryGetValue<string>(out var part))
                return default;
            if (current != (kind, id))
            {
                Finish();
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) return default;
                current = (kind, id);
                json.WriteStartArray();
                json.WriteStringValue(kind);
                json.WriteStringValue(kind == "user_message_chunk" ? id : null);
            }
            // Same compact JSON array across chunk boundaries, without allocating
            // another string or byte array the size of the whole message.
            var remaining = part.AsSpan();
            while (!remaining.IsEmpty)
            {
                var size = Math.Min(4096, remaining.Length);
                json.WriteStringValueSegment(remaining[..size], isFinalSegment: false);
                HashPending();
                remaining = remaining[size..];
            }
        }
        Finish();
        return count == 0 || !matched ? default : (count, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }
}

public sealed partial class SessionJournal
{
    // Called before taking a host cursor or touching a restored journal. Hash the
    // original bytes, including any corrupt tail, under the normal journal lease.
    internal string HostFileDigest()
    {
        lock (gate)
        {
            using var held = JournalLock();
            return FileDigestUnderLease();
        }
    }

    string FileDigestUnderLease()
    {
        try
        {
            using var file = OpenJournal(FileAccess.Read, FileShare.Read | FileShare.Delete, snapshot: true);
            // The surviving host knows the same digest, including prefix retention,
            // for the journal the previous conductor saw at idle unload.
            return UnloadHash(file.CopyTo);
        }
        catch (FileNotFoundException) { return "missing"; }
    }

    internal HostJournalCheckpoint Checkpoint(long invalidThrough, HostJournalCheckpoint? previous = null)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var snapshot = Load(held);
            if (activeTail) throw new IOException("Journal append still pending");
            var digest = FileDigestUnderLease();
            bool complete = !Trimmed && !ReplayGap;
            // Host reports may include long-idle, evicted sessions on every restart.
            // Reuse a text proof only after reading the bytes again, irrespective
            // of the file timestamp, length or number of host notifications.
            if (complete && previous is { TextDigest: not null } && previous.Position == last &&
                previous.InvalidThrough == invalidThrough && previous.FileDigest == digest) return previous;
            var proof = complete ? HostJournalCheckpoint.Text(new ReplaySnapshot(last, snapshot.ToArray()).V1()) : default;
            return new(last, digest, invalidThrough, proof.Count, proof.Digest);
        }
    }

    internal void RebuildFromReplay(List<JsonObject> rows, DateTimeOffset now, long floor, string expectedFile) =>
        ReplaceCore(rows, now, null, false, floor: floor, expectedFile: expectedFile);
}
