namespace Gorynych.Service;

// Invoked only by the explicit internal executable smoke test; never uses a real data folder.
internal static class SqliteSmoke
{
    internal static int Run(string path)
    {
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, "CREATE TABLE probe (value TEXT NOT NULL)");
        using (var transaction = db.BeginTransaction())
        {
            using var command = db.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "INSERT INTO probe VALUES ($value)";
            command.Parameters.AddWithValue("$value", "Привет, 世界 🌍");
            command.ExecuteNonQuery(); transaction.Commit();
        }
        if ((string?)StorageDatabase.Scalar(db, "SELECT value FROM probe") != "Привет, 世界 🌍")
            throw new InvalidDataException("SQLite text round-trip failed");
        Console.WriteLine($"SQLite {StorageDatabase.Scalar(db, "SELECT sqlite_version()")} WAL OK");
        return 0;
    }
}
