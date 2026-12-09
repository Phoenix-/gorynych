using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class DoctorCommandTests
{
    [TestMethod]
    public async Task ReportsMissingUnknownOutdatedAndCheckedVersions()
    {
        string? Find(string name) => name == "npm" ? null : "fake/" + name;
        Task<string?> Probe(string name, string _, CancellationToken ct) => Task.FromResult<string?>(name switch
        {
            "claude" => "2.1.327 (Claude Code)", "codex" => "codex-cli 0.173.0", "node" => "v22.1.0",
            "claude-agent-acp" => "0.115.0", "codex-acp" => "@agentclientprotocol/codex-acp 2.13.0",
            "kimi" => "2.8.1", "dsh" => "0.2.2-rc.5", "omp" => null, _ => null
        });
        var checks = await DoctorCommand.CheckAsync(Find, Probe);
        Assert.AreEqual(9, checks.Count);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "claude").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "claude").Hint!, "2.1.328");
        Assert.AreEqual("missing", checks.Single(c => c.Name == "npm").Status);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "omp").Status);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "dsh").Status);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "codex-acp").Status);
        Assert.IsTrue(checks.Where(c => c.Status != "ok").All(c => !string.IsNullOrEmpty(c.Hint)));
        var json = DoctorCommand.ToJson(checks);
        Assert.AreEqual(9, json["checks"]!.AsArray().Count);
        Assert.AreEqual("missing", (string?)json["checks"]!.AsArray().Single(c => (string?)c?["name"] == "npm")?["status"]);
    }

    [TestMethod]
    public void DoctorAcceptsOnlyJsonOption()
    {
        Assert.AreEqual("doctor", CommandLine.Parse(["doctor", "--json", "--verbose"]).Command);
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["doctor", "--data", "x"]));
    }
}
