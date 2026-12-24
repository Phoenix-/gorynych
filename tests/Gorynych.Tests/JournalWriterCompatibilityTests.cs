using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalWriterCompatibilityTests
{
    [TestMethod]
    public void RollbackWriterPreservesV1BytesForAppendAndReplacement()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records: false);
        journal.AppendMany([
            JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"Edit","content":[{"type":"diff","path":"/work/file","oldText":"old","newText":"new"}]}""")!,
            JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","_meta":{"example/seen":null}}""")!
        ]);
        journal.Append(JsonNode.Parse("""{"sessionUpdate":"plan","entries":[{"content":"Edit","priority":"medium","status":"completed"}]}""")!);

        var initial = V1Bytes("""
            {"sessionUpdate":"tool_call","toolCallId":"t","title":"Edit","content":[{"type":"diff","path":"/work/file","oldText":"old","newText":"new"}],"_meta":{"gorynych/position":"1"}}
            {"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","_meta":{"example/seen":null,"gorynych/position":"2"}}
            {"sessionUpdate":"plan","entries":[{"content":"Edit","priority":"medium","status":"completed"}],"_meta":{"gorynych/position":"3"}}
            """);
        CollectionAssert.AreEqual(initial, File.ReadAllBytes(path));

        journal.Replace([JsonNode.Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"old chunk"}}""")!],
            DateTimeOffset.UtcNow, mark: null, trimmed: false);
        CollectionAssert.AreEqual(V1Bytes("""
            {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"old chunk"},"_meta":{"gorynych/position":"4"}}
            """), File.ReadAllBytes(path));
        CollectionAssert.AreEqual(initial, File.ReadAllBytes(journal.KeptHistories().Single()));
    }

    [TestMethod]
    [DataRow("""{"version":3}""")]
    [DataRow("""{"version":"2"}""")]
    [DataRow("{}")]
    [DataRow("null")]
    public void UnsupportedStoredFormatBlocksRepairAppendAndReplacement(string marker)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        // The legacy prefix needs position repair and the final record lacks a newline.
        const string prefix = """{"sessionUpdate":"plan"}""";
        var unknown = """{"sessionUpdate":"plan","_gorynychJournal":""" + marker + "}";
        var original = Encoding.UTF8.GetBytes(prefix + "\n" + unknown);
        File.WriteAllBytes(path, original);
        var journal = new SessionJournal(path, 100, writeV2Records: false);
        Assert.ThrowsExactly<InvalidDataException>(() => journal.CaptureReplay());
        Assert.ThrowsExactly<InvalidDataException>(() => journal.Append(JsonNode.Parse(prefix)!));
        Assert.ThrowsExactly<InvalidDataException>(() => journal.Replace([], DateTimeOffset.UtcNow, null, false));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.AreEqual(0, journal.KeptHistories().Count);
        Assert.ThrowsExactly<InvalidDataException>(() => new JournalUpdateFormat.ModelReader().Read(JsonNode.Parse(unknown)!.AsObject()));

        // Restoring a supported file must allow the same reader to recover.
        File.WriteAllText(path, prefix + "\n");
        journal.Append(JsonNode.Parse(prefix)!);
        Assert.AreEqual(2, journal.ReadAll().Count);
    }

    [TestMethod]
    public void RollbackRepairsTornTailAndReupgradeContinuesMixedHistory()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        static JsonObject Message(string id) => new()
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["messageId"] = id,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same" }
        };
        var original = new SessionJournal(path, 100, writeV2Records: false);
        original.Append(Message("first"));
        new SessionJournal(path, 100).Append(Message("second"));
        File.AppendAllText(path, "{\"sessionUpdate\":");
        original.Append(Message("third"));
        new SessionJournal(path, 100).Append(Message("fourth"));

        var disk = File.ReadLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        CollectionAssert.AreEqual(new[] { false, true, false, true },
            disk.Select(row => row.ContainsKey(JournalUpdateFormat.Marker)).ToArray());
        var snapshot = original.CaptureReplay();
        foreach (var rows in new IEnumerable<JsonNode>[] { snapshot.V1(), snapshot.Model() })
        {
            var replay = rows.ToArray();
            CollectionAssert.AreEqual(new[] { "first", "second", "third", "fourth" },
                replay.Select(row => (string?)row["messageId"]).ToArray());
            CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4 }, replay.Select(SessionJournal.PositionOf).ToArray());
        }
    }

    static byte[] V1Bytes(string rows) =>
        [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(rows.ReplaceLineEndings("\n") + "\n")];
}
