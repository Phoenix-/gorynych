namespace Gorynych.Service;

// Select once per conductor. New hosts choose from the durable marker on every read.
internal static class SessionStorage
{
    internal static SessionStore Open(string directory, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot,
        Action<string>? log = null)
    {
        try { return OpenCore(directory, adapters, hostIsAlive, currentSlot, log); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"sessions: could not open or migrate storage: {error.Message}; inspect the data folder before restarting");
            throw;
        }
    }

    static SessionStore OpenCore(string directory, IEnumerable<string> adapters,
        Func<string, string, bool> hostIsAlive, Func<string, string?> currentSlot, Action<string>? log)
    {
        var source = Path.Combine(directory, "sessions.json");
        var db = Path.Combine(directory, "gorynych.db");
        if (SqliteSessionBackend.HasImportMarker(db))
            return new SessionStore(source, SqliteSessionBackend.Import(db, source));

        var legacy = new SessionStore(source);
        var known = adapters.ToHashSet(StringComparer.Ordinal);
        var candidates = known.Select(adapter => (Adapter: adapter, Slot: ""))
            .Concat(legacy.All().Where(record => record.HostOf is not null || record.HostSlot is not null)
                .Select(record => (Adapter: record.Agent, Slot: record.HostSlot ?? "")))
            .Distinct();
        foreach (var (adapter, slot) in candidates)
        {
            if (!known.Contains(adapter))
            {
                log?.Invoke($"sessions: SQLite migration deferred: cannot verify host for unknown adapter {adapter}; restart when it is resolved");
                return legacy;
            }
            var current = currentSlot(adapter);
            if (current is not null && (slot == current || slot.StartsWith(current + ".", StringComparison.Ordinal))) continue;
            bool alive;
            try { alive = hostIsAlive(adapter, slot); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                log?.Invoke($"sessions: SQLite migration deferred: could not check host {adapter} slot '{slot}' ({error.Message}); restart when it is resolved");
                return legacy;
            }
            if (!alive) continue;
            log?.Invoke($"sessions: SQLite migration deferred: old host {adapter} slot '{slot}' is still alive; restart the service when it is idle");
            return legacy;
        }
        return new SessionStore(source, SqliteSessionBackend.Import(db, source));
    }

    internal static SessionRecord? ReadForHost(string directory, string sessionId, Action? afterFirstCheck = null,
        Func<SessionRecord?>? readLegacyForTests = null)
    {
        var db = Path.Combine(directory, "gorynych.db");
        if (SqliteSessionBackend.HasImportMarker(db)) return new SqliteSessionBackend(db).ReadAll(sessionId).SingleOrDefault();
        afterFirstCheck?.Invoke();
        SessionRecord? old;
        try
        {
            old = readLegacyForTests is null
                ? new SessionStore(Path.Combine(directory, "sessions.json")).Get(sessionId)
                : readLegacyForTests();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The file may have been renamed between File.Exists and File.ReadAllText.
            if (SqliteSessionBackend.HasImportMarker(db)) return new SqliteSessionBackend(db).ReadAll(sessionId).SingleOrDefault();
            throw;
        }
        // A new host can straddle cutover: retry from the committed DB if the JSON was renamed.
        return SqliteSessionBackend.HasImportMarker(db) ? new SqliteSessionBackend(db).ReadAll(sessionId).SingleOrDefault() : old;
    }
}
