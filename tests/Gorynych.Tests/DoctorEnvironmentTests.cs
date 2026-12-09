using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class DoctorEnvironmentTests
{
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
        var fork = Path.Combine(local, "Programs", "zed-gorynych", OperatingSystem.IsWindows() ? "zed.exe" : "zed");
        var settings = Path.Combine(app, OperatingSystem.IsWindows() ? "Zed" : "zed", "settings.json");
        var files = new Dictionary<string, string> { [fork] = "", [settings] = "{ // comment\n \"agent_servers\":{\"Gorynych: Codex\":{\"args\":[\"--agent\",\"codex\"]},},}" };
        var checks = DoctorClients.Check(local, app, "", files.ContainsKey, p => files[p], _ => "1.2.3", null);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "zed-gorynych").Status);
        Assert.AreEqual("missing", checks.Single(c => c.Name == "zed").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "zed-settings").Version!, "Gorynych: Codex -> codex");
        Assert.AreEqual("codex", (string?)checks.Single(c => c.Name == "zed-settings").Details?[0]?["agent"]);
        var stock = Path.Combine(local, "Programs", "Zed", OperatingSystem.IsWindows() ? "zed.exe" : "zed");
        files[stock] = "";
        Assert.AreEqual("ok", DoctorClients.Check(local, app, "", files.ContainsKey, p => files[p], _ => "1", null).Single(c => c.Name == "zed").Status);
        files[settings] = "{";
        Assert.AreEqual("warn", DoctorClients.Check(local, app, "", files.ContainsKey, p => files[p], _ => null, null).Single(c => c.Name == "zed-settings").Status);
    }

    [TestMethod]
    public void WindowsStatusWarnsAboutDeadSessionsAndTaskResult()
    {
        var task = new DoctorEnvironment.TaskInfo(true, "service", "serve --pipe p", "2026-01-01", unchecked((int)0xc0000142));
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
        var task = new DoctorEnvironment.TaskInfo(true, "service", "serve --pipe p", "2026-01-01", unchecked((int)0x800710e0));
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
    public void ForkFoundInDownloadsOrRunningProcessAndStockStaysDistinct()
    {
        var local = Path.Combine("root", "local"); var app = Path.Combine("root", "app");
        var exe = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var download = Path.Combine("root", "Downloads", "zed-gorynych-windows-x64");
        var fork = Path.Combine(download, "zed-gorynych", exe);
        var stock = Path.Combine(local, "Programs", "Zed", exe);
        var files = new HashSet<string> { fork, stock };
        var checks = DoctorClients.Check(local, app, "", files.Contains, _ => "{}", p => p == fork ? "1.2.3-dev" : "1.2.3", null, downloadParents: [download]);
        Assert.AreEqual(fork, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(stock, checks.Single(c => c.Name == "zed").Path);
        checks = DoctorClients.Check(local, app, "", files.Contains, _ => "{}", _ => null, null, runningPaths: [fork]);
        Assert.AreEqual(fork, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(stock, checks.Single(c => c.Name == "zed").Path);
    }

    [TestMethod]
    public void ForkVersionAndSiblingDiscovery()
    {
        var local = Path.Combine("root", "local"); var app = Path.Combine("root", "app");
        var exe = OperatingSystem.IsWindows() ? "zed.exe" : "zed";
        var running = Path.Combine("root", "portable", exe);
        var sibling = Path.Combine("root", "portable", "zed-gorynych", exe);
        var files = new HashSet<string> { running, sibling };
        var checks = DoctorClients.Check(local, app, "", files.Contains, _ => "{}", p => p == running ? "1.0.0" : "1.0.0-dev", null, runningPaths: [running]);
        Assert.AreEqual(sibling, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual(running, checks.Single(c => c.Name == "zed").Path);
        files.Remove(sibling);
        checks = DoctorClients.Check(local, app, "", files.Contains, _ => "{}", _ => "1.0.0-dev", null, runningPaths: [running]);
        Assert.AreEqual(running, checks.Single(c => c.Name == "zed-gorynych").Path);
        Assert.AreEqual("missing", checks.Single(c => c.Name == "zed").Status);
    }
}
