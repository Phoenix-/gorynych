using System.Diagnostics;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ServiceSettingsTests
{
    static string FileIn(string json)
    {
        var dir = TestDirs.New();
        DataFolder.Claim(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), json);
        return dir;
    }

    [TestMethod]
    public void EveryServiceOptionIsMappedOrExplicitlyExcluded()
    {
        string[] supported = ["--default-agent", "--agents", "--claude-model", "--unload-after", "--claude-transport", "--claude-channels", "--omp-executable", "--claude-acp-executable", "--codex-acp-executable", "--hosts", "--ahp", "--completion-project", "--completion-group", "--completion-instance", "--completion-observe-project", "--completion-observe-group", "--completion-observe-instance", "--no-channel", "--no-peers", "--completion-auto", "--peer-turn-replies", "--no-peer-turn-replies", "--acp-v2", "--upstream-acp-v2"];
        CollectionAssert.AreEquivalent(supported.Concat(ServiceSettings.Excluded.Where(x => x != "--console")).ToArray(), CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags).ToArray());
        CollectionAssert.AreEquivalent(supported.Where(x => x != "--no-peer-turn-replies").ToArray(), ServiceSettings.Keys.Values.ToArray());
    }

    [TestMethod]
    public void MergeUsesFlagsAndPassesFileValuesToHostsWithoutPersistingThem()
    {
        var dir = FileIn("""{"agents":["claude","codex"],"defaultAgent":"claude","claudeModel":"file","claudeTransport":"tui","unloadAfter":2.5,"upstreamAcpV2":["codex-acp"],"peerTurnReplies":false,"acpV2":true,"noPeers":true,"ahp":9000}""");
        var original = CommandLine.Parse(["--claude-model", "flag", "--peer-turn-replies"]);
        var effective = ServiceSettings.Load(dir, original);
        Assert.AreEqual("flag", effective.Value("--claude-model"));
        Assert.AreEqual("claude,codex", effective.Value("--agents"));
        Assert.AreEqual("2.5", effective.Value("--unload-after"));
        Assert.AreEqual("9000", effective.Value("--ahp"));
        Assert.IsTrue(effective.Flag("--acp-v2"));
        Assert.IsTrue(effective.UpstreamAcpV2For("codex-acp"));
        CollectionAssert.Contains(effective.AdapterArguments("claude"), "tui");
        CollectionAssert.Contains(effective.AdapterArguments("claude"), "--peer-turn-replies");
        CollectionAssert.Contains(effective.AdapterArguments("dsh"), "--no-peers");
        ServiceOptions.Write(dir, original.PersistentServiceArguments());
        CollectionAssert.AreEqual(original.PersistentServiceArguments(), ServiceOptions.Read(dir).ToList());
        CollectionAssert.DoesNotContain(ServiceOptions.Read(dir).ToList(), "--claude-transport");
    }

    [TestMethod]
    public void AbsentFileLeavesCommandUnchanged()
    {
        var line = CommandLine.Parse(["--hosts", "off"]);
        Assert.AreSame(line, ServiceSettings.Load(TestDirs.New(), line));
    }

    [TestMethod]
    public void RemainingOptionsAreAcceptedAndNegativeReplyReachesHosts()
    {
        var dir = FileIn("""{"$schema":"https://example.test/schema","claudeChannels":"accept","ompExecutable":"omp-path","claudeAcpExecutable":"claude-path","codexAcpExecutable":"codex-path","completionProject":"p","completionGroup":"g","completionInstance":"i","completionObserveProject":"op","completionObserveGroup":"og","completionObserveInstance":"oi","completionAuto":true,"noChannel":true,"peerTurnReplies":false,"upstreamAcpV2":true,"hosts":"off"}""");
        var line = ServiceSettings.Load(dir, CommandLine.Parse([]));
        Assert.AreEqual("accept", line.Value("--claude-channels"));
        Assert.AreEqual("omp-path", line.Value("--omp-executable"));
        Assert.AreEqual("claude-path", line.Value("--claude-acp-executable"));
        Assert.AreEqual("codex-path", line.Value("--codex-acp-executable"));
        Assert.AreEqual("p", line.Value("--completion-project"));
        Assert.AreEqual("g", line.Value("--completion-group"));
        Assert.AreEqual("i", line.Value("--completion-instance"));
        Assert.AreEqual("op", line.Value("--completion-observe-project"));
        Assert.AreEqual("og", line.Value("--completion-observe-group"));
        Assert.AreEqual("oi", line.Value("--completion-observe-instance"));
        Assert.IsTrue(line.Flag("--completion-auto"));
        Assert.IsTrue(line.Flag("--no-channel"));
        Assert.IsTrue(line.UpstreamAcpV2For("claude-acp"));
        CollectionAssert.DoesNotContain(line.AdapterArguments("claude"), "--peer-turn-replies");
    }

    [TestMethod]
    public async Task ServicePersistsOnlyOriginalFlags()
    {
        var dir = FileIn("""{"claudeModel":"from-file","noPeers":true}""");
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", "settings-test-" + Guid.NewGuid().ToString("N"), "--hosts", "off"]) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(ServiceOptions.PathIn(dir)) && !process.HasExited && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.IsTrue(File.Exists(ServiceOptions.PathIn(dir)), "service did not persist its options");
            CollectionAssert.AreEqual(new[] { "--hosts", "off" }, ServiceOptions.Read(dir).ToArray());
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    [DataRow("{\"typo\":true}", "typo")]
    [DataRow("{\"agents\":\"claude\"}", "agents")]
    [DataRow("{\"hosts\":\"maybe\"}", "hosts")]
    [DataRow("{\"hosts\":", "hosts")]
    [DataRow("{\"agents\":[\"nobody\"]}", "agents")]
    [DataRow("{\"defaultAgent\":\"nobody\"}", "defaultAgent")]
    public async Task InvalidFileFailsStartup(string json, string key)
    {
        var dir = FileIn(json);
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", dir]) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(2, process.ExitCode, stderr);
        StringAssert.Contains(stderr, Path.Combine(dir, "settings.json"));
        StringAssert.Contains(stderr, key);
    }
}
