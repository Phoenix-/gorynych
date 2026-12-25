using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class StorageDatabaseTests
{
    [TestMethod]
    public async Task ReadOnlyOpenSeesOneCommittedVersionAndReaderMinimum()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        using var writer = StorageDatabase.Open(path);
        // Both committed pairs are valid. Only a torn read can see version 2 with minimum 5.
        StorageDatabase.Execute(writer, "PRAGMA synchronous=OFF");
        using var ready = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var changes = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                int version = i % 2 == 0 ? 2 : 5;
                StorageDatabase.Execute(writer, $"BEGIN; PRAGMA user_version={version}; UPDATE storage_schema SET min_reader_version={version}; COMMIT");
                ready.Set();
            }
        });
        try
        {
            Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(5)));
            for (int i = 0; i < 100; i++)
            {
                using var reader = StorageDatabase.OpenReadOnly(path);
                using var tx = reader.BeginTransaction(deferred: true);
                tx.Commit();
            }
        }
        finally
        {
            stop.Cancel();
            await changes;
        }
    }

    [TestMethod]
    public void ProviderTimeoutMatchesSqliteBusyBudget()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        using (var ordinary = StorageDatabase.Open(path))
        {
            Assert.AreEqual(5, ordinary.DefaultTimeout);
            Assert.AreEqual(5000L, StorageDatabase.Scalar(ordinary, "PRAGMA busy_timeout"));
        }
        using var report = StorageDatabase.Open(path, SqliteReportBackend.TimeoutSeconds);
        Assert.AreEqual(2, report.DefaultTimeout);
        Assert.AreEqual(2000L, StorageDatabase.Scalar(report, "PRAGMA busy_timeout"));
    }
    [TestMethod]
    public void VersionFiveCannotInferAnOriginalGenerationFromALegacyAssignment()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var store = new SessionStore(path);
        store.Update("child", "fake", r => r.ParentSessionId = "parent");
        store.CommitSpawnAssignment("child", "old");
        var original = store.ReadSpawnOrigin("child")!;
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, "DROP TABLE spawn_origins; PRAGMA user_version=4");
        var upgraded = new SessionStore(path);
        Assert.IsNotNull(upgraded.Get("child")!.SpawnAssignment);
        Assert.IsNull(upgraded.ReadSpawnOrigin("child"));
        Assert.AreEqual(SpawnOriginResult.Unknown, upgraded.TryRecordSpawnOrigin(original));
        using var check = StorageDatabase.Open(path);
        Assert.AreEqual(5L, StorageDatabase.Scalar(check, "PRAGMA user_version"));
        Assert.AreEqual(2L, StorageDatabase.Scalar(check, "SELECT min_reader_version FROM storage_schema WHERE id=1"));
    }

    [TestMethod]
    public void AdditiveVersionFourKeepsMailboxAndMinimumReader()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        using (var db = StorageDatabase.Open(path))
            StorageDatabase.Execute(db, """
                DROP TABLE spawn_origins; DROP TABLE reports; DROP TABLE report_state; DROP TABLE ui_sessions; DROP TABLE ui_groups;
                DROP TABLE ui_legacy_aliases; DROP TABLE ui_state;
                INSERT INTO mailbox_state VALUES(1,7,2,NULL,'old'); PRAGMA user_version=3;
                """);
        using var upgraded = StorageDatabase.Open(path);
        Assert.AreEqual(5L, StorageDatabase.Scalar(upgraded, "PRAGMA user_version"));
        Assert.AreEqual(2L, StorageDatabase.Scalar(upgraded, "SELECT min_reader_version FROM storage_schema WHERE id=1"));
        Assert.AreEqual(7L, StorageDatabase.Scalar(upgraded, "SELECT next_sequence FROM mailbox_state WHERE id=1"));
        Assert.AreEqual(0L, StorageDatabase.Scalar(upgraded, "SELECT count(*) FROM reports"));
    }
    [TestMethod]
    public void AddsReaderMetadataToExistingVersionTwoDatabase()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        using (var db = StorageDatabase.Open(path))
        {
            StorageDatabase.Execute(db, """
                DROP TABLE mailbox_entries; DROP TABLE mailbox_state; DROP TABLE mailbox_assignments;
                DROP TABLE machine_receipts; DROP TABLE machine_outbounds; DROP TABLE hold_notice_ledger;
                DROP TABLE spawn_origins; DROP TABLE reports; DROP TABLE report_state; DROP TABLE ui_sessions; DROP TABLE ui_groups;
                DROP TABLE ui_legacy_aliases; DROP TABLE ui_state;
                INSERT INTO sessions VALUES('s','kimi','2026','2026',NULL,0,0,0,'{}'); DROP TABLE storage_schema;
                PRAGMA user_version=2;
                """);
        }
        using var upgraded = StorageDatabase.Open(path);
        Assert.AreEqual(5L, StorageDatabase.Scalar(upgraded, "PRAGMA user_version"));
        Assert.AreEqual(2L, StorageDatabase.Scalar(upgraded, "SELECT min_reader_version FROM storage_schema WHERE id=1"));
        Assert.AreEqual(1L, StorageDatabase.Scalar(upgraded, "SELECT count(*) FROM sessions WHERE session_id='s'"));
        Assert.AreEqual(0L, StorageDatabase.Scalar(upgraded, "SELECT count(*) FROM mailbox_entries"));
    }

    [TestMethod]
    public void NewerAdditiveSchemaIsAcceptedButRaisedOrMissingMinimumIsRefused()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        using (var db = StorageDatabase.Open(path))
        {
            StorageDatabase.Execute(db, "CREATE TABLE future_additive(value TEXT); PRAGMA user_version=6");
        }
        using (var oldReader = StorageDatabase.Open(path))
        {
            Assert.AreEqual(6L, StorageDatabase.Scalar(oldReader, "PRAGMA user_version"));
            Assert.AreEqual(2L, StorageDatabase.Scalar(oldReader, "SELECT min_reader_version FROM storage_schema WHERE id=1"));
            Assert.AreEqual(0L, StorageDatabase.Scalar(oldReader, "SELECT count(*) FROM sessions"));
            StorageDatabase.Execute(oldReader, "UPDATE storage_schema SET min_reader_version=6 WHERE id=1");
        }
        Assert.ThrowsExactly<InvalidDataException>(() => StorageDatabase.Open(path));
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open(); StorageDatabase.Execute(db, "DROP TABLE storage_schema");
        }
        Assert.ThrowsExactly<InvalidDataException>(() => StorageDatabase.Open(path));
    }

    [TestMethod]
    public void OpensWalAndPersistsTransactions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gorynych-sqlite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "gorynych.db");
            using (var db = StorageDatabase.Open(path))
            {
                Assert.AreEqual("3.55.0", StorageDatabase.Scalar(db, "SELECT sqlite_version()"));
                Assert.AreEqual(5L, StorageDatabase.Scalar(db, "PRAGMA user_version"));
                Assert.AreEqual("wal", StorageDatabase.Scalar(db, "PRAGMA journal_mode"));
                StorageDatabase.Execute(db, "CREATE TABLE sample (value TEXT)");
                using var tx = db.BeginTransaction();
                using var command = db.CreateCommand(); command.Transaction = tx;
                command.CommandText = "INSERT INTO sample VALUES ($value)";
                command.Parameters.AddWithValue("$value", "Привет, 世界 🌍");
                command.ExecuteNonQuery(); tx.Commit();
                if (!OperatingSystem.IsWindows())
                    foreach (var suffix in new[] { "", "-wal", "-shm" })
                        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path + suffix));
            }
            using (var db = StorageDatabase.Open(path))
            {
                Assert.AreEqual("Привет, 世界 🌍", StorageDatabase.Scalar(db, "SELECT value FROM sample"));
                StorageDatabase.Execute(db, "UPDATE storage_schema SET min_reader_version=999 WHERE id=1; PRAGMA user_version=999");
                Assert.AreEqual("delete", StorageDatabase.Scalar(db, "PRAGMA journal_mode=DELETE"));
            }
            Assert.ThrowsExactly<InvalidDataException>(() => StorageDatabase.Open(path));
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                Assert.AreEqual("delete", StorageDatabase.Scalar(db, "PRAGMA journal_mode"));
            }
            if (!OperatingSystem.IsWindows())
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally { Directory.Delete(dir, true); }
    }
}
