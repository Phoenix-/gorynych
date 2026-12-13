using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Only the conductor accesses mailbox.json; hosts communicate with it through peers.
internal static class MailboxStorage
{
    internal static MailboxStore Open(string directory, TimeProvider? clock = null, Action<string>? log = null,
        Action? afterCommit = null, Action? beforeCommit = null)
    {
        var source = Path.Combine(directory, "mailbox.json"); var database = Path.Combine(directory, "gorynych.db");
        try
        {
            var marker = ReadMarker(database);
            if (marker.Found)
            {
                FinishImport(source, marker.Hash);
                return new MailboxStore(source, clock: clock, sqliteDatabase: database);
            }
            byte[]? bytes;
            try { bytes = File.ReadAllBytes(source); }
            catch (FileNotFoundException) { bytes = null; }
            if (File.Exists(source + ".migrated")) throw new IOException("Mailbox backup exists without an import marker");
            var hash = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
            if (bytes is not null) Validate(bytes);
            var legacy = new MailboxStore(source, clock: clock, legacyBytes: bytes, providedLegacyBytes: true);
            legacy.ValidateSqliteIndexesForImport();
            var snapshot = legacy.SnapshotForImport();
            var backend = new SqliteMailboxBackend(database, clock); var empty = backend.Load();
            if ((long)empty["next"]! != 0 || empty["entries"]!.AsArray().Count != 0 || empty["assignments"]!.AsObject().Count != 0 ||
                empty["machineReceipts"]!.AsObject().Count != 0 || empty["machineOutbounds"]!.AsObject().Count != 0 || empty["holdNoticeLedger"]!.AsObject().Count != 0)
                throw new InvalidDataException("Mailbox data exists without an import marker");
            var generation = Guid.NewGuid().ToString("N");
            backend.Save(empty, snapshot, (db, tx) =>
            {
                using var command = db.CreateCommand(); command.Transaction = tx;
                command.CommandText = "INSERT INTO storage_imports(domain,source_name,source_sha256,generation) VALUES('mailbox',$name,$hash,$generation)";
                command.Parameters.AddWithValue("$name", Path.GetFileName(source));
                command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
                command.Parameters.AddWithValue("$generation", generation); command.ExecuteNonQuery(); beforeCommit?.Invoke();
            });
            afterCommit?.Invoke();
            FinishImport(source, hash);
            return new MailboxStore(source, clock: clock, sqliteDatabase: database);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or SqliteException or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"mailbox: could not open or migrate storage: {error.Message}; inspect the data folder before restarting");
            throw;
        }
    }

    static (bool Found, string? Hash) ReadMarker(string database)
    {
        using var db = StorageDatabase.Open(database); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT source_sha256 FROM storage_imports WHERE domain='mailbox'";
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (true, reader.IsDBNull(0) ? null : reader.GetString(0)) : (false, null);
    }

    static void Validate(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var root = JsonNode.Parse(reader.ReadToEnd())?.AsObject() ?? throw new InvalidDataException("Invalid mailbox document");
        ValidateNodes(root);
        var entries = root["entries"]?.AsArray() ?? throw new InvalidDataException("Missing mailbox entries");
        var next = (long?)root["next"] ?? throw new InvalidDataException("Missing mailbox sequence");
        var trimmed = (long?)root["trimmedThrough"] ?? 0;
        if (next < 0 || trimmed < 0 || trimmed > next) throw new InvalidDataException("Invalid mailbox counters");
        var ids = new HashSet<string>(StringComparer.Ordinal); var sequences = new HashSet<long>(); long last = 0;
        foreach (var node in entries)
        {
            var row = node as JsonObject ?? throw new InvalidDataException("Invalid mailbox entry");
            var id = (string?)row["id"]; var seq = (long?)row["sequence"];
            if (string.IsNullOrEmpty(id) || !ids.Add(id) || seq is null || seq <= last || seq > next || !sequences.Add(seq.Value) ||
                string.IsNullOrEmpty((string?)row["sender"]) || string.IsNullOrEmpty((string?)row["recipient"]))
                throw new InvalidDataException("Invalid or duplicate mailbox identity or sequence");
            last = seq.Value;
        }
        foreach (var name in new[] { "assignments", "machineReceipts", "machineOutbounds", "holdNoticeLedger" })
            if (root[name] is not null && root[name] is not JsonObject) throw new InvalidDataException($"Invalid mailbox {name}");
    }

    static void ValidateNodes(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var item in obj) ValidateNodes(item.Value);
        else if (node is JsonArray array) foreach (var item in array) ValidateNodes(item);
    }

    static void FinishImport(string source, string? hash)
    {
        var backup = source + ".migrated";
        if (hash is null)
        {
            if (File.Exists(source) || File.Exists(backup)) throw new IOException("Unexpected mailbox file after empty import");
            return;
        }
        if (File.Exists(backup))
        {
            if (File.Exists(source) || !Matches(backup, hash)) throw new IOException("Mailbox migration backup conflicts with import marker");
            return;
        }
        if (!File.Exists(source) || !Matches(source, hash)) throw new IOException("Mailbox source differs from import marker");
        File.Move(source, backup, overwrite: false);
    }

    static bool Matches(string path, string hash) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) == hash;
}
