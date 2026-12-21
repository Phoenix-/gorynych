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
}
