using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalWriterCompatibilityTests
{
    [TestMethod]
    public void DefaultWriterPreservesV1BytesForAppendAndReplacement()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100);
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

    static byte[] V1Bytes(string rows) =>
        [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(rows.ReplaceLineEndings("\n") + "\n")];
}
