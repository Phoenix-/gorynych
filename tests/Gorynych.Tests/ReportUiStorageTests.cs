using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ReportUiStorageTests
{
    static ReportStore OpenReports(string dir, bool clean = true, Func<string, string, bool>? alive = null,
        Action? before = null, Action? after = null, Action<string>? log = null) =>
        ReportStorage.Open(dir, new SessionStore(Path.Combine(dir, "sessions.json")), ["fake"],
            alive ?? ((_, _) => false), _ => "current", clean, log, before, after);

    [TestMethod]
    public void ReportsImportPreservesDataAndSequenceAcrossCrash()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "reports");
        var old = new ReportStore(path);
        var id = old.Reserve(new ReportIdentity("turn", "child", "parent", ReportCause.Native)).ReportId;
        using (var capture = old.OpenCapture(id)) { capture.Append("body"); capture.Seal("ended"); old.Commit(id, capture); }
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, before: () => throw new IOException("before")));
        Assert.IsTrue(File.Exists(Path.Combine(path, "reports.json")));
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, after: () => throw new IOException("after")));
        var imported = OpenReports(dir);
        Assert.AreEqual("body", imported.Read(id, "parent").Text);
        Assert.IsTrue(File.Exists(Path.Combine(path, "reports.json.migrated")));
        Assert.IsTrue(File.Exists(Path.Combine(path, "id-sequence.json.migrated")));
        var next = imported.Reserve(new ReportIdentity("next", "child", "parent", ReportCause.Native)).ReportId;
        Assert.IsTrue(ReportStore.TryCompareReportOrder(id, next, out var order) && order < 0);
    }

    [TestMethod]
    public void ReportsGateDefersOnUncleanAliveOrUnknownHost()
    {
        var dir = TestDirs.New(); var log = new List<string>();
        _ = OpenReports(dir, clean: false, log: log.Add);
        _ = OpenReports(dir, alive: (_, _) => true, log: log.Add);
        _ = OpenReports(dir, alive: (_, _) => throw new IOException("unknown"), log: log.Add);
        Assert.IsFalse(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
        Assert.AreEqual(3, log.Count);
        _ = OpenReports(dir);
        Assert.IsTrue(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UiImportHandlesLegacyAndV2Crash(bool v2)
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "ui-metadata.json");
        File.WriteAllText(path, """{"projects":{"p":{"g":"Group"}},"sessions":{}}""");
        if (v2) _ = new UiMetadataStore(path);
        Assert.ThrowsExactly<IOException>(() => UiMetadataStorage.Open(dir, beforeCommit: () => throw new IOException("before")));
        Assert.IsTrue(File.Exists(v2 ? path + ".v2" : path));
        Assert.ThrowsExactly<IOException>(() => UiMetadataStorage.Open(dir, afterCommit: () => throw new IOException("after")));
        var ui = UiMetadataStorage.Open(dir);
        Assert.AreEqual(1, ui.List("p").Count);
        Assert.IsNotNull(ui.ResolveLegacyGroup("p", "g"));
        Assert.IsTrue(File.Exists(path + ".migrated"));
        if (v2) Assert.IsTrue(File.Exists(path + ".v2.migrated"));
    }

    [TestMethod]
    public void MalformedImportsLeaveSourcesAndMarkersUntouched()
    {
        var dir = TestDirs.New(); var ui = Path.Combine(dir, "ui-metadata.json"); File.WriteAllText(ui, "{");
        Assert.Throws<System.Text.Json.JsonException>(() => UiMetadataStorage.Open(dir));
        Assert.IsTrue(File.Exists(ui)); Assert.IsFalse(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "ui-metadata"));
        var reports = Path.Combine(dir, "reports"); Directory.CreateDirectory(reports);
        File.WriteAllText(Path.Combine(reports, "reports.json"), "{");
        Assert.Throws<System.Text.Json.JsonException>(() => OpenReports(dir));
        Assert.IsTrue(File.Exists(Path.Combine(reports, "reports.json")));
        Assert.IsFalse(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
    }

    [TestMethod]
    public void ImportRefusesDuplicateReportRowsWithoutRenaming()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "reports"); var old = new ReportStore(path);
        _ = old.Reserve(new ReportIdentity("duplicate", "child", "parent", ReportCause.Native));
        var manifest = Path.Combine(path, "reports.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        var entries = root["entries"]!.AsArray(); entries.Add(entries[0]!.DeepClone()); File.WriteAllText(manifest, root.ToJsonString());
        Assert.ThrowsExactly<InvalidDataException>(() => OpenReports(dir));
        Assert.IsTrue(File.Exists(manifest)); Assert.IsFalse(File.Exists(manifest + ".migrated"));
        Assert.IsFalse(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
    }

    [TestMethod]
    public void ImportCompletesPartialRenameButRefusesChangedSource()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "reports"); var old = new ReportStore(path);
        _ = old.Reserve(new ReportIdentity("partial", "child", "parent", ReportCause.Native));
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, after: () => throw new IOException("crash")));
        var manifest = Path.Combine(path, "reports.json"); var sequence = Path.Combine(path, "id-sequence.json");
        File.Move(manifest, manifest + ".migrated");
        var original = File.ReadAllText(sequence); File.WriteAllText(sequence, "changed");
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir));
        Assert.IsFalse(File.Exists(sequence + ".migrated"));
        File.WriteAllText(sequence, original);
        _ = OpenReports(dir);
        Assert.IsTrue(File.Exists(sequence + ".migrated"));
    }

    [TestMethod]
    public async Task HostProducerLeaseDefersCutover()
    {
        var dir = TestDirs.New(); var reports = Path.Combine(dir, "reports"); Directory.CreateDirectory(reports);
        var db = Path.Combine(dir, "gorynych.db");
        using var host = ReportHostProbe.Start("sqlite-report-producer", reports, db);
        var id = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)); Assert.IsNotNull(id);
        var log = new List<string>(); _ = OpenReports(dir, log: log.Add);
        Assert.IsFalse(DomainImport.HasMarker(db, "reports")); Assert.IsTrue(log.Any(x => x.Contains("producer lease")));
        await host.StandardInput.WriteLineAsync("finish"); await host.StandardInput.FlushAsync();
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, host.ExitCode, await host.StandardError.ReadToEndAsync());
        Assert.AreEqual("cross-process report", OpenReports(dir).Read(id, "parent").Text);
    }

    [TestMethod]
    public async Task ExistingHostSwitchesToSqliteAfterCutover()
    {
        var dir = TestDirs.New(); var reports = Path.Combine(dir, "reports"); Directory.CreateDirectory(reports);
        var db = Path.Combine(dir, "gorynych.db");
        using var host = ReportHostProbe.Start("sqlite-report-cutover", reports, db);
        var id = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)); Assert.IsNotNull(id);
        var conductor = OpenReports(dir); Assert.IsTrue(DomainImport.HasMarker(db, "reports"));
        await host.StandardInput.WriteLineAsync("continue"); await host.StandardInput.FlushAsync();
        Assert.AreEqual("committed", await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, host.ExitCode, await host.StandardError.ReadToEndAsync());
        Assert.AreEqual("after cutover", conductor.Read(id, "parent").Text);
        Assert.IsFalse(File.Exists(Path.Combine(reports, "reports.json")));
    }

    [TestMethod]
    [DataRow("before")]
    [DataRow("after")]
    public async Task ReportImportRecoversFromProcessExit(string point)
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "reports");
        var legacy = new ReportStore(path);
        var id = legacy.Reserve(new ReportIdentity("crash", "child", "parent", ReportCause.Native)).ReportId;
        using (var host = ReportHostProbe.Start("sqlite-report-import-exit", dir, point))
        {
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(78, host.ExitCode, await host.StandardError.ReadToEndAsync());
        }
        Assert.AreEqual(point == "after", DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
        Assert.IsTrue(File.Exists(Path.Combine(path, "reports.json")));
        Assert.AreEqual(id, OpenReports(dir).GetReport(id).ReportId);
        Assert.IsTrue(File.Exists(Path.Combine(path, "reports.json.migrated")));
    }
}
