using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalInsertionTests
{
    static JsonObject Chunk(string text) => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = "steered-1",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        ["_meta"] = new JsonObject { ["gorynych/steered"] = true }
    };

    static JsonObject Insertion(JsonObject row) => row[JournalUpdateFormat.Marker]!["insertion"]!.AsObject();

    [TestMethod]
    [DataRow("response", "key-1")]
    [DataRow("recovered", "key-2")]
    [DataRow("response", null)]
    public void V2InsertionSurvivesReopeningAndProjectsTheSameV1Rows(string evidence, string? key)
    {
        var dir = TestDirs.New();
        var v1Path = Path.Combine(dir, "legacy.jsonl");
        var v2Path = Path.Combine(dir, "versioned.jsonl");
        var baselinePath = Path.Combine(dir, "baseline.jsonl");
        var details = new JournalUpdateFormat.InsertionDetails(
            evidence == "response" ? JournalUpdateFormat.InsertionEvidence.Response : JournalUpdateFormat.InsertionEvidence.Recovered, key);
        new SessionJournal(baselinePath, 100, writeV2Records: false).AppendMany([Chunk("first"), Chunk("second")]);
        new SessionJournal(v1Path, 100, writeV2Records: false).AppendMany([Chunk("first"), Chunk("second")], details);
        new SessionJournal(v2Path, 100, writeV2Records: true).AppendMany([Chunk("first"), Chunk("second")], details);

        CollectionAssert.AreEqual(File.ReadAllBytes(baselinePath), File.ReadAllBytes(v1Path));
        var v1 = new SessionJournal(v1Path, 100, writeV2Records: false);
        foreach (var row in v1.ReadModel())
        {
            var insertion = Insertion(row);
            Assert.AreEqual("steered-1", (string?)insertion["messageId"]);
            Assert.IsFalse(insertion.ContainsKey("evidence"));
            Assert.IsFalse(insertion.ContainsKey("idempotencyKey"));
        }

        // Even a reader configured to write v1 sees both observations in v2 storage.
        var v2 = new SessionJournal(v2Path, 100, writeV2Records: false);
        foreach (var row in v2.ReadModel())
        {
            var insertion = Insertion(row);
            Assert.AreEqual("steered-1", (string?)insertion["messageId"]);
            Assert.AreEqual(evidence, (string?)insertion["evidence"]);
            Assert.AreEqual(key, (string?)insertion["idempotencyKey"]);
            Assert.AreEqual(key is not null, insertion.ContainsKey("idempotencyKey"));
        }
        CollectionAssert.AreEqual(
            v1.ReadAll().Select(row => row.ToJsonString(AcpJson.TextOptions)).ToArray(),
            v2.ReadAll().Select(row => row.ToJsonString(AcpJson.TextOptions)).ToArray());
    }

    [TestMethod]
    public void Stage2aV2RowUpgradesWithoutGuessingInsertionEvidence()
    {
        var path = Path.Combine(TestDirs.New(), "turn.jsonl");
        const string row = """{"sessionUpdate":"user_message_chunk","messageId":"steered-1","content":{"type":"text","text":"mail"},"_meta":{"gorynych/steered":true,"gorynych/mailboxMessage":"mail-id","gorynych/position":"1"},"_gorynychJournal":{"version":2}}""";
        File.WriteAllText(path, row + "\n");
        var journal = new SessionJournal(path, 100);
        var insertion = Insertion(journal.ReadModel().Single());
        Assert.AreEqual("steered-1", (string?)insertion["messageId"]);
        Assert.IsFalse(insertion.ContainsKey("evidence"));
        Assert.IsFalse(insertion.ContainsKey("idempotencyKey"));
        Assert.AreEqual("mail-id", (string?)journal.ReadAll().Single()["_meta"]?["gorynych/mailboxMessage"]);
        Assert.AreEqual(row + "\n", File.ReadAllText(path));
    }
}
