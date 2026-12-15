using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ReportUiStorageTests
{
    static ReportStore OpenReports(string dir, bool clean = true, Func<string, string, bool>? alive = null,
        Action? before = null, Action? after = null, Action<string>? log = null) =>
        ReportStorage.Open(dir, () => [], ["fake"],
            alive ?? ((_, _) => false), _ => "current", clean, log, before, after);

    [TestMethod]
    public void ReportsImportPreservesDataAndSequenceAcrossCrash()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "reports");
        var old = new ReportStore(path);
        var id = old.Reserve(new ReportIdentity("turn", "child", "parent", ReportCause.Native)).ReportId;
        using (var capture = old.OpenCapture(id)) { capture.Append("body"); capture.Seal("ended"); old.Commit(id, capture); }
        LegacyStorageFixture.Reports(path, old);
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
        var path = Path.Combine(dir, "reports"); Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "id-sequence.json"), """{"prefix":"0123456789abcdef","next":2}""");
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, clean: false, log: log.Add));
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, alive: (_, _) => true, log: log.Add));
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, alive: (_, _) => throw new IOException("unknown"), log: log.Add));
        Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
        Assert.IsFalse(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
        Assert.AreEqual(3, log.Count);
        _ = OpenReports(dir);
        Assert.IsTrue(DomainImport.HasMarker(Path.Combine(dir, "gorynych.db"), "reports"));
    }

    [TestMethod]
    public void ReportsGateChecksThePreviousExitAfterSessionsCutOverEvenWithoutReportFiles()
    {
        var dir = TestDirs.New();
        var db = Path.Combine(dir, "gorynych.db");
        _ = SessionStorage.Import(dir);
        Assert.ThrowsExactly<IOException>(() => OpenReports(dir, clean: false));
        Assert.IsFalse(DomainImport.HasMarker(db, "reports"));
        Assert.IsFalse(Directory.Exists(Path.Combine(dir, "reports")));
        _ = OpenReports(dir);
        Assert.IsTrue(DomainImport.HasMarker(db, "reports"));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ServiceRefusesAnUncleanPartialCutoverWithoutSessionOrReportFiles()
    {
        var dir = TestDirs.New();
        DataFolder.Claim(dir);
        _ = MailboxStorage.Open(dir);
        _ = UiMetadataStorage.Open(dir);
        var db = Path.Combine(dir, "gorynych.db");
        CollectionAssert.AreEquivalent(new[] { "mailbox", "ui-metadata" }, DomainImport.ReadMarkers(db).ToArray());
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));

        var pipe = "pc" + Guid.NewGuid().ToString("N")[..16];
        using var service = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
        try
        {
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(2, service.ExitCode);
            StringAssert.Contains(await service.StandardError.ReadToEndAsync(), "reports: SQLite migration deferred because the previous exit was not clean");
        }
        finally
        {
            if (!service.HasExited) { service.Kill(); await service.WaitForExitAsync(); }
        }
        CollectionAssert.AreEquivalent(new[] { "mailbox", "ui-metadata" }, DomainImport.ReadMarkers(db).ToArray());
        Assert.IsFalse(Directory.Exists(Path.Combine(dir, "reports")));
    }

    [TestMethod]
    [DataRow("mailbox.json")]
    [DataRow("ui-metadata.json.v2.migrated")]
    public void ReportsGateChecksEmptyLegacySlotsWhenAnotherDomainHasSources(string source)
    {
        var dir = TestDirs.New();
        File.WriteAllText(Path.Combine(dir, source), "{}");
        var error = Assert.ThrowsExactly<IOException>(() => OpenReports(dir, alive: (adapter, slot) => adapter == "fake" && slot == ""));
        StringAssert.Contains(error.Message, "old host fake slot '' is still alive");
        Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UiImportHandlesLegacyAndV2Crash(bool v2)
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "ui-metadata.json");
        File.WriteAllText(path, """{"projects":{"p":{"g":"Group"}},"sessions":{}}""");
        if (v2) File.WriteAllText(path + ".v2", """
            {"version":2,"migrationAliasesCaptured":true,"sessions":{},"groups":{"g":{"name":"Group","instanceId":"id","order":0}},
             "legacyGroups":{"p":{"g":{"groupId":"g","instanceId":"id","migration":true}}}}
            """);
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
        LegacyStorageFixture.Reports(path, old);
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
        LegacyStorageFixture.Reports(path, old);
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostProducerLeaseDefersCutover(bool legacy)
    {
        var dir = TestDirs.New(); var reports = Path.Combine(dir, "reports"); Directory.CreateDirectory(reports);
        var db = Path.Combine(dir, "gorynych.db");
        if (legacy)
            File.WriteAllText(Path.Combine(reports, "id-sequence.json"), """{"prefix":"0123456789abcdef","next":2}""");
        using var host = ReportHostProbe.Start("hold-report-producer-lease", Path.Combine(reports, "producer-slot-0000.lock"));
        Assert.AreEqual("held", await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        var log = new List<string>(); Assert.ThrowsExactly<IOException>(() => OpenReports(dir, log: log.Add));
        Assert.IsFalse(DomainImport.HasMarker(db, "reports")); Assert.IsTrue(log.Any(x => x.Contains("producer lease")));
        await host.StandardInput.WriteLineAsync("finish"); await host.StandardInput.FlushAsync();
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, host.ExitCode, await host.StandardError.ReadToEndAsync());
        _ = OpenReports(dir);
        Assert.IsTrue(DomainImport.HasMarker(db, "reports"));
    }

    [TestMethod]
    public async Task HostAndConductorPublishThroughOneSqliteIndex()
    {
        var dir = TestDirs.New(); var reports = Path.Combine(dir, "reports"); Directory.CreateDirectory(reports);
        var db = Path.Combine(dir, "gorynych.db");
        var conductor = OpenReports(dir); Assert.IsTrue(DomainImport.HasMarker(db, "reports"));
        using var host = ReportHostProbe.Start("sqlite-report-producer", reports, db);
        var id = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)); Assert.IsNotNull(id);
        Assert.AreEqual("reserved", conductor.GetReport(id).Status);
        await host.StandardInput.WriteLineAsync("continue"); await host.StandardInput.FlushAsync();
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, host.ExitCode, await host.StandardError.ReadToEndAsync());
        Assert.AreEqual("cross-process report", conductor.Read(id, "parent").Text);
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
        LegacyStorageFixture.Reports(path, legacy);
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

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow("before")]
    [DataRow("after")]
    public async Task FreshStartupRecoversFromProcessExitWithoutCleanMarker(string point)
    {
        var dir = TestDirs.New();
        DataFolder.Claim(dir);
        var db = Path.Combine(dir, "gorynych.db");
        var domains = new[] { "sessions", "mailbox", "reports", "ui-metadata" };
        using (var probe = ReportHostProbe.Start("sqlite-report-import-exit", dir, point))
        {
            try
            {
                await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.AreEqual(78, probe.ExitCode, await probe.StandardError.ReadToEndAsync());
            }
            finally
            {
                if (!probe.HasExited) { probe.Kill(); await probe.WaitForExitAsync(); }
            }
        }
        CollectionAssert.AreEquivalent(point == "after" ? domains : [], DomainImport.ReadMarkers(db).ToArray());
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));

        var pipe = "fi" + Guid.NewGuid().ToString("N")[..16];
        using var service = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using (var ready = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(30)))
                Assert.IsNotNull(ready, "service opened its pipe without a clean marker");
            CollectionAssert.AreEquivalent(domains, DomainImport.ReadMarkers(db).ToArray());
            Assert.AreEqual(0, await AcpBridge.ShutdownAsync(pipe));
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(0, service.ExitCode);
        }
        finally
        {
            if (!service.HasExited) { service.Kill(); await service.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public void FreshStartupRefusesExistingStateWithoutImportMarkers()
    {
        var dir = TestDirs.New();
        var db = Path.Combine(dir, "gorynych.db");
        _ = new MailboxStore(db).Accept("one", "sender", "recipient", "kept");
        var error = Assert.ThrowsExactly<InvalidDataException>(() => OpenReports(dir, clean: false));
        StringAssert.Contains(error.Message, "already contains SQLite state");
        Assert.AreEqual(0, DomainImport.ReadMarkers(db).Count);
        Assert.IsNotNull(new MailboxStore(db).Find("one"));
    }
}
