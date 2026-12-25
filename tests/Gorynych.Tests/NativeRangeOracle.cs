using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

// Read-only comparison against an independently recorded producer schedule.
// No use of NativeIngress.Read, ReadView, host decoding or the v1 journal.
// The caller owns the payloads and any independent check of the base contents.
internal static class NativeRangeOracle
{
    internal sealed record Range(long After, long Next, IReadOnlyList<NativeSessionUpdate> Rows);

    internal static string? Check(string path, NativeScope scope, NativeIngress.Cursor? baseEnd,
        NativeIngress.Cursor checkpoint, IReadOnlyList<Range> ranges)
    {
        if (checkpoint.Root != scope.Root || checkpoint.Connection == Guid.Empty || checkpoint.Position < 0 ||
            baseEnd is { } start && (start.Root != scope.Root || start.Connection != checkpoint.Connection ||
            start.Position < 0 || start.Position > checkpoint.Position)) return "invalid expected cursor";

        long position = baseEnd?.Position ?? 0;
        foreach (var range in ranges)
        {
            if (range.After != position || range.Next <= position || range.Next > checkpoint.Position ||
                range.Rows.Count > range.Next - position) return $"invalid expected range after {position}";
            position = range.Next;
        }
        if (position != checkpoint.Position) return "incomplete expected ranges";

        using var db = StorageDatabase.OpenReadOnly(path);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        var connection = checkpoint.Connection.ToString("D");
        cmd.CommandText = "SELECT connection,position FROM native_checkpoints WHERE adapter=$a AND root=$r";
        using (var row = cmd.ExecuteReader())
            if (!row.Read() || row.GetString(0) != connection || row.GetInt64(1) != checkpoint.Position)
                return "checkpoint mismatch";

        cmd.CommandText = "SELECT connection,position FROM native_bases WHERE adapter=$a AND root=$r";
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                if (baseEnd == null || row.GetString(0) != connection || row.GetInt64(1) != baseEnd.Value.Position)
                    return "base mismatch";
            }
            else if (baseEnd != null) return "missing base";
        }

        cmd.CommandText = """
            SELECT connection,after_position,next_position,ordinal,session_id,owner,history,interval,patch
            FROM native_patches WHERE adapter=$a AND root=$r ORDER BY next_position,ordinal
            """;
        using var reader = cmd.ExecuteReader();
        foreach (var range in ranges)
        {
            for (int ordinal = 0; ordinal < range.Rows.Count; ordinal++)
            {
                var expected = range.Rows[ordinal];
                var where = $"({range.After},{range.Next}] ordinal {ordinal}";
                if (string.IsNullOrWhiteSpace(expected.SessionId) ||
                    expected.OwnerSessionId != (expected.SessionId == scope.Root ? null : scope.Root))
                    return $"invalid expected route at {where}";
                if (!reader.Read()) return $"missing row at {where}";
                if (reader.GetString(0) != connection || reader.GetInt64(1) != range.After ||
                    reader.GetInt64(2) != range.Next || reader.GetInt64(3) != ordinal)
                    return $"range or ordinal mismatch at {where}";
                if (reader.GetString(4) != expected.SessionId ||
                    (reader.IsDBNull(5) ? null : reader.GetString(5)) != expected.OwnerSessionId ||
                    reader.GetInt64(6) != (expected.History ? 1 : 0) ||
                    expected.ForegroundInterval is Guid interval &&
                        (reader.IsDBNull(7) || reader.GetString(7) != interval.ToString("D")))
                    return $"metadata mismatch at {where}";
                try
                {
                    if (!JsonNode.DeepEquals(JsonNode.Parse(reader.GetString(8)), expected.Update))
                        return $"patch mismatch at {where}";
                }
                catch (JsonException) { return $"invalid JSON at {where}"; }
            }
        }
        return reader.Read() ? "unexpected trailing row" : null;
    }
}
