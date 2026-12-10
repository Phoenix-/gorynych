using System.Diagnostics;
using System.Xml.Linq;
using Gorynych.Acp.Hosting;
using Gorynych.Management;
using Gorynych.Outside;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// How the bridge and the outside server start the service, the logon task they run, and the
/// service executable's command line (docs/service-protocol.md, Endpoint; docs/external-clients.md).
/// </summary>
[TestClass]
public sealed class ServiceLaunchTests
{
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [TestMethod]
    public async Task ManagementStart_UsesTheCommonPolicy_AndDoesNotWaitWhenRefused()
    {
        foreach (var way in Enum.GetValues<ServiceLaunch.Way>())
        {
            var taskRuns = 0;
            var processRuns = 0;
            var waits = 0;
            var result = await ManagementCommand.StartServiceAsync("test", TestDirs.New(), "service", decision: way,
                runTask: _ => { taskRuns++; return null; },
                startProcess: (_, _) => { processRuns++; return true; },
                ready: () => { waits++; return Task.FromResult(true); });
            Assert.AreEqual(way == ServiceLaunch.Way.Refuse ? ManagementCommand.StartResult.Refused : ManagementCommand.StartResult.Ready, result);
            Assert.AreEqual(way == ServiceLaunch.Way.RunTask ? 1 : 0, taskRuns);
            Assert.AreEqual(way == ServiceLaunch.Way.StartProcess ? 1 : 0, processRuns);
            Assert.AreEqual(way == ServiceLaunch.Way.Refuse ? 0 : 1, waits);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InvalidDetachedSettingsBlockActivationButAllowRollback(bool validateSettings)
    {
        var data = TestDirs.New();
        DataFolder.Claim(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{"defaultAgent":"codex"}""");
        var executable = validateSettings ? "new-service" : "restored-service";
        var launches = 0;
        var waits = 0;
        var result = await ManagementCommand.StartServiceAsync("test", data, executable, extraArguments: ["--agents", "kimi"],
            validateSettings: validateSettings, decision: ServiceLaunch.Way.StartProcess,
            startProcess: (exe, args) =>
            {
                launches++;
                Assert.AreEqual(executable, exe);
                CollectionAssert.AreEqual(new[] { "--pipe", "test", "--data", data, "--agents", "kimi" }, args.ToArray());
                return true;
            },
            ready: () => { waits++; return Task.FromResult(true); });
        Assert.AreEqual(validateSettings ? ManagementCommand.StartResult.InvalidOptions : ManagementCommand.StartResult.Ready, result);
        Assert.AreEqual(validateSettings ? 0 : 1, launches);
        Assert.AreEqual(validateSettings ? 0 : 1, waits);
    }

    [TestMethod]
    public void RegisteredTaskDoesNotValidateTheCallersSettings()
    {
        var data = TestDirs.New();
        File.WriteAllText(Path.Combine(data, "settings.json"), """{"typo":true}""");
        var taskRuns = 0;
        var way = ServiceLaunch.Start("test", "service", ["--data", data], true, _ => { }, _ => { },
            decision: ServiceLaunch.Way.RunTask, runTask: _ => { taskRuns++; return null; });
        Assert.AreEqual(ServiceLaunch.Way.RunTask, way);
        Assert.AreEqual(1, taskRuns);
    }

    [TestMethod]
    [DataRow("acp")]
    [DataRow("peer")]
    [DataRow("start")]
    public async Task DetachedStarterReportsSettingsErrorAsUsageError(string command)
    {
        if (ServiceLaunch.IsRemoteLogon()) Assert.Inconclusive("direct service launch requires the user's session");
        var data = TestDirs.New();
        DataFolder.Claim(data);
        var path = Path.Combine(data, "settings.json");
        File.WriteAllText(path, """{"claudeTransport":"wrong"}""");
        var pipe = "settings-rejection-" + Guid.NewGuid().ToString("N");
        string[] commandArgs = command switch { "acp" => ["--agent", "claude"], "start" => ["--all"], _ => [] };
        if (command == "start") ManagementState.Write(data, ManagementState.Empty.WithStopped([], all: true));
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), [command, .. commandArgs, "--pipe", pipe, "--data", data])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        })!;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var message = await stderr;
            Assert.AreEqual(2, process.ExitCode, message);
            StringAssert.Contains(message, $"{path} (claudeTransport)");
            Assert.IsFalse(Directory.Exists(Path.Combine(data, "logs")), "a detached service process would have logged the error");
            if (command == "start") Assert.IsTrue(ManagementState.Read(data).StoppedAll);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public async Task Update_DefersOnlyWhenLaunchIsRefused()
    {
        var deferred = await UpdateCommand.StartAfterRestartAsync(() => Task.FromResult(ManagementCommand.StartResult.Refused));
        Assert.IsTrue(deferred.Ok);
        Assert.IsTrue(deferred.Deferred);
        var ready = await UpdateCommand.StartAfterRestartAsync(() => Task.FromResult(ManagementCommand.StartResult.Ready));
        Assert.IsFalse(ready.Deferred);
        await Assert.ThrowsExactlyAsync<PackageException>(() => UpdateCommand.StartAfterRestartAsync(() => Task.FromResult(ManagementCommand.StartResult.Failed)));
        await Assert.ThrowsExactlyAsync<UpdateCommand.InvalidLaunchOptionsException>(() =>
            UpdateCommand.StartAfterRestartAsync(() => Task.FromResult(ManagementCommand.StartResult.InvalidOptions)));
    }

    [TestMethod]
    public void TheTaskStartsTheService_WhenThereIsOne_AndOtherwiseNothingIsStartedFromAnSshLogin()
    {
        Assert.AreEqual(ServiceLaunch.Way.RunTask, ServiceLaunch.Decide(taskExists: true, remoteLogon: true), "ssh, with the task");
        Assert.AreEqual(ServiceLaunch.Way.RunTask, ServiceLaunch.Decide(taskExists: true, remoteLogon: false), "the person's session, with the task");
        Assert.AreEqual(ServiceLaunch.Way.Refuse, ServiceLaunch.Decide(taskExists: false, remoteLogon: true), "ssh, no task");
        Assert.AreEqual(ServiceLaunch.Way.StartProcess, ServiceLaunch.Decide(taskExists: false, remoteLogon: false), "as before");
    }

    [TestMethod]
    public void TheRefusal_SaysWhatToRun_WithThePipeWhenItIsNotTheDefault()
    {
        var plain = ServiceLaunch.Refusal(GorynychProtocol.DefaultPipeName, defaultPipe: true);
        StringAssert.EndsWith(plain, "Gorynych.Service.exe task install");
        StringAssert.Contains(plain, "ssh");
        StringAssert.EndsWith(ServiceLaunch.Refusal("my pipe", defaultPipe: false), "Gorynych.Service.exe task install --pipe \"my pipe\"");
    }

    [TestMethod]
    public void TheTask_RunsTheServiceAtTheUsersLogon_InTheirSession_WithALimitedToken_OnceAtATime_WithNoLimits()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        var exe = OperatingSystem.IsWindows() ? @"C:\Program Files\Go & Co\Gorynych.Service.exe" : "/opt/go & co/Gorynych.Service";
        var xml = LogonTask.Xml(sid, exe, ["--pipe", "gorynych-acp-x", "--data", @"C:\My Data\G", "--claude-model", "a\"b", "--no-peers"]);
        Assert.AreEqual("UTF-16", xml.Declaration?.Encoding, "as Task Scheduler exports a task");
        // Parsed back from its text, as schtasks reads it.
        var task = XDocument.Parse(xml.ToString()).Root!;
        Assert.AreEqual(Ns + "Task", task.Name);

        var logon = task.Element(Ns + "Triggers")!.Elements().Single();
        Assert.AreEqual(Ns + "LogonTrigger", logon.Name, "at logon, and nothing else");
        Assert.AreEqual(sid, logon.Element(Ns + "UserId")?.Value, "this user's logon only");
        Assert.AreEqual("true", logon.Element(Ns + "Enabled")?.Value);

        var principal = task.Element(Ns + "Principals")!.Elements().Single();
        Assert.AreEqual(sid, principal.Element(Ns + "UserId")?.Value);
        Assert.AreEqual("InteractiveToken", principal.Element(Ns + "LogonType")?.Value, "in the user's own session, with no password");
        Assert.AreEqual("LeastPrivilege", principal.Element(Ns + "RunLevel")?.Value, "never elevated");

        var settings = task.Element(Ns + "Settings")!;
        Assert.AreEqual("IgnoreNew", settings.Element(Ns + "MultipleInstancesPolicy")?.Value);
        Assert.AreEqual("PT0S", settings.Element(Ns + "ExecutionTimeLimit")?.Value, "no time limit (the default stops it after 72 hours)");
        Assert.AreEqual("false", settings.Element(Ns + "DisallowStartIfOnBatteries")?.Value);
        Assert.AreEqual("false", settings.Element(Ns + "StopIfGoingOnBatteries")?.Value);
        Assert.AreEqual("true", settings.Element(Ns + "AllowStartOnDemand")?.Value, "the bridge runs it");
        Assert.AreEqual("true", settings.Element(Ns + "Enabled")?.Value);
        Assert.AreEqual("4", settings.Element(Ns + "Priority")?.Value, "normal CPU, I/O and memory priority (the default, 7, is low)");

        var actions = task.Element(Ns + "Actions")!;
        Assert.AreEqual((string?)principal.Attribute("id"), (string?)actions.Attribute("Context"));
        var exec = actions.Elements().Single();
        Assert.AreEqual(Ns + "Exec", exec.Name);
        Assert.AreEqual(exe, exec.Element(Ns + "Command")?.Value);
        Assert.AreEqual(Path.GetDirectoryName(exe), exec.Element(Ns + "WorkingDirectory")?.Value);
        Assert.AreEqual("--pipe gorynych-acp-x --data \"C:\\My Data\\G\" --claude-model \"a\\\"b\" --no-peers",
            exec.Element(Ns + "Arguments")?.Value, "quoted as the C runtime splits a command line");

        var bare = XDocument.Parse(LogonTask.Xml(sid, exe, []).ToString()).Root!;
        Assert.IsNull(bare.Descendants(Ns + "Arguments").SingleOrDefault(), "no options, no arguments");
    }

    [TestMethod]
    public void TheBridge_BlamesElevationOnlyForAPipeWhoseAclRefusedIt()
    {
        StringAssert.Contains(AcpBridge.Hint(new UnauthorizedAccessException("Access to the path is denied.")), "elevated");
        Assert.AreEqual("", AcpBridge.Hint(new ServicePipe.ForeignPipeException("the pipe p is owned by S-1-5-21-1-2-3-1002")),
            "another user's pipe is no matter of elevation");
        Assert.AreEqual("", AcpBridge.Hint(new IOException("the pipe broke")));
    }

    [TestMethod]
    public void TheTask_IsNamedForTheUserAndPipe_AsTheServicesMutex()
    {
        Assert.AreEqual("Gorynych.Service.gorynych-acp-x", LogonTask.Name("gorynych-acp-x"));
        Assert.AreNotEqual(LogonTask.Name("a"), LogonTask.Name("b"));
    }

    [TestMethod]
    public void NoTask_IsFoundForAPipeNobodyRegistered()
    {
        Assert.IsFalse(LogonTask.Exists("gorynych-test-" + Guid.NewGuid().ToString("N")));
    }

    /// <summary>
    /// schtasks writes in the OEM code page (866 on a Russian Windows), which is not UTF-8, so its
    /// errors are readable from an ssh login too, where this process has no console.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows, IgnoreMessage = "schtasks is Windows only")]
    public void WhatSchtasksSays_IsReadInItsOemCodePage()
    {
        var said = LogonTask.Run("gorynych-test-" + Guid.NewGuid().ToString("N"));
        Assert.IsNotNull(said, "no such task runs");
        Assert.IsFalse(said.Contains('�'), said);
        Assert.IsTrue(said.Count(char.IsLetter) > 10, said);
    }

    [TestMethod]
    public void TheCommandLine_TakesOnlyWhatACommandKnows_AndHelpIsNoCommandToRun()
    {
        var serve = CommandLine.Parse([]);
        Assert.IsNull(serve.Command, "no arguments: the service, as before");
        serve = CommandLine.Parse(["--pipe", "p", "--console", "--no-peers", "--unload-after", "0.5"]);
        Assert.AreEqual("p", serve.Value("--pipe"));
        Assert.IsTrue(serve.Flag("--console"));
        Assert.AreEqual("0.5", serve.Value("--unload-after"));
        serve = CommandLine.Parse(["serve", "--pipe", "p"]);
        Assert.IsNull(serve.Command, "serve names the service itself");
        Assert.AreEqual("p", serve.Value("--pipe"));

        var acp = CommandLine.Parse(["acp", "--agent", "kimi", "--pipe", "p", "--data", "d", "--no-channel", "--claude-transport", "tui"]);
        Assert.AreEqual("acp", acp.Command);
        Assert.AreEqual("kimi", acp.Value("--agent"));
        CollectionAssert.AreEqual(new[] { "--data", "d", "--no-channel", "--claude-transport", "tui" }, ServiceSettings.FromCommandLine(acp).Arguments("--pipe"),
            "what the bridge passes on to a service it starts, in order");

        var install = CommandLine.Parse(["task", "install", "--pipe", "p", "--data", "d", "--no-peers"]);
        Assert.AreEqual(("task", "install"), (install.Command, install.Action));
        CollectionAssert.AreEqual(new[] { "--pipe", "p", "--data", "d", "--no-peers" }, ServiceSettings.FromCommandLine(install).Arguments());
        Assert.AreEqual("uninstall", CommandLine.Parse(["task", "uninstall", "--pipe", "p"]).Action);
        Assert.AreEqual("t", CommandLine.Parse(["peers", "--pipe", "p", "--token", "t", "--reply-url", "u"]).Value("--token"));
        Assert.AreEqual("p", CommandLine.Parse(["shutdown", "--pipe", "p"]).Value("--pipe"));
        Assert.AreEqual("-x", CommandLine.Parse(["--claude-model", "-x"]).Value("--claude-model"), "a value may start with one dash");

        foreach (var help in new[] { new[] { "--help" }, ["-h"], ["/?"], ["help"], ["acp", "--agent", "kimi", "-?"], ["task", "--help"], ["task", "install", "--help"] })
            Assert.IsNull(Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(help)).Problem, string.Join(' ', help));

        foreach (var (wrong, problem) in new[]
        {
            (new[] { "--bogus" }, "unknown option '--bogus'"),
            (["stopp"], "unknown command 'stopp'"),
            (["start"], "start needs --all or --agent <name>"),
            (["stop"], "stop needs --all or --agent <name>"),
            (["serve", "--bogus"], "unknown option '--bogus'"),
            (["--pipe"], "--pipe needs a value"),
            (["--pipe", "--data", "d"], "--pipe needs a value"),
            (["--claude-model", "--no-peers"], "--claude-model needs a value"),
            (["--pipe", ""], "--pipe needs a value"),
            (["--pipe", "a", "--pipe", "b"], "--pipe is given twice"),
            (["acp", "--pipe", "p"], "acp needs --agent"),
            (["acp", "--agent", "kimi", "--console"], "acp does not take '--console'"),
            (["shutdown", "--data", "d"], "shutdown does not take '--data'"),
            (["task"], "task takes install or uninstall"),
            (["task", "start"], "task takes install or uninstall, not 'start'"),
            (["task", "install", "--console"], "task install does not take '--console'"),
            (["task", "uninstall", "--data", "d"], "task uninstall does not take '--data'"),
            (["--upstream-acp-v2", "codex"], "--upstream-acp-v2 takes a comma-separated list of claude-acp and codex-acp, not 'codex'"),
            (["--upstream-acp-v2", "claude-acp,codex"], "--upstream-acp-v2 takes a comma-separated list of claude-acp and codex-acp, not 'claude-acp,codex'"),
            (["--upstream-acp-v2", "codex-acp,"], "--upstream-acp-v2 takes a comma-separated list of claude-acp and codex-acp, not 'codex-acp,'"),
            (["--upstream-acp-v2", ""], "--upstream-acp-v2 takes a comma-separated list of claude-acp and codex-acp, not ''"),
            (["--upstream-acp-v2", "codex-acp", "--upstream-acp-v2"], "--upstream-acp-v2 is given twice"),
            (["shutdown", "--upstream-acp-v2", "codex-acp"], "shutdown does not take '--upstream-acp-v2'"),
            (["--claude-transport", "pty"], "--claude-transport takes headless or tui, not 'pty'"),
            (["--claude-channels", "yes"], "--claude-channels takes ask, accept or decline, not 'yes'"),
            (["task", "install", "--unload-after", "-1"], "--unload-after takes a number of minutes, 0 or more, not '-1'"),
            (["--unload-after", "Infinity"], "--unload-after takes a number of minutes, 0 or more, not 'Infinity'"),
            (["--unload-after", "1e300"], "--unload-after takes a number of minutes, 0 or more, not '1e300'"),
        })
            Assert.AreEqual(problem, Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(wrong)).Problem, string.Join(' ', wrong));
    }

    [TestMethod]
    [DataRow(false, null, false, false)]
    [DataRow(true, null, true, true)]
    [DataRow(true, "codex-acp", false, true)]
    [DataRow(true, "claude-acp", true, false)]
    [DataRow(true, "claude-acp, codex-acp", true, true)]
    public void UpstreamAcpV2SelectionSurvivesServiceLaunchAndRestore(bool given, string? names, bool claude, bool codex)
    {
        string[] selection = !given ? [] : names is null ? ["--upstream-acp-v2"] : ["--upstream-acp-v2", names];
        var bridge = CommandLine.Parse(["acp", "--agent", "codex-acp", "--pipe", "p", .. selection, "--hosts", "on"]);
        var startupArgs = ServiceSettings.FromCommandLine(bridge).Arguments("--pipe");
        string[] expected = [.. selection, "--hosts", "on"];
        CollectionAssert.AreEqual(expected, startupArgs);
        var install = CommandLine.Parse(["task", "install", .. selection]);
        CollectionAssert.AreEqual(selection, ServiceSettings.FromCommandLine(install).Arguments());
        var service = ServiceSettings.FromCommandLine(CommandLine.Parse([.. startupArgs]));
        var restored = ServiceSettings.FromCommandLine(CommandLine.Parse([.. service.PersistentServiceArguments()]));
        foreach (var line in new[] { service, restored })
        {
            Assert.AreEqual(claude, line.UpstreamAcpV2.Contains("claude-acp"));
            Assert.AreEqual(codex, line.UpstreamAcpV2.Contains("codex-acp"));
            Assert.IsFalse(line.UpstreamAcpV2.Contains("claude"));
            Assert.IsFalse(line.UpstreamAcpV2.Contains("codex"));
        }
    }

    /// <summary>
    /// The logon task starts the service with a console window of its own, which would stop the
    /// service when closed. Here <c>CREATE_NO_WINDOW</c> gives it such a console, without the window.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows, IgnoreMessage = "consoles are Windows only")]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AServiceWithAConsoleOfItsOwn_LetsItGo_ButNotWhenAskedToLogThere()
    {
        foreach (var console in new[] { false, true })
        {
            var pipe = "gorynych-test-" + Guid.NewGuid().ToString("N")[..8];
            var data = TestDirs.New();
            List<string> args = ["--pipe", pipe, "--data", data];
            if (console) args.Add("--console");
            using var service = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), args) { UseShellExecute = false, CreateNoWindow = true })!;
            try
            {
                await using (var up = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(20)))
                    Assert.IsNotNull(up, "it serves");
                var log = string.Concat(Directory.EnumerateFiles(Path.Combine(data, "logs"), "service-*.log").Select(f =>
                {
                    using var reader = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    return reader.ReadToEnd();
                }));
                Assert.AreEqual(!console, log.Contains("let go of its own console window", StringComparison.Ordinal), $"--console: {console}");
            }
            finally
            {
                service.Kill();
                await service.WaitForExitAsync();
            }
        }
    }

    /// <summary>The executable itself: a wrong command line or <c>--help</c> prints the usage and exits with 2, and never opens the pipe.</summary>
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheExecutable_PrintsTheUsage_ForHelpAndUnknownArguments_AndRunsNoService()
    {
        foreach (var extra in new[] { "--help", "--bogus" })
        {
            var pipe = "gorynych-test-" + Guid.NewGuid().ToString("N")[..8];
            using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), ["--pipe", pipe, "--data", TestDirs.New(), extra])
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            })!;
            try
            {
                var stderr = process.StandardError.ReadToEndAsync();
                Assert.IsTrue(process.WaitForExit(10_000), $"{extra}: it exits instead of serving");
                Assert.AreEqual(2, process.ExitCode, extra);
                StringAssert.Contains(await stderr, "Usage:", extra);
                if (extra == "--bogus") StringAssert.Contains(await stderr, "unknown option '--bogus'");
                Assert.IsNull(await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(500)), $"{extra}: no service on the pipe");
            }
            finally
            {
                if (!process.HasExited) process.Kill();
            }
        }
    }
}
