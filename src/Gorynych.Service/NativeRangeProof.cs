using System.Security.Cryptography;
using System.Text.Json;

namespace Gorynych.Service;

// Consistency evidence from the private host link. No authentication or
// guarantee about events omitted before the host sampled its window.
internal sealed record NativeRangeProof(long After, int Count, string Digest)
{
    internal const long Base = -1;

    // Fixed-size links over the already checked source digests, including empty advances.
    internal string Extend(string previous) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(previous + Digest)));

    internal static NativeRangeProof Create(long after, NativeIngress.Cursor next,
        IReadOnlyList<NativeSessionUpdate> rows)
    {
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartArray();
            json.WriteStringValue("native-range-v1");
            json.WriteStringValue(next.Connection);
            json.WriteStringValue(next.Root);
            json.WriteNumberValue(after);
            json.WriteNumberValue(next.Position);
            json.WriteNumberValue(rows.Count);
            foreach (var row in rows)
            {
                json.WriteStartArray();
                json.WriteStringValue(row.SessionId);
                json.WriteStringValue(row.OwnerSessionId);
                json.WriteBooleanValue(row.History);
                json.WriteStringValue(row.ForegroundInterval?.ToString("D"));
                row.Update.WriteTo(json);
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
        stream.FlushFinalBlock();
        return new(after, rows.Count, Convert.ToHexString(sha.Hash!));
    }
}
