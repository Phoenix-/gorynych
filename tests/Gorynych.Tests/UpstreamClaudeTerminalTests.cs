using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamClaudeTerminalTests
{
    [TestMethod]
    public void RefinementUsesDescriptionAndRecordsCommand()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","title":"echo hi","rawInput":{"command":"echo hi"},"_meta":{"claudeCode":{"toolName":"Bash"},"jetbrains":{"air":{"commandTitle":"Say hello"}}}}""")!.AsObject();
        var cwd = Path.GetFullPath(".");
        UpstreamClaudeTerminal.Normalize(tool, cwd);
        Assert.AreEqual("Say hello", (string?)tool["title"]);
        Assert.AreEqual("echo hi", (string?)tool["_meta"]?["terminal_info"]?["command"]);
        Assert.AreEqual(cwd, (string?)tool["_meta"]?["terminal_info"]?["cwd"]);
        Assert.AreEqual("t", (string?)tool["_meta"]?["terminal_info"]?["terminal_id"]);
    }

    [TestMethod]
    public void PermissionProducesCommandSubject()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","title":"echo hi","rawInput":{"command":"echo hi"}}""")!.AsObject();
        var cwd = Path.GetFullPath(".");
        UpstreamClaudeTerminal.Normalize(tool, cwd, permission: true);
        var request = new JsonObject { ["toolCall"] = tool };
        V2ClientProjection.Permission(request);
        Assert.AreEqual("command", (string?)request["subject"]?["type"]);
        Assert.AreEqual("echo hi", (string?)request["subject"]?["command"]);
        Assert.AreEqual(cwd, (string?)request["subject"]?["cwd"]);
    }
}
