using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeV2ProjectionTests
{
    [TestMethod]
    [DataRow("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"tool","content":{"type":"content","content":{"type":"text","text":"chunk"}}}""")]
    [DataRow("""{"sessionUpdate":"compaction_summary_chunk","compactionId":"compact","content":{"type":"text","text":"summary"}}""")]
    [DataRow("""{"sessionUpdate":"compaction_update","compactionId":"compact","status":"completed","summary":null}""")]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"markdown","planId":"plan","content":"# Plan"}}""")]
    [DataRow("""{"sessionUpdate":"plan_removed","planId":"plan"}""")]
    [DataRow("""{"sessionUpdate":"user_message","messageId":"user","content":[{"type":"text","text":"prompt"}]}""")]
    [DataRow("""{"sessionUpdate":"agent_message_chunk","messageId":"reply","content":{"type":"text","text":"delta"}}""")]
    [DataRow("""{"sessionUpdate":"agent_thought","messageId":"thought","content":null}""")]
    [DataRow("""{"sessionUpdate":"terminal_output_chunk","terminalId":"terminal","data":"//4A"}""")]
    public void NativeHistoryKeepsItsDiscriminatorAndPayload(string json)
    {
        var update = Parse(json);
        var native = new NativeSessionUpdate("child", "owner", update);
        AssertCopy(update, V2ClientProjection.Update(native, history: false));
        AssertCopy(update, V2ClientProjection.Update(native, history: true));
        if ((string?)update["sessionUpdate"] == "tool_call_content_chunk")
        {
            Assert.IsNull(V2ClientProjection.Update(update, history: false));
            Assert.IsNull(V2ClientProjection.Update(update, history: true));
        }
    }

    [TestMethod]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"items","planId":"p","entries":[]}}""")]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"markdown","planId":"p","content":""}}""")]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"future","planId":"p","extra":1}}""")]
    [DataRow("""{"sessionUpdate":"plan_removed","planId":"p"}""")]
    public void NativePlanSurvivesJoin(string json)
    {
        var stream = new NativeTranscript("root", follow: true, work: true, streaming: true);
        var row = Parse(json);
        var frame = stream.Project(new NativeSessionUpdate("root", null, row) { History = true })!;
        var snapshot = NativeTranscript.Snapshot("root", [frame, NativeTranscript.Frame.ReplayEnd("root")], false).ToArray();
        Assert.HasCount(2, snapshot);
        AssertCopy(row, snapshot[0].Value);
        Assert.AreEqual("replay_complete", snapshot[1].Kind);
    }

    [TestMethod]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"items","entries":[]}}""")]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"items","planId":"p","entries":false}}""")]
    [DataRow("""{"sessionUpdate":"plan_update","plan":{"type":"markdown","planId":"p"}}""")]
    [DataRow("""{"sessionUpdate":"plan_removed","messageId":"p"}""")]
    [DataRow("""{"sessionUpdate":"session_rewound"}""")]
    public void NativePlanRejectsBrokenHistory(string json)
    {
        var stream = new NativeTranscript("root", follow: true, work: true, streaming: true);
        Assert.Throws<Gorynych.Acp.JsonRpc.JsonRpcException>(() =>
            stream.Project(new NativeSessionUpdate("root", null, Parse(json)) { History = true }));
    }

    [TestMethod]
    [DataRow("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""")]
    [DataRow("""{"sessionUpdate":"replay_complete"}""")]
    [DataRow("""{"sessionUpdate":"available_commands_update","availableCommands":[]}""")]
    [DataRow("""{"sessionUpdate":"config_option_update","configOptions":[{"type":"select","configId":"mode","name":"Mode","currentValue":"ask","options":[{"value":"ask","name":"Ask"}]}]}""")]
    public void NativeSynchronizationUpdatesAreLiveOnly(string json)
    {
        var update = Parse(json);
        var native = new NativeSessionUpdate("session", null, update);
        AssertCopy(update, V2ClientProjection.Update(native, history: false));
        Assert.IsNull(V2ClientProjection.Update(native, history: true));
        Assert.IsNull(V2ClientProjection.Update(native with { History = true }, history: false));
    }

    [TestMethod]
    public void NativeUserChunkStripsPrivateSteeringCorrelation()
    {
        var update = Parse("""
            {
                "sessionUpdate":"user_message_chunk",
                "messageId":"accepted",
                "content":{"type":"text","text":"Steer"},
                "_meta":{
                    "gorynych/steered":true,
                    "gorynych/promptId":"private-prompt",
                    "gorynych/steeringMessageId":"private-steer",
                    "gorynych/messageId":"private-message"
                }
            }
            """);
        var expected = update.DeepClone().AsObject();
        expected.Remove("_meta");
        var native = new NativeSessionUpdate("session", null, update);
        Assert.IsTrue(JsonNode.DeepEquals(expected, V2ClientProjection.Update(native, history: false)));
        Assert.IsTrue(JsonNode.DeepEquals(expected, V2ClientProjection.Update(native, history: true)));
    }

    [TestMethod]
    public void NativeToolKeepsSparsePatchAndDropsPrivateMetadata()
    {
        var update = Parse("""
            {
                "sessionUpdate":"tool_call_update",
                "toolCallId":"edit",
                "title":null,
                "status":"cancelled",
                "capabilities":{"cancel":{}},
                "rawOutput":{"_meta":{"gorynych/hostSeq":42}},
                "content":[{
                    "type":"diff",
                    "changes":[{"operation":"modify","path":"file.cs"}],
                    "_meta":{"gorynych/v1Diff":{"type":"diff","path":"file.cs","newText":"legacy"},"vendor/label":"edit"}
                }],
                "_meta":{
                    "gorynych/hostSeq":42,
                    "gorynych/subagentSessionId":"child",
                    "gorynych/terminalProjection":null,
                    "terminal_output":{"terminal_id":"old-terminal","data":"legacy"},
                    "vendor/clear":null,
                    "vendor/stats":{"tokens":3}
                },
                "_gorynychJournal":{"version":2,"v1Kind":"tool_call"}
            }
            """);
        var expected = Parse("""
            {
                "sessionUpdate":"tool_call_update",
                "toolCallId":"edit",
                "title":null,
                "status":"cancelled",
                "rawOutput":{"_meta":{"gorynych/hostSeq":42}},
                "content":[{
                    "type":"diff",
                    "changes":[{"operation":"modify","path":"file.cs"}],
                    "_meta":{"vendor/label":"edit"}
                }],
                "_meta":{"vendor/clear":null,"vendor/stats":{"tokens":3}}
            }
            """);
        var original = update.DeepClone();
        var native = new NativeSessionUpdate("child", "owner", update);
        foreach (var history in new[] { false, true })
        {
            var actual = V2ClientProjection.Update(native, history);
            Assert.IsTrue(JsonNode.DeepEquals(expected, actual), actual?.ToJsonString());
        }
        Assert.IsTrue(JsonNode.DeepEquals(original, update));
    }

    [TestMethod]
    public void NativeTerminalPreservesSnapshotAndByteData()
    {
        var update = Parse("""
            {
                "sessionUpdate":"terminal_update",
                "terminalId":"terminal",
                "output":{"data":"//4A"},
                "size":{"cols":80,"rows":24},
                "exitStatus":{"exitCode":0},
                "capabilities":{"cancel":{}},
                "_meta":null
            }
            """);
        var expected = update.DeepClone().AsObject();
        expected.Remove("capabilities");
        var native = new NativeSessionUpdate("session", null, update);
        Assert.IsTrue(JsonNode.DeepEquals(expected, V2ClientProjection.Update(native, history: false)));
        Assert.IsTrue(JsonNode.DeepEquals(expected, V2ClientProjection.Update(native, history: true)));
    }

    [TestMethod]
    public void NativeChildAssociationExposesLiveStateAndReplaysAssociation()
    {
        var update = Parse("""
            {
                "sessionUpdate":"subagent_update",
                "sessionId":"child",
                "title":"Worker",
                "capabilities":{"prompt":{}},
                "state":{"state":"running","_meta":{"gorynych/hostSeq":3,"vendor/phase":"work"}}
            }
            """);
        var native = new NativeSessionUpdate("parent", null, update);
        var live = V2ClientProjection.Update(native, history: false)!;
        var replay = V2ClientProjection.Update(native with { History = true }, history: false)!;
        Assert.IsTrue(JsonNode.DeepEquals(
            Parse("""{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker","state":{"state":"running","_meta":{"vendor/phase":"work"}}}"""), live));
        Assert.IsTrue(JsonNode.DeepEquals(
            Parse("""{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}"""), replay));
    }

    [TestMethod]
    public void LegacyToolStillProjectsDiffAndTerminalExtension()
    {
        var legacy = Parse("""
            {
                "sessionUpdate":"tool_call",
                "toolCallId":"tool",
                "title":"Edit",
                "content":[{"type":"diff","path":"file.cs","oldText":"old","newText":"new"}],
                "_meta":{"terminal_output":{"terminal_id":"terminal","data":"hello"}}
            }
            """);
        var model = new JournalUpdateFormat.Writer().Encode(legacy);
        var projected = V2ClientProjection.Update(model, history: true)!;
        var content = projected["content"]![0]!;
        Assert.AreEqual("tool_call_update", (string?)projected["sessionUpdate"]);
        Assert.AreEqual("git_patch", (string?)content["patch"]?["format"]);
        Assert.IsNull(content["_meta"]);
        Assert.IsNull(projected["_meta"]);
        Assert.IsNull(projected[JournalUpdateFormat.Marker]);
        var terminal = V2ClientProjection.Terminals(model).Single();
        Assert.AreEqual("terminal_output_chunk", (string?)terminal["sessionUpdate"]);
        Assert.AreEqual("terminal", (string?)terminal["terminalId"]);
        Assert.AreEqual("aGVsbG8=", (string?)terminal["data"]);
    }

    [TestMethod]
    public void LegacyCompactionSummaryChunkAlsoReachesV2Clients()
    {
        var chunk = Parse("""{"sessionUpdate":"compaction_summary_chunk","compactionId":"compact","content":{"type":"text","text":"summary"}}""");
        var model = new JournalUpdateFormat.Writer().Encode(chunk);
        AssertCopy(chunk, V2ClientProjection.Update(model, history: false));
        AssertCopy(chunk, V2ClientProjection.Update(model, history: true));
    }

    static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    static void AssertCopy(JsonObject expected, JsonObject? actual)
    {
        Assert.AreNotSame(expected, actual);
        Assert.IsTrue(JsonNode.DeepEquals(expected, actual), actual?.ToJsonString());
    }
}
