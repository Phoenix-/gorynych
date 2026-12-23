using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionMessageProjectionTests
{
    static JsonObject Row(string? origin, string? sender = null) => new()
    {
        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "m1",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "hello" },
        ["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = origin,
            [GorynychProtocol.MetaFromSessionId] = sender, [GorynychProtocol.MetaPromptId] = "p1" },
    };

    [TestMethod]
    [DataRow("peer")]
    [DataRow("spawn")]
    [DataRow("report")]
    [DataRow("live")]
    [DataRow("channel")]
    public void IncomingMailProjectsWithoutChangingOriginal(string origin)
    {
        var row = Row(origin, "sender");
        var original = row.DeepClone();
        var parts = SessionMessageProjection.Project(row, "recipient", true);
        Assert.AreEqual(2, parts.Count);
        Assert.AreEqual("session_message", (string?)parts[0]["sessionUpdate"]);
        Assert.AreEqual("sender", (string?)parts[0]["senderSessionId"]);
        Assert.AreEqual("recipient", (string?)parts[0]["recipientSessionId"]);
        Assert.IsNull(parts[0]["content"]);
        Assert.IsTrue(JsonNode.DeepEquals(row["_meta"], parts[0]["_meta"]));
        Assert.AreEqual("session_message_chunk", (string?)parts[1]["sessionUpdate"]);
        Assert.IsTrue(JsonNode.DeepEquals(row["content"], parts[1]["content"]));
        Assert.IsTrue(JsonNode.DeepEquals(original, row));
        Assert.AreSame(row, SessionMessageProjection.Project(row, "recipient", false)[0]);
    }

    [TestMethod]
    public void UnknownSenderAndSpawnParentAreHandled()
    {
        var unknown = SessionMessageProjection.Project(Row("peer"), "child", true);
        Assert.IsFalse(unknown[0].ContainsKey("senderSessionId"));
        var spawn = Row("spawn");
        spawn["_meta"]![GorynychProtocol.MetaParentSessionId] = "parent";
        Assert.AreEqual("parent", (string?)SessionMessageProjection.Project(spawn, "child", true)[0]["senderSessionId"]);
    }

    [TestMethod]
    public void UserInputAndUnattributedChannelStayUserMessages()
    {
        foreach (var origin in new string?[] { null, "terminal", "native", "notice", "live", "channel" })
        {
            var row = Row(origin);
            Assert.AreSame(row, SessionMessageProjection.Project(row, "recipient", true).Single());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DisconnectAfterHeaderResumesAtTheMissingBlock(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "resume.jsonl");
        var journal = new SessionJournal(path, 100, versioned);
        var first = Row("peer", "sender");
        var second = Row("peer", "sender");
        second["content"]!["text"] = " again";
        journal.AppendMany([first, second]);
        var parts = journal.ReadAll().SelectMany(row => SessionMessageProjection.Project(row.AsObject(), "root", true)).ToArray();
        Assert.AreEqual(4, parts.Length);
        // Model the v1 bridge's last received mark after the second header.
        var mark = parts.Take(3).Select(p => (string?)p["_meta"]?[GorynychProtocol.MetaPosition]).Last(id => id is not null);
        Assert.AreEqual("1", mark);
        var tail = new SessionJournal(path, 100).ReadAfter(long.Parse(mark!)).Single();
        var retry = SessionMessageProjection.Project(tail.AsObject(), "root", true);
        Assert.IsTrue(JsonNode.DeepEquals(parts[2], retry[0]));
        Assert.IsNull(retry[0]["content"]);
        Assert.AreEqual(" again", (string?)retry[1]["content"]!["text"]);
        Assert.AreEqual("2", (string?)retry[1]["_meta"]![GorynychProtocol.MetaPosition]);
        Assert.AreEqual("2", (string?)second["_meta"]![GorynychProtocol.MetaPosition]);
    }

    [TestMethod]
    public void PagedMailIsOneWholeMessageWithTheSameBudgetAndCursor()
    {
        var older = Row("native");
        older["messageId"] = "older";
        var first = Row("peer", "sender");
        first["_meta"]![GorynychProtocol.MetaPosition] = "2";
        first["_meta"]![GorynychProtocol.MetaHostSeq] = "host/1";
        var second = Row("peer", "sender");
        second["content"]!["text"] = " again";
        JsonNode[] rows = [older, first, second];
        var page = SessionReader.Read(rows, null, 1, thoughts: false);
        Assert.AreEqual(2, page.Total);
        Assert.AreEqual("m1", page.NextCursor);
        var mail = page.Project("root", true).Single()!;
        Assert.AreEqual("session_message", (string?)mail["sessionUpdate"]);
        Assert.AreEqual("sender", (string?)mail["senderSessionId"]);
        Assert.AreEqual("hello again", (string?)mail["content"]![0]!["text"]);
        Assert.IsNull(mail["_meta"]![GorynychProtocol.MetaPosition]);
        Assert.IsNull(mail["_meta"]![GorynychProtocol.MetaHostSeq]);
        var legacy = page.Project("root", false).Single()!;
        Assert.AreEqual("user_message_chunk", (string?)legacy["sessionUpdate"]);
        Assert.IsTrue(JsonNode.DeepEquals(legacy["content"], mail["content"]![0]));
        var before = SessionReader.Read(rows, page.NextCursor, 1, thoughts: false);
        Assert.AreEqual("older", (string?)before.Project("root", true).Single()!["messageId"]);
    }
}
