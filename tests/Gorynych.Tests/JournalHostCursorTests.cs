using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalHostCursorTests
{
    static JsonObject Chunk(string stamp) => new()
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["messageId"] = "shared",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "x" },
        ["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = stamp },
    };

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompactionKeepsEachHostsCursorWithoutAnOverlay(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "moved.jsonl");
        var journal = new SessionJournal(path, 16, versioned);
        journal.AppendMany([Chunk("old/40"), Chunk("old/41"),
            .. Enumerable.Range(1, 15).Select(n => Chunk($"new/{n}"))]);

        var reopened = new SessionJournal(path, 16);
        var feed = new SessionFeed("root", reopened);
        Assert.IsFalse(reopened.Trimmed);
        Assert.AreEqual(41L, feed.HostCursor("old"));
        Assert.AreEqual(15L, feed.HostCursor("new"));
        Assert.IsFalse(feed.TakeFromHost("old/41"));
        Assert.IsFalse(feed.TakeFromHost("new/15"));
        Assert.IsTrue(feed.TakeFromHost("old/42"));
        Assert.IsTrue(feed.TakeFromHost("new/16"));
        var rows = reopened.RootEvents("root").ToArray();
        CollectionAssert.AreEqual(new long[] { 2, 13, 14, 15, 16, 17 }, rows.Select(e => e.Position).ToArray());
        Assert.AreEqual(new string('x', 17), string.Concat(rows.Select(e => (string?)e.Row["content"]!["text"])));
    }
}
