using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupCommandTests
{
    [TestMethod]
    public void MergeServiceAgentsPreservesOtherKeysAndExistingOrder()
    {
        var created = SetupCommand.MergeAgents(null, ["kimi"]);
        CollectionAssert.AreEqual(new[] { "kimi" }, created.Agents);
        var merged = SetupCommand.MergeAgents("{\"unloadAfter\":10,\"agents\":[\"codex\",\"kimi\"]}", ["kimi", "omp"]);
        CollectionAssert.AreEqual(new[] { "codex", "kimi", "omp" }, merged.Agents);
        Assert.AreEqual(10, (int)System.Text.Json.Nodes.JsonNode.Parse(merged.Json)!["unloadAfter"]!);
    }
    static DoctorCommand.Check Found(string name) => new(name, "ok", "/fake/" + name, "1.2.3", null);
    static SetupCommand.Options Options(bool yes = false, IReadOnlyList<string>? agents = null) => new(yes, false, false, false, false, agents);

    [TestMethod]
    public void SetupFlagsAndAgentValidation()
    {
        var line = CommandLine.Parse(["setup", "--yes", "--agents", "claude-acp,codex-acp", "--no-npm", "--no-task", "--no-zed", "--no-zed-entries", "--no-cleanup"]);
        Assert.AreEqual("setup", line.Command); Assert.IsTrue(line.Flag("--yes")); Assert.IsTrue(line.Flag("--no-task"));
        Assert.IsTrue(line.Flag("--no-zed")); Assert.IsTrue(line.Flag("--no-zed-entries")); Assert.IsTrue(line.Flag("--no-npm"));
        Assert.IsTrue(line.Flag("--no-cleanup"));
        Assert.AreEqual("claude-acp,codex-acp", line.Value("--agents"));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["setup", "--agents", "claude"]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["setup", "--agents", "kimi,kimi"]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["setup", "--json"]));
    }

    [TestMethod]
    public async Task RedirectedInputUsesDefaultsWithoutReading()
    {
        var output = new StringWriter(); var calls = 0;
        var code = await SetupCommand.RunCoreAsync(Options(), new ThrowingReader(), output, false, _ =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([Found("claude"), Found("kimi")]);
        });
        Assert.AreEqual(0, code); Assert.AreEqual(1, calls);
        StringAssert.Contains(output.ToString(), "No interactive console; using defaults.");
        StringAssert.Contains(output.ToString(), "Available agents: claude-acp, kimi");
        StringAssert.Contains(output.ToString(), "Selected agents: claude-acp");
        StringAssert.Contains(output.ToString(), "No changes were made.");
    }

    [TestMethod]
    public async Task InteractiveSelectionRetriesInvalidNamesAndUsesAnswer()
    {
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(Options(), new StringReader("\nwrong\nkimi,omp\n"), output, true,
            _ => Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([Found("claude"), Found("kimi"), Found("omp")]));
        Assert.AreEqual(0, code);
        StringAssert.Contains(output.ToString(), "Run doctor? [Y/n]");
        StringAssert.Contains(output.ToString(), "[claude-acp]");
        StringAssert.Contains(output.ToString(), "Choose distinct names");
        StringAssert.Contains(output.ToString(), "Selected agents: kimi, omp");
    }

    [TestMethod]
    public async Task YesAndExplicitAgentsNeverReadInput()
    {
        var output = new StringWriter();
        var code = await SetupCommand.RunCoreAsync(Options(yes: true, agents: ["codex-acp"]), new ThrowingReader(), output, true,
            _ => Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([Found("claude")]));
        Assert.AreEqual(0, code); StringAssert.Contains(output.ToString(), "Selected agents: codex-acp");
        StringAssert.Contains(output.ToString(), "codex was not detected");
    }

    [TestMethod]
    public async Task DecliningDoctorDoesNotRunIt()
    {
        var output = new StringWriter(); var calls = 0;
        var code = await SetupCommand.RunCoreAsync(Options(), new StringReader("n\nnone\n"), output, true, _ =>
        { calls++; return Task.FromResult<IReadOnlyList<DoctorCommand.Check>>([]); });
        Assert.AreEqual(0, code); Assert.AreEqual(0, calls);
        StringAssert.Contains(output.ToString(), "Diagnosis skipped."); StringAssert.Contains(output.ToString(), "Selected agents: none");
    }

    sealed class ThrowingReader : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => throw new AssertFailedException("Unexpected interactive read");
    }
}
