using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamClaudeTerminalTests
{
    [TestMethod]
    public void McpCommandDoesNotBecomeShellPermission()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","title":"MCP","rawInput":{"command":"do work"},"_meta":{"claudeCode":{"toolName":"mcp__server__tool"}}}""")!.AsObject();
        UpstreamClaudeTerminal.Normalize(tool, Path.GetFullPath("."), knownToolName: "Bash");
        Assert.IsNull(tool["_meta"]?["terminal_info"]);
        var request = new JsonObject { ["toolCall"] = tool };
        V2ClientProjection.Permission(request);
        Assert.AreEqual("tool_call", (string?)request["subject"]?["type"]);
    }

    [TestMethod]
    public void UnknownCommandPermissionDoesNotBecomeTerminal()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","rawInput":{"command":"do work"}}""")!.AsObject();
        UpstreamClaudeTerminal.Normalize(tool, Path.GetFullPath("."));
        Assert.IsNull(tool["_meta"]);
    }

    [TestMethod]
    public async Task PermissionFindsToolNameInJournalAfterFeedRecreation()
    {
        var agent = new ScriptedAdapter("claude-acp", (_, _, _) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var service = TestDirs.Conductor(TestDirs.New(), agent);
        var feed = service.Feed("recorded-tool");
        feed.Journal.Append(JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"MCP","_meta":{"claudeCode":{"toolName":"mcp__server__tool"}}}""")!.AsObject());
        var tool = JsonNode.Parse("""{"toolCallId":"t","rawInput":{"command":"do work"}}""")!.AsObject();
        UpstreamClaudeTerminal.Normalize(tool, Path.GetFullPath("."), feed.ClaudeToolName("t"));
        Assert.IsNull(tool["_meta"]);
        var request = new JsonObject { ["toolCall"] = tool };
        V2ClientProjection.Permission(request);
        Assert.AreEqual("tool_call", (string?)request["subject"]?["type"]);
    }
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
    public async Task V2PermissionFindsShellNameFromFirstFrame()
    {
        var agent = new ScriptedAdapter("claude-acp", (_, _, _) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var service = TestDirs.Conductor(TestDirs.New(), agent);
        var feed = service.Feed("v2-tool");
        await feed.PublishAsync(JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","name":"Bash","title":"Terminal"}""")!.AsObject(), null, () => { });
        Assert.AreEqual("Bash", feed.ClaudeToolName("t"));
    }

    [TestMethod]
    public void DescriptionOfAnotherToolDoesNotBecomeTitle()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","name":"Agent","title":"Agent","rawInput":{"description":"Find files","command":"x"}}""")!.AsObject();
        UpstreamClaudeTerminal.Normalize(tool, Path.GetFullPath("."));
        Assert.AreEqual("Agent", (string?)tool["title"]);
        Assert.IsNull(tool["_meta"]);
    }

    [TestMethod]
    public void PermissionProducesCommandSubject()
    {
        var tool = JsonNode.Parse("""{"toolCallId":"t","title":"echo hi","rawInput":{"command":"echo hi"}}""")!.AsObject();
        var cwd = Path.GetFullPath(".");
        UpstreamClaudeTerminal.Normalize(tool, cwd, knownToolName: "Bash");
        var request = new JsonObject { ["toolCall"] = tool };
        V2ClientProjection.Permission(request);
        Assert.AreEqual("command", (string?)request["subject"]?["type"]);
        Assert.AreEqual("echo hi", (string?)request["subject"]?["command"]);
        Assert.AreEqual(cwd, (string?)request["subject"]?["cwd"]);
    }
}
