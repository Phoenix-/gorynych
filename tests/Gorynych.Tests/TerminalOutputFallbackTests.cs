using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class TerminalOutputFallbackTests
{
    [TestMethod]
    public void UpstreamFramesRoundTripForTerminalAndPlainClients()
    {
        string[] frames = [
            """{"sessionUpdate":"tool_call","toolCallId":"t","title":"Terminal","content":[{"type":"terminal","terminalId":"t"}],"_meta":{"terminal_info":{"terminal_id":"t"}}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"hello"}}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","_meta":{"terminal_exit":{"terminal_id":"t","exit_code":0}}}"""
        ];
        var up = new V1ToV2Updates();
        var down = new V2ToV1Updates();
        var replay = frames.Select(frame => down.Convert(up.Convert(JsonNode.Parse(frame)!.AsObject()))).ToArray();
        var terminal = replay.Select(row => (JsonObject)row.DeepClone()).ToArray();
        foreach (var row in terminal) SessionFeed.ProjectTerminalOutput(row, true);
        Assert.AreEqual(1, terminal.Count(row => row["_meta"]?["terminal_output"] is not null));
        Assert.AreEqual("hello", (string?)terminal[1]["_meta"]?["terminal_output"]?["data"]);
        foreach (var row in replay) SessionFeed.ProjectTerminalOutput(row, false);
        Assert.AreEqual("```\nhello\n```", (string?)replay[1]["content"]?[0]?["content"]?["text"]);
        Assert.IsTrue(replay.All(row => row["_meta"]?["terminal_output"] is null));
    }
    [TestMethod]
    public void UpstreamMetadataOnlyOutputBecomesContent()
    {
        var update = JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"hello\n"}}}""")!.AsObject();
        SessionFeed.TerminalOutputFallback(update);
        Assert.AreEqual("```\nhello\n\n```", (string?)update["content"]?[0]?["content"]?["text"]);
        Assert.IsNull(update["_meta"]);
    }
    [TestMethod]
    public void ReplacesTerminalAndPreservesOtherMetadata()
    {
        var update = JsonNode.Parse("""{"content":[{"type":"terminal","terminalId":"t"}],"_meta":{"terminal_output":{"terminal_id":"t","data":"*a* ``` #"},"terminal_exit":{"terminal_id":"t"},"other":1}}""")!.AsObject();
        SessionFeed.TerminalOutputFallback(update);
        Assert.AreEqual("````\n*a* ``` #\n````", (string?)update["content"]?[0]?["content"]?["text"]);
        Assert.IsNull(update["_meta"]?["terminal_output"]);
        Assert.AreEqual(1, (int?)update["_meta"]?["other"]);
    }

    [TestMethod]
    public void DropsTerminalBeforeOutput()
    {
        var update = JsonNode.Parse("""{"content":[{"type":"terminal","terminalId":"t"}],"_meta":{"terminal_info":{"terminal_id":"t","cwd":"/tmp","command":"echo hi"}}}""")!.AsObject();
        SessionFeed.TerminalOutputFallback(update);
        Assert.AreEqual(0, update["content"]!.AsArray().Count);
        Assert.IsNull(update["_meta"]);
    }
}
