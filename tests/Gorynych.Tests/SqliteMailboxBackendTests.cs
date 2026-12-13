using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteMailboxBackendTests
{
    [TestMethod]
    public void LogicalByteLimitEvictsOnlyTerminalAndRefusesPending()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db) { SqliteByteCapacityForTests = 650 };
        store.Accept("first", "a", "b", new string('x', 400));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("blocked", "a", "b", new string('x', 400)));
        Assert.IsNotNull(store.Find("first"));
        store.MarkDelivered("first", "b");
        store.Accept("second", "a", "b", new string('x', 400));
        Assert.IsNull(store.Find("first")); Assert.IsNotNull(store.Find("second"));
        Assert.AreEqual(1L, store.TrimmedThrough);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("third", "a", "b", new string('x', 400)));
        var reopened = new MailboxStore(path, sqliteDatabase: db);
        Assert.IsNull(reopened.Find("first")); Assert.IsNotNull(reopened.Find("second"));
    }

    [TestMethod]
    public void MachineAdmissionHonorsLogicalByteLimit()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db) { SqliteByteCapacityForTests = 800 };
        var origin = new System.Text.Json.Nodes.JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["machine"] = "peer" };
        var first = store.AcceptMachine("peer", "one", "b", new string('x', 400), origin);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.AcceptMachine("peer", "two", "b", new string('x', 400), origin));
        Assert.IsNotNull(store.Find(first));
        store.MarkDelivered(first, "b");
        var second = store.AcceptMachine("peer", "two", "b", new string('x', 400), origin);
        Assert.IsNull(store.Find(first)); Assert.IsNotNull(store.Find(second));
    }

    [TestMethod]
    public void AgeEvictionPreservesPendingEntriesAcrossRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db"); var clock = new ManualTime();
        var store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("old", "a", "b", "terminal"); store.MarkDelivered("old", "b");
        store.Accept("pending", "a", "b", "still pending");
        clock.Advance(TimeSpan.FromDays(91));
        store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.PruneSqliteHistory();
        Assert.IsNull(store.Find("old")); Assert.IsNotNull(store.Find("pending"));
        Assert.AreEqual(1L, store.TrimmedThrough);
        var reopened = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        Assert.IsNull(reopened.Find("old")); Assert.IsNotNull(reopened.Find("pending"));
    }

    [TestMethod]
    public void AgeEvictionDoesNotDiscardPinnedReadCheck()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db"); var clock = new ManualTime();
        var store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("steer", "a", "b", "message", delivery: "steer");
        var batch = store.SteerCandidates("b"); Assert.IsTrue(store.ClaimSteerBatch(batch));
        store.MarkSteerBatchDelivered(batch, "b", new("prompt", "host", "position"));
        clock.Advance(TimeSpan.FromDays(91));
        store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("new", "a", "b", "new");
        Assert.IsNotNull(store.Find("steer")); Assert.AreEqual(1, store.PendingSteerReadChecks().Count);
    }

    [TestMethod]
    public void MeasureRetainedMailboxWritesWhenRequested()
    {
        var resultPath = Environment.GetEnvironmentVariable("GORYNYCH_MAILBOX_BENCH");
        if (resultPath is null) return;
        var jsonDir = TestDirs.New(); var sqliteDir = TestDirs.New();
        var rows = new System.Text.Json.Nodes.JsonArray();
        for (var i = 0; i < 5000; i++) rows.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "old-" + i, ["sequence"] = i + 1, ["sender"] = "a", ["recipient"] = "b",
            ["text"] = new string('x', 500), ["delivered"] = true
        });
        var snapshot = new System.Text.Json.Nodes.JsonObject { ["next"] = 5000, ["entries"] = rows };
        var input = snapshot.ToJsonString();
        File.WriteAllText(Path.Combine(jsonDir, "mailbox.json"), input);
        File.WriteAllText(Path.Combine(sqliteDir, "mailbox.json"), input);
        var json = new MailboxStore(Path.Combine(jsonDir, "mailbox.json"));
        var sql = MailboxStorage.Open(sqliteDir);
        static double Run(MailboxStore store)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++) { var id = "new-" + i; store.Accept(id, "a", "b", "message"); store.MarkDelivered(id, "b"); }
            return watch.Elapsed.TotalMilliseconds / 20;
        }
        var jsonMs = Run(json); var sqliteMs = Run(sql);
        File.WriteAllText(resultPath, $"5000 entries, 500-character payload, 20 accept+delivered pairs: JSON {jsonMs:F2} ms/pair, SQLite {sqliteMs:F2} ms/pair");
    }

    [TestMethod]
    public void EntryChangesCopyOnlyEditedRowsBeforePublication()
    {
        var first = new System.Text.Json.Nodes.JsonObject { ["id"] = "one", ["text"] = "before" };
        var second = new System.Text.Json.Nodes.JsonObject { ["id"] = "two", ["text"] = "untouched" };
        var rows = new System.Text.Json.Nodes.JsonArray(first, second);
        var changes = new MailboxEntryChanges(rows);
        var copy = changes.Edit(first); copy["text"] = "after";
        Assert.AreEqual("before", (string?)first["text"]);
        Assert.AreSame(second, changes.Single(row => (string?)row["id"] == "two"));
        Assert.AreEqual("after", (string?)changes.Single(row => (string?)row["id"] == "one")["text"]);
        changes.Remove(second);
        Assert.AreEqual(1, changes.Count); Assert.AreEqual(2, rows.Count);
    }

    [TestMethod]
    public void ImportRecoversAfterCommitBeforeRename()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json");
        var legacy = new MailboxStore(path);
        legacy.Accept("one", "alice", "bob", "Привет", delegation: true);
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, afterCommit: () => throw new IOException("crash")));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var store = MailboxStorage.Open(dir);
        Assert.AreEqual("Привет", (string?)store.Find("one")!["text"]);
        Assert.IsNotNull(store.FindAssignment("one", "alice"));
        Assert.IsFalse(File.Exists(path)); Assert.IsTrue(File.Exists(path + ".migrated"));
        store.Accept("two", "alice", "bob", "next");
        Assert.AreEqual("next", (string?)MailboxStorage.Open(dir).Find("two")!["text"]);
    }

    [TestMethod]
    public void InvalidOrInterruptedImportKeepsSource()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var logs = new List<string>();
        const string broken = "{\"next\":1,\"entries\":[";
        File.WriteAllText(path, broken);
        Assert.Throws<System.Text.Json.JsonException>(() => MailboxStorage.Open(dir, log: logs.Add));
        Assert.IsTrue(logs.Any(line => line.Contains("could not open or migrate", StringComparison.Ordinal)));
        Assert.AreEqual(broken, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var legacy = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        legacy.Accept("x", "a", "b", "work");
        File.WriteAllText(path, legacy.SnapshotForImport().ToJsonString());
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, beforeCommit: () => throw new IOException("before commit")));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.IsNotNull(MailboxStorage.Open(dir).Find("x"));
    }

    [TestMethod]
    public void ImportRejectsDuplicateMessagesAndConflictingBackup()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json");
        const string duplicates = """{"next":2,"entries":[{"id":"same","sequence":1,"sender":"a","recipient":"b"},{"id":"same","sequence":2,"sender":"a","recipient":"b"}]}""";
        File.WriteAllText(path, duplicates);
        Assert.ThrowsExactly<InvalidDataException>(() => MailboxStorage.Open(dir));
        Assert.AreEqual(duplicates, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var original = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json")); original.Accept("one", "a", "b", "value");
        File.WriteAllText(path, original.SnapshotForImport().ToJsonString());
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, afterCommit: () => throw new IOException("crash")));
        File.WriteAllText(path + ".migrated", "conflict");
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir));
        Assert.IsTrue(File.Exists(path)); Assert.AreEqual("conflict", File.ReadAllText(path + ".migrated"));
    }

    [TestMethod]
    public void CommitFailureNeverPublishesAnUncommittedMutation()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db);
        store.Accept("first", "a", "b", "kept");
        store.SqliteForTests!.BeforeCommitForTests = () => throw new IOException("before commit");
        Assert.ThrowsExactly<IOException>(() => store.Accept("before", "a", "b", "rolled back"));
        Assert.IsNull(store.Find("before"));
        Assert.IsNull(new MailboxStore(path, sqliteDatabase: db).Find("before"));
        Assert.ThrowsExactly<IOException>(() => store.MarkDelivered("first", "b"));
        Assert.AreEqual(false, (bool?)store.Find("first")!["delivered"]);
        Assert.AreEqual(false, (bool?)new MailboxStore(path, sqliteDatabase: db).Find("first")!["delivered"]);
        store.SqliteForTests.BeforeCommitForTests = null;
        store.SqliteForTests.AfterCommitForTests = () => throw new IOException("response lost");
        store.Accept("after", "a", "b", "committed");
        Assert.AreEqual("committed", (string?)store.Find("after")!["text"]);
        Assert.AreEqual("committed", (string?)new MailboxStore(path, sqliteDatabase: db).Find("after")!["text"]);
    }

    [TestMethod]
    public void UnknownCommitPreventsReadsUntilRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db);
        store.SqliteForTests!.AfterCommitForTests = () => throw new IOException("commit response lost");
        store.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("database unavailable");
        Assert.ThrowsExactly<IOException>(() => store.Accept("one", "a", "b", "committed"));
        Assert.ThrowsExactly<IOException>(() => store.Find("one"));
        Assert.ThrowsExactly<IOException>(() => store.TryRetry("one", "a", "b", "committed", false));
        Assert.ThrowsExactly<IOException>(() => _ = store.LastSequence);
        Assert.AreEqual("committed", (string?)new MailboxStore(path, sqliteDatabase: db).Find("one")!["text"]);
    }

    [TestMethod]
    public void StaleWriterCannotOverwriteACommittedMailbox()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var first = new MailboxStore(path, sqliteDatabase: db);
        var stale = new MailboxStore(path, sqliteDatabase: db);
        first.Accept("first", "a", "b", "kept");
        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Accept("second", "a", "b", "stale"));
        var reopened = new MailboxStore(path, sqliteDatabase: db);
        Assert.AreEqual("kept", (string?)reopened.Find("first")!["text"]);
        Assert.IsNull(reopened.Find("second"));
        Assert.IsFalse(File.Exists(path));
    }
}
