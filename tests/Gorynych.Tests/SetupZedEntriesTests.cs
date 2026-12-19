using System.Text.Json;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupZedEntriesTests
{
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    static extern int Link(string oldPath, string newPath);
    [TestMethod]
    public void AddsEntriesWithoutChangingCommentsOrExistingEntry()
    {
        const string input = "{\r\n  // keep this\r\n  \"agent_servers\": {\r\n    \"Gorynych: Claude ACP\": { \"command\": \"custom\" }, // keep, comma\r\n  },\r\n  \"other\": true\r\n}";
        var plan = SetupZedEntries.Build(input, ["claude-acp", "codex-acp"], @"C:\Tools\Gorynych.Service.exe");
        CollectionAssert.AreEqual(new[] { "Gorynych: Claude ACP" }, plan.Fixed.ToArray());
        CollectionAssert.AreEqual(new[] { "Gorynych: Codex ACP" }, plan.Added.ToArray());
        StringAssert.Contains(plan.Text, "// keep this"); StringAssert.Contains(plan.Text, "// keep, comma");
        StringAssert.Contains(plan.Text, "\"command\": \"custom\"");
        StringAssert.Contains(plan.Text, "\"type\": \"custom\"");
        var entries = DoctorClients.ParseEntries(plan.Text);
        Assert.AreEqual("codex-acp", entries.Single(e => e.Name == "Gorynych: Codex ACP").Agent);
        var repeat = SetupZedEntries.Build(plan.Text, ["claude-acp", "codex-acp"], "ignored");
        Assert.AreEqual(plan.Text, repeat.Text); Assert.AreEqual(0, repeat.Added.Count);
    }

    [TestMethod]
    public void RepairsWrongTypeWithoutChangingOtherFields()
    {
        var input = "{\"agent_servers\":{\"Gorynych: Kimi\":{ /* comment */ \"type\": \"extension\", \"command\": \"mine\" }}}";
        var plan = SetupZedEntries.Build(input, ["kimi"], "new command");
        Assert.AreEqual(input.Replace("\"extension\"", "\"custom\""), plan.Text);
        CollectionAssert.AreEqual(new[] { "Gorynych: Kimi" }, plan.Fixed.ToArray());
    }

    [TestMethod]
    public void SettingsBackupIsPrivateAndExistingInodeIsPreserved()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestDirs.New(), "settings.json");
        File.WriteAllText(path, "{}");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(path, mode);
        var hardLink = path + ".link";
        Assert.AreEqual(0, Link(path, hardLink));
        var backup = SystemSetupActions.WriteSettings(path, "{}", "{\"x\":1}");
        Assert.AreEqual(mode, File.GetUnixFileMode(path));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup!));
        Assert.AreEqual("{\"x\":1}", File.ReadAllText(hardLink));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"other\": 1 /* , comment */}")]
    [DataRow("{\"agent_servers\": {\"other\": {\"x\":1} /* , comment */ }}")]
    [DataRow("{\"agent_servers\": {\"other\": 1, /* trailing */ }}")]
    public void InsertsIntoDifferentJsoncShapes(string input)
    {
        var plan = SetupZedEntries.Build(input, ["kimi"], "service");
        Assert.AreEqual("kimi", DoctorClients.ParseEntries(plan.Text).Single().Agent);
    }

    [TestMethod]
    public void RejectsAmbiguousOrInvalidSettings()
    {
        Assert.ThrowsExactly<JsonException>(() => SetupZedEntries.Build("{\"agent_servers\":[],}", ["kimi"], "service"));
        Assert.ThrowsExactly<JsonException>(() => SetupZedEntries.Build("{\"agent_servers\":{},\"agent_servers\":{}}", ["kimi"], "service"));
    }

    [TestMethod]
    public void AddsAcpBetaAlongsideEntriesAndPreservesJsonc()
    {
        const string input = "\uFEFF{\r\n  \"feature_flags\": {\r\n    \"other\": \"флаг\", // keep, trailing\r\n  },\r\n}\r\n";
        var plan = SetupZedEntries.Build(input, ["kimi"], "service", enableAcpBeta: true);
        Assert.IsTrue(plan.AcpBetaAdded);
        Assert.IsNull(plan.AcpBetaProblem);
        Assert.IsTrue(plan.Text.StartsWith('\uFEFF'));
        StringAssert.Contains(plan.Text, "    \"other\": \"флаг\", // keep, trailing\r\n    \"acp-beta\": \"on\"\r\n  },");
        Assert.AreEqual("kimi", DoctorClients.ParseEntries(plan.Text).Single().Agent);
        var repeat = SetupZedEntries.Build(plan.Text, ["kimi"], "service", enableAcpBeta: true);
        Assert.IsFalse(repeat.AcpBetaAdded);
        Assert.AreEqual(plan.Text, repeat.Text);
    }

    [TestMethod]
    [DataRow("\"on\"")]
    [DataRow("\"off\"")]
    [DataRow("\"some other value\"")]
    [DataRow("null")]
    [DataRow("{\"x\": true}")]
    public void PreservesAnyExplicitAcpBetaValue(string value)
    {
        var input = "{\"feature_flags\":{\"acp-beta\":" + value + "}}";
        var plan = SetupZedEntries.Build(input, [], "service", enableAcpBeta: true);
        Assert.IsFalse(plan.AcpBetaAdded);
        Assert.IsNull(plan.AcpBetaProblem);
        Assert.AreEqual(input, plan.Text);
    }

    [TestMethod]
    [DataRow("{\"feature_flags\":null}")]
    [DataRow("{\"feature_flags\":{},\"feature_flags\":{}}")]
    [DataRow("{\"feature_flags\":{\"acp-beta\":\"off\",\"acp-beta\":\"on\"}}")]
    public void SkipsAcpBetaWhenItsLocationIsAmbiguousOrInvalid(string input)
    {
        var plan = SetupZedEntries.Build(input, [], "service", enableAcpBeta: true);
        Assert.IsFalse(plan.AcpBetaAdded);
        Assert.IsNotNull(plan.AcpBetaProblem);
        Assert.AreEqual(input, plan.Text);
    }

    [TestMethod]
    public void WritesBackupAndRefusesChangedFile()
    {
        var path = Path.Combine(TestDirs.New(), "settings.json");
        var original = "\uFEFF{ // original\n}\n";
        File.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(original));
        var updated = SetupZedEntries.Build(original, ["kimi"], "service", enableAcpBeta: true).Text;
        var backup = SystemSetupActions.WriteSettings(path, original, updated);
        Assert.IsNotNull(backup); Assert.AreEqual(original, SystemSetupActions.ReadSettings(backup));
        Assert.AreEqual(updated, SystemSetupActions.ReadSettings(path));
        const string changed = "{\"feature_flags\":{\"acp-beta\":\"off\"}}";
        File.WriteAllText(path, changed);
        Assert.ThrowsExactly<IOException>(() => SystemSetupActions.WriteSettings(path, original, updated));
        Assert.AreEqual(changed, SystemSetupActions.ReadSettings(path));
    }
}
