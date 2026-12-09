using System.Diagnostics;
using System.Text.Json.Nodes;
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
        var dir = TestDirs.New();
        Assert.AreSame(line, ServiceSettings.Load(dir, line, out var snapshot));
        Assert.AreEqual(false, (bool?)snapshot["found"]);
        Assert.AreEqual(Path.Combine(dir, "settings.json"), (string?)snapshot["path"]);
        Assert.AreEqual("off", (string?)snapshot["options"]!["hosts"]!["value"]);
        Assert.AreEqual("flag", (string?)snapshot["options"]!["hosts"]!["source"]);
    }

    [TestMethod]
    public void SchemaPropertiesMatchLoader()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "docs", "schemas", "service-settings.schema.json"))) root = root.Parent;
        Assert.IsNotNull(root);
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(root.FullName, "docs", "schemas", "service-settings.schema.json")))!;
        var properties = (JsonObject)schema["properties"]!;
        CollectionAssert.AreEquivalent(ServiceSettings.Keys.Keys.Append("$schema").ToArray(), properties.Select(p => p.Key).ToArray());
        Assert.AreEqual(false, (bool?)schema["additionalProperties"]);
    }

    [TestMethod]
    public void OfflineStatusIncludesTheSettingsDiagnostic()
    {
        var dir = FileIn("""{"bogus":true}""");
        var settings = StatusCommand.Report("unused", dir, null, [])["json"]!["settings"]!;
        Assert.AreEqual(true, (bool?)settings["found"]);
        StringAssert.Contains((string)settings["error"]!, $"{Path.Combine(dir, "settings.json")} (bogus)");
    }

    [TestMethod]
    public void OfflineStatusTellsAMissingFileFromADirectory()
    {
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "settings.json");
        var missing = StatusCommand.Report("unused", dir, null, [])["json"]!["settings"]!;
        Assert.AreEqual(false, (bool?)missing["found"]);
        Assert.IsNull(missing["error"]);

        Directory.CreateDirectory(path);
        AssertOfflineStatusMatchesServeError(dir);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows, IgnoreMessage = "Tests Windows file sharing enforcement")]
    public void OfflineStatusReportsAnUnreadableSettingsFile()
    {
        var dir = FileIn("{}");
        using var locked = File.Open(Path.Combine(dir, "settings.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        AssertOfflineStatusMatchesServeError(dir);
    }

    static void AssertOfflineStatusMatchesServeError(string dir)
    {
        var error = Assert.ThrowsExactly<InvalidDataException>(() => ServiceSettings.Load(dir, CommandLine.Parse([])));
        var settings = StatusCommand.Report("unused", dir, null, [])["json"]!["settings"]!;
        Assert.AreEqual(true, (bool?)settings["found"]);
        Assert.AreEqual(error.Message, (string?)settings["error"]);
        Assert.IsNull(settings["options"]);
    }

    [TestMethod]
    public async Task StatusReportsStartupSnapshotInTextAndJson()
    {
        var dir = FileIn("""{"claudeModel":"file","noPeers":false,"unloadAfter":3}""");
        var pipe = "settings-status-" + Guid.NewGuid().ToString("N");
        using var service = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off", "--claude-model", "flag"]) { UseShellExecute = false, CreateNoWindow = true })!;
        async Task<(int Exit, string Output)> Status(bool json)
        {
            var args = new List<string> { "status", "--data", dir, "--pipe", pipe };
            if (json) args.Add("--json");
            using var p = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            _ = await error;
            return (p.ExitCode, await output);
        }
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            (int Exit, string Output) result;
            do { result = await Status(true); if (result.Exit != 0) await Task.Delay(100); } while (result.Exit != 0 && !service.HasExited && DateTime.UtcNow < deadline);
            Assert.AreEqual(0, result.Exit, result.Output);
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{}");
            var settings = JsonNode.Parse(result.Output)!["settings"]!;
            Assert.AreEqual(Path.Combine(dir, "settings.json"), (string?)settings["path"]);
            Assert.AreEqual(true, (bool?)settings["found"]);
            Assert.AreEqual("flag", (string?)settings["options"]!["claudeModel"]!["value"]);
            Assert.AreEqual("flag", (string?)settings["options"]!["claudeModel"]!["source"]);
            Assert.AreEqual(false, (bool?)settings["options"]!["noPeers"]!["value"]);
            Assert.AreEqual("file", (string?)settings["options"]!["noPeers"]!["source"]);
            var text = await Status(false);
            Assert.AreEqual(0, text.Exit);
            StringAssert.Contains(text.Output, "claudeModel: \"flag\" (flag)");
            StringAssert.Contains(text.Output, "noPeers: false (file)");
            StringAssert.Contains(text.Output, "(found)");
        }
        finally { if (!service.HasExited) { service.Kill(); await service.WaitForExitAsync(); } }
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
    [DataRow("{\"agents\":[\" claude\"]}", "agents")]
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
        var log = File.ReadAllText(Directory.GetFiles(Path.Combine(dir, "logs"), "service-*.log").Single());
        StringAssert.Contains(log, Path.Combine(dir, "settings.json"));
        StringAssert.Contains(log, key);
    }
}
