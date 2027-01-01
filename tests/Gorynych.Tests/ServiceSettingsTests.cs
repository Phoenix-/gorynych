using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Outside;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

[TestClass]
public sealed class ServiceSettingsTests
{
    [TestMethod]
    public void ProtocolDefaultsAndFileOptOuts()
    {
        var dir = TestDirs.New();
        var defaults = ServiceSettings.Load(dir, CommandLine.Parse([]), out var snapshot);
        Assert.IsTrue(defaults.AcpV2);
        Assert.IsTrue(defaults.UpstreamAcpV2.SetEquals(["codex-acp"]));
        Assert.IsFalse(snapshot["options"]!.AsObject().ContainsKey("acpV2"));
        File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"acpV2\":false,\"upstreamAcpV2\":false}");
        var disabled = ServiceSettings.Load(dir, CommandLine.Parse([]));
        Assert.IsFalse(disabled.AcpV2);
        Assert.AreEqual(0, disabled.UpstreamAcpV2.Count);
    }
    [TestMethod]
    public void NativeSessionHostsAreDistinctFromTheIsolatedProbes()
    {
        Assert.IsFalse(ServiceSettings.Load(TestDirs.New(), CommandLine.Parse([])).NativeSessions);
        var dir = FileIn("""{"nativeSessions":true,"agents":["codex-acp","claude-acp"],"upstreamAcpV2":true}""");
        var options = ServiceSettings.Load(dir, CommandLine.Parse([]));
        Assert.IsTrue(options.NativeSessions);
        foreach (var adapter in options.Agents!)
        {
            var args = options.AdapterArguments(adapter);
            CollectionAssert.Contains(args, "--native-sessions");
            CollectionAssert.DoesNotContain(args, "--native-test-ingress");
            var child = ServiceSettings.FromCommandLine(CommandLine.Parse(["host", "--adapter", adapter, .. args]));
            Assert.IsTrue(child.NativeSessions);
            Assert.IsTrue(child.UpstreamAcpV2.Contains(adapter));
        }
    }

    [TestMethod]
    public void NativePeerSelectionIsExactAndStaysInsideTheService()
    {
        var directory = FileIn("""{"nativeSessions":true,"agents":["codex-acp","claude-acp"],"nativePeerRoots":["codex-acp/a","claude-acp/b"]}""");
        var fromFile = ServiceSettings.Load(directory, CommandLine.Parse([]));
        CollectionAssert.AreEqual(new[] { "codex-acp/a", "claude-acp/b" }, fromFile.NativePeerRoots);
        var fromFlag = ServiceSettings.Load(directory, CommandLine.Parse(["--native-peer-roots", "codex-acp/c"]));
        CollectionAssert.AreEqual(new[] { "codex-acp/c" }, fromFlag.NativePeerRoots);
        CollectionAssert.DoesNotContain(fromFlag.AdapterArguments("codex-acp"), "--native-peer-roots");
        foreach (var value in new[] { "[]", "false", "[\"codex-acp/*\"]", "[\"claude/root\"]", "[\"codex-acp/\"]" })
        {
            var invalid = FileIn("{\"nativePeerRoots\":" + value + "}");
            Assert.ThrowsExactly<InvalidDataException>(() => ServiceSettings.Load(invalid, CommandLine.Parse([])));
        }
    }

    [TestMethod]
    public void JournalShadowRequiresExplicitOptIn()
    {
        var plain = CommandLine.Parse([]);
        Assert.IsFalse(ServiceSettings.Load(TestDirs.New(), plain).JournalShadow);
        var dir = FileIn("""{"journalShadow":true}""");
        Assert.IsTrue(ServiceSettings.Load(dir, plain).JournalShadow);
        Assert.IsTrue(ServiceSettings.Load(TestDirs.New(), CommandLine.Parse(["--journal-shadow"])).JournalShadow);
    }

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
        string[] supported = ["--default-agent", "--agents", "--claude-model", "--unload-after", "--claude-transport", "--claude-channels", "--omp-executable", "--claude-acp-executable", "--codex-acp-executable", "--hosts", "--ahp", "--no-channel", "--no-peers", "--no-peer-turn-replies", "--journal-shadow", "--acp-v2", "--native-sessions", "--native-peer-roots", "--upstream-acp-v2"];
        CollectionAssert.AreEquivalent(supported.Concat(ServiceSettings.Excluded.Where(x => x != "--console")).ToArray(), CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags).ToArray());
        CollectionAssert.AreEquivalent(supported.Where(x => x != "--no-peer-turn-replies").ToArray(), ServiceSettings.Keys.Values.ToArray());
    }

    [TestMethod]
    public void MergeUsesFlagsAndPassesFileValuesToHostsWithoutPersistingThem()
    {
        var dir = FileIn("""{"agents":["claude","codex"],"defaultAgent":"claude","claudeModel":"file","claudeTransport":"tui","unloadAfter":2.5,"upstreamAcpV2":["codex-acp"],"acpV2":true,"noPeers":true,"ahp":9000}""");
        var original = CommandLine.Parse(["--claude-model", "flag"]);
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
        Assert.IsTrue(effective.PeerTurnReplies);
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
              "ahp": 9e3
            }
            """);
        string[] taskArgs = ["--pipe", "my-pipe", "--data", dir, "--agents", "claude, kimi",
            "--upstream-acp-v2", "codex-acp", "--no-peer-turn-replies"];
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
        Assert.AreEqual(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), defaults.RunHosts);
        Assert.IsTrue(defaults.PeerTurnReplies);
        Assert.IsTrue(defaults.UpstreamAcpV2.SetEquals(["codex-acp"]));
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
    [DataRow("{\"ahp\":3.5}", "ahp", "Invalid AHP setting: '3.5'")]
    [DataRow("{\"unloadAfter\":\"5\"}", "unloadAfter", "expected a number")]
    [DataRow("{\"unloadAfter\":-1}", "unloadAfter", "Invalid duration for --unload-after: '-1'")]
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
    public void RememberedOptionsRemainCompatibleWithVersionOne()
    {
        var dir = FileIn("{}");
        string[] args = ["--hosts", "off", "--no-peers", "--agents", "claude,kimi"];
        RememberedServiceOptions.Write(dir, args);
        var json = JsonNode.Parse(File.ReadAllText(RememberedServiceOptions.PathIn(dir)))!;
        Assert.AreEqual(1, (int?)json["schemaVersion"]);
        CollectionAssert.AreEqual(args, json["arguments"]!.AsArray().Select(n => (string)n!).ToArray());
        CollectionAssert.AreEqual(args, RememberedServiceOptions.Read(dir).ToArray());
        Assert.IsNull(json["options"]);
    }

    [TestMethod]
    public void RememberedRetiredOptionsAreRemovedWithoutLosingCurrentOptions()
    {
        var dir = FileIn("{}");
        string[] oldArguments = ["--peer-turn-replies", "--agents", "claude", "--hosts", "off", "--no-peers",
            "--completion-project", "project", "--completion-group", "group", "--completion-instance", "instance",
            "--completion-observe-project", "observed-project", "--completion-observe-group", "observed-group",
            "--completion-observe-instance", "observed-instance", "--completion-auto", "--no-peer-turn-replies"];
        RememberedServiceOptions.Write(dir, oldArguments);
        var retained = RememberedServiceOptions.Read(dir).ToArray();
        CollectionAssert.AreEqual(new[] { "--agents", "claude", "--hosts", "off", "--no-peers", "--no-peer-turn-replies" }, retained);
        var options = ServiceSettings.FromCommandLine(CommandLine.Parse(["serve", .. retained]));
        CollectionAssert.AreEqual(new[] { "claude" }, options.Agents!);
        Assert.IsFalse(options.RunHosts);
        Assert.IsTrue(options.NoPeers);
        Assert.IsFalse(options.PeerTurnReplies);
        CollectionAssert.AreEqual(oldArguments, JsonNode.Parse(File.ReadAllText(RememberedServiceOptions.PathIn(dir)))!["arguments"]!
            .AsArray().Select(n => (string)n!).ToArray(), "reading must not rewrite the remembered file");
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["serve", "--peer-turn-replies"]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["serve", "--completion-project", "project"]));
    }

    [TestMethod]
    public void RetiredRememberedValueMustNotConsumeAnotherOption()
    {
        var dir = FileIn("{}");
        RememberedServiceOptions.Write(dir, ["--completion-project", "--no-peers"]);
        Assert.AreEqual(0, RememberedServiceOptions.Read(dir).Count);
    }

    [TestMethod]
    public void InvalidRememberedArgumentsAreIgnoredAndUnchanged()
    {
        var dir = TestDirs.New(); var path = RememberedServiceOptions.PathIn(dir);
        Assert.AreEqual(0, RememberedServiceOptions.Read(null!).Count);
        foreach (var json in new[] { "not json", "{\"schemaVersion\":2,\"options\":{}}", "{\"schemaVersion\":1,\"arguments\":[\"--hosts\",\"bad\"]}", "{\"schemaVersion\":1,\"arguments\":[true]}" })
        {
            File.WriteAllText(path, json);
            Assert.AreEqual(0, RememberedServiceOptions.Read(dir).Count);
            Assert.AreEqual(json, File.ReadAllText(path));
        }
    }

    [TestMethod]
    public async Task RollbackLaunchesWithDefaultsWhenRememberedArgumentsAreCorrupt()
    {
        var dir = TestDirs.New(); DataFolder.Claim(dir); File.WriteAllText(RememberedServiceOptions.PathIn(dir), "{broken");
        IReadOnlyList<string>? started = null;
        var result = await ManagementCommand.StartServiceAsync("test-pipe", dir, "old-service", TimeSpan.FromSeconds(1),
            RememberedServiceOptions.Read(dir), validateSettings: false, decision: ServiceLaunch.Way.StartProcess,
            startProcess: (_, args) => { started = args.ToArray(); return true; }, ready: () => Task.FromResult(true));
        Assert.AreEqual(ManagementCommand.StartResult.Ready, result);
        CollectionAssert.AreEqual(new[] { "--pipe", "test-pipe", "--data", dir }, started!.ToArray());
    }

    [TestMethod]
    public void MultiplePeerEnvironmentOptionsRetainTheirOrder()
    {
        var line = CommandLine.Parse(["peer", "add", "--env", "A=one", "--env", "B=two", "machine", "--", "ssh", "-T"]);
        CollectionAssert.AreEqual(new[] { "A=one", "B=two" }, line.Values("--env").ToArray());
        CollectionAssert.AreEqual(new[] { "machine", "ssh", "-T" }, line.Arguments);
    }

    [TestMethod]
    public void DetachedStarterReplaysVersionOneArguments()
    {
        var dir = FileIn("{}");
        RememberedServiceOptions.Write(dir, ["--hosts", "off", "--no-peers"]);
        var args = new[] { "--pipe", "test-pipe", "--data", dir }.Concat(RememberedServiceOptions.Read(dir)).ToArray();
        IReadOnlyList<string>? started = null;
        ServiceLaunch.Start("test-pipe", "service", args, true, _ => { }, _ => { },
            decision: ServiceLaunch.Way.StartProcess, startProcess: (_, values) => { started = values.ToArray(); return true; });
        CollectionAssert.AreEqual(args, started!.ToArray());
        Assert.IsFalse(started!.Contains("--remembered-options"));
    }

    [TestMethod]
    public void DocumentedServiceOptionsAndExamplesMatchCommandDeclarations()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "docs", "service-protocol.md"))) root = root.Parent;
        Assert.IsNotNull(root);
        var protocol = File.ReadAllText(Path.Combine(root.FullName, "docs", "service-protocol.md"));
        var start = protocol.IndexOf("Command line: " + (char)96, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0);
        var end = protocol.IndexOf((char)96, start + "Command line: ".Length + 1);
        Assert.IsTrue(end > start);
        var usage = protocol[start..end];
        var documented = System.Text.RegularExpressions.Regex.Matches(usage, @"--[a-z][a-z0-9-]*")
            .Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEquivalent(CommandLine.ServiceValues.Concat(CommandLine.ServiceFlags).Append("--console").ToArray(), documented);

        foreach (var name in CommandLine.ServiceValues)
        {
            var value = name switch
            {
                "--default-agent" or "--agents" => "claude",
                "--unload-after" => "2",
                "--claude-transport" => "headless",
                "--claude-channels" => "ask",
                "--hosts" or "--ahp" => "on",
                "--native-peer-roots" => "codex-acp/selected",
                _ => "sample",
            };
            Assert.AreEqual(value, CommandLine.Parse([name, value]).Value(name), name);
        }
        foreach (var name in CommandLine.ServiceFlags.Append("--console"))
            Assert.IsTrue(CommandLine.Parse([name]).Flag(name), name);

        var gettingStarted = File.ReadAllText(Path.Combine(root.FullName, "docs", "getting-started.md")).Replace("\r\n", "\n");
        var examples = System.Text.RegularExpressions.Regex.Matches(gettingStarted,
            "(?m)^& \"[^\"\\r\\n]*Gorynych\\.Service\\.exe\" (?<args>[^\\r\\n]+)$");
        Assert.IsTrue(examples.Count >= 5, "expected the documented PowerShell service examples");
        foreach (System.Text.RegularExpressions.Match example in examples)
        {
            var args = example.Groups["args"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.IsNotNull(CommandLine.Parse(args), example.Value);
        }
    }

    [TestMethod]
    public async Task ResumedServiceRunsRememberedArguments()
    {
        var dir = FileIn("{}"); var pipe = "settings-resume-" + Guid.NewGuid().ToString("N");
        RememberedServiceOptions.Write(dir, ["--hosts", "off", "--no-peers"]);
        var args = new[] { "serve", "--data", dir, "--pipe", pipe }.Concat(RememberedServiceOptions.Read(dir)).ToArray();
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), args) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15); JsonObject? status = null;
            while (status is null && !process.HasExited && DateTime.UtcNow < deadline)
            {
                status = (await StatusCommand.ProbeAsync(pipe, readOnly: false, deadline: TimeSpan.FromSeconds(1))).Status;
                if (status is null) await Task.Delay(50);
            }
            Assert.IsNotNull(status, "the isolated service did not start");
            var snapshot = status["_meta"]!["gorynych/serviceSettings"]!["options"]!;
            Assert.AreEqual(true, (bool?)snapshot["noPeers"]!["value"]);
            CollectionAssert.AreEqual(new[] { "--hosts", "off", "--no-peers" }, RememberedServiceOptions.Read(dir).ToArray());
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public void CommandLineRejectsLegacyInvalidFormsAndPreservesLiteralValues()
    {
        foreach (var args in new[]
        {
            new[] { "--no-peers", "true" },
            new[] { "--version" },
            new[] { "peer", "add", "one", "two", "--", "ssh" },
            new[] { "peer", "add", "machine", "ssh" },
            new[] { "--", "serve" },
            new[] { "--hosts=on" },
            new[] { "--pipe", "--data", "x" },
            new[] { "--pipe", "--help" },
            new[] { "peer", "add", "--data", "d", "--help", "--", "host", "ssh" },
        })
        {
            try { CommandLine.Parse(args); Assert.Fail("Accepted: " + string.Join(" ", args)); }
            catch (UsageException) { }
        }
        Assert.AreEqual("@literal", CommandLine.Parse(["--claude-model", "@literal"]).Value("--claude-model"));
        Assert.AreEqual("-h", CommandLine.Parse(["--claude-model", "-h"]).Value("--claude-model"));
        var forwarded = CommandLine.Parse(["peer", "add", "host", "--", "ssh", "--help"]);
        CollectionAssert.AreEqual(new[] { "host", "ssh", "--help" }, forwarded.Arguments);
    }

    [TestMethod]
    public void OfflineStatusReadsLegacyOptionsWithoutMigratingThem()
    {
        var dir = FileIn("{}");
        var path = RememberedServiceOptions.PathIn(dir);
        var original = """{"schemaVersion":1,"arguments":["--hosts","off"]}""";
        File.WriteAllText(path, original);
        var settings = StatusCommand.Report("unused", dir, null, [])["json"]!["settings"]!;
        Assert.IsNull(settings["error"]);
        Assert.AreEqual(original, File.ReadAllText(path));
        Assert.IsFalse(File.Exists(path + ".lock"));
    }

    [TestMethod]
    public void ConcurrentReadersKeepVersionOneArguments()
    {
        var dir = TestDirs.New();
        RememberedServiceOptions.Write(dir, ["--hosts", "off", "--no-peers"]);
        Parallel.For(0, 8, _ => CollectionAssert.AreEqual(new[] { "--hosts", "off", "--no-peers" }, RememberedServiceOptions.Read(dir).ToArray()));
        Assert.AreEqual(1, (int?)JsonNode.Parse(File.ReadAllText(RememberedServiceOptions.PathIn(dir)))!["schemaVersion"]);
    }

    [TestMethod]
    public void TaskStartUsesTaskArgumentsWithoutRememberedLayer()
    {
        var dir = FileIn("""{"claudeModel":"file"}""");
        RememberedServiceOptions.Write(dir, ["--claude-model", "remembered"]);
        var starts = 0;
        var way = ServiceLaunch.Start("test-pipe", "service", ["--data", dir], true, _ => { }, _ => { },
            decision: ServiceLaunch.Way.RunTask, runTask: _ => { starts++; return null; });
        Assert.AreEqual(ServiceLaunch.Way.RunTask, way);
        Assert.AreEqual(1, starts);
        var taskOptions = ServiceSettings.Load(dir, CommandLine.Parse(["--hosts", "off"]));
        Assert.AreEqual("file", taskOptions.ClaudeModel);
    }

    [TestMethod]
    public void CommandSelectionRejectsDirectivesAndMisplacedOptions()
    {
        foreach (var args in new[]
        {
            new[] { "[suggest]" }, new[] { "[diagram]" }, new[] { "[other]" },
            new[] { "--pipe", "example", "shutdown" }, new[] { "--hosts:on" },
            new[] { "--upstream-acp-v2:" }, new[] { "peer", "add", "--", "machine", "ssh" },
        }) Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(args), string.Join(" ", args));
        Assert.AreEqual("/?", CommandLine.Parse(["--claude-model", "/?"]).Value("--claude-model"));
        Assert.IsNull(Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["/?"])).Problem);
        Assert.AreEqual("shutdown", CommandLine.Parse(["shutdown", "--pipe", "example"]).Command);
        var peer = CommandLine.Parse(["peer", "add", "machine", "--", "ssh"]);
        Assert.AreEqual("peer", peer.Command); Assert.AreEqual("add", peer.Action);
    }

    [TestMethod]
    public void EveryCommandRejectsOptionsMatchedOnAnAncestor()
    {
        string[][] commands =
        [
            ["serve"], ["acp", "--agent", "kimi"], ["peer"], ["peer", "add", "machine", "--", "ssh"],
            ["peer", "remove", "machine"], ["peer", "list"], ["shutdown"], ["status"], ["doctor"], ["setup"],
            ["stop", "--all"], ["start", "--all"], ["update", "package.zip"], ["restart"],
            ["host", "--adapter", "kimi"], ["peers"], ["ahp", "address"], ["task", "install"], ["task", "uninstall"],
        ];
        foreach (var command in commands)
        {
            Assert.IsNotNull(CommandLine.Parse(command), "valid command: " + string.Join(" ", command));
            string[] input = ["--pipe", "isolated-pipe", .. command];
            Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(input), string.Join(" ", input));
        }
        foreach (var action in new[] { "add", "remove", "list" })
        {
            string[] suffix = action == "add" ? ["machine", "--", "ssh"] : action == "remove" ? ["machine"] : [];
            string[] input = ["peer", "--data", "scratch", action, .. suffix];
            Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(input), string.Join(" ", input));
        }
    }

    [TestMethod]
    public void DashPrefixedTokensCannotBePositionalArguments()
    {
        foreach (var args in new[]
        {
            new[] { "update", "--unknown" }, new[] { "update", "-x" },
            new[] { "peer", "remove", "--unknown" }, new[] { "peer", "remove", "-x" },
            new[] { "peer", "add", "-x", "--", "ssh" },
        }) Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(args), string.Join(" ", args));
        CollectionAssert.AreEqual(new[] { "machine", "ssh", "-T", "--unknown" },
            CommandLine.Parse(["peer", "add", "machine", "--", "ssh", "-T", "--unknown"]).Arguments);
    }

    [TestMethod]
    public void IsolationGuardRequiresSeparatePeerDataAndBridgePipe()
    {
        var dir = TestDirs.New();
        Assert.IsFalse(TestIsolation.Allows(CommandLine.Parse(["peer", "list"])));
        Assert.IsTrue(TestIsolation.Allows(CommandLine.Parse(["peer", "list", "--data", dir])));
        Assert.IsFalse(TestIsolation.Allows(CommandLine.Parse(["peer", "--data", dir])));
        Assert.IsTrue(TestIsolation.Allows(CommandLine.Parse(["peer", "--data", dir, "--pipe", "test-peer-pipe"])));
    }

    [TestMethod]
    public void IsolationGuardCanonicalizesDevicePathsAndLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(DataFolder.IsDefaultPath(@"\\?\" + DataFolder.DefaultPath() + @"\"));
            Assert.AreEqual(@"\\server\share\folder", DataFolder.NormalPath(@"\\?\UNC\server\share\folder\"));
        }
        else
        {
            var dir = TestDirs.New(); var target = Path.Combine(dir, "target"); var link = Path.Combine(dir, "link");
            Directory.CreateDirectory(Path.Combine(target, "child"));
            Directory.CreateSymbolicLink(link, target);
            Assert.AreEqual(DataFolder.CanonicalPath(Path.Combine(target, "child")), DataFolder.CanonicalPath(Path.Combine(link, "child")));
        }
    }

    [TestMethod]
    public void DirectoryIdentityComparesAliasesAndDistinctFolders()
    {
        var root = TestDirs.New(); var first = Path.Combine(root, "first"); var second = Path.Combine(root, "second");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second);
        Assert.IsNotNull(DirectoryIdentity.Read(first));
        Assert.IsTrue(DataFolder.SameDirectory(first, first + Path.DirectorySeparatorChar));
        Assert.IsFalse(DataFolder.SameDirectory(first, second));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(DataFolder.SameDirectory(first, @"\\.\" + first));
            Assert.IsTrue(DataFolder.IsDefaultPath(@"\\.\" + DataFolder.DefaultPath()));
            Assert.AreEqual(@"\\server\share\folder", DataFolder.NormalPath(@"\\.\UNC\server\share\folder\"));
        }
        else
        {
            var alias = Path.Combine(root, "alias"); Directory.CreateSymbolicLink(alias, first);
            Assert.IsTrue(DataFolder.SameDirectory(first, alias));
        }
        var missing = Path.Combine(root, "not-created");
        Assert.IsTrue(DataFolder.SameDirectory(missing, missing + Path.DirectorySeparatorChar));
    }

    [TestMethod]
    public void DataGuardUsesTheSameLexicalResolutionAsCommands()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var first = Path.Combine(root, "first"); var other = Path.Combine(root, "other");
        Directory.CreateDirectory(Path.Combine(first, "Gorynych"));
        Directory.CreateDirectory(Path.Combine(other, "Gorynych"));
        Directory.CreateDirectory(Path.Combine(other, "inside"));
        var link = Path.Combine(first, "link"); Directory.CreateSymbolicLink(link, Path.Combine(other, "inside"));
        var raw = Path.Combine(link, "..", "Gorynych");
        Assert.IsTrue(DataFolder.SameDirectory(raw, Path.Combine(other, "Gorynych")), "raw stat follows the link before ..");
        Assert.IsTrue(DataFolder.SameResolvedDirectory(raw, Path.Combine(first, "Gorynych")), "command uses lexical full path");
        Assert.IsFalse(DataFolder.SameResolvedDirectory(raw, Path.Combine(other, "Gorynych")));
        Assert.AreEqual(Path.GetFullPath(raw), ManagementCommand.DataDirectory(new ServiceOptions { Data = raw }));
    }

    [TestMethod]
    public async Task UnixPipeClientPreservesSymlinkDotDotAndGuardComparesSocketIdentity()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var inside = Path.Combine(root, "other", "inside");
        Directory.CreateDirectory(inside);
        var link = Path.Combine(root, "link"); Directory.CreateSymbolicLink(link, inside);
        var raw = Path.Combine(link, "..", "socket"); var actual = Path.Combine(root, "other", "socket");
        Assert.AreNotEqual(Path.GetFullPath(raw), actual);
        await using var server = new System.IO.Pipes.NamedPipeServerStream(raw, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        Assert.IsTrue(TestIsolation.SamePipe(raw, actual), "guard compares the socket the kernel opens");
        var accept = server.WaitForConnectionAsync();
        await using var client = await ServicePipe.ConnectAsync(raw, TimeSpan.FromSeconds(5));
        Assert.IsNotNull(client);
        await accept.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void PipeIsolationUsesTheEndpointActuallyOpened()
    {
        var standard = GorynychProtocol.DefaultPipeName;
        Assert.IsTrue(TestIsolation.IsDefaultPipe(standard));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(TestIsolation.IsDefaultPipe(@".\" + standard));
            Assert.IsTrue(TestIsolation.IsDefaultPipe(standard + "."));
            Assert.AreEqual(TestIsolation.PipePath(standard), TestIsolation.PipePath(@".\" + standard + "."));
        }
        else Assert.IsTrue(TestIsolation.IsDefaultPipe(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + standard)));
        Assert.IsFalse(TestIsolation.IsDefaultPipe("isolated-" + Guid.NewGuid().ToString("N")));
    }

    [TestMethod]
    public async Task NormalizedPipeAliasConnectsToTheSameIsolatedEndpoint()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = "gorynych-normalized-pipe-" + Guid.NewGuid().ToString("N");
        await using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var accept = server.WaitForConnectionAsync();
        await using var client = await ServicePipe.ConnectAsync(@".\" + name + ".", TimeSpan.FromSeconds(5));
        Assert.IsNotNull(client);
        await accept.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProgramNameCannotBeUsedAsACommand(bool fullPath)
    {
        var dir = FileIn("{}"); var pipe = "root-name-test-" + Guid.NewGuid().ToString("N");
        var executable = BridgeTests.ServiceExe();
        var fileName = Path.GetFileName(executable);
        var token = fullPath ? executable : OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(fileName) : fileName;
        var info = new ProcessStartInfo(executable, [token, "--data", dir, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var process = Process.Start(info)!; var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(2, process.ExitCode); StringAssert.Contains(await stderr, "program name");
            Assert.IsFalse(File.Exists(RememberedServiceOptions.PathIn(dir)));
            Assert.IsNull(await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(250)));
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task DirectiveCannotStartAnIsolatedService()
    {
        var dir = FileIn("{}"); var pipe = "directive-test-" + Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["[suggest]", "--data", dir, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var process = Process.Start(info)!; var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(2, process.ExitCode); Assert.IsFalse(string.IsNullOrEmpty(await stderr));
            Assert.IsFalse(File.Exists(RememberedServiceOptions.PathIn(dir)));
            Assert.IsNull(await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(250)));
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task LosingServiceDoesNotOverwriteOwnersRememberedOptions()
    {
        var dir = FileIn("{}"); var pipe = "ownership-test-" + Guid.NewGuid().ToString("N");
        Process Start(params string[] extra) => Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(),
            new[] { "serve", "--data", dir, "--pipe", pipe, "--hosts", "off" }.Concat(extra))
            { UseShellExecute = false, CreateNoWindow = true })!;
        using var owner = Start(); Process? competitor = null;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && !owner.HasExited)
            {
                await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(300));
                if (connection is not null) break;
                await Task.Delay(50);
            }
            Assert.IsFalse(owner.HasExited, "owner exited before starting");
            CollectionAssert.AreEqual(new[] { "--hosts", "off" }, RememberedServiceOptions.Read(dir).ToArray());
            competitor = Start("--no-peers");
            await competitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.AreEqual(3, competitor.ExitCode);
            CollectionAssert.AreEqual(new[] { "--hosts", "off" }, RememberedServiceOptions.Read(dir).ToArray());
        }
        finally
        {
            if (competitor is not null) { if (!competitor.HasExited) { competitor.Kill(entireProcessTree: true); await competitor.WaitForExitAsync(); } competitor.Dispose(); }
            if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public void IsolationGuardRecognizesDefaultDirectoryWithTrailingSeparator()
    {
        Assert.IsTrue(DataFolder.IsDefaultPath(DataFolder.DefaultPath() + Path.DirectorySeparatorChar));
        Assert.IsFalse(DataFolder.IsDefaultPath(TestDirs.New()));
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
    public void RemovedSettingsAreIgnoredForExistingDataDirectories()
    {
        var dir = FileIn("""{"peerTurnReplies":false,"completionAuto":true,"completionProject":"p","completionGroup":"g","completionInstance":"i","completionObserveProject":"p","completionObserveGroup":"g","completionObserveInstance":"i"}""");
        var options = ServiceSettings.Load(dir, CommandLine.Parse([]), out var snapshot);
        Assert.IsTrue(options.PeerTurnReplies);
        Assert.AreEqual(0, snapshot["options"]!.AsObject().Count);
    }

    [TestMethod]
    public void RemainingOptionsAreAcceptedAndNegativeReplyReachesHosts()
    {
        var dir = FileIn("""{"$schema":"https://example.test/schema","claudeChannels":"accept","ompExecutable":"omp-path","claudeAcpExecutable":"claude-path","codexAcpExecutable":"codex-path","noChannel":true,"upstreamAcpV2":true,"hosts":"off"}""");
        var line = ServiceSettings.Load(dir, CommandLine.Parse(["--no-peer-turn-replies"]));
        Assert.AreEqual(ClaudeChannelsSetting.Accept, line.ClaudeChannels);
        Assert.AreEqual("omp-path", line.OmpExecutable);
        Assert.AreEqual("claude-path", line.ClaudeAcpExecutable);
        Assert.AreEqual("codex-path", line.CodexAcpExecutable);
        Assert.AreEqual(HostsSetting.Off, line.Hosts);
        Assert.IsFalse(line.RunHosts);
        Assert.IsFalse(line.PeerTurnReplies);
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
