using Gorynych.Outside;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupTaskTests
{
    [TestMethod]
    public void AddCodexV2WithoutLosingExistingOptions()
    {
        var executable = OperatingSystem.IsWindows() ? @"C:\Gorynych\Gorynych.Service.exe" : "/Gorynych/Gorynych.Service.exe";
        var current = new DoctorEnvironment.TaskInfo(true, executable, "", "today", 0, true);
        var args = new[] { "--data", @"C:\data folder", "--upstream-acp-v2", "claude-acp", "--no-channel" };
        var plan = SetupTask.Build(current, executable, args, ["codex-acp"]);
        Assert.IsTrue(plan.Needed);
        CollectionAssert.AreEqual(new[] { "--data", @"C:\data folder", "--upstream-acp-v2", "claude-acp,codex-acp", "--no-channel" }, plan.Arguments.ToArray());
        Assert.IsFalse(SetupTask.Build(current, executable, plan.Arguments, ["codex-acp"]).Needed);
        Assert.IsFalse(SetupTask.Build(current, executable, ["--upstream-acp-v2"], ["codex-acp"]).Needed);
        var restricted = SetupTask.Build(current, executable, ["--agents", "claude", "--upstream-acp-v2", "codex-acp"], ["codex-acp"]);
        CollectionAssert.AreEqual(new[] { "--agents", "claude,codex-acp", "--upstream-acp-v2", "codex-acp" }, restricted.Arguments.ToArray());
    }

    [TestMethod]
    public void RefusesUnknownOptionsAndRepairsMissingExecutable()
    {
        var missing = new DoctorEnvironment.TaskInfo(true, "missing.exe", "", "today", 0, false);
        var exe = OperatingSystem.IsWindows() ? @"C:\Gorynych\Gorynych.Service.exe" : "/Gorynych/Gorynych.Service.exe";
        Assert.ThrowsExactly<UsageException>(() => SetupTask.Build(missing, exe, ["--unknown"], ["codex-acp"]));
        var plan = SetupTask.Build(missing, exe, [], ["codex-acp"]);
        Assert.IsTrue(plan.Needed); Assert.AreEqual(exe, plan.Executable);
    }

    [TestMethod]
    public void WindowsArgumentsRoundTripWithExistingQuoting()
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = new[] { "--data", @"C:\folder with spaces\", "--claude-model", "value with spaces" };
        var encoded = string.Join(' ', args.Select(DetachedProcess.Quote));
        CollectionAssert.AreEqual(args, SetupTask.ParseWindowsArguments(encoded));
    }
}
