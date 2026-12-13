using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class TerminalOutputFallbackTests
{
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
