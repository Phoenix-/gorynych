using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class StorageDatabaseTests
{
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
                Assert.AreEqual(2L, StorageDatabase.Scalar(db, "PRAGMA user_version"));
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
                StorageDatabase.Execute(db, "PRAGMA user_version=999");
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
