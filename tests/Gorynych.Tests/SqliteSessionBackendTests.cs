using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteSessionBackendTests
{
    [TestMethod]
    public void IdenticalUpdateRetriesAnUnwrittenSessionChange()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), path);
        SessionStore Open() => new SessionStore(backend);
        var store = Open();
        store.Update("s", "kimi", record => record.Title = "old");
        var write = store.BeforeWriteForTests;
        store.BeforeWriteForTests = _ => throw new IOException("injected failure");
        store.Update("s", "kimi", record => record.Title = "new");
        Assert.AreEqual("new", store.Get("s")!.Title);
        Assert.AreEqual("old", Open().Get("s")!.Title);

        store.BeforeWriteForTests = write;
        store.Update("s", "kimi", record => record.Title = "new");
        Assert.AreEqual("new", Open().Get("s")!.Title);
    }
    [TestMethod]
    public void SourceGeneratedSessionRecordsUseRelaxedSqliteJson()
    {
        const string title = "\u0421\u0435\u0441\u0441\u0438\u044f";
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        var backend = SqliteSessionBackend.Import(db, path);
        new SessionStore(backend).Update("s", "kimi", record => record.Title = title, durable: true);
        using var connection = StorageDatabase.Open(db);
        StringAssert.Contains((string)StorageDatabase.Scalar(connection, "SELECT record_json FROM sessions WHERE session_id='s'")!, title);
        Assert.AreEqual(title, backend.ReadAll("s").Single().Title);
    }
    [TestMethod]
    public void SessionImportRechecksMarkerAfterPreparingOutsideWriteTransaction()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        File.WriteAllText(source, "[]");
        var backend = SqliteSessionBackend.Import(db, source, afterPrepare: () => SqliteSessionBackend.Import(db, source));
        Assert.AreEqual(0, backend.ReadAll().Count);
        Assert.IsTrue(File.Exists(source + ".migrated"));
    }
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow("sessions")]
    [DataRow("reports")]
    public async Task ServiceRefusesUncleanLegacyDataThenStartsAfterACleanExit(string domain)
    {
        var dir = TestDirs.New(); DataFolder.Claim(dir); var path = Path.Combine(dir, "sessions.json");
        var pipe = "sc" + Guid.NewGuid().ToString("N")[..16];
        if (domain == "sessions")
            LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "kimi", Title = "kept" });
        else
        {
            Directory.CreateDirectory(Path.Combine(dir, "reports"));
            path = Path.Combine(dir, "reports", "id-sequence.json");
            File.WriteAllText(path, """{"prefix":"0123456789abcdef","next":2}""");
        }
        var source = File.ReadAllText(path);
        const string mailboxJson = """{"next":0,"entries":[]}""";
        var mailbox = Path.Combine(dir, "mailbox.json"); File.WriteAllText(mailbox, mailboxJson);
        var database = Path.Combine(dir, "gorynych.db");
        using (var blocked = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!)
        {
            try
            {
                await blocked.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.AreEqual(2, blocked.ExitCode);
                StringAssert.Contains(await blocked.StandardError.ReadToEndAsync(), $"{domain}: SQLite migration deferred because the previous exit was not clean");
            }
            finally
            {
                if (!blocked.HasExited) { blocked.Kill(); await blocked.WaitForExitAsync(); }
            }
        }
        Assert.AreEqual(source, File.ReadAllText(path)); Assert.AreEqual(mailboxJson, File.ReadAllText(mailbox));
        Assert.IsFalse(File.Exists(database)); Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));

        SessionStorage.WriteCleanMarker(dir); // The prior service version shut down cleanly.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using (var ready = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(30)))
                Assert.IsNotNull(ready, "service opened its pipe");
            Assert.IsTrue(File.Exists(path + ".migrated"));
            Assert.IsTrue(File.Exists(mailbox + ".migrated"));
            Assert.IsTrue(SqliteSessionBackend.HasImportMarker(database));
            Assert.IsTrue(DomainImport.HasMarker(database, "reports"));
            Assert.AreEqual(0, await AcpBridge.ShutdownAsync(pipe));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(0, process.ExitCode);
            Assert.IsTrue(SessionStorage.HasCleanMarker(dir));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
        if (domain == "sessions") Assert.AreEqual("kept", SessionStorage.ReadForHost(dir, "s")!.Title);
    }

    [TestMethod]
    public void MissingCleanMarkerDefersUntilNextCleanStart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var logs = new List<string>();
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "fake", Title = "kept" });
        Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(dir, ["fake"], (_, _) => false, _ => "current", logs.Add, previousClean: false));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
        StringAssert.Contains(logs.Single(), "previous exit was not clean");
        SessionStorage.WriteCleanMarker(dir);
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "sessions.clean")));
        Assert.IsTrue(SessionStorage.HasCleanMarker(dir));
        SessionStorage.ConsumeCleanMarker(dir);
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));
        var migrated = SessionStorage.Open(dir, ["fake"], (_, _) => false, _ => "current", previousClean: true);
        Assert.AreEqual("kept", migrated.Get("s")!.Title);
        Assert.IsTrue(File.Exists(path + ".migrated"));
    }

    [TestMethod]
    public async Task FailedShutdownFlushDoesNotWriteCleanMarker()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var store = new SessionStore(TestDirs.StoragePath(path));
        var adapter = new ScriptedAdapter("fake", (_, _, _) => Task.FromResult<JsonNode?>(null));
        var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "test", SessionStoreFactory = () => store,
            SessionCleanExit = () => SessionStorage.WriteCleanMarker(dir)
        }, [adapter]);
        store.BeforeWriteForTests = _ => throw new IOException("injected failure");
        store.Update("s", "fake", r => r.Title = "pending");
        await conductor.DisposeAsync();
        Assert.IsFalse(File.Exists(Path.Combine(dir, "sessions.clean")));
        Assert.IsFalse(SessionStorage.HasCleanMarker(dir));
    }

    [TestMethod]
    public async Task CleanConductorShutdownFlushesSqliteAndWritesMarker()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var adapter = new ScriptedAdapter("fake", (_, _, _) => Task.FromResult<JsonNode?>(null));
        var options = new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "test",
            SessionStoreFactory = () => new SessionStore(Path.Combine(dir, "gorynych.db")),
            SessionCleanExit = () => SessionStorage.WriteCleanMarker(dir)
        };
        await using (var conductor = new Conductor(options, [adapter]))
            conductor.Store.Update("s", "fake", r => r.Title = "kept", durable: true);
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(SessionStorage.HasCleanMarker(dir));
        Assert.AreEqual("kept", new SessionStore(Path.Combine(dir, "gorynych.db")).Get("s")!.Title);
    }

    [TestMethod]
    public async Task ProcessExitAfterImportCommitIsRecovered()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "kimi", Title = "survived" });
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["--internal-session-import-exit", dir])
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(73, process.ExitCode);
            Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
            var backend = SqliteSessionBackend.Import(db, path);
            Assert.AreEqual("survived", backend.ReadAll().Single().Title);
            Assert.IsTrue(File.Exists(path + ".migrated"));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public void LiveHostSlotLockDefersImportUntilNextStart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var pipe = "sqlite-gate-" + Guid.NewGuid().ToString("N");
        const string slot = "aaaaaaaaaaaa.abcdef12";
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "kimi", HostOf = "old", HostSlot = slot });
        IDisposable held = OperatingSystem.IsWindows()
            ? new Mutex(false, Gorynych.Service.Hosts.HostNames.Mutex(pipe, "kimi", slot), Gorynych.Service.Hosts.HostNames.MutexOptions)
            : UnixFileLock.Acquire(dir, UnixFileLock.HostKey("kimi", slot), TimeSpan.Zero)!;
        using (held)
        {
            var log = new List<string>();
            Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(dir, ["kimi"], (a, s) => Gorynych.Service.Hosts.HostNames.IsHeld(pipe, a, s, dir), _ => "bbbbbbbbbbbb", log.Add, previousClean: true));
            Assert.AreEqual(1, log.Count); StringAssert.Contains(log[0], slot);
            Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
        }
        var store = SessionStorage.Open(dir, ["kimi"], (a, s) => Gorynych.Service.Hosts.HostNames.IsHeld(pipe, a, s, dir), _ => "bbbbbbbbbbbb", previousClean: true);
        Assert.IsNotNull(store.Get("s")); Assert.IsTrue(File.Exists(path + ".migrated"));
    }

    [TestMethod]
    public void DuplicateSessionIdsRollBackImportAndKeepSource()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        const string input = """[{"sessionId":"s","agent":"kimi"},{"sessionId":"s","agent":"codex"}]""";
        File.WriteAllText(path, input);
        Assert.ThrowsExactly<InvalidDataException>(() => SqliteSessionBackend.Import(db, path));
        Assert.IsFalse(SqliteSessionBackend.HasImportMarker(db));
        Assert.AreEqual(input, File.ReadAllText(path));
        Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.AreEqual(0, new SqliteSessionBackend(db).ReadAll().Count);
    }

    [TestMethod]
    public void DuplicateAssignmentIdsRollBackImportAndKeepSource()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        const string input = """[{"sessionId":"one","agent":"kimi","spawnAssignment":{"assignmentId":"same","status":"first"}},{"sessionId":"two","agent":"kimi","spawnAssignment":{"assignmentId":"same","status":"second"}}]""";
        File.WriteAllText(path, input);
        Assert.ThrowsExactly<InvalidDataException>(() => SqliteSessionBackend.Import(db, path));
        Assert.IsFalse(SqliteSessionBackend.HasImportMarker(db));
        Assert.AreEqual(input, File.ReadAllText(path));
        Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.AreEqual(0, new SqliteSessionBackend(db).ReadAll().Count);
    }

    [TestMethod]
    public void MalformedSourceDoesNotImportAndIsLogged()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        const string input = "[{\"sessionId\":";
        File.WriteAllText(path, input);
        var logs = new List<string>();
        Assert.Throws<JsonException>(() => SessionStorage.Open(dir, ["kimi"], (_, _) => false, _ => "current", logs.Add, previousClean: true));
        Assert.IsTrue(logs.Any(line => line.Contains("could not open or migrate storage", StringComparison.Ordinal)));
        Assert.IsFalse(SqliteSessionBackend.HasImportMarker(db));
        Assert.AreEqual(input, File.ReadAllText(path));
        Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.AreEqual(0, new SqliteSessionBackend(db).ReadAll().Count);
    }

    [TestMethod]
    public void UnknownHostProbeDefersMigration()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "kimi", Title = "kept" });
        var logs = new List<string>();
        Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(dir, ["kimi"], (_, _) => throw new IOException("probe unavailable"), _ => "current", logs.Add, previousClean: true));
        Assert.IsTrue(logs.Any(line => line.Contains("could not check host", StringComparison.Ordinal)));
        Assert.IsTrue(File.Exists(path));
        Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
    }

    [TestMethod]
    public void ImportsLegacyAssignmentWithoutAnOperationsMap()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        File.WriteAllText(path, """[{"sessionId":"child","agent":"kimi","spawnAssignment":{"assignmentId":"task","continuation":"obsolete"}}]""");
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), path);
        var assignment = backend.ReadAll().Single().SpawnAssignment!;
        Assert.AreEqual("task", (string?)assignment["assignmentId"]);
        Assert.IsFalse(assignment.ContainsKey("operations"));
        Assert.IsFalse(assignment.ContainsKey("continuation"));
    }

    [TestMethod]
    public void ImportsUtf8BomAndPreservesOriginalBackupBytes()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var bytes = new System.Text.UTF8Encoding(true).GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes("[{\"sessionId\":\"s\",\"agent\":\"fake\"}]")).ToArray();
        File.WriteAllBytes(path, bytes);
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), path);
        Assert.AreEqual("fake", backend.ReadAll().Single().Agent);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path + ".migrated"));
    }

    [TestMethod]
    public void CommitErrorIsReconciledBeforePublishingSpawn()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), path);
        var store = new SessionStore(backend);
        store.Update("child", "fake", r => r.ParentSessionId = "parent", durable: true);
        backend.AfterCommitForTests = () => throw new IOException("lost commit response");
        var committed = store.CommitSpawnAssignment("child", "assignment");
        Assert.AreEqual("assignment", committed.SpawnAssignmentId);
        Assert.IsNotNull(new SessionStore(backend).FindSpawnAssignment("assignment", "parent"));
    }

    [TestMethod]
    public void UnverifiableCommitStopsFurtherOperationsUntilRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        var backend = SqliteSessionBackend.Import(db, path);
        var store = new SessionStore(backend);
        store.Update("child", "fake", r => r.ParentSessionId = "parent", durable: true);
        backend.AfterCommitForTests = () => throw new IOException("lost commit response");
        backend.ReadMarkerForTests = () => throw new IOException("cannot reopen database");
        Assert.ThrowsExactly<IOException>(() => store.CommitSpawnAssignment("child", "assignment"));
        Assert.ThrowsExactly<IOException>(() => store.Get("child"));
        var called = false;
        Assert.ThrowsExactly<IOException>(() => store.ClaimSpawnContinuation("child", "parent", "assignment", "generation", () => called = true));
        Assert.IsFalse(called);
        var restarted = new SessionStore(new SqliteSessionBackend(db));
        Assert.IsNotNull(restarted.FindSpawnAssignment("assignment", "parent"));
    }

    [TestMethod]
    public async Task ConductorUsesMigratedStoreAndHostReadsItsChanges()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "fake", Title = "legacy" });
        var adapter = new ScriptedAdapter("fake", (_, _, _) => Task.FromResult<JsonNode?>(null));
        var options = new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "test",
            SessionStoreFactory = () => SessionStorage.Open(dir, ["fake"], (_, _) => false, _ => "current", previousClean: true)
        };
        await using (var conductor = new Conductor(options, [adapter]))
        {
            Assert.AreEqual("legacy", conductor.Store.Get("s")!.Title);
            conductor.Store.Update("s", "fake", r => r.Title = "live", durable: true);
            Assert.AreEqual("live", SessionStorage.ReadForHost(dir, "s")!.Title);
        }
        await using var restarted = new Conductor(options, [adapter]);
        Assert.AreEqual("live", restarted.Store.Get("s")!.Title);
    }

    [TestMethod]
    public void FailedImportBeforeCommitLeavesSourceAndNoPartialRows()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "fake", Title = "kept" });
        Assert.ThrowsExactly<IOException>(() => SqliteSessionBackend.Import(db, path, beforeCommit: () => throw new IOException("fault")));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.IsFalse(SqliteSessionBackend.HasImportMarker(db));
        Assert.AreEqual(0, new SqliteSessionBackend(db).ReadAll().Count);
        Assert.AreEqual("kept", SqliteSessionBackend.Import(db, path).ReadAll().Single().Title);
    }

    [TestMethod]
    public void FailedSqliteWriteStaysDirtyAndNextWritePersistsBothSessions()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), path);
        var store = new SessionStore(backend);
        store.Update("a", "fake", r => r.Title = "first", durable: true);
        var write = store.BeforeWriteForTests;
        store.BeforeWriteForTests = _ => throw new IOException("injected failure");
        store.Update("a", "fake", r => r.Title = "pending");
        Assert.ThrowsExactly<IOException>(() => store.Update("a", "fake", r => r.Draft = true, durable: true));
        Assert.AreEqual("first", new SessionStore(backend).Get("a")!.Title);
        store.BeforeWriteForTests = write;
        store.Update("b", "fake", r => r.Title = "other", durable: true);
        var recovered = new SessionStore(backend);
        Assert.AreEqual("pending", recovered.Get("a")!.Title);
        Assert.IsTrue(recovered.Get("a")!.Draft);
        Assert.AreEqual("other", recovered.Get("b")!.Title);
    }

    [TestMethod]
    public void HostRefusesLegacySessionsAndReadsCommittedRecords()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "sessions.json");
        LegacyStorageFixture.Sessions(path, new SessionRecord { SessionId = "s", Agent = "fake", Title = "kept" });
        Assert.ThrowsExactly<IOException>(() => SessionStorage.ReadForHost(dir, "s"));
        _ = SessionStorage.Open(dir, ["fake"], (_, _) => false, _ => "current", previousClean: true);
        var record = SessionStorage.ReadForHost(dir, "s");
        Assert.AreEqual("kept", record!.Title);
    }


    [TestMethod]
    public void TouchDoesNotWaitForSqliteWriterAndFlushKeepsLatestStamp()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json");
        var backend = SqliteSessionBackend.Import(Path.Combine(dir, "gorynych.db"), source);
        long ticks = 0;
        var store = new SessionStore(backend) { Ticks = () => ticks };
        store.Update("s", "fake", _ => { }, durable: true);
        using var started = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        store.BeforeWriteForTests = _ => { started.Set(); Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10))); };
        try
        {
            ticks = 2000;
            var touch = Task.Run(() => store.Touch("s"));
            Assert.IsTrue(touch.Wait(TimeSpan.FromSeconds(3)), "Touch must not wait for SQLite");
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(3)));
            ticks = 4000; store.Touch("s");
        }
        finally { release.Set(); }
        store.BeforeWriteForTests = null;
        store.Flush();
        Assert.AreEqual(store.Get("s")!.UpdatedAt, new SessionStore(backend).Get("s")!.UpdatedAt);
    }

    [TestMethod]
    public void DefersOldHostAndImportsOnNextStart()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json");
        LegacyStorageFixture.Sessions(source, new SessionRecord { SessionId = "child", Agent = "fake", Title = "legacy", HostOf = "old-host", HostSlot = "old.0123" });
        var logs = new List<string>();
        Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(dir, ["fake"], (adapter, slot) => slot == "old.0123", _ => "new", logs.Add, previousClean: true));
        Assert.IsTrue(File.Exists(source)); Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
        StringAssert.Contains(logs.Single(), "old.0123");
        var migrated = SessionStorage.Open(dir, ["fake"], (_, _) => false, _ => "new", logs.Add, previousClean: true);
        Assert.AreEqual("legacy", migrated.Get("child")!.Title);
        Assert.IsTrue(File.Exists(source + ".migrated")); Assert.IsFalse(File.Exists(source));
        migrated.Update("child", "fake", r => r.Title = "SQLite", durable: true);
        Assert.AreEqual("SQLite", SessionStorage.ReadForHost(dir, "child")!.Title);
    }

    [TestMethod]
    public void EmptyLegacySlotIsCheckedEvenWithoutSessionHostMetadata()
    {
        var dir = TestDirs.New(); var logs = new List<string>();
        LegacyStorageFixture.Sessions(Path.Combine(dir, "sessions.json"));
        Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(dir, ["fake"], (_, slot) => slot == "", _ => "new", logs.Add, previousClean: true));
        Assert.AreEqual(1, logs.Count); Assert.IsFalse(File.Exists(Path.Combine(dir, "gorynych.db")));
    }

    [TestMethod]
    public void SessionStateMachinePersistsAssignmentsAndRetainsOnly64Receipts()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        var backend = SqliteSessionBackend.Import(db, source);
        var store = new SessionStore(backend);
        store.Update("child", "fake", r => { r.ParentSessionId = "parent"; r.Draft = true; }, durable: true);
        store.CommitSpawnAssignment("child", "assignment");
        var generation = (string)store.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        for (var i = 0; i < 66; i++)
            store.TransitionSpawnAssignment("child", "assignment", "child", i + 1, "op" + i,
                i % 2 == 0 ? "blocked" : "open", i % 2 == 0 ? "waiting" : "", generation: generation);
        var reopened = new SessionStore(backend);
        Assert.AreEqual("open", (string?)reopened.FindSpawnAssignment("assignment", "parent")!["status"]);
        var operations = reopened.Get("child")!.SpawnAssignment!["operations"]!.AsObject();
        Assert.AreEqual(64, operations.Count); Assert.IsFalse(operations.ContainsKey("op0"));
        Assert.IsNotNull(reopened.RetrySpawnTransition("child", "assignment", "child", 66, "op65", "open", "", null, generation));
        reopened.Remove("child");
        Assert.IsTrue(new SessionStore(backend).Get("child")!.Deleted);
    }

    [TestMethod]
    public void ImportsOnceAndFinishesRenameAfterCommitFailure()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        var original = new SessionStore(Path.Combine(TestDirs.New(), "gorynych.db"));
        original.Update("child", "fake", r => r.ParentSessionId = "parent", durable: true);
        original.CommitSpawnAssignment("child", "assignment");
        var generation = (string)original.FindSpawnAssignment("assignment", "parent")!["generation"]!;
        original.TransitionSpawnAssignment("child", "assignment", "parent", 1, "op", "completed", "ok", generation: generation);
        LegacyStorageFixture.Sessions(source, original.All().ToArray());
        Assert.ThrowsExactly<IOException>(() => SqliteSessionBackend.Import(db, source, () => throw new IOException("crash")));
        Assert.IsTrue(File.Exists(source)); Assert.IsFalse(File.Exists(source + ".migrated"));
        var backend = SqliteSessionBackend.Import(db, source);
        Assert.IsFalse(File.Exists(source)); Assert.IsTrue(File.Exists(source + ".migrated"));
        var item = backend.ReadAll().Single();
        Assert.AreEqual("fake", item.Agent);
        Assert.AreEqual("completed", (string?)item.SpawnAssignment?["status"]);
        Assert.IsNotNull(item.SpawnAssignment?["operations"]?["op"]);
        item.Title = "After import"; backend.Write([item], []);
        Assert.AreEqual("After import", SqliteSessionBackend.Import(db, source).ReadAll().Single().Title);
    }

    [TestMethod]
    public void ChangedSourceIsNeverOverwrittenAfterCommit()
    {
        var dir = TestDirs.New(); var source = Path.Combine(dir, "sessions.json"); var db = Path.Combine(dir, "gorynych.db");
        File.WriteAllText(source, "[]");
        Assert.ThrowsExactly<IOException>(() => SqliteSessionBackend.Import(db, source, () => throw new IOException("crash")));
        File.WriteAllText(source, "[{}]");
        Assert.ThrowsExactly<IOException>(() => SqliteSessionBackend.Import(db, source));
        Assert.AreEqual("[{}]", File.ReadAllText(source)); Assert.IsFalse(File.Exists(source + ".migrated"));
    }
}
