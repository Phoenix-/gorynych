using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteMailboxBackendTests
{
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
        store.SqliteForTests.BeforeCommitForTests = null;
        store.SqliteForTests.AfterCommitForTests = () => throw new IOException("response lost");
        store.Accept("after", "a", "b", "committed");
        Assert.AreEqual("committed", (string?)store.Find("after")!["text"]);
        Assert.AreEqual("committed", (string?)new MailboxStore(path, sqliteDatabase: db).Find("after")!["text"]);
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
