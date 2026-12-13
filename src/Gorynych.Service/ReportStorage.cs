using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal static class ReportStorage
{
    internal static ReportStore Open(string directory, SessionStore sessions, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot, bool previousClean,
        Action<string>? log = null, Action? beforeCommit = null, Action? afterCommit = null)
    {
        var reports = Path.Combine(directory, "reports"); Directory.CreateDirectory(reports);
        var db = Path.Combine(directory, "gorynych.db");
        var files = new[] { Path.Combine(reports, "reports.json"), Path.Combine(reports, "id-sequence.json") };
        using var manifestLock = SharedFileLock.Acquire(files[0]);
        try
        {
            var marker = DomainImport.Read(db, "reports", SqliteReportBackend.TimeoutSeconds);
            if (marker is not null) { DomainImport.Finish(files, marker); return new ReportStore(reports, autoDatabase: db); }
            if (!SessionStorage.CanCutOver(sessions, adapters, hostIsAlive, currentSlot, previousClean, "reports", log))
                return new ReportStore(reports, autoDatabase: db);
            var snapshot = DomainImport.Snapshot(files, out var bytes);
            if (bytes[0] is { } manifestBytes) ValidateManifest(manifestBytes);
            var legacy = new ReportStore(reports); var entries = legacy.ReadLegacyForImport();
            if (bytes[0] is not null && bytes[1] is null) throw new InvalidDataException("Report ID sequence is missing");
            string? prefix = null; long? next = null;
            if (bytes[1] is { } sequenceBytes)
            {
                var sequence = Parse(sequenceBytes)?.AsObject() ?? throw new InvalidDataException("Invalid report ID sequence");
                prefix = (string?)sequence["prefix"]; next = (long?)sequence["next"];
                if (prefix is null || prefix.Length != 16 || !prefix.All(Uri.IsHexDigit) || next is null or < 1)
                    throw new InvalidDataException("Invalid report ID sequence");
                foreach (var item in entries.OfType<JsonObject>())
                {
                    var id = (string)item["id"]!;
                    if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(id.AsSpan(16), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var used) && used >= next)
                        throw new InvalidDataException("Report ID sequence would reuse an existing ID");
                }
            }
            var leases = new List<FileStream>();
            try
            {
                foreach (var lease in Directory.EnumerateFiles(reports, "producer-slot-*.lock"))
                {
                    try { leases.Add(new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None)); }
                    catch (IOException) { log?.Invoke($"reports: SQLite migration deferred: producer lease is held ({Path.GetFileName(lease)}); restart when idle"); return legacy; }
                }
                var backend = new SqliteReportBackend(db, ReportStore.DefaultBodyLimit, ReportStore.DefaultTotalLimit,
                    ReportStore.DefaultRecordLimit, ReportStore.DefaultPinnedLimit);
                if (backend.Load().Count != 0 || backend.Revision is not null) throw new InvalidDataException("Report data exists without an import marker");
                backend.Save(entries, (connection, tx) =>
                {
                    using var command = connection.CreateCommand(); command.Transaction = tx;
                    command.CommandText = "UPDATE report_state SET id_prefix=$prefix,next_id=$next WHERE id=1";
                    command.Parameters.AddWithValue("$prefix", (object?)prefix ?? DBNull.Value); command.Parameters.AddWithValue("$next", (object?)next ?? DBNull.Value);
                    command.ExecuteNonQuery(); DomainImport.Mark(connection, tx, "reports", snapshot); beforeCommit?.Invoke();
                });
            }
            finally { foreach (var lease in leases) lease.Dispose(); }
            afterCommit?.Invoke(); DomainImport.Finish(files, snapshot);
            return new ReportStore(reports, autoDatabase: db);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"reports: could not open or migrate storage: {error.Message}; inspect the data folder before restarting"); throw;
        }
    }

    static void ValidateManifest(byte[] bytes)
    {
        var root = Parse(bytes)?.AsObject() ?? throw new InvalidDataException("Invalid reports manifest");
        ValidateNodes(root);
        var entries = root["entries"]?.AsArray() ?? throw new InvalidDataException("Missing reports entries");
        var ids = new HashSet<string>(StringComparer.Ordinal); var turns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in entries)
        {
            var item = node as JsonObject ?? throw new InvalidDataException("Invalid report row");
            var id = (string?)item["id"]; var turn = (string?)item["identity"]?["turnKey"];
            if (id is null || !Guid.TryParseExact(id, "N", out _) || !ids.Add(id) || string.IsNullOrEmpty(turn) || !turns.Add(turn) ||
                string.IsNullOrEmpty((string?)item["identity"]?["child"]) || string.IsNullOrEmpty((string?)item["status"]) || (long?)item["created"] is null)
                throw new InvalidDataException("Invalid or duplicate report identity");
        }
    }

    static void ValidateNodes(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var (_, value) in obj) ValidateNodes(value);
        else if (node is JsonArray array) foreach (var value in array) ValidateNodes(value);
    }

    static JsonNode? Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        return JsonNode.Parse(reader.ReadToEnd());
    }
}
