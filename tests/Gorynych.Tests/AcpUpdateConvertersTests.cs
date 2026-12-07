using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class AcpUpdateConvertersTests
{
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    static void Same(JsonObject expected, JsonObject actual) =>
        Assert.IsTrue(JsonNode.DeepEquals(expected, actual), $"Expected {expected}\nActual {actual}");

    [TestMethod]
    [DataRow("tool-and-turn")]
    [DataRow("plan")]
    [DataRow("steered")]
    public void JournalReplayRoundTrips(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcpUpdateConversion", fixture + ".jsonl");
        var up = new V1ToV2Updates();
        var down = new V2ToV1Updates();
        foreach (var line in File.ReadLines(path))
        {
            var v1 = Row(line);
            var v2 = up.Convert(v1);
            // Crossing a JSON boundary proves preservation does not depend on object identity.
            Same(Row(line), down.Convert(Row(v2.ToJsonString())));
            Same(Row(line), v1);
        }
    }

    [TestMethod]
    public void LegacyToolFieldsStaySparseAndMetadataTracksTheRow()
    {
        var up = new V1ToV2Updates();
        var down = new V2ToV1Updates();
        var start = Row("""
            {"sessionUpdate":"tool_call","toolCallId":"t","title":"Read","locations":[{"path":"/work/a"}],
             "_meta":{"gorynych/position":"4","old":1,"kept":2,"config":{"old":true}}}
            """);
        var change = Row("""
            {"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","locations":[],
             "_meta":{"gorynych/position":"8","kept":2,"config":{"new":null}}}
            """);
        var final = Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","rawOutput":null}""");
        var first = up.Convert(start);
        Assert.AreEqual("tool_call_update", (string?)first["sessionUpdate"]);
        Same(start, down.Convert(first));

        var patch = up.Convert(change);
        Assert.IsFalse(patch.ContainsKey("title"));
        Same(Row("""{"gorynych/position":"8","old":null,"kept":2,"config":{"new":null}}"""), patch["_meta"]!.AsObject());
        Same(change, down.Convert(patch));
        Same(change["_meta"]!.AsObject(), new V2ToV1Updates().Convert(patch)["_meta"]!.AsObject());

        var clear = up.Convert(final);
        Assert.IsTrue(clear.ContainsKey("_meta"));
        Assert.IsNull(clear["_meta"]);
        Same(final, down.Convert(clear));
    }

    [TestMethod]
    public void NativeV2PatchesAreAppliedPerEntityAndConnection()
    {
        var first = new V2ToV1Updates();
        var second = new V2ToV1Updates();
        var start = Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"Read","_meta":{"a":{"x":1},"b":2}}""");
        var patch = Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"a":{"y":null}}}""");
        Assert.AreEqual("tool_call", (string?)first.Convert(start)["sessionUpdate"]);
        first.Convert(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"other","_meta":{"b":3}}"""));
        var result = first.Convert(patch);
        Assert.AreEqual("tool_call_update", (string?)result["sessionUpdate"]);
        Same(Row("""{"a":{"y":null},"b":2}"""), result["_meta"]!.AsObject());
        var lateJoin = second.Convert(patch);
        Assert.AreEqual("tool_call", (string?)lateJoin["sessionUpdate"]);
        Assert.AreEqual("", (string?)lateJoin["title"]);
        Same(Row("""{"a":{"y":null}}"""), lateJoin["_meta"]!.AsObject());

        var noChange = first.Convert(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{}}"""));
        Same(result["_meta"]!.AsObject(), noChange["_meta"]!.AsObject());
        var removed = first.Convert(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"b":null}}"""));
        Same(Row("""{"a":{"y":null}}"""), removed["_meta"]!.AsObject());
        var cleared = first.Convert(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":null}"""));
        Assert.IsFalse(cleared.ContainsKey("_meta"));
    }

    [TestMethod]
    public void PlansUseOneStableIdAndReplaceEveryEntry()
    {
        var up = new V1ToV2Updates();
        var down = new V2ToV1Updates();
        var entries = Row("""{"sessionUpdate":"plan","entries":[{"content":"Step","priority":"high","status":"in_progress"}]}""");
        var empty = Row("""{"sessionUpdate":"plan","entries":[]}""");
        var first = up.Convert(entries);
        var second = up.Convert(empty);
        Assert.AreEqual("items", (string?)first["plan"]!["type"]);
        Assert.AreEqual((string?)first["plan"]!["planId"], (string?)second["plan"]!["planId"]);
        Same(entries, down.Convert(first));
        Same(empty, down.Convert(second));
    }

    [TestMethod]
    public void OldChunksGainStableIdsWithoutJoiningUnrelatedMessages()
    {
        var native = Row("""{"sessionUpdate":"user_message_chunk","messageId":"native","content":{"type":"text","text":"One"}}""");
        var positioned = Row("""
            {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Two"},
             "_meta":{"gorynych/position":"9"}}
            """);
        var unpositioned = Row("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"Three"}}""");
        var up = new V1ToV2Updates();
        Same(native, up.Convert(native));
        var withPosition = up.Convert(positioned);
        var withoutPosition = up.Convert(unpositioned);
        Assert.AreEqual((string?)withPosition["messageId"],
            (string?)new V1ToV2Updates().Convert(positioned)["messageId"]);
        var replay = new V1ToV2Updates();
        replay.Convert(native);
        replay.Convert(positioned);
        Same(withoutPosition, replay.Convert(unpositioned));
        Assert.AreNotEqual((string?)withoutPosition["messageId"], (string?)replay.Convert(unpositioned)["messageId"]);
        Same(withPosition, new V2ToV1Updates().Convert(withPosition));
    }

    [TestMethod]
    public void LegacyDiffKeepsTextForV1AndHasAFileChangeForV2()
    {
        var original = Row("""
            {"sessionUpdate":"tool_call","toolCallId":"t","title":"Edit",
             "content":[{"type":"diff","path":"/work/file","oldText":"old","newText":"new","_meta":{"x":1}}]}
            """);
        var upgraded = new V1ToV2Updates().Convert(original);
        var diff = upgraded["content"]![0]!.AsObject();
        Assert.IsFalse(diff.ContainsKey("oldText"));
        Assert.IsFalse(diff.ContainsKey("newText"));
        Same(Row("""{"operation":"modify","path":"/work/file"}"""), diff["changes"]![0]!.AsObject());
        Same(original, new V2ToV1Updates().Convert(upgraded));
    }
}
