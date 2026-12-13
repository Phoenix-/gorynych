using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteMailboxBackendTests
{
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
