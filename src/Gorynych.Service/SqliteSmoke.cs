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
        var source = path + ".sessions.json";
        var backend = SqliteSessionBackend.Import(path, source);
        var store = new SessionStore(backend);
        store.Update("child", "fake", r => r.ParentSessionId = "parent", durable: true);
        store.CommitSpawnAssignment("child", "assignment");
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        store.TransitionSpawnAssignment("child", "assignment", "parent", 1, "op", "completed", "done", generation: generation);
        var reread = new SessionStore(backend).FindSpawnAssignment("assignment", "parent");
        if ((string?)reread?["status"] != "completed") throw new InvalidDataException("SQLite session round-trip failed");
        var mailboxDirectory = path + ".mailbox"; Directory.CreateDirectory(mailboxDirectory);
        var mailbox = MailboxStorage.Open(mailboxDirectory);
        mailbox.Accept("message", "sender", "recipient", "Привет, 世界 🌍");
        mailbox.MarkDelivered("message", "recipient");
        var retained = MailboxStorage.Open(mailboxDirectory).Find("message");
        if ((string?)retained?["text"] != "Привет, 世界 🌍" || (bool?)retained?["delivered"] != true)
            throw new InvalidDataException("SQLite mailbox round-trip failed");
        var reportDirectory = path + ".reports";
        var reports = new ReportStore(reportDirectory, sqliteDatabase: path);
        var reportId = reports.Reserve(new ReportIdentity("smoke", "child", "parent", ReportCause.Native)).ReportId;
        using (var capture = reports.OpenCapture(reportId))
        {
            capture.Append("SQLite report"); capture.Seal("ended"); reports.Commit(reportId, capture);
        }
        if (new ReportStore(reportDirectory, sqliteDatabase: path).Read(reportId, "parent").Text != "SQLite report")
            throw new InvalidDataException("SQLite report round-trip failed");
        var ui = new UiMetadataStore(path);
        ui.Set("smoke", "group", "Group");
        if (new UiMetadataStore(path).List("smoke").Count != 1)
            throw new InvalidDataException("SQLite UI round-trip failed");
        var cutover = path + ".cutover"; Directory.CreateDirectory(cutover);
        File.WriteAllText(Path.Combine(cutover, "ui-metadata.json"), """{"projects":{"smoke":{"group":"Group"}},"sessions":{}}""");
        if (UiMetadataStorage.Open(cutover).List("smoke").Count != 1) throw new InvalidDataException("SQLite UI import failed");
        var legacyReports = Path.Combine(cutover, "reports"); Directory.CreateDirectory(legacyReports);
        File.WriteAllText(Path.Combine(legacyReports, "id-sequence.json"), """{"prefix":"0123456789abcdef","next":2}""");
        var imported = ReportStorage.Open(cutover, () => [],
            ["smoke"], (_, _) => false, _ => "current", previousClean: true);
        var allocated = imported.Reserve(new ReportIdentity("cutover", "child", "parent", ReportCause.Native)).ReportId;
        if (allocated != "0123456789abcdef0000000000000002") throw new InvalidDataException("SQLite report import failed");
        Console.WriteLine($"SQLite {StorageDatabase.Scalar(db, "SELECT sqlite_version()")} WAL OK");
        return 0;
    }
}
