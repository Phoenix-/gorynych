using System.Text.Json;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupZedEntriesTests
{
    [TestMethod]
    public void AddsEntriesWithoutChangingCommentsOrExistingEntry()
    {
        const string input = "{\r\n  // keep this\r\n  \"agent_servers\": {\r\n    \"Gorynych: Claude ACP\": { \"command\": \"custom\" }, // keep, comma\r\n  },\r\n  \"other\": true\r\n}";
        var plan = SetupZedEntries.Build(input, ["claude-acp", "codex-acp"], @"C:\Tools\Gorynych.Service.exe");
        CollectionAssert.AreEqual(new[] { "Gorynych: Claude ACP" }, plan.Existing.ToArray());
        CollectionAssert.AreEqual(new[] { "Gorynych: Codex ACP" }, plan.Added.ToArray());
        StringAssert.Contains(plan.Text, "// keep this"); StringAssert.Contains(plan.Text, "// keep, comma");
        StringAssert.Contains(plan.Text, "\"command\": \"custom\"");
        var entries = DoctorClients.ParseEntries(plan.Text);
        Assert.AreEqual("codex-acp", entries.Single(e => e.Name == "Gorynych: Codex ACP").Agent);
        var repeat = SetupZedEntries.Build(plan.Text, ["claude-acp", "codex-acp"], "ignored");
        Assert.AreEqual(plan.Text, repeat.Text); Assert.AreEqual(0, repeat.Added.Count);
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
    public void WritesBackupAndRefusesChangedFile()
    {
        var path = Path.Combine(TestDirs.New(), "settings.json");
        var original = "\uFEFF{ // original\n}\n";
        File.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(original));
        var updated = SetupZedEntries.Build(original, ["kimi"], "service").Text;
        var backup = SystemSetupActions.WriteSettings(path, original, updated);
        Assert.IsNotNull(backup); Assert.AreEqual(original, SystemSetupActions.ReadSettings(backup));
        Assert.AreEqual(updated, SystemSetupActions.ReadSettings(path));
        Assert.ThrowsExactly<IOException>(() => SystemSetupActions.WriteSettings(path, original, "{}"));
        Assert.AreEqual(updated, SystemSetupActions.ReadSettings(path));
    }
}
