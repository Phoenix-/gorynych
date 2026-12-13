namespace Gorynych.Service;

internal static class UiMetadataStorage
{
    internal static UiMetadataStore Open(string directory, Action<string>? log = null, Action? beforeCommit = null, Action? afterCommit = null)
    {
        var path = Path.Combine(directory, "ui-metadata.json"); var files = new[] { path, path + ".v2" };
        var db = Path.Combine(directory, "gorynych.db");
        try
        {
            var marker = DomainImport.Read(db, "ui-metadata");
            if (marker is not null) { DomainImport.Finish(files, marker); return new UiMetadataStore(path, sqliteDatabase: db); }
            var snapshot = DomainImport.Snapshot(files, out var bytes);
            var state = UiMetadataStore.PrepareImport(bytes[1] ?? bytes[0], bytes[1] is not null);
            var backend = new SqliteUiMetadataBackend(db); var empty = backend.Load();
            using (var connection = StorageDatabase.Open(db))
                if (Convert.ToInt64(StorageDatabase.Scalar(connection, "SELECT count(*) FROM ui_state")) != 0 ||
                    Convert.ToInt64(StorageDatabase.Scalar(connection, "SELECT (SELECT count(*) FROM ui_sessions)+(SELECT count(*) FROM ui_groups)+(SELECT count(*) FROM ui_legacy_aliases)")) != 0)
                    throw new InvalidDataException("UI metadata exists without an import marker");
            backend.Save(empty, state, (connection, tx) => { DomainImport.Mark(connection, tx, "ui-metadata", snapshot); beforeCommit?.Invoke(); });
            afterCommit?.Invoke(); DomainImport.Finish(files, snapshot);
            return new UiMetadataStore(path, sqliteDatabase: db);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"ui metadata: could not open or migrate storage: {error.Message}; inspect the data folder before restarting"); throw;
        }
    }
}
