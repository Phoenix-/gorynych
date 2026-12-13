using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// SQLite is not wired to the live stores until the session cutover is implemented.
internal static class StorageDatabase
{
    internal const int SchemaVersion = 1;
    static readonly Lazy<bool> Provider = new(() =>
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
        return true;
    });

    internal static SqliteConnection Open(string path)
    {
        _ = Provider.Value;
        // SQLite derives WAL and shared-memory file permissions from the database file.
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                using var created = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            catch (IOException) when (File.Exists(path)) { }
        }
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            db.Open();
            Execute(db, "PRAGMA busy_timeout=5000");
            // Do not change journal mode on a database owned by a newer binary.
            var existingVersion = Convert.ToInt32(Scalar(db, "PRAGMA user_version"));
            if (existingVersion > SchemaVersion || existingVersion < 0)
                throw new InvalidDataException($"Unsupported SQLite schema version {existingVersion}");
            if (!string.Equals(Scalar(db, "PRAGMA journal_mode=WAL") as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SQLite WAL mode is unavailable");
            Execute(db, "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON");
            if (Convert.ToInt64(Scalar(db, "PRAGMA synchronous")) != 2 ||
                Convert.ToInt64(Scalar(db, "PRAGMA foreign_keys")) != 1 ||
                Convert.ToInt64(Scalar(db, "PRAGMA busy_timeout")) != 5000)
                throw new InvalidOperationException("SQLite connection settings were not applied");
            using var transaction = db.BeginTransaction(deferred: false);
            var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version", transaction));
            if (version > SchemaVersion || version < 0) throw new InvalidDataException($"Unsupported SQLite schema version {version}");
            if (version == 0) Execute(db, $"PRAGMA user_version={SchemaVersion}", transaction);
            transaction.Commit();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? transaction = null)
    {
        using var command = db.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        return command.ExecuteScalar();
    }
    internal static void Execute(SqliteConnection db, string sql, SqliteTransaction? transaction = null)
    {
        using var command = db.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
