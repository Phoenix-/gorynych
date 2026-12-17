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
        Assert.IsFalse(plan.Needed);
        CollectionAssert.AreEqual(args, plan.Arguments.ToArray());
        Assert.IsFalse(SetupTask.Build(current, executable, plan.Arguments, ["codex-acp"]).Needed);
        Assert.IsFalse(SetupTask.Build(current, executable, ["--upstream-acp-v2"], ["codex-acp"]).Needed);
        var restricted = SetupTask.Build(current, executable, ["--agents", "claude", "--upstream-acp-v2", "codex-acp"], ["codex-acp"]);
        CollectionAssert.AreEqual(new[] { "--agents", "claude,codex-acp" }, restricted.Arguments.ToArray());
        var cleaned = SetupTask.Build(current, executable, ["--pipe", "p", "--acp-v2", "--upstream-acp-v2", "codex-acp"], ["codex-acp"]);
        Assert.IsTrue(cleaned.Needed);
        CollectionAssert.AreEqual(new[] { "--pipe", "p" }, cleaned.Arguments.ToArray());
        var defaults = SetupTask.Build(current, executable, ["--agents", "claude"], ["codex-acp"], selectionExplicit: false);
        Assert.AreEqual("claude", defaults.Arguments[1]);
    }

    [TestMethod]
    public void RepairsMissingExecutableAndRefusesUnknownOptions()
    {
        var missing = new DoctorEnvironment.TaskInfo(true, "missing.exe", "", "today", 0, false);
        var exe = OperatingSystem.IsWindows() ? @"C:\Gorynych\Gorynych.Service.exe" : "/Gorynych/Gorynych.Service.exe";
        var repaired = SetupTask.Build(missing, exe, ["--agents", "claude"], ["kimi"]);
        Assert.AreEqual(exe, repaired.Executable); Assert.IsTrue(repaired.Needed);
        CollectionAssert.AreEqual(new[] { "--agents", "claude,kimi" }, repaired.Arguments.ToArray());
        Assert.ThrowsExactly<UsageException>(() => SetupTask.Build(missing with { ExecutableExists = true }, exe, ["--unknown"], ["codex-acp"]));
    }

    [TestMethod]
    public void UpdatingArgumentsPreservesTaskDefinition()
    {
        var exe = Path.Combine("C:", "Gorynych", "Gorynych.Service.exe");
        var document = LogonTask.Xml("S-1-2-3", exe, ["--agents", "claude"]);
        var root = document.Root!; var ns = root.Name.Namespace;
        root.Element(ns + "Triggers")!.Add(new System.Xml.Linq.XElement(ns + "BootTrigger", new System.Xml.Linq.XElement(ns + "Enabled", "true")));
        var action = root.Element(ns + "Actions")!.Element(ns + "Exec")!;
        action.Element(ns + "WorkingDirectory")!.Value = "custom working folder";
        root.Element(ns + "Actions")!.Add(new System.Xml.Linq.XElement(ns + "Exec", new System.Xml.Linq.XElement(ns + "Command", "other.exe")));
        var expected = new System.Xml.Linq.XDocument(document);
        expected.Root!.Element(ns + "Actions")!.Element(ns + "Exec")!.Element(ns + "Arguments")!.Value = "--agents claude,codex-acp";
        var old = (string?)action.Element(ns + "Arguments");
        LogonTask.UpdateArguments(document, exe, old, ["--agents", "claude,codex-acp"]);
        Assert.IsTrue(System.Xml.Linq.XNode.DeepEquals(expected, document));
        var replacement = Path.Combine("C:", "new", "Gorynych.Service.exe");
        var args = (string?)action.Element(ns + "Arguments");
        LogonTask.UpdateArguments(document, exe, args, ["--agents", "claude,codex-acp"], replacement);
        Assert.AreEqual(replacement, (string?)action.Element(ns + "Command"));
        Assert.AreEqual("custom working folder", (string?)action.Element(ns + "WorkingDirectory"));
        Assert.IsFalse(LogonTask.HasRegistrationTrigger(document));
        root.Element(ns + "Triggers")!.Add(new System.Xml.Linq.XElement(ns + "RegistrationTrigger"));
        Assert.IsTrue(LogonTask.HasRegistrationTrigger(document));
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
