using System.Text.Json.Nodes;
using Gorynych.Adapters.Omp;
namespace Gorynych.Tests;
[TestClass]
public sealed class OmpPeerReceiptTests
{
    const string Trigger = "11111111111111111111111111111111";
    const string Reply = "22222222222222222222222222222222";
    static JsonObject Row(string status, string receipt, int exit = 0, bool error = false) => new()
    {
        ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call-1", ["status"] = status,
        ["rawOutput"] = new JsonObject { ["details"] = new JsonObject { ["toolCommands"] = new JsonArray(new JsonObject
        {
            ["tool"] = "mcp__gorynych_reply_message", ["mode"] = "execute", ["exitCode"] = exit,
            ["args"] = new JsonObject { ["message_id"] = Trigger, ["text"] = "hello" },
            ["inner"] = new JsonObject { ["serverName"] = "gorynych", ["mcpToolName"] = "reply_message", ["isError"] = error,
                ["rawContent"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = receipt }) },
        }) } },
    };
    [TestMethod]
    public void RepeatedSnapshotsYieldOneAcceptedReceipt()
    {
        var parser = new OmpPeerReceipt(Trigger);
        var receipt = "{\"status\":\"accepted\",\"messageId\":\"" + Reply + "\"}";
        parser.Observe(Row("in_progress", receipt));
        parser.Observe(Row("in_progress", receipt));
        Assert.IsFalse(parser.TryGetAcceptedMessage(out _));
        parser.Observe(Row("completed", receipt));
        parser.Observe(Row("completed", receipt));
        Assert.IsTrue(parser.TryGetAcceptedMessage(out var accepted));
        Assert.AreEqual(Reply, accepted);
    }
    [TestMethod]
    public void ConflictingTerminalSnapshotsAreNotProof()
    {
        var parser = new OmpPeerReceipt(Trigger);
        parser.Observe(Row("completed", "{\"status\":\"accepted\",\"messageId\":\"" + Reply + "\"}"));
        parser.Observe(Row("failed", "{}", 1, true));
        Assert.IsFalse(parser.TryGetAcceptedMessage(out _));
    }

    [TestMethod]
    public void UpdateAfterTerminalMakesEvidenceUnknown()
    {
        var parser = new OmpPeerReceipt(Trigger);
        var receipt = "{\"status\":\"accepted\",\"messageId\":\"" + Reply + "\"}";
        parser.Observe(Row("completed", receipt));
        parser.Observe(Row("in_progress", receipt));
        Assert.IsFalse(parser.TryGetAcceptedMessage(out _));
    }

    [TestMethod]
    public void HelpIsNotAReplyReceipt()
    {
        var parser = new OmpPeerReceipt(Trigger);
        var row = Row("completed", "{\"status\":\"accepted\",\"messageId\":\"" + Reply + "\"}");
        row["rawOutput"]!["details"]!["toolCommands"]![0]!["mode"] = "help";
        parser.Observe(row);
        Assert.IsFalse(parser.TryGetAcceptedMessage(out _));
    }

    [TestMethod]
    public void CompletedStandaloneHelpDoesNotHideTheFollowingAcceptedReply()
    {
        var parser = new OmpPeerReceipt(Trigger);
        var help = Row("completed", "{}");
        help["toolCallId"] = "help";
        help["rawOutput"]!["details"]!["toolCommands"] = new JsonArray(new JsonObject
        { ["tool"] = "mcp__gorynych_reply_message", ["mode"] = "help", ["exitCode"] = 0 });
        parser.Observe(help);
        Assert.IsTrue(parser.TryGetAcceptedMessage(out var noReply));
        Assert.IsNull(noReply);
        parser.Observe(Row("completed", "{\"status\":\"accepted\",\"messageId\":\"" + Reply + "\"}"));
        Assert.IsTrue(parser.TryGetAcceptedMessage(out var reply));
        Assert.AreEqual(Reply, reply);
    }
    [TestMethod]
    public void FailedAndAmbiguousReceiptsDoNotProveCompletion()
    {
        foreach (var row in new[] { Row("failed", "{}", 1, true), Row("completed", "{}"), Row("completed", "{bad") })
        {
            var parser = new OmpPeerReceipt(Trigger);
            parser.Observe(row);
            Assert.IsFalse(parser.TryGetAcceptedMessage(out _));
        }
    }
}
