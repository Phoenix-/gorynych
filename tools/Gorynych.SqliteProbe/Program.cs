using Microsoft.Data.Sqlite;
using System.Runtime.InteropServices;

#if SYSTEM_SQLITE
if (OperatingSystem.IsWindows())
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
else
{
    NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly, (name, assembly, path) =>
        name == "sqlite3" && OperatingSystem.IsLinux() ? NativeLibrary.Load("libsqlite3.so.0", assembly, path) : IntPtr.Zero);
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
}
#else
SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
#endif
var path = Path.Combine(Path.GetTempPath(), $"gorynych-sqlite-{Guid.NewGuid():N}.db");
try
{
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        if (!string.Equals((string?)command.ExecuteScalar(), "wal", StringComparison.OrdinalIgnoreCase)) throw new Exception("WAL unavailable");
        command.CommandText = "SELECT sqlite_version()";
        Console.WriteLine($"SQLite {command.ExecuteScalar()}; WAL enabled");
        command.CommandText = "CREATE TABLE t(id INTEGER PRIMARY KEY, value TEXT NOT NULL)";
        command.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO t VALUES (1, $value)";
        command.Parameters.AddWithValue("$value", "initial");
        if (command.ExecuteNonQuery() != 1) throw new Exception("Insert failed");
        command.CommandText = "UPDATE t SET value = $value WHERE id = 1";
        command.Parameters["$value"].Value = "Привет, 世界 🌍";
        if (command.ExecuteNonQuery() != 1) throw new Exception("Update failed");
        command.CommandText = "SELECT value FROM t WHERE id = 1";
        if ((string?)command.ExecuteScalar() != "Привет, 世界 🌍") throw new Exception("Text round-trip failed");
        transaction.Commit();
        Console.WriteLine("Transaction and Unicode round-trip OK");
    }
}
finally
{
    foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
}
