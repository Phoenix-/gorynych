using Gorynych.Acp;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Codex.Protocol;

namespace Gorynych.Tests;

[TestClass]
public sealed class CodexTerminalReplayTests
{
    [TestMethod]
    public void RunningCommandDoesNotExitDuringReplay()
    {
        var cwd = OperatingSystem.IsWindows() ? "C:/" : "/";
        var item = new CommandExecutionThreadItem { Id = "a", Command = "echo", Cwd = cwd, Status = CommandExecutionStatus.InProgress, AggregatedOutput = "partial" };
        var updates = CodexAgent.ReplayOf(item).ToArray();
        Assert.AreEqual(1, updates.Length);
        var call = (ToolCall)updates[0];
        Assert.AreEqual("a", (string?)call.Meta?["terminal_info"]?["terminal_id"]);
        Assert.AreEqual("echo", (string?)call.Meta?["terminal_info"]?["command"]);
        Assert.AreEqual(cwd, (string?)call.Meta?["terminal_info"]?["cwd"]);
        item.Status = CommandExecutionStatus.Completed;
        updates = CodexAgent.ReplayOf(item).ToArray();
        Assert.AreEqual(2, updates.Length);
        var end = (SessionUpdateToolCallUpdate)updates[1];
        Assert.IsNotNull(end.Meta?["terminal_exit"]);
        Assert.AreEqual("partial", (string?)end.Meta?["terminal_output"]?["data"]);
    }
}
