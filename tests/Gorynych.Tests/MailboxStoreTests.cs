using Gorynych.Service;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

[TestClass]
public class MailboxStoreTests
{
    [TestMethod]
    public void OldExperimentRecordsAreIgnoredWithoutLosingMessagesOrAssignments()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var mailbox = new MailboxStore(path);
        mailbox.Accept("task", "parent", "child", "work", delegation: true);
        var saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        saved["replyWaits"] = "obsolete malformed wait data";
        saved["completionReceipts"] = 42;
        saved["completionStream"] = new JsonArray();
        saved["completionNext"] = "obsolete";
        saved["assignments"]!["task"]!["completionReminder"] = "obsolete";
        saved["assignments"]!["task"]!["continuation"] = "obsolete";
        saved["entries"]!.AsArray().Add(new JsonObject { ["id"] = "old-reminder", ["sequence"] = 2,
            ["sender"] = "service", ["recipient"] = "child", ["text"] = "obsolete", ["reminderFor"] = "task" });
        saved["next"] = 2;
        File.WriteAllText(path, saved.ToJsonString());

        mailbox = new MailboxStore(path);
        Assert.AreEqual("work", (string?)mailbox.Find("task")!["text"]);
        Assert.IsNull(mailbox.Find("old-reminder"));
        Assert.AreEqual(0, mailbox.OpenReplyWaitCount);
        Assert.IsNull(mailbox.FindAssignment("task", "parent")!["continuation"]);
        mailbox.Accept("next", "parent", "child", "next message");
        saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.IsNull(saved["replyWaits"]);
        Assert.IsNull(saved["completionReceipts"]);
        Assert.IsNull(saved["completionStream"]);
        Assert.IsNull(saved["completionNext"]);
        Assert.IsNull(saved["assignments"]!["task"]!["completionReminder"]);
    }

    [TestMethod]
    public void OldSpawnContinuationIsIgnoredOnSessionLoad()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        File.WriteAllText(path, """[{"sessionId":"child","agent":"kimi","spawnAssignment":{"assignmentId":"task","continuation":"obsolete"}}]""");
        var session = new SessionStore(path).Get("child");
        Assert.IsNotNull(session);
        Assert.AreEqual("task", (string?)session.SpawnAssignment!["assignmentId"]);
        Assert.IsNull(session.SpawnAssignment["continuation"]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [DataRow(null)]
    public void SteerReadCheckSurvivesRestartAndSettlesBatchAtomically(bool? step)
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, 2);
        store.Accept("one", "alice", "bob", "first", delivery: "queue");
        store.Accept("two", "alice", "bob", "second", delivery: "steer");
        var batch = store.SteerCandidates("bob");
        Assert.IsTrue(store.ClaimSteerBatch(batch));
        store.MarkSteerBatchDelivered(batch, "bob", new("prompt", "host", "1"));
        store = new MailboxStore(path, 2);
        Assert.AreEqual(2, store.PendingSteerReadChecks().Count);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("three", "alice", "bob", "third"));
        var writes = 0;
        var write = store.WriteFile;
        store.WriteFile = (name, contents) => { writes++; write(name, contents); };
        store.SettleSteerReadCheck("bob", "two", step);
        Assert.AreEqual(1, writes);
        store = new MailboxStore(path, 2);
        Assert.AreEqual(0, store.PendingSteerReadChecks().Count);
        Assert.AreEqual(step == false ? 2 : 0, store.Read("bob", 0, 10, pendingOnly: true).Count);
        if (step == false) Assert.AreEqual("two", (string?)store.Find("one")!["unreadBatch"]);
    }

    [TestMethod]
    public void SteerReadCheckSettlementFailureLeavesTheWholeBatchProtected()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, 2);
        store.Accept("one", "alice", "bob", "first", delivery: "queue");
        store.Accept("two", "alice", "bob", "second", delivery: "steer");
        var batch = store.SteerCandidates("bob");
        Assert.IsTrue(store.ClaimSteerBatch(batch));
        store.MarkSteerBatchDelivered(batch, "bob", new("prompt", "host", "1"));
        store.WriteFile = (_, _) => throw new IOException("failed save");
        Assert.ThrowsExactly<IOException>(() => store.SettleSteerReadCheck("bob", "two", false));
        Assert.AreEqual(2, store.PendingSteerReadChecks().Count);
        var recovered = new MailboxStore(path, 2);
        Assert.AreEqual(2, recovered.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, recovered.Read("bob", 0, 10, pendingOnly: true).Count);
    }

    [TestMethod]
    public void SteerReadCheckBecomesUncertainWhenResponseIsLost()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path);
        store.Accept("one", "alice", "bob", "first", delivery: "steer");
        var batch = store.SteerCandidates("bob");
        Assert.IsTrue(store.ClaimSteerBatch(batch));
        store.MarkSteerBatchDelivered(batch, "bob", new("prompt", "host", "1"));
        store.FailSteerBatch(batch, "bob", "response lost", "alice");
        var recovered = new MailboxStore(path);
        Assert.AreEqual(0, recovered.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, recovered.Read("bob", 0, 10, pendingOnly: true).Count);
        Assert.AreEqual(1, recovered.Read("alice", 0, 10).Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SteerBatchSettlesAtomicallyWithAtMostOneFailureNotice(bool uncertain)
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path);
        store.Accept("one", "alice", "bob", "first", delivery: "queue");
        store.Accept("two", "alice", "bob", "second", delivery: "steer");
        var batch = store.SteerCandidates("bob");
        Assert.IsTrue(store.ClaimSteerBatch(batch));
        Assert.IsFalse(store.TryMarkStarted("one", "bob", (long)batch[0]["sequence"]!, onlyUnstarted: true));
        var writes = 0;
        var write = store.WriteFile;
        store.WriteFile = (name, contents) => { writes++; write(name, contents); };
        if (uncertain) store.FailSteerBatch(batch, "bob", "unknown handoff", "alice");
        else store.MarkSteerBatchDelivered(batch, "bob");
        Assert.AreEqual(1, writes);
        var recovered = new MailboxStore(path);
        Assert.AreEqual(0, recovered.Read("bob", 0, 10, pendingOnly: true).Count);
        var notices = recovered.Read("alice", 0, 10);
        Assert.AreEqual(uncertain ? 1 : 0, notices.Count);
        if (uncertain) StringAssert.Contains((string?)notices[0]["text"], "unknown handoff");
    }

    [TestMethod]
    public void DelegationRetrySurvivesRestartAndCannotCollideWithOrdinaryMessages()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path);
        store.Accept("ordinary", "parent", "child", "task");
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("ordinary", "parent", "child", "task", delegation: true));
        var item = store.Accept("assignment", "parent", "child", "task", delegation: true);
        Assert.AreEqual("assignment", (string?)item["assignmentId"]);
        store = new MailboxStore(path);
        Assert.AreEqual("assignment", (string?)store.Accept("assignment", "parent", "child", "task", delegation: true)["assignmentId"]);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("assignment", "parent", "child", "task"));
        Assert.AreEqual(2, store.Read("child", 0, 10).Count);
    }
    [TestMethod]
    public void FailureAndItsNotice_ArePersistedTogetherEvenAtCapacity()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, 1);
        store.Accept("failed", "alice", "bob", "hello");
        store.MarkFailed("failed", "bob", "cannot start", "alice");
        var recovered = new MailboxStore(path, 1);
        var notice = recovered.Read("alice", 0, 10).Single();
        Assert.AreEqual("service", (string?)notice["sender"]);
        StringAssert.Contains((string?)notice["text"], "cannot start");
        Assert.AreEqual(0, recovered.Read("bob", 0, 10, true).Count);
    }

    [TestMethod]
    public void RecoveryRetryAndReplyOwnership()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gorynych-mailbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "mailbox.json");
            var store = new MailboxStore(path, 3);
            store.Accept("one", "alice", "bob", "hello");
            store = new MailboxStore(path, 3);
            Assert.AreEqual("one", (string?)store.Accept("one", "alice", "bob", "hello")["id"]);
            Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("one", "mallory", "bob", "hello"));
            Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("two", "mallory", "alice", "forged", "one"));
            store.Accept("two", "bob", "alice", "answer", "one");
            Assert.AreEqual("one", (string?)store.Read("alice", 0, 10)[0]["replyTo"]);
            Assert.AreEqual(1, store.Read("bob", 0, 10, pendingOnly: true).Count);
            store.MarkDelivered("one", "bob");
            store = new MailboxStore(path, 3);
            Assert.AreEqual(0, store.Read("bob", 0, 10, pendingOnly: true).Count);
            Assert.AreEqual(1, store.Read("bob", 0, 10).Count);
            Assert.AreEqual(0, store.Read("bob", 1, 10).Count);
            store.Accept("three", "alice", "bob", "last");
            store.Accept("four", "alice", "bob", "replacement");
            Assert.IsNull(store.Find("one"));
            Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("five", "alice", "bob", "full"));
            Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("reply", "bob", "alice", "too late", "one"));
            Assert.ThrowsExactly<ArgumentException>(() => store.Accept("large", "a", "b", new string('x', MailboxStore.MaxTextLength + 1)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void ConcurrentAcceptanceAndFailedWrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gorynych-mailbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "mailbox.json");
            var store = new MailboxStore(path, 100);
            Parallel.For(0, 50, i => store.Accept(i.ToString(), "a", "b", "text"));
            var page = store.Read("b", 0, 10);
            Assert.AreEqual(10, page.Count);
            var cursor = (long)page[^1]["sequence"]!;
            Assert.AreEqual(40, store.Read("b", cursor, 100).Count);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => store.Read("b", -1, 10));
            // A missing parent makes AtomicFile fail before committing; no in-memory acceptance.
            var broken = new MailboxStore(Path.Combine(directory, "missing", "state.json"));
            Assert.ThrowsExactly<DirectoryNotFoundException>(() => broken.Accept("id", "a", "b", "text"));
            Assert.IsNull(broken.Find("id"));
            Assert.AreEqual(50, new MailboxStore(path, 100).Read("b", 0, 100).Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    [TestMethod]
    public void OpenWaitsAreNeverEvictedAndCancelDoesNotPreventReply()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, capacity: 10, waitCapacity: 1);
        store.Accept("one", "alice", "bob", "question", expectReply: true);
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("two", "alice", "bob", "question", expectReply: true));
        StringAssert.Contains(error.Message, "full of open waits");
        Assert.IsNull(store.Find("two"));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.CancelReplyWait("one", "bob"));
        Assert.AreEqual("cancelled", (string?)store.CancelReplyWait("one", "alice")["state"]);
        store.Accept("reply", "bob", "alice", "answer", "one");
        Assert.AreEqual("cancelled", (string?)store.CancelReplyWait("one", "alice")["state"]);
        store.Accept("two", "alice", "bob", "question", expectReply: true);
        Assert.AreEqual("two", (string?)store.ListReplyWaits("bob", 0, 10)["items"]![0]!["messageId"]);
    }

    [TestMethod]
    public void ReplyWaitFailedWriteDoesNotPublishMessageOrWait()
    {
        var path = Path.Combine(TestDirs.New(), "missing", "mailbox.json");
        var store = new MailboxStore(path);
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => store.Accept("id", "a", "b", "text", expectReply: true));
        Assert.IsNull(store.Find("id"));
        Assert.AreEqual(0, store.ListReplyWaits("a", 0, 10)["items"]!.AsArray().Count);
    }

    [TestMethod]
    public void RetryOfExpiredWaitDoesNotPromiseAnExpectation()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, capacity: 10, waitCapacity: 1);
        store.Accept("old", "a", "b", "question", expectReply: true);
        store.CancelReplyWait("old", "a");
        store.Accept("new", "a", "b", "other", expectReply: true);
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("old", "a", "b", "question", expectReply: true));
        StringAssert.Contains(error.Message, "expired");
        Assert.AreEqual("new", (string?)store.ListReplyWaits("a", 0, 10)["items"]![0]!["messageId"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RetryOnlyNeverReadmitsAfterObservedIdentityIsEvicted(bool firstReply)
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path, capacity: 1, waitCapacity: 1);
        store.Accept("q", "alice", "bob", "question", expectReply: true);
        store.MarkDelivered("q", "bob");
        if (firstReply)
        {
            store.Accept("r", "bob", "alice", "answer", "q");
            store.MarkDelivered("r", "alice");
        }
        else store.CancelReplyWait("q", "alice");
        var id = firstReply ? "r" : "q";
        var sender = firstReply ? "bob" : "alice";
        var target = firstReply ? "q" : "bob";
        var text = firstReply ? "answer" : "question";
        Assert.IsNotNull(store.FindAddress(id), "the previous lookup observed an identity");
        store.Accept("new", "alice", "bob", "new question", expectReply: true);
        Assert.IsNull(store.FindAddress(id), "both message and terminal wait correlation were evicted");
        Assert.IsNull(store.TryRetry(id, sender, target, text, firstReply, expectReply: !firstReply));
        Assert.IsNull(store.Find(id), "retry-only must never create a message or dispatchable work");
        Assert.AreEqual(1, store.Read("bob", 0, 10, pendingOnly: true).Count);
        Assert.AreEqual(0, store.Read("alice", 0, 10, pendingOnly: true).Count);
    }


    [TestMethod]
    public void RetryOnlyValidatesRetainedIdentityAndDoesNotMutate()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var store = new MailboxStore(path);
        store.Accept("q", "alice", "bob", "question", expectReply: true);
        Assert.AreEqual("bob", store.TryRetry("q", "alice", "bob", "question", false, expectReply: true));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TryRetry("q", "mallory", "bob", "question", false, expectReply: true));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.TryRetry("q", "alice", "bob", "changed", false, expectReply: true));
        Assert.AreEqual(1, store.Read("bob", 0, 10, pendingOnly: true).Count);
    }

}
