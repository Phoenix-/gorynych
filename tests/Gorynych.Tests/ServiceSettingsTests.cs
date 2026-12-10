using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Acp.Hosting;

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
        Assert.AreEqual("flag", effective.ClaudeModel);
        CollectionAssert.AreEqual(new[] { "claude", "codex" }, effective.Agents);
        Assert.AreEqual(TimeSpan.FromMinutes(2.5), effective.UnloadAfter);
        Assert.AreEqual(9000, effective.Ahp.Port);
        Assert.IsTrue(effective.AcpV2);
        Assert.IsTrue(effective.NoPeers);
        Assert.AreEqual("claude", effective.DefaultAgent);
        Assert.AreEqual(ClaudeTransportSetting.Tui, effective.ClaudeTransport);
        Assert.IsFalse(effective.UpstreamAcpV2.Contains("claude-acp"));
        Assert.IsTrue(effective.UpstreamAcpV2.Contains("codex-acp"));
        CollectionAssert.Contains(effective.AdapterArguments("claude"), "tui");
        CollectionAssert.Contains(effective.AdapterArguments("claude"), "--peer-turn-replies");
        CollectionAssert.Contains(effective.AdapterArguments("dsh"), "--no-peers");
        RememberedServiceOptions.Write(dir, effective.PersistentServiceArguments());
        CollectionAssert.AreEqual(effective.PersistentServiceArguments(), RememberedServiceOptions.Read(dir).ToList());
        CollectionAssert.DoesNotContain(RememberedServiceOptions.Read(dir).ToList(), "--claude-transport");
    }

    [TestMethod]
    public void AbsentFileBindsExplicitOptions()
    {
        var line = CommandLine.Parse(["--hosts", "off"]);
        var dir = TestDirs.New();
        Assert.AreEqual(HostsSetting.Off, ServiceSettings.Load(dir, line, out var snapshot).Hosts);
        Assert.AreEqual(false, (bool?)snapshot["found"]);
        Assert.AreEqual(Path.Combine(dir, "settings.json"), (string?)snapshot["path"]);
        Assert.AreEqual("off", (string?)snapshot["options"]!["hosts"]!["value"]);
        Assert.AreEqual("flag", (string?)snapshot["options"]!["hosts"]!["source"]);
    }

    [TestMethod]
    public void TaskArgumentsReplaceWholeListsAndKeepTheirOriginalTokens()
    {
        var dir = FileIn("""
            {
              "agents": ["claude", "codex", "omp"],
              "defaultAgent": "claude",
              "upstreamAcpV2": ["claude-acp", "codex-acp"],
              "claudeTransport": "headless",
              "claudeChannels": "ask",
              "unloadAfter": 2.5e0,
              "ahp": 9e3,
              "peerTurnReplies": true
            }
            """);
        string[] taskArgs = ["--pipe", "my-pipe", "--data", dir, "--agents", "claude, kimi",
            "--upstream-acp-v2", "codex-acp", "--peer-turn-replies", "--no-peer-turn-replies"];
        var options = ServiceSettings.Load(dir, CommandLine.Parse(["serve", .. taskArgs]), out var snapshot);

        Assert.AreEqual("my-pipe", options.Pipe);
        Assert.AreEqual(dir, options.Data);
        Assert.AreEqual("claude", options.DefaultAgent);
        CollectionAssert.AreEqual(new[] { "claude", "kimi" }, options.Agents);
        Assert.IsTrue(options.UpstreamAcpV2.SetEquals(["codex-acp"]));
        Assert.AreEqual(TimeSpan.FromMinutes(2.5), options.UnloadAfter);
        Assert.AreEqual(9000, options.Ahp.Port);
        Assert.IsFalse(options.PeerTurnReplies);
        CollectionAssert.AreEqual(new[] { "--no-peer-turn-replies", "--claude-transport", "headless", "--claude-channels", "ask" },
            options.AdapterArguments("claude"));
        CollectionAssert.AreEqual(new[] { "--upstream-acp-v2" }, options.AdapterArguments("codex-acp"));
        CollectionAssert.AreEqual(taskArgs, options.Arguments());
        CollectionAssert.AreEqual(taskArgs[4..], options.PersistentServiceArguments());

        var selected = snapshot["options"]!;
        Assert.AreEqual("flag", (string?)selected["agents"]!["source"]);
        Assert.AreEqual("flag", (string?)selected["upstreamAcpV2"]!["source"]);
        Assert.AreEqual(false, (bool?)selected["peerTurnReplies"]!["value"]);
        Assert.AreEqual("flag", (string?)selected["peerTurnReplies"]!["source"]);
        Assert.AreEqual("file", (string?)selected["ahp"]!["source"]);
        Assert.AreEqual(9000d, (double?)selected["ahp"]!["value"]);
    }

    [TestMethod]
    public void DefaultsAndFlagOnlyOptionsKeepTheirPriorMeaning()
    {
        var defaults = ServiceSettings.FromCommandLine(CommandLine.Parse([]));
        Assert.IsNull(defaults.Agents);
        Assert.IsNull(defaults.UnloadAfter);
        Assert.IsNull(defaults.Ahp.Port);
        Assert.IsNull(defaults.CompletionScope);
        Assert.IsNull(defaults.CompletionObservationScope);
        Assert.AreEqual(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), defaults.RunHosts);
        Assert.IsTrue(defaults.PeerTurnReplies);
        Assert.IsFalse(defaults.HostedPeerTurnReplies);
        Assert.IsEmpty(defaults.UpstreamAcpV2);
        Assert.IsEmpty(defaults.PersistentServiceArguments());

        var flags = ServiceSettings.FromCommandLine(CommandLine.Parse(["--console", "--ahp", "on", "--upstream-acp-v2"]));
        Assert.IsTrue(flags.Console);
        Assert.AreEqual(AhpSetting.DefaultPort, flags.Ahp.Port);
        Assert.IsTrue(flags.UpstreamAcpV2.SetEquals(["claude-acp", "codex-acp"]));
        CollectionAssert.AreEqual(new[] { "--ahp", "on", "--upstream-acp-v2" }, flags.PersistentServiceArguments());
    }

    [TestMethod]
    [DataRow("{\"noPeers\":\"true\"}", "noPeers", "expected a boolean")]
    [DataRow("{\"upstreamAcpV2\":\"false\"}", "upstreamAcpV2", "expected a boolean")]
    [DataRow("{\"upstreamAcpV2\":[]}", "upstreamAcpV2", "expected a non-empty array of adapter names")]
    [DataRow("{\"agents\":[true]}", "agents", "expected an array of strings")]
    [DataRow("{\"agents\":[\"codex\"]}", "defaultAgent/agents", "--default-agent must name an offered agent")]
    [DataRow("{\"ahp\":\"9000\"}", "ahp", "--ahp takes off, on or a port")]
    [DataRow("{\"ahp\":3.5}", "ahp", "--ahp takes off, on or a port, not '3.5'")]
    [DataRow("{\"unloadAfter\":\"5\"}", "unloadAfter", "expected a number")]
    [DataRow("{\"unloadAfter\":-1}", "unloadAfter", "--unload-after takes a number of minutes, 0 or more, not '-1'")]
    [DataRow("{\"claudeTransport\":null}", "claudeTransport", "expected a string")]
    [DataRow("{\"claudeModel\":\"--not-a-model\"}", "claudeModel", "--claude-model needs a value")]
    [DataRow("{\"noPeers\":false,\"noPeers\":true}", "noPeers", "duplicate key")]
    [DataRow("{\"NoPeers\":true}", "NoPeers", "unknown key")]
    [DataRow("{\"console\":true}", "console", "unknown key")]
    [DataRow("{\"$schema\":0}", "$schema", "expected a string")]
    public void InvalidJsonRetainsExactDiagnosticEvenWithExplicitFlags(string json, string key, string reason)
    {
        var dir = FileIn(json);
        var command = CommandLine.Parse(["--no-peers", "--default-agent", "claude"]);
        var error = Assert.ThrowsExactly<InvalidDataException>(() => ServiceSettings.Load(dir, command));
        Assert.AreEqual($"{Path.Combine(dir, "settings.json")} ({key}): {reason}", error.Message);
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
        Assert.AreEqual(ClaudeChannelsSetting.Accept, line.ClaudeChannels);
        Assert.AreEqual("omp-path", line.OmpExecutable);
        Assert.AreEqual("claude-path", line.ClaudeAcpExecutable);
        Assert.AreEqual("codex-path", line.CodexAcpExecutable);
        Assert.AreEqual("p", line.CompletionProject);
        Assert.AreEqual("g", line.CompletionGroup);
        Assert.AreEqual("i", line.CompletionInstance);
        Assert.AreEqual("op", line.CompletionObserveProject);
        Assert.AreEqual("og", line.CompletionObserveGroup);
        Assert.AreEqual("oi", line.CompletionObserveInstance);
        Assert.AreEqual(("p", "g", "i"), line.CompletionScope);
        Assert.AreEqual(("op", "og", "oi"), line.CompletionObservationScope);
        Assert.AreEqual(HostsSetting.Off, line.Hosts);
        Assert.IsFalse(line.RunHosts);
        Assert.IsFalse(line.PeerTurnReplies);
        Assert.IsTrue(line.CompletionAuto);
        Assert.IsTrue(line.NoChannel);
        Assert.IsTrue(line.UpstreamAcpV2.Contains("claude-acp"));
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
            while (!File.Exists(RememberedServiceOptions.PathIn(dir)) && !process.HasExited && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.IsTrue(File.Exists(RememberedServiceOptions.PathIn(dir)), "service did not persist its options");
            CollectionAssert.AreEqual(new[] { "--hosts", "off" }, RememberedServiceOptions.Read(dir).ToArray());
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public async Task ServiceProcessGuardRejectsDefaultOrMissingIsolation()
    {
        var data = TestDirs.New();
        var pipe = "isolation-" + Guid.NewGuid().ToString("N");
        string[][] invalid =
        [
            ["serve", "--data", data],
            ["serve", "--pipe", GorynychProtocol.DefaultPipeName, "--data", data],
            ["serve", "--pipe", OperatingSystem.IsWindows() ? GorynychProtocol.DefaultPipeName.ToUpperInvariant() : GorynychProtocol.DefaultPipeName, "--data", data],
            ["serve", "--pipe", pipe],
            ["serve", "--pipe", pipe, "--data", DataFolder.DefaultPath()],
            ["start", "--all", "--data", data],
            ["status", "--pipe", pipe],
            ["shutdown"],
        ];
        foreach (var args in invalid)
        {
            using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            })!;
            try
            {
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.AreEqual(2, process.ExitCode);
                StringAssert.Contains(await error, "Gorynych test isolation requires");
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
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
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", "settings-invalid-" + Guid.NewGuid().ToString("N")]) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
        try
        {
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(2, process.ExitCode, stderr);
            StringAssert.Contains(stderr, Path.Combine(dir, "settings.json"));
            StringAssert.Contains(stderr, key);
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
        var log = File.ReadAllText(Directory.GetFiles(Path.Combine(dir, "logs"), "service-*.log").Single());
        StringAssert.Contains(log, Path.Combine(dir, "settings.json"));
        StringAssert.Contains(log, key);
    }
}
