using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeMailboxEvidenceTests
{
    const string Root = "root";
    const string Id = "confirmed";
    const string Agent = "scripted";
    const string Letter = "letter";
    static JsonObject Marker() => new() { ["sessionUpdate"] = "replay_complete" };
    static JsonObject Header() => new()
    {
        ["sessionUpdate"] = "user_message", ["messageId"] = Id, ["content"] = new JsonArray(),
    };
    static JsonObject Chunk(string text) => new()
    {
        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = Id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    [TestMethod]
    [DataRow("first", false)]
    [DataRow("first", true)]
    [DataRow("header", true)]
    [DataRow("split", false)]
    [DataRow("split", true)]
    [DataRow("null-content", true)]
    [DataRow("metadata", true)]
    public void CompleteEnvelopeMatchesOnlyAfterTheReply(string form, bool replay)
    {
        var path = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
        var store = new MailboxStore(path);
        var entry = store.Accept(Letter, "sender", Root, "two words 📨\r\nand whitespace ");
        var claim = store.ClaimAcpHeadForTests(Root, Agent, (long)entry["sequence"]!)!;
        var body = MailboxLetter.Format(entry);
        var rows = new List<(string, JsonObject)>();
        if (form is "header" or "null-content" or "metadata")
        {
            var header = Header();
            if (form == "null-content") header["content"] = null;
            if (form == "metadata") header.Remove("content");
            rows.Add((Root, header));
        }
        if (form == "split")
        {
            rows.Add((Root, Chunk(body[..5])));
            rows.Add(("child", Chunk(body)));
            rows.Add(("child", Marker()));
            rows.Add((Root, Chunk(body[5..])));
        }
        else rows.Add((Root, Chunk(body)));
        if (replay)
        {
            rows.Add((Root, Marker()));
            rows.Add((Root, Chunk("later live change")));
        }
        var client = new NativeMailboxClient(store, Agent, Root);
        Assert.IsFalse(client.Confirm(Letter, rows, replay));
        Assert.IsTrue(store.RecordAcpReplyForTests(claim, Id));
        var after = new NativeMailboxClient(new MailboxStore(path), Agent, Root);
        Assert.IsTrue(after.Confirm(Letter, rows, replay));
        var saved = new MailboxStore(path).Find(Letter)!;
        Assert.IsTrue((bool)saved["delivered"]!);
        Assert.IsNull(saved["error"]);
    }

    [TestMethod]
    public void AmbiguousOrIncompleteInputDoesNotMatch()
    {
        const string body = "expected text";
        var first = Chunk("expected ");
        var last = Chunk("text");
        var entire = Chunk(body);
        var full = Header();
        full["content"] = new JsonArray(entire["content"]!.DeepClone());
        var wrongId = Chunk("text");
        wrongId["messageId"] = "other";
        var wrongRole = Chunk("text");
        wrongRole["sessionUpdate"] = "agent_message_chunk";
        var rich = Chunk("text");
        rich["content"]!["type"] = "image";
        var malformed = Chunk("text");
        malformed["content"] = 42;

        void Reject(string reason, params JsonObject[] frames)
        {
            var rows = frames.Select(r => (Root, r)).ToArray();
            Assert.IsFalse(NativeMailboxEvidence.Matches(rows, Root, Id, body, replay: false), reason);
            Assert.IsFalse(NativeMailboxEvidence.Matches(rows.Append((Root, Marker())), Root, Id, body, replay: true), reason);
        }

        Reject("missing tail", Header(), first);
        Reject("trailing chunk", first, last, Chunk("!"));
        Reject("empty chunk", entire, Chunk(""));
        Reject("duplicate chunk", first, first, last);
        Reject("reversed", last, first);
        Reject("second header", Header(), Header(), entire);
        Reject("clear", entire, Header());
        Reject("replacement", first, full);
        Reject("append to full", full, entire);
        Reject("other ID", first, wrongId);
        Reject("other role", first, wrongRole);
        Reject("mixed content", first, rich);
        Reject("malformed", first, malformed);
        Reject("malformed suffix", entire, malformed);
        Reject("different whitespace", Chunk("expected  text"));
        Reject("marker inside", first, Marker(), last);
        Reject("duplicate marker in replay", entire, Marker());
        Assert.IsFalse(NativeMailboxEvidence.Matches([(Root, first), ("child", last)], Root, Id, body, false));
        Assert.IsFalse(NativeMailboxEvidence.Matches([(Root, entire), ("child", Marker())], Root, Id, body, true));
        Assert.IsFalse(NativeMailboxEvidence.Matches([(Root, first), (Root, Marker()), (Root, last)], Root, Id, body, true));
    }
}
