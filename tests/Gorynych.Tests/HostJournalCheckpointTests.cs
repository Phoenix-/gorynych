using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostJournalCheckpointTests
{
    [TestMethod]
    public void HostJournalCheckpointHashesTheWholeMessageAcrossArbitraryChunks()
    {
        const string user = "user_message_chunk", agent = "agent_message_chunk";
        const string id = "u<1>\"";
        var text = new string('a', 4095) + "\U0001F680\u00e9\n\"\\\u0000" + new string('\u0416', 8192);
        JsonObject Chunk(string kind, string messageId, string part) => new()
        {
            ["sessionUpdate"] = kind, ["messageId"] = messageId,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = part },
        };
        // Construct the exact pre-streaming input independently, including an
        // empty answer. The first 4096-char block ends inside a surrogate pair.
        var body = new JsonArray(user, id, text).ToJsonString() + new JsonArray(agent, null, "").ToJsonString();
        var expected = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var single = HostJournalCheckpoint.Text([Chunk(user, id, text), Chunk(agent, "a", "")]);
        var split = HostJournalCheckpoint.Text([Chunk(user, id, text[..3]), Chunk(user, id, ""),
            Chunk(user, id, text[3..]), Chunk(agent, "different", "")]);
        Assert.AreEqual(2, single.Count);
        Assert.AreEqual(expected, single.Digest);
        Assert.AreEqual(single, split);
        Assert.IsNull(HostJournalCheckpoint.Text([Chunk(user, id, text), Chunk(agent, id, "")]).Digest);
        var child = Chunk(agent, "a", "");
        SubagentRouting.SetSession(child, "child");
        Assert.IsNull(HostJournalCheckpoint.Text([Chunk(user, id, text), child]).Digest);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReuseOnlyAfterCheckingFileBytesPositionAndTrim(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "sample.jsonl");
        SessionJournal Open() => new(path, 5000, versioned);
        var journal = Open();
        journal.Append(new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["messageId"] = "stable",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "sample" },
        });
        var first = journal.Checkpoint(0);
        Assert.IsNotNull(first.TextDigest);
        Assert.AreEqual(journal.UnloadDigest(), first.FileDigest);
        Assert.AreSame(first, journal.Checkpoint(0, first));
        Assert.AreSame(first, Open().Checkpoint(0, first));
        Assert.AreEqual(first, Open().Checkpoint(0, first with { Position = 17 }));
        Assert.AreEqual(first, Open().Checkpoint(0, first with { InvalidThrough = 12 }));

        // A byte-length and mtime check cannot detect this edit.
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        var edit = bytes.AsSpan().IndexOf("sample"u8);
        Assert.IsTrue(edit >= 0);
        bytes[edit] = (byte)'S';
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
        var second = Open().Checkpoint(0, first);
        Assert.AreEqual(first.Position, second.Position);
        Assert.AreNotEqual(first.FileDigest, second.FileDigest);
        Assert.AreNotEqual(first.TextDigest, second.TextDigest);
        Assert.IsNotNull(second.TextDigest);

        var restored = Open();
        restored.MarkTrimmed();
        var trimmed = restored.Checkpoint(0, second);
        Assert.IsNull(trimmed.TextDigest);
        Assert.AreNotEqual(second.FileDigest, trimmed.FileDigest);
        Assert.AreEqual(restored.UnloadDigest(), trimmed.FileDigest);
    }
}
