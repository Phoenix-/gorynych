namespace Gorynych.Service;

// Only service startup imports legacy sessions. Hosts use the committed SQLite store.
internal static class SessionStorage
{
    internal static SessionStore Open(string directory, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot,
        Action<string>? log = null, bool previousClean = false)
    {
        try
        {
            CheckLegacySessions(directory, () => ReadForMigration(directory), adapters, hostIsAlive, currentSlot, previousClean);
            return Import(directory);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"sessions: could not open or migrate storage: {error.Message}; inspect the data folder before restarting");
            throw;
        }
    }

    internal static void CheckLegacySessions(string directory, Func<IReadOnlyList<SessionRecord>> readSessions, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot, bool previousClean)
    {
        var source = Path.Combine(directory, "sessions.json");
        var db = Path.Combine(directory, "gorynych.db");
        if (File.Exists(source) && !SqliteSessionBackend.HasImportMarker(db))
            RequireCutover(readSessions(), adapters, hostIsAlive, currentSlot, previousClean, "sessions");
    }

    internal static SessionStore Import(string directory) => new(SqliteSessionBackend.Import(
        Path.Combine(directory, "gorynych.db"), Path.Combine(directory, "sessions.json")));

    internal static IReadOnlyList<SessionRecord> ReadForMigration(string directory)
    {
        var db = Path.Combine(directory, "gorynych.db");
        return SqliteSessionBackend.HasImportMarker(db)
            ? new SqliteSessionBackend(db).ReadAll(readOnly: true)
            : SqliteSessionBackend.PrepareImport(Path.Combine(directory, "sessions.json")).Records;
    }

    internal static void RequireCutover(IEnumerable<SessionRecord> sessions, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot,
        bool previousClean, string domain)
    {
        if (!previousClean)
            throw Deferred(domain, "the previous exit was not clean. Start the previous service version and shut it down cleanly, then retry with this version");
        var known = adapters.ToHashSet(StringComparer.Ordinal);
        var candidates = known.Select(adapter => (Adapter: adapter, Slot: ""))
            .Concat(sessions.Where(record => record.HostOf is not null || record.HostSlot is not null)
                .Select(record => (Adapter: record.Agent, Slot: record.HostSlot ?? "")))
            .Distinct();
        foreach (var (adapter, slot) in candidates)
        {
            if (!known.Contains(adapter))
                throw Deferred(domain, $"cannot verify host for unknown adapter {adapter}. Resolve it and try starting the service again");
            var current = currentSlot(adapter);
            if (current is not null && (slot == current || slot.StartsWith(current + ".", StringComparison.Ordinal))) continue;
            bool alive;
            try { alive = hostIsAlive(adapter, slot); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                throw Deferred(domain, $"could not check host {adapter} slot '{slot}' ({error.Message}). Resolve it and try starting the service again");
            }
            if (!alive) continue;
            throw Deferred(domain, $"old host {adapter} slot '{slot}' is still alive. Start the service again once old hosts have exited");
        }
    }

    internal static IOException Deferred(string domain, string reason) => new($"{domain}: SQLite migration deferred because {reason}");

    // A session/new result can collide with an orphaned journal. In the
    // isolated delegation test, veto that opening without taking a lease,
    // creating a file, parsing a receipt or extending its lifetime.
    internal static bool HasLegacyInputFilesForTests(string journal) =>
        Present(journal) || Present(SessionJournal.TrimmedPathFor(journal)) ||
        Present(SessionJournal.PromptReceiptPathFor(journal));

    internal static bool HasLegacyCatalogForTests(string directory)
    {
        var db = Path.Combine(directory, "gorynych.db");
        return Present(Path.Combine(directory, "sessions.json")) || Present(db) ||
            Present(db + "-wal") || Present(db + "-shm") || Present(db + "-journal");
    }

    // Only absence passes. Never treat an access failure as an empty directory.
    static bool Present(string file)
    {
        try { File.GetAttributes(file); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal static bool HasCleanMarker(string directory)
    {
        var path = Path.Combine(directory, "sessions.clean");
        try { return File.ReadAllText(path) == "1\n"; }
        catch (FileNotFoundException) { return false; }
    }

    internal static void ConsumeCleanMarker(string directory) => File.Delete(Path.Combine(directory, "sessions.clean"));

    internal static void WriteCleanMarker(string directory)
    {
        var path = Path.Combine(directory, "sessions.clean");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write("1\n"u8);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static SessionRecord? ReadForHost(string directory, string sessionId)
    {
        var db = Path.Combine(directory, "gorynych.db");
        if (!SqliteSessionBackend.HasImportMarker(db)) throw new IOException("Sessions are not imported. Start the service before adapter hosts");
        return new SqliteSessionBackend(db).ReadAll(sessionId, readOnly: true).SingleOrDefault();
    }
}
