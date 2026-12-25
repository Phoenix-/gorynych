using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal static class StorageDatabase
{
    internal const int SchemaVersion = 5;
    static readonly Lazy<bool> Provider = new(() =>
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
        return true;
    });

    internal static SqliteConnection OpenReadOnly(string path, int timeoutSeconds = 5, StorageTiming? timing = null)
    {
        _ = Provider.Value;
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ToString());
        try
        {
            timing?.Own(db);
            db.Open();
            timing?.Mark("open");
            ReadSchema(db);
            timing?.Mark("setup");
            return db;
        }
        catch { if (timing is null) db.Dispose(); throw; }
    }

    internal static SqliteConnection Open(string path, int timeoutSeconds = 5, StorageTiming? timing = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);
        var timeoutMs = checked(timeoutSeconds * 1000);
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
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = timeoutSeconds }.ToString());
        try
        {
            timing?.Own(db);
            db.Open();
            timing?.Mark("open");
            Execute(db, $"PRAGMA busy_timeout={timeoutMs}");
            // Check compatibility before changing journal mode or touching domain tables.
            var (existingVersion, hasMeta) = ReadSchema(db);
            if (!string.Equals(Scalar(db, "PRAGMA journal_mode=WAL") as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SQLite WAL mode is unavailable");
            Execute(db, "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON");
            if (Convert.ToInt64(Scalar(db, "PRAGMA synchronous")) != 2 ||
                Convert.ToInt64(Scalar(db, "PRAGMA foreign_keys")) != 1 ||
                Convert.ToInt64(Scalar(db, "PRAGMA busy_timeout")) != timeoutMs)
                throw new InvalidOperationException("SQLite connection settings were not applied");
            if (existingVersion < SchemaVersion || existingVersion == SchemaVersion && !hasMeta)
            {
                using var transaction = db.BeginTransaction(deferred: false);
                var (version, _) = CheckVersion(db, transaction);
                // Operations also hold delegation receipts in a later migration; their owner is
                // selected by source, so no single-table foreign key applies here.
                if (version < 2) Execute(db, """
                    CREATE TABLE sessions (
                        session_id TEXT PRIMARY KEY, agent TEXT NOT NULL, created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL, parent_id TEXT, draft INTEGER NOT NULL,
                        deleted INTEGER NOT NULL, archived INTEGER NOT NULL, record_json TEXT NOT NULL
                    );
                    CREATE INDEX sessions_list ON sessions(deleted, draft, archived, updated_at, session_id);
                    CREATE INDEX sessions_parent ON sessions(parent_id);
                    CREATE TABLE spawn_assignments (
                        assignment_id TEXT PRIMARY KEY, child_id TEXT NOT NULL UNIQUE,
                        parent_id TEXT, generation TEXT, status TEXT, delivery TEXT, revision INTEGER,
                        payload_json TEXT NOT NULL, FOREIGN KEY(child_id) REFERENCES sessions(session_id)
                    );
                    CREATE TABLE assignment_operations (
                        source TEXT NOT NULL, assignment_id TEXT NOT NULL, operation_id TEXT NOT NULL,
                        generation TEXT, expected_revision INTEGER NOT NULL, receipt_json TEXT NOT NULL,
                        PRIMARY KEY(source, assignment_id, operation_id)
                    );
                    CREATE INDEX assignment_operations_revision ON assignment_operations(source, assignment_id, expected_revision, operation_id);
                    CREATE TABLE storage_imports (
                        domain TEXT PRIMARY KEY, source_name TEXT, source_sha256 TEXT, generation TEXT NOT NULL
                    );
                    CREATE TABLE sessions_commit_marker (id INTEGER PRIMARY KEY CHECK(id=1), write_id TEXT NOT NULL);
                    PRAGMA user_version=2;
                    """, transaction);
                if (version <= SchemaVersion) Execute(db, """
                    CREATE TABLE IF NOT EXISTS storage_schema (id INTEGER PRIMARY KEY CHECK(id=1), min_reader_version INTEGER NOT NULL);
                    INSERT OR IGNORE INTO storage_schema(id,min_reader_version) VALUES(1,2);
                    """, transaction);
                if (version < 3) Execute(db, """
                    CREATE TABLE mailbox_state (
                        id INTEGER PRIMARY KEY CHECK(id=1), next_sequence INTEGER NOT NULL,
                        trimmed_through INTEGER NOT NULL, peer_incarnation TEXT, write_id TEXT NOT NULL
                    );
                    CREATE TABLE mailbox_entries (
                        sequence INTEGER PRIMARY KEY, message_id TEXT NOT NULL UNIQUE,
                        sender TEXT NOT NULL, recipient TEXT NOT NULL, delivered INTEGER NOT NULL,
                        logical_bytes INTEGER NOT NULL, payload_json TEXT NOT NULL,
                        created_at TEXT NOT NULL, terminal_at TEXT
                    );
                    CREATE INDEX mailbox_recipient_sequence ON mailbox_entries(recipient, sequence);
                    CREATE INDEX mailbox_pending ON mailbox_entries(recipient, delivered, sequence);
                    CREATE INDEX mailbox_terminal_age ON mailbox_entries(terminal_at, sequence) WHERE terminal_at IS NOT NULL;
                    CREATE TABLE mailbox_assignments (
                        assignment_id TEXT PRIMARY KEY, parent_id TEXT, child_id TEXT,
                        generation TEXT, status TEXT, delivery TEXT, revision INTEGER, sequence INTEGER,
                        fingerprint TEXT, payload_json TEXT NOT NULL
                    );
                    CREATE INDEX mailbox_assignment_parent ON mailbox_assignments(parent_id, status, sequence);
                    CREATE INDEX mailbox_assignment_child ON mailbox_assignments(child_id, status, sequence);
                    CREATE TABLE machine_receipts (key TEXT PRIMARY KEY, peer TEXT, payload_json TEXT NOT NULL);
                    CREATE TABLE machine_outbounds (key TEXT PRIMARY KEY, peer TEXT, payload_json TEXT NOT NULL);
                    CREATE TABLE hold_notice_ledger (key TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                    PRAGMA user_version=3;
                    """, transaction);
                if (version < 4) Execute(db, """
                    CREATE TABLE report_state (
                        id INTEGER PRIMARY KEY CHECK(id=1), body_limit INTEGER NOT NULL, total_limit INTEGER NOT NULL,
                        record_limit INTEGER NOT NULL, pinned_limit INTEGER NOT NULL, id_prefix TEXT, next_id INTEGER,
                        write_id TEXT NOT NULL
                    );
                    CREATE TABLE reports (
                        report_id TEXT PRIMARY KEY, turn_key TEXT NOT NULL UNIQUE, child_id TEXT NOT NULL, parent_id TEXT,
                        status TEXT NOT NULL, producer_ack INTEGER NOT NULL, lease_slot INTEGER NOT NULL,
                        created INTEGER NOT NULL, payload_json TEXT NOT NULL
                    );
                    CREATE UNIQUE INDEX reports_active_lease ON reports(lease_slot) WHERE producer_ack=0;
                    CREATE INDEX reports_child ON reports(child_id, report_id);
                    CREATE INDEX reports_parent ON reports(parent_id, report_id);
                    CREATE INDEX reports_status ON reports(status, producer_ack, report_id);
                    CREATE TABLE ui_state (id INTEGER PRIMARY KEY CHECK(id=1), payload_json TEXT NOT NULL, write_id TEXT NOT NULL);
                    CREATE TABLE ui_sessions (session_id TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                    CREATE TABLE ui_groups (group_id TEXT PRIMARY KEY, instance_id TEXT, payload_json TEXT NOT NULL);
                    CREATE INDEX ui_group_instance ON ui_groups(instance_id);
                    CREATE TABLE ui_legacy_aliases (project TEXT NOT NULL, legacy_id TEXT NOT NULL, payload_json TEXT NOT NULL,
                        PRIMARY KEY(project, legacy_id));
                    PRAGMA user_version=4;
                    """, transaction);
                if (version < 5) Execute(db, """
                    CREATE TABLE spawn_origins (
                        child_id TEXT NOT NULL, generation TEXT NOT NULL, parent_id TEXT NOT NULL, assignment_id TEXT NOT NULL,
                        current_child TEXT UNIQUE REFERENCES sessions(session_id) ON DELETE SET NULL,
                        retained_parent TEXT REFERENCES sessions(session_id) ON DELETE SET NULL,
                        parent_route TEXT, execution_id TEXT, tool_id TEXT, tool_source TEXT,
                        PRIMARY KEY(child_id, generation),
                        CHECK(current_child IS NULL OR current_child = child_id),
                        CHECK(retained_parent IS NULL OR retained_parent = parent_id),
                        CHECK((tool_id IS NULL) = (tool_source IS NULL))
                    );
                    CREATE INDEX spawn_origins_parent ON spawn_origins(retained_parent);
                    CREATE TRIGGER release_spawn_origin AFTER UPDATE OF current_child, retained_parent ON spawn_origins
                    WHEN NEW.current_child IS NULL AND NEW.retained_parent IS NULL
                    BEGIN
                        DELETE FROM spawn_origins WHERE child_id=NEW.child_id AND generation=NEW.generation;
                    END;
                    PRAGMA user_version=5;
                    """, transaction);
                transaction.Commit();
            }
            timing?.Mark("setup");
            return db;
        }
        catch { if (timing is null) db.Dispose(); throw; }
    }

    // Initialization can commit between statements. Read all compatibility fields
    // from one snapshot and release it before changing journal mode.
    static (int Version, bool HasMeta) ReadSchema(SqliteConnection db)
    {
        using var transaction = db.BeginTransaction(deferred: true);
        var schema = CheckVersion(db, transaction);
        transaction.Commit();
        return schema;
    }

    static (int Version, bool HasMeta) CheckVersion(SqliteConnection db, SqliteTransaction transaction)
    {
        var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version", transaction));
        if (version < 0) throw new InvalidDataException($"Unsupported SQLite schema version {version}");
        var hasMeta = HasSchemaMeta(db, transaction);
        if (!hasMeta)
        {
            if (version > SchemaVersion) throw new InvalidDataException($"Unsupported SQLite schema version {version}: reader compatibility is missing");
            return (version, false); // Version 2 databases created before reader compatibility was introduced.
        }
        try
        {
            var value = Scalar(db, "SELECT min_reader_version FROM storage_schema WHERE id=1", transaction);
            if (value is not long minimum || minimum < 1 || minimum > version || minimum > SchemaVersion)
                throw new InvalidDataException($"Unsupported SQLite schema version {version}: incompatible minimum reader version");
        }
        catch (SqliteException error) { throw new InvalidDataException($"Invalid SQLite schema compatibility metadata for version {version}", error); }
        return (version, true);
    }

    static bool HasSchemaMeta(SqliteConnection db, SqliteTransaction transaction) =>
        Convert.ToInt64(Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='storage_schema'", transaction)) != 0;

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
