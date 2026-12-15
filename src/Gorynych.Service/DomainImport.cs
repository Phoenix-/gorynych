using Gorynych.Acp;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// The marker and domain rows commit together. Rename is retried only for the exact bytes imported.
internal static class DomainImport
{
    static readonly (string Domain, string[] Sources)[] Domains =
    [
        ("reports", ["reports/reports.json", "reports/id-sequence.json"]),
        ("sessions", ["sessions.json"]),
        ("mailbox", ["mailbox.json"]),
        ("ui-metadata", ["ui-metadata.json", "ui-metadata.json.v2"])
    ];

    internal static HashSet<string> ReadMarkers(string database, int timeoutSeconds = 5)
    {
        var markers = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(database)) return markers;
        using var db = StorageDatabase.OpenReadOnly(database, timeoutSeconds);
        if (Convert.ToInt32(StorageDatabase.Scalar(db, "PRAGMA user_version")) < 2) return markers;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT domain FROM storage_imports";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) markers.Add(rows.GetString(0));
        return markers;
    }

    internal static bool IsFresh(string directory, IReadOnlySet<string> imported) =>
        imported.Count == 0 && !Domains.Any(item => item.Sources.Any(source =>
            File.Exists(Path.Combine(directory, source)) || File.Exists(Path.Combine(directory, source + ".migrated"))));

    internal static string? PendingHostGate(string directory, IReadOnlySet<string> imported)
    {
        if (Domains.All(item => imported.Contains(item.Domain))) return null;
        bool Exists(string source) => File.Exists(Path.Combine(directory, source));

        if (!imported.Contains("sessions") && Exists("sessions.json")) return "sessions";
        foreach (var (domain, sources) in Domains)
            if (!imported.Contains(domain) && (domain is "reports" or "sessions" || !sources.Any(Exists)))
                return domain;
        return null;
    }

    // The startup lock and report leases are held. Empty stores already have read defaults,
    // so only their markers need to be written. A crash can leave an empty schema behind.
    internal static void InitializeFresh(string directory, string database, Action? beforeCommit = null)
    {
        using var db = StorageDatabase.Open(database, SqliteReportBackend.TimeoutSeconds);
        using var tx = db.BeginTransaction(deferred: false);
        if (Convert.ToInt64(StorageDatabase.Scalar(db, """
            SELECT EXISTS (
                SELECT 1 FROM storage_imports
                UNION ALL SELECT 1 FROM sessions
                UNION ALL SELECT 1 FROM spawn_assignments
                UNION ALL SELECT 1 FROM assignment_operations
                UNION ALL SELECT 1 FROM sessions_commit_marker
                UNION ALL SELECT 1 FROM mailbox_state
                UNION ALL SELECT 1 FROM mailbox_entries
                UNION ALL SELECT 1 FROM mailbox_assignments
                UNION ALL SELECT 1 FROM machine_receipts
                UNION ALL SELECT 1 FROM machine_outbounds
                UNION ALL SELECT 1 FROM hold_notice_ledger
                UNION ALL SELECT 1 FROM report_state
                UNION ALL SELECT 1 FROM reports
                UNION ALL SELECT 1 FROM ui_state
                UNION ALL SELECT 1 FROM ui_sessions
                UNION ALL SELECT 1 FROM ui_groups
                UNION ALL SELECT 1 FROM ui_legacy_aliases
            )
            """, tx)) != 0)
            throw new InvalidDataException("A fresh data folder already contains SQLite state");

        foreach (var (domain, sources) in Domains)
        {
            var snapshot = Snapshot(sources.Select(source => Path.Combine(directory, source)).ToArray(), out var bytes);
            if (bytes.Any(source => source is not null))
                throw new IOException("A legacy storage source appeared during fresh initialization; retry startup");
            if (sources.Length == 1) Mark(db, tx, domain, sources[0], null);
            else Mark(db, tx, domain, snapshot);
        }
        beforeCommit?.Invoke();
        tx.Commit();
    }

    internal static bool HasMarker(string database, string domain, int timeoutSeconds = 5)
    {
        if (!File.Exists(database)) return false;
        using var db = StorageDatabase.OpenReadOnly(database, timeoutSeconds); using var cmd = db.CreateCommand();
        if (Convert.ToInt32(StorageDatabase.Scalar(db, "PRAGMA user_version")) < 2) return false;
        cmd.CommandText = "SELECT count(*) FROM storage_imports WHERE domain=$domain";
        cmd.Parameters.AddWithValue("$domain", domain);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    internal static string? Read(string database, string domain, int timeoutSeconds = 5)
    {
        using var db = StorageDatabase.Open(database, timeoutSeconds); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT source_sha256 FROM storage_imports WHERE domain=$domain";
        cmd.Parameters.AddWithValue("$domain", domain);
        return cmd.ExecuteScalar() as string;
    }

    internal static string Snapshot(IReadOnlyList<string> paths, out byte[]?[] bytes)
    {
        bytes = new byte[]?[paths.Count]; var sources = new JsonArray();
        for (int i = 0; i < paths.Count; i++)
        {
            if (File.Exists(paths[i] + ".migrated")) throw new IOException($"Migration backup already exists: {paths[i]}.migrated");
            try { bytes[i] = File.ReadAllBytes(paths[i]); } catch (FileNotFoundException) { }
            sources.Add((JsonNode)new JsonObject { ["name"] = Path.GetFileName(paths[i]),
                ["sha256"] = bytes[i] is { } data ? Convert.ToHexString(SHA256.HashData(data)) : null });
        }
        return sources.ToJsonString(AcpJson.TextOptions);
    }

    internal static void Mark(SqliteConnection db, SqliteTransaction tx, string domain, string snapshot) =>
        Mark(db, tx, domain, "sources-v1", snapshot);

    static void Mark(SqliteConnection db, SqliteTransaction tx, string domain, string sourceName, string? hash)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO storage_imports(domain,source_name,source_sha256,generation) VALUES($domain,$name,$hash,$generation)";
        cmd.Parameters.AddWithValue("$domain", domain); cmd.Parameters.AddWithValue("$name", sourceName);
        cmd.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$generation", Guid.NewGuid().ToString("N")); cmd.ExecuteNonQuery();
    }

    internal static void Finish(IReadOnlyList<string> paths, string snapshot)
    {
        var sources = JsonNode.Parse(snapshot)?.AsArray() ?? throw new InvalidDataException("Invalid import marker");
        if (sources.Count != paths.Count) throw new InvalidDataException("Invalid import source count");
        for (int i = 0; i < paths.Count; i++)
        {
            var source = paths[i]; var backup = source + ".migrated";
            if ((string?)sources[i]?["name"] != Path.GetFileName(source)) throw new InvalidDataException("Invalid import source name");
            var hash = (string?)sources[i]?["sha256"];
            if (hash is null)
            {
                if (File.Exists(source) || File.Exists(backup)) throw new IOException($"Unexpected migration source: {source}");
                continue;
            }
            var candidate = File.Exists(backup) ? backup : source;
            if (!File.Exists(candidate) || (candidate == backup && File.Exists(source)) ||
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(candidate))) != hash)
                throw new IOException($"Migration source or backup conflicts with import marker: {source}");
            if (candidate == source) File.Move(source, backup, overwrite: false);
        }
    }
}
