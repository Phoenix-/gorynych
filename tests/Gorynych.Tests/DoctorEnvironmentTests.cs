using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class DoctorEnvironmentTests
{
    [TestMethod]
    public void ForkReportsPortableAndInstalledMarker()
    {
        if (!OperatingSystem.IsWindows()) return;
        var local = Path.Combine(Path.GetTempPath(), "doctor-zed");
        var folder = Path.Combine(local, "Programs", "Zed Gorynych");
        var exe = Path.Combine(folder, "zed.exe");
        var marker = Path.Combine(folder, "gorynych-installed");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { exe };
        var portable = DoctorClients.Check(local, "app", files.Contains, _ => "", _ => "1").Single(c => c.Name == "zed-gorynych");
        StringAssert.Contains(portable.Version!, "portable");
        Assert.AreEqual("portable", (string?)portable.Details?["kind"]);
        StringAssert.Contains(portable.Hint!, "manually");
        files.Add(marker);
        var installed = DoctorClients.Check(local, "app", files.Contains, _ => "", _ => "1").Single(c => c.Name == "zed-gorynych");
        StringAssert.Contains(installed.Version!, "installed");
        Assert.AreEqual("installed", (string?)installed.Details?["kind"]);
    }
    [TestMethod]
    public void RegistryInstallationAndPortableCopiesAreIndependent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var local = Path.Combine(Path.GetTempPath(), "doctor-zed");
        var portable = Path.Combine(local, "Programs", "Zed Gorynych", "zed.exe");
        var other = Path.Combine(local, "other", "zed-gorynych", "zed.exe");
        var installDir = Path.Combine(local, "custom-install");
        var installed = Path.Combine(installDir, "zed.exe");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { portable, other, installed };
        var checks = DoctorClients.Check(local, "app", files.Contains, _ => "", _ => "1", [other], installLocation: installDir)
            .Where(c => c.Name == "zed-gorynych").ToArray();
        Assert.AreEqual(3, checks.Length);
        Assert.AreEqual(installed, checks[0].Path);
        StringAssert.Contains(checks[0].Version!, "installed");
        Assert.AreEqual(2, checks.Count(c => (string?)c.Details?["kind"] == "portable"));
        files.Remove(installed);
        checks = DoctorClients.Check(local, "app", files.Contains, _ => "", _ => "1", [other], installLocation: installDir)
            .Where(c => c.Name == "zed-gorynych").ToArray();
        Assert.AreEqual(2, checks.Length);
        Assert.IsTrue(checks.All(c => (string?)c.Details?["kind"] == "portable"));
    }
    [TestMethod]
    public void SessionsDescribeServiceSessionAndOtherUsersSessions()
    {
        var check = DoctorWindowsSessions.Describe(0, [new(2, "Active"), new(3, "Disconnected")], null);
        StringAssert.Contains(DoctorCommand.FormatLine(check), "current session 0 (services/ssh); 2 other sessions of this user: 2 active, 3 disconnected");
        Assert.AreEqual("warn", check.Status);
    }

    [TestMethod]
    public void SettingsAcceptJsoncAndIdentifyAgents()
    {
        var text = """
        { // local settings
          "agent_servers": {
            "Gorynych: Claude": {"command":"service", "args":["acp", "--agent", "claude",],},
            "Gorynych: custom": {"args":[]},
            "unrelated": {"args":["--agent", "ignored"]},
          },
        }
        """;
        var entries = DoctorClients.ParseEntries(text);
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual(("Gorynych: Claude", "claude"), entries[0]);
        Assert.IsNull(entries[1].Agent);
    }

    [TestMethod]
    public void ClientChecksUseOnlyInjectedFiles()
    {
        var local = Path.Combine("root", "local"); var app = Path.Combine("root", "app");
        var fork = Path.Combine(local, "Programs", "Zed Gorynych", OperatingSystem.IsWindows() ? "zed.exe" : "zed");
        var settings = Path.Combine(app, OperatingSystem.IsWindows() ? "Zed" : "zed", "settings.json");
        var files = new Dictionary<string, string> { [fork] = "", [settings] = "{ // comment\n \"agent_servers\":{\"Gorynych: Codex\":{\"args\":[\"--agent\",\"codex\"]},},}" };
        var checks = DoctorClients.Check(local, app, files.ContainsKey, p => files[p], _ => "1.2.3");
        Assert.AreEqual("ok", checks.Single(c => c.Name == "zed-gorynych").Status);
        Assert.AreEqual("skip zed: not installed (optional)", DoctorCommand.FormatLine(checks.Single(c => c.Name == "zed")));
        var neither = DoctorClients.Check(local, app, _ => false, _ => "", _ => null);
        Assert.AreEqual("missing zed: not found", DoctorCommand.FormatLine(neither.Single(c => c.Name == "zed")));
        StringAssert.Contains(checks.Single(c => c.Name == "zed-settings").Version!, "Gorynych: Codex -> codex");
        Assert.AreEqual("warn", checks.Single(c => c.Name == "zed-settings").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "zed-settings").Hint!, "type: custom");
        StringAssert.Contains(checks.Single(c => c.Name == "zed-settings").Hint!, "Run setup to enable ACP v2");
        Assert.AreEqual("codex", (string?)checks.Single(c => c.Name == "zed-settings").Details?[0]?["agent"]);
        var stock = Path.Combine(local, "Programs", "Zed", OperatingSystem.IsWindows() ? "zed.exe" : "zed");
        files[stock] = "";
        Assert.AreEqual("ok", DoctorClients.Check(local, app, files.ContainsKey, p => files[p], _ => "1").Single(c => c.Name == "zed").Status);
        files[settings] = "{";
        Assert.AreEqual("warn", DoctorClients.Check(local, app, files.ContainsKey, p => files[p], _ => null).Single(c => c.Name == "zed-settings").Status);
    }

    [TestMethod]
    [DataRow(true, null, "warn", "absent", true)]
    [DataRow(false, null, "missing", "absent", false)]
    [DataRow(true, "{}", "warn", "absent", true)]
    [DataRow(false, "{}", "ok", "absent", false)]
    [DataRow(true, "\uFEFF{ // flags\n \"feature_flags\": {\"acp-beta\":\"on\",},}", "ok", "\"on\"", false)]
    [DataRow(true, "{\"feature_flags\":{\"acp-beta\":\"off\"}}", "ok", "\"off\"", false)]
    [DataRow(true, "{\"feature_flags\":{\"acp-beta\":null}}", "ok", "null", false)]
    [DataRow(true, "{\"feature_flags\":{},\"feature_flags\":{}}", "warn", "unavailable", false)]
    public void ZedSettingsReportAcpBeta(bool fork, string? content, string status, string flag, bool suggestSetup)
    {
        var executable = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var client = Path.Combine("local", "Programs", fork ? "Zed Gorynych" : "Zed", executable);
        const string settings = "settings.json";
        var check = DoctorClients.Check("local", "app", path => path == client || path == settings && content is not null,
            _ => content!, _ => "1", settingsPath: settings).Single(c => c.Name == "zed-settings");

        Assert.AreEqual(status, check.Status);
        StringAssert.Contains(DoctorCommand.FormatLine(check), "acp-beta: " + flag);
        Assert.AreEqual(suggestSetup, check.Hint?.Contains("Run setup to enable ACP v2", StringComparison.Ordinal) == true);
    }

    [TestMethod]
    public void WindowsStatusWarnsAboutDeadSessionsAndTaskResult()
    {
        var task = new DoctorEnvironment.TaskInfo(true, "service", "serve --pipe p", "2026-01-01", unchecked((int)0xc0000142), true);
        var snapshot = new DoctorEnvironment.Snapshot("install", "data", "pipe", "build", "build", true, null, 2, true, task,
            1, [new(1, "Active"), new(2, "Disconnected")], null, null);
        var checks = DoctorEnvironment.Describe(snapshot);
        StringAssert.Contains(checks.Single(c => c.Name == "logon-task").Version!, "0xC0000142");
        StringAssert.Contains(checks.Single(c => c.Name == "windows-sessions").Hint!, "reboot");
        Assert.AreEqual(2, (int?)checks.Single(c => c.Name == "windows-sessions").Details?["sessions"]?[1]?["id"]);
        Assert.AreEqual("0xC0000142", (string?)checks.Single(c => c.Name == "logon-task").Details?["lastResult"]);
        Assert.AreEqual("2", checks.Single(c => c.Name == "old-copies").Version);
        var unix = DoctorEnvironment.Describe(snapshot with { Windows = false });
        Assert.AreEqual("skip", unix.Single(c => c.Name == "logon-task").Status);
        Assert.AreEqual("skip", unix.Single(c => c.Name == "windows-sessions").Status);
    }

    [TestMethod]
    public void ErrorsDoNotHideOtherChecks()
    {
        var snapshot = new DoctorEnvironment.Snapshot("install", "data", "pipe", null, "disk", false, "ACL not verified", null, true, null,
            1, [new(1, "Active"), new(2, "Down")], "task unavailable", null);
        var checks = DoctorEnvironment.Describe(snapshot);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "logon-task").Status);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "windows-sessions").Status);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "data-acl").Status);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "old-copies").Status);
    }

    [TestMethod]
    public void OldCopiesIncludeRenamedWindowsApphost()
    {
        Assert.IsTrue(DoctorEnvironment.IsOldCopy("Gorynych.Service.123.old.exe"));
        Assert.IsTrue(DoctorEnvironment.IsOldCopy("Gorynych.Acp.dll.123.old"));
        Assert.IsFalse(DoctorEnvironment.IsOldCopy("other.old.exe"));
        Assert.IsFalse(DoctorEnvironment.IsOldCopy("Gorynych.Service.exe"));
    }

    [TestMethod]
    public void TaskResultAndDisplayFollowPipeAndVerbose()
    {
        var task = new DoctorEnvironment.TaskInfo(true, "service", "serve --pipe p", "2026-01-01", unchecked((int)0x800710e0), true);
        var snapshot = new DoctorEnvironment.Snapshot("install", "data", "pipe", "build", "build", true, null, 21, true, task,
            1, [new(1, "Active")], null, null);
        var checks = DoctorEnvironment.Describe(snapshot);
        var check = checks.Single(c => c.Name == "logon-task");
        Assert.AreEqual("ok", check.Status); StringAssert.Contains(check.Version!, "an instance was already running");
        Assert.IsFalse(DoctorCommand.FormatLine(check).Contains("serve --pipe p"));
        StringAssert.Contains(DoctorCommand.FormatLine(check, true), "serve --pipe p");
        Assert.AreEqual("serve --pipe p", (string?)DoctorCommand.ToJson(checks)["checks"]!.AsArray().Single(x => (string?)x?["name"] == "logon-task")?["details"]?["arguments"]);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "old-copies").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "old-copies").Hint!, "rollback");
        Assert.AreEqual("warn", DoctorEnvironment.Describe(snapshot with { PipeReachable = false }).Single(c => c.Name == "logon-task").Status);
        Assert.AreEqual("ok", DoctorEnvironment.Describe(snapshot with { OldCount = 20 }).Single(c => c.Name == "old-copies").Status);
        var sessions = checks.Single(c => c.Name == "windows-sessions");
        Assert.AreEqual("ok windows-sessions: current session 1; no other sessions of this user", DoctorCommand.FormatLine(sessions));
    }

    [TestMethod]
    [DataRow(0x00041300, "ok", "ready")]
    [DataRow(0x00041301, "ok", "running")]
    [DataRow(0x00041302, "warn", "disabled")]
    [DataRow(0x00041303, "ok", "has not yet run")]
    [DataRow(0x00041304, "warn", "no further runs scheduled")]
    [DataRow(0x00041305, "warn", "not scheduled")]
    [DataRow(0x00041306, "warn", "last run was terminated")]
    [DataRow(0x00041307, "warn", "no valid triggers")]
    [DataRow(0x00041308, "ok", "event trigger has no fixed run time")]
    [DataRow(0x0004131B, "warn", "some triggers failed")]
    [DataRow(0x0004131C, "warn", "batch logon privilege missing")]
    [DataRow(0x00041325, "ok", "queued")]
    public void TaskSchedulerSuccessCodesDescribeTaskHealth(int code, string status, string label)
    {
        var task = new DoctorEnvironment.TaskInfo(true, "service", null, "2026-01-01", code, true);
        var snapshot = new DoctorEnvironment.Snapshot("install", "data", "pipe", "build", "build", true, null, 0,
            true, task, 1, [new(1, "Active")], null, null);
        var check = DoctorEnvironment.Describe(snapshot).Single(c => c.Name == "logon-task");
        Assert.AreEqual(status, check.Status);
        Assert.AreEqual(status == "warn", check.Hint is not null);
        StringAssert.Contains(DoctorCommand.FormatLine(check), $"last result: 0x{code:X8} ({label})");
        Assert.AreEqual($"0x{code:X8}", (string?)check.Details?["lastResult"]);
    }

    [TestMethod]
    public void ForkFoundInKnownFolderOrRunningProcessAndStockStaysDistinct()
    {
        var local = Path.Combine("root", "local"); var app = Path.Combine("root", "app");
        var exe = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var fork = Path.Combine(local, "Programs", "Zed Gorynych", exe);
        var stock = Path.Combine(local, "Programs", "Zed", exe);
        var files = new HashSet<string> { fork, stock };
        var checks = DoctorClients.Check(local, app, files.Contains, _ => "{}", p => p == fork ? "1.2.3-dev" : "1.2.3");
        Assert.AreEqual(fork, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(stock, checks.Single(c => c.Name == "zed").Path);
        checks = DoctorClients.Check(local, app, files.Contains, _ => "{}", _ => null, runningPaths: [fork]);
        Assert.AreEqual(fork, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(stock, checks.Single(c => c.Name == "zed").Path);
    }

    [TestMethod]
    public void ForkVersionAndSiblingDiscovery()
    {
        var local = Path.Combine("root", "local"); var app = Path.Combine("root", "app");
        var exe = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var running = Path.Combine("root", "portable", exe);
        var sibling = Path.Combine("root", "portable", "Zed Gorynych", exe);
        var files = new HashSet<string> { running, sibling };
        var checks = DoctorClients.Check(local, app, files.Contains, _ => "{}", p => p == running ? "1.0.0" : "1.0.0-dev", runningPaths: [running]);
        Assert.AreEqual(sibling, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(running, checks.Single(c => c.Name == "zed").Path);
        files.Remove(sibling);
        checks = DoctorClients.Check(local, app, files.Contains, _ => "{}", _ => "1.0.0-dev", runningPaths: [running]);
        Assert.AreEqual("missing", checks.Single(c => c.Name == "zed-gorynych").Status);
        Assert.AreEqual(running, checks.Single(c => c.Name == "zed").Path);
    }

    [TestMethod]
    public void DetectsLegacyForkFolder()
    {
        var exe = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var local = Path.Combine("root", "local");
        var fork = Path.Combine(local, "Programs", "zed-gorynych", exe);
        var checks = DoctorClients.Check(local, "app", p => p == fork, _ => "{}", _ => null);
        Assert.AreEqual(fork, checks.Single(c => c.Name == "zed-gorynych").Path);
        var running = Path.Combine("root", "download", "zed-gorynych", exe);
        checks = DoctorClients.Check("other", "app", p => p == running, _ => "{}", _ => null, runningPaths: [running]);
        Assert.AreEqual(running, checks.Single(c => c.Name == "zed-gorynych").Path);
    }

    [TestMethod]
    public async Task ProcessScanDeadlineAndMacApplications()
    {
        var visited = 0;
        var capped = DoctorClients.ScanProcesses(Enumerable.Range(0, 100).ToArray(), n => { visited++; return n.ToString(); });
        Assert.AreEqual(DoctorClients.ProcessScanLimit, visited); Assert.IsTrue(capped.Incomplete);
        var signal = new ManualResetEventSlim();
        try
        {
            var scan = await DoctorClients.RunningZedAsync(() => { signal.Wait(); return new(["late"], false); }, TimeSpan.FromMilliseconds(50));
            Assert.AreEqual(0, scan.Paths.Length); Assert.IsTrue(scan.Incomplete);
        }
        finally { signal.Set(); }
        var mac = Path.Combine("/Applications", "Zed.app", "Contents", "MacOS", "zed");
        var user = Path.Combine("/home/u", "Applications", "Zed.app", "Contents", "MacOS", "zed");
        var files = new HashSet<string> { mac, user };
        var checks = DoctorClients.Check("local", "app", files.Contains, _ => "{}", p => p == user ? "dev" : "stable", macOS: true, userHome: "/home/u");
        Assert.AreEqual("missing", checks.Single(c => c.Name == "zed-gorynych").Status);
        Assert.AreEqual(mac, checks.Single(c => c.Name == "zed").Path);
    }

    [TestMethod]
    public void SettingsPathUsesZedConfigLocations()
    {
        Assert.AreEqual(Path.Combine("app", "Zed", "settings.json"), DoctorClients.SettingsPath(true, false, "app", "home", "xdg"));
        Assert.AreEqual(Path.Combine("home", ".config", "zed", "settings.json"), DoctorClients.SettingsPath(false, true, "app", "home", null));
        var xdg = Path.GetFullPath("custom-config");
        Assert.AreEqual(Path.Combine(xdg, "zed", "settings.json"), DoctorClients.SettingsPath(false, false, "app", "home", xdg));
    }

    [TestMethod]
    public void SessionDisappearanceDoesNotHideOthers()
    {
        var sessions = DoctorWindowsSessions.Filter([(1, 0), (2, 4), (3, 0)], "user", "domain", (id, field) =>
            id == 2 ? throw new System.ComponentModel.Win32Exception() : field == 5 ? "user" : "domain");
        CollectionAssert.AreEqual(new[] { 1, 3 }, sessions.Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public void MissingTaskExecutableAndHungServiceAreFailures()
    {
        var executable = Path.Combine(TestDirs.New(), "service.exe");
        Assert.AreEqual(false, DoctorEnvironment.TaskExecutableExists(executable));
        File.WriteAllText(executable, "test");
        Assert.AreEqual(true, DoctorEnvironment.TaskExecutableExists(executable));
        var task = new DoctorEnvironment.TaskInfo(true, "missing.exe", "", "today", 0, ExecutableExists: false);
        var snapshot = new DoctorEnvironment.Snapshot("install", "data", "pipe", null, "disk", false, null, 0, true, task,
            1, [], null, null, StatusTimedOut: true);
        var checks = DoctorEnvironment.Describe(snapshot);
        Assert.AreEqual("fail", checks.Single(c => c.Name == "logon-task").Status);
        Assert.AreEqual("fail", checks.Single(c => c.Name == "pipe").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "pipe").Hint!, "deadline");
    }
}
