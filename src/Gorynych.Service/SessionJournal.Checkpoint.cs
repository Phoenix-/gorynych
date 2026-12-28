using System.Security.Cryptography;
using System.Text;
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
        var text = new StringBuilder();
        int count = 0;
        bool matched = prefix is null;
        void Finish()
        {
            if (current is not { } item) return;
            var id = item.Kind == "user_message_chunk" ? item.Id : null;
            var bytes = Encoding.UTF8.GetBytes(new JsonArray(item.Kind, id, text.ToString()).ToJsonString());
            sha.AppendData(bytes);
            if (++count == prefix?.Messages) matched = Convert.ToHexStringLower(sha.GetCurrentHash()) == prefix.TextDigest;
            text.Clear();
        }
        foreach (var node in rows)
        {
            if (node is not JsonObject row || row["_meta"] is not (null or JsonObject) || SubagentRouting.IsPreview(row) ||
                SubagentRouting.SessionOf(row) is not null) return default;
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
            }
            text.Append(part);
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
            return Convert.ToHexStringLower(SHA256.HashData(file));
        }
        catch (FileNotFoundException) { return "missing"; }
    }

    internal HostJournalCheckpoint Checkpoint(long invalidThrough)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var snapshot = Load(held);
            if (activeTail) throw new IOException("Journal append still pending");
            var proof = Trimmed ? default : HostJournalCheckpoint.Text(new ReplaySnapshot(last, snapshot.ToArray()).V1());
            return new(last, FileDigestUnderLease(), invalidThrough, proof.Count, proof.Digest);
        }
    }

    internal void RebuildFromReplay(List<JsonObject> rows, DateTimeOffset now, long floor, string expectedFile) =>
        ReplaceCore(rows, now, null, false, floor: floor, expectedFile: expectedFile);
}
