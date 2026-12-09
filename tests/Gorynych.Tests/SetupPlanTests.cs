using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupPlanTests
{
    static DoctorCommand.Check Found(string name, string? version = null) => new(name, "ok", "/fake/" + name, version, null);
    static DoctorCommand.Check Missing(string name) => new(name, "missing", null, null, "not found");

    [TestMethod]
    public void DefaultsSelectDetectedUpstreamHarnessesOnly()
    {
        var plan = SetupPlan.Build([Found("claude"), Found("codex"), Found("kimi"), Missing("dsh"), Found("omp"), Found("node"), Found("npm")], windows: true);
        CollectionAssert.AreEqual(new[] { "claude-acp", "codex-acp" }, plan.Selected.ToArray());
        Assert.IsTrue(plan.Agents.Single(a => a.Name == "kimi").Available);
        Assert.IsTrue(plan.Agents.Single(a => a.Name == "omp").Available);
        Assert.IsFalse(plan.Agents.Single(a => a.Name == "dsh").Available);
        Assert.IsFalse(plan.Agents.Single(a => a.Name == "kimi").DefaultSelected);
        Assert.AreEqual(2, plan.Npm.Count);
        Assert.IsTrue(plan.Npm.All(a => a.Needed && a.CanOffer && a.Executable == "npm.cmd"));
        CollectionAssert.AreEqual(new[] { "install", "-g", "@agentclientprotocol/claude-agent-acp@" + CheckedVersions.ClaudeAcp }, plan.Npm[0].Arguments);
        CollectionAssert.AreEqual(new[] { "install", "-g", "@agentclientprotocol/codex-acp@" + CheckedVersions.CodexAcp }, plan.Npm[1].Arguments);
    }

    [TestMethod]
    public void CurrentAdaptersAreNotInstalledAgain()
    {
        var checks = new[] { Found("node"), Found("npm"), Found("claude-agent-acp", CheckedVersions.ClaudeAcp),
            Found("codex-acp", CheckedVersions.CodexAcp) };
        var plan = SetupPlan.Build(checks, ["codex-acp", "claude-acp", "kimi"], windows: false);
        CollectionAssert.AreEqual(new[] { "codex-acp", "claude-acp", "kimi" }, plan.Selected.ToArray());
        Assert.IsTrue(plan.Npm.All(a => !a.Needed && !a.CanOffer && a.Executable == "npm"));
    }

    [TestMethod]
    public void MissingNodeAndDisabledNpmExplainSkippedWork()
    {
        var withoutNode = SetupPlan.Build([Found("npm"), Found("claude-agent-acp", "0.1.0")], ["claude-acp"], windows: true).Npm.Single();
        Assert.IsTrue(withoutNode.Needed); Assert.IsFalse(withoutNode.CanOffer);
        StringAssert.Contains(withoutNode.Reason!, "Node.js");
        StringAssert.Contains(string.Join(" ", withoutNode.Arguments), "@agentclientprotocol/claude-agent-acp@" + CheckedVersions.ClaudeAcp);
        var disabled = SetupPlan.Build([Found("node"), Found("npm")], ["codex-acp"], noNpm: true).Npm.Single();
        Assert.IsTrue(disabled.Needed); Assert.IsFalse(disabled.CanOffer); StringAssert.Contains(disabled.Reason!, "disabled");
        var withoutNpm = SetupPlan.Build([Found("node")], ["codex-acp"]).Npm.Single();
        Assert.IsFalse(withoutNpm.CanOffer); StringAssert.Contains(withoutNpm.Reason!, "npm");
    }

    [TestMethod]
    public void RejectsUnknownAndDuplicateExplicitAgents()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SetupPlan.Build([], []));
        Assert.ThrowsExactly<ArgumentException>(() => SetupPlan.Build([], ["claude"]));
        Assert.ThrowsExactly<ArgumentException>(() => SetupPlan.Build([], ["kimi", "kimi"]));
        Assert.AreEqual(0, SetupPlan.Build([]).Selected.Count);
    }
}
