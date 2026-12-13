using System.Text;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteMailboxBackendTests
{
    [TestMethod]
    public void WritesUnescapedCyrillicAndKeepsExistingEscapedRowsReadable()
    {
        const string message = "\u041f\u0440\u0438\u0432\u0435\u0442";
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var box = new MailboxStore(path, sqliteDatabase: db);
        var old = box.Accept("old", "a", "b", message);
        var escaped = old.ToJsonString();
        StringAssert.Contains(escaped, @"\u041F");
        using (var connection = StorageDatabase.Open(db))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE mailbox_entries SET payload_json=$json,logical_bytes=$bytes WHERE message_id='old'";
            command.Parameters.AddWithValue("$json", escaped);
            command.Parameters.AddWithValue("$bytes", Encoding.UTF8.GetByteCount(escaped));
            command.ExecuteNonQuery();
        }

        box = new MailboxStore(path, sqliteDatabase: db);
        var oldRow = box.Find("old")!;
        Assert.AreEqual(message, (string?)oldRow["text"]);
        box.SqliteForTests!.BeforeCommitForTests = () => Assert.Fail("Releasing an unclaimed message must not commit");
        box.ReleaseSteerBatch([oldRow]);
        box.SqliteForTests.BeforeCommitForTests = null;
        box.Accept("new", "a", "b", message);

        using var check = StorageDatabase.Open(db);
        Assert.AreEqual(escaped, StorageDatabase.Scalar(check, "SELECT payload_json FROM mailbox_entries WHERE message_id='old'"));
        var raw = (string)StorageDatabase.Scalar(check, "SELECT payload_json FROM mailbox_entries WHERE message_id='new'")!;
        StringAssert.Contains(raw, message);
        Assert.AreEqual((long)Encoding.UTF8.GetByteCount(raw), StorageDatabase.Scalar(check, "SELECT logical_bytes FROM mailbox_entries WHERE message_id='new'"));
        Assert.AreEqual(message, (string?)new MailboxStore(path, sqliteDatabase: db).Find("new")!["text"]);
    }
    [TestMethod]
    public void ReadCheckIndexTracksCommitFailureSettlementAndRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var box = new MailboxStore(path, sqliteDatabase: db);
        box.Accept("one", "a", "b", "first", delivery: "steer");
        var batch = box.SteerCandidates("b"); Assert.IsTrue(box.ClaimSteerBatch(batch));
        box.MarkSteerBatchDelivered(batch, "b", new("prompt", "host", "position"));
        box = new MailboxStore(path, sqliteDatabase: db);
        Assert.AreEqual("one", (string?)box.PendingSteerReadChecks().Single()["id"]);
        box.SqliteForTests!.BeforeCommitForTests = () => throw new IOException("fault");
        Assert.ThrowsExactly<IOException>(() => box.SettleSteerReadCheck("b", "one", false));
        Assert.AreEqual(1, box.PendingSteerReadChecks().Count);
        box.SqliteForTests.BeforeCommitForTests = null;
        box.SettleSteerReadCheck("b", "one", false);
        Assert.AreEqual(0, box.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, new MailboxStore(path, sqliteDatabase: db).PendingSteerReadChecks().Count);
    }
    [TestMethod]
    [DataRow("before")]
    [DataRow("after")]
    public async Task ProcessExitDuringImportIsRecovered(string phase)
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json");
        new MailboxStore(path).Accept("one", "a", "b", "kept");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["--internal-mailbox-import-exit", dir, phase])
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(73, process.ExitCode);
            Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
            var store = MailboxStorage.Open(dir);
            Assert.AreEqual("kept", (string?)store.Find("one")!["text"]);
            Assert.IsFalse(File.Exists(path)); Assert.IsTrue(File.Exists(path + ".migrated"));
        }
        finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public void MapChangesKeepOriginalValuesUntilPublication()
    {
        var source = new System.Text.Json.Nodes.JsonObject { ["one"] = new System.Text.Json.Nodes.JsonObject { ["state"] = "before" }, ["two"] = true };
        var changes = new MailboxMapChanges(source, legacy: false);
        changes["one"]!["state"] = "after"; changes.Remove("two");
        Assert.AreEqual("before", (string?)source["one"]!["state"]); Assert.IsTrue(source.ContainsKey("two"));
        var (before, after) = changes.Delta();
        Assert.AreEqual("before", (string?)before["one"]!["state"]); Assert.AreEqual("after", (string?)after["one"]!["state"]);
        changes.Publish(); Assert.AreEqual("after", (string?)source["one"]!["state"]); Assert.IsFalse(source.ContainsKey("two"));
    }
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task ServiceImportsMailboxAndRetainsPendingMessage()
    {
        var dir = TestDirs.New(); DataFolder.Claim(dir);
        var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var pipe = "mb" + Guid.NewGuid().ToString("N")[..16];
        new MailboxStore(path).Accept("one", "sender", "outside:target", "Привет");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using (var ready = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(30)))
                Assert.IsNotNull(ready, "service opened its pipe");
            Assert.IsFalse(File.Exists(path)); Assert.IsTrue(File.Exists(path + ".migrated"));
            var migrated = new MailboxStore(path, sqliteDatabase: db);
            Assert.AreEqual("Привет", (string?)migrated.Find("one")!["text"]);
            Assert.AreEqual(1, migrated.Read("outside:target", 0, 10, pendingOnly: true).Count);
            Assert.AreEqual(0, await AcpBridge.ShutdownAsync(pipe));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(0, process.ExitCode);
        }
        finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public void LogicalByteLimitEvictsOnlyTerminalAndRefusesPending()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db) { SqliteByteCapacityForTests = 650 };
        store.Accept("first", "a", "b", new string('x', 400));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("blocked", "a", "b", new string('x', 400)));
        Assert.IsNotNull(store.Find("first"));
        store.MarkDelivered("first", "b");
        store.Accept("second", "a", "b", new string('x', 400));
        Assert.IsNull(store.Find("first")); Assert.IsNotNull(store.Find("second"));
        Assert.AreEqual(1L, store.TrimmedThrough);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Accept("third", "a", "b", new string('x', 400)));
        var reopened = new MailboxStore(path, sqliteDatabase: db);
        Assert.IsNull(reopened.Find("first")); Assert.IsNotNull(reopened.Find("second"));
    }

    [TestMethod]
    public void MachineAdmissionHonorsLogicalByteLimit()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db) { SqliteByteCapacityForTests = 800 };
        var origin = new System.Text.Json.Nodes.JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["machine"] = "peer" };
        var first = store.AcceptMachine("peer", "one", "b", new string('x', 400), origin);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.AcceptMachine("peer", "two", "b", new string('x', 400), origin));
        Assert.IsNotNull(store.Find(first));
        store.MarkDelivered(first, "b");
        var second = store.AcceptMachine("peer", "two", "b", new string('x', 400), origin);
        Assert.IsNull(store.Find(first)); Assert.IsNotNull(store.Find(second));
    }

    [TestMethod]
    public void MachineReceiptAndRouteIndexesSurviveRestartAndExpire()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db"); var clock = new ManualTime();
        var origin = new System.Text.Json.Nodes.JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["machine"] = "peer" };
        var store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.MachineReceiptCapacityForTests = 1;
        var first = store.AcceptMachine("peer", "one", "b", "first", origin);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.AcceptMachine("peer", "two", "b", "next", origin));
        store.ReserveMachineOutbound("route", "peer", "a", "b", "question", origin);
        store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.MachineReceiptCapacityForTests = 1;
        Assert.AreEqual(first, store.AcceptMachine("peer", "one", "b", "first", origin));
        clock.Advance(TimeSpan.FromHours(25));
        var second = store.AcceptMachine("peer", "two", "b", "next", origin);
        Assert.AreNotEqual(first, second);
        store.ReserveMachineOutbound("new-route", "peer", "a", "b", "new", origin);
        Assert.IsFalse(store.IsMachineReplyRoute("peer", "route", "a", "b"));
        Assert.IsTrue(store.IsMachineReplyRoute("peer", "new-route", "a", "b"));
    }

    [TestMethod]
    public void AgeEvictionPreservesPendingEntriesAcrossRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db"); var clock = new ManualTime();
        var store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("old", "a", "b", "terminal"); store.MarkDelivered("old", "b");
        store.Accept("pending", "a", "b", "still pending");
        clock.Advance(TimeSpan.FromDays(91));
        store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.PruneSqliteHistory();
        Assert.IsNull(store.Find("old")); Assert.IsNotNull(store.Find("pending"));
        Assert.AreEqual(1L, store.TrimmedThrough);
        var reopened = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        Assert.IsNull(reopened.Find("old")); Assert.IsNotNull(reopened.Find("pending"));
    }

    [TestMethod]
    public void CompactedEvictionIndexesKeepLiveEntriesAndWatermark()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, capacity: 1, sqliteDatabase: db) { SqliteTombstoneSlackForTests = 0 };
        for (var i = 0; i < 10; i++) { var id = "m" + i; store.Accept(id, "a", "b", "x"); store.MarkDelivered(id, "b"); }
        Assert.AreEqual(9L, store.TrimmedThrough); Assert.AreEqual("m9", (string?)store.Read("b", 0, 10).Single()["id"]);
        Assert.AreEqual("m9", (string?)new MailboxStore(path, capacity: 1, sqliteDatabase: db).Read("b", 0, 10).Single()["id"]);
    }

    [TestMethod]
    public void AgeEvictionDoesNotDiscardPinnedReadCheck()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db"); var clock = new ManualTime();
        var store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("steer", "a", "b", "message", delivery: "steer");
        var batch = store.SteerCandidates("b"); Assert.IsTrue(store.ClaimSteerBatch(batch));
        store.MarkSteerBatchDelivered(batch, "b", new("prompt", "host", "position"));
        clock.Advance(TimeSpan.FromDays(91));
        store = new MailboxStore(path, clock: clock, sqliteDatabase: db);
        store.Accept("new", "a", "b", "new");
        Assert.IsNotNull(store.Find("steer")); Assert.AreEqual(1, store.PendingSteerReadChecks().Count);
        store.SettleSteerReadCheck("b", "steer", null); store.PruneSqliteHistory();
        Assert.IsNotNull(store.Find("steer"), "terminal history starts when the read check is resolved");
        clock.Advance(TimeSpan.FromDays(91)); store.PruneSqliteHistory();
        Assert.IsNull(store.Find("steer")); Assert.IsNotNull(store.Find("new"));
    }

    [TestMethod]
    public void PeerSettlementAndPinReleaseSurviveRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db);
        var item = store.Accept("trigger", "sender", "worker", "question");
        var turn = new PeerTurnIdentity("trigger", (long)item["sequence"]!, "sender", "worker", "prompt");
        Assert.IsTrue(store.TryMarkStarted("trigger", "worker", turn.Sequence, turn)); store.MarkDelivered("trigger", "worker");
        var report = Guid.NewGuid().ToString("N");
        var result = store.SettlePeerTurn(turn, "ended", "answer", reportId: report, producerEvidenceComplete: true);
        Assert.AreEqual("automatic_reply_accepted", (string?)result["state"]);
        store = new MailboxStore(path, sqliteDatabase: db);
        var incarnation = (string)store.Find("trigger")!["peerTurn"]!["mailboxIncarnation"]!;
        Assert.IsTrue(store.AcknowledgePeerRetained(turn, report, incarnation));
        store = new MailboxStore(path, sqliteDatabase: db);
        Assert.IsTrue(store.AcknowledgePeerRetained(turn, report, incarnation));
        Assert.AreEqual("answer", (string?)store.Read("sender", 0, 10).Single()["text"]);
    }

    [TestMethod]
    public void MeasureRetainedMailboxWritesWhenRequested()
    {
        var resultPath = Environment.GetEnvironmentVariable("GORYNYCH_MAILBOX_BENCH");
        if (resultPath is null) return;
        var jsonDir = TestDirs.New(); var sqliteDir = TestDirs.New();
        var rows = new System.Text.Json.Nodes.JsonArray();
        for (var i = 0; i < 5000; i++) rows.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "old-" + i, ["sequence"] = i + 1, ["sender"] = "a", ["recipient"] = "b",
            ["text"] = new string('x', 500), ["delivered"] = true
        });
        var snapshot = new System.Text.Json.Nodes.JsonObject { ["next"] = 5000, ["entries"] = rows };
        var input = snapshot.ToJsonString();
        File.WriteAllText(Path.Combine(jsonDir, "mailbox.json"), input);
        File.WriteAllText(Path.Combine(sqliteDir, "mailbox.json"), input);
        var json = new MailboxStore(Path.Combine(jsonDir, "mailbox.json"));
        var sql = MailboxStorage.Open(sqliteDir);
        static double Run(MailboxStore store)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++) { var id = "new-" + i; store.Accept(id, "a", "b", "message"); store.MarkDelivered(id, "b"); }
            return watch.Elapsed.TotalMilliseconds / 20;
        }
        var jsonMs = Run(json); var sqliteMs = Run(sql);
        File.WriteAllText(resultPath, $"5000 entries, 500-character payload, 20 accept+delivered pairs: JSON {jsonMs:F2} ms/pair, SQLite {sqliteMs:F2} ms/pair");
    }

    [TestMethod]
    public void EntryChangesCopyOnlyEditedRowsBeforePublication()
    {
        var first = new System.Text.Json.Nodes.JsonObject { ["id"] = "one", ["text"] = "before" };
        var second = new System.Text.Json.Nodes.JsonObject { ["id"] = "two", ["text"] = "untouched" };
        var rows = new System.Text.Json.Nodes.JsonArray(first, second);
        var changes = new MailboxEntryChanges(rows);
        var copy = changes.Edit(first); copy["text"] = "after";
        Assert.AreEqual("before", (string?)first["text"]);
        Assert.AreSame(second, changes.Single(row => (string?)row["id"] == "two"));
        Assert.AreEqual("after", (string?)changes.Single(row => (string?)row["id"] == "one")["text"]);
        changes.Remove(second);
        Assert.AreEqual(1, changes.Count); Assert.AreEqual(2, rows.Count);
    }

    [TestMethod]
    public void ImportRecoversAfterCommitBeforeRename()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json");
        var legacy = new MailboxStore(path);
        legacy.Accept("one", "alice", "bob", "Привет", delegation: true);
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, afterCommit: () => throw new IOException("crash")));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var store = MailboxStorage.Open(dir);
        Assert.AreEqual("Привет", (string?)store.Find("one")!["text"]);
        Assert.IsNotNull(store.FindAssignment("one", "alice"));
        Assert.IsFalse(File.Exists(path)); Assert.IsTrue(File.Exists(path + ".migrated"));
        store.Accept("two", "alice", "bob", "next");
        Assert.AreEqual("next", (string?)MailboxStorage.Open(dir).Find("two")!["text"]);
    }

    [TestMethod]
    public void InvalidOrInterruptedImportKeepsSource()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var logs = new List<string>();
        const string broken = "{\"next\":1,\"entries\":[";
        File.WriteAllText(path, broken);
        Assert.Throws<System.Text.Json.JsonException>(() => MailboxStorage.Open(dir, log: logs.Add));
        Assert.IsTrue(logs.Any(line => line.Contains("could not open or migrate", StringComparison.Ordinal)));
        Assert.AreEqual(broken, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var legacy = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        legacy.Accept("x", "a", "b", "work");
        File.WriteAllText(path, legacy.SnapshotForImport().ToJsonString());
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, beforeCommit: () => throw new IOException("before commit")));
        Assert.IsTrue(File.Exists(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        Assert.IsNotNull(MailboxStorage.Open(dir).Find("x"));
    }

    [TestMethod]
    public void ImportRejectsDuplicateMessagesAndConflictingBackup()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json");
        const string duplicates = """{"next":2,"entries":[{"id":"same","sequence":1,"sender":"a","recipient":"b"},{"id":"same","sequence":2,"sender":"a","recipient":"b"}]}""";
        File.WriteAllText(path, duplicates);
        Assert.ThrowsExactly<InvalidDataException>(() => MailboxStorage.Open(dir));
        Assert.AreEqual(duplicates, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
        var original = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json")); original.Accept("one", "a", "b", "value");
        File.WriteAllText(path, original.SnapshotForImport().ToJsonString());
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir, afterCommit: () => throw new IOException("crash")));
        File.WriteAllText(path + ".migrated", "conflict");
        Assert.ThrowsExactly<IOException>(() => MailboxStorage.Open(dir));
        Assert.IsTrue(File.Exists(path)); Assert.AreEqual("conflict", File.ReadAllText(path + ".migrated"));
    }

    [TestMethod]
    public void ImportRejectsInvalidIndexFieldsBeforeCommit()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var dbPath = Path.Combine(dir, "gorynych.db");
        const string input = """{"next":1,"entries":[{"id":"one","sequence":1,"sender":"a","recipient":"b","steerBatch":42}]}""";
        File.WriteAllText(path, input);
        Assert.Throws<InvalidOperationException>(() => MailboxStorage.Open(dir));
        using var db = StorageDatabase.Open(dbPath);
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM storage_imports WHERE domain='mailbox'"));
        Assert.AreEqual(input, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".migrated"));
    }

    [TestMethod]
    public void CommitFailureNeverPublishesAnUncommittedMutation()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db);
        store.Accept("first", "a", "b", "kept");
        store.SqliteForTests!.BeforeCommitForTests = () => throw new IOException("before commit");
        Assert.ThrowsExactly<IOException>(() => store.Accept("before", "a", "b", "rolled back"));
        Assert.IsNull(store.Find("before"));
        Assert.IsNull(new MailboxStore(path, sqliteDatabase: db).Find("before"));
        Assert.ThrowsExactly<IOException>(() => store.MarkDelivered("first", "b"));
        Assert.AreEqual(false, (bool?)store.Find("first")!["delivered"]);
        Assert.AreEqual(false, (bool?)new MailboxStore(path, sqliteDatabase: db).Find("first")!["delivered"]);
        store.SqliteForTests.BeforeCommitForTests = null;
        store.SqliteForTests.AfterCommitForTests = () => throw new IOException("response lost");
        store.Accept("after", "a", "b", "committed");
        Assert.AreEqual("committed", (string?)store.Find("after")!["text"]);
        Assert.AreEqual("committed", (string?)new MailboxStore(path, sqliteDatabase: db).Find("after")!["text"]);
    }

    [TestMethod]
    public void UnknownCommitPreventsReadsUntilRestart()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new MailboxStore(path, sqliteDatabase: db);
        store.SqliteForTests!.AfterCommitForTests = () => throw new IOException("commit response lost");
        store.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("database unavailable");
        Assert.ThrowsExactly<IOException>(() => store.Accept("one", "a", "b", "committed"));
        Assert.ThrowsExactly<IOException>(() => store.Find("one"));
        Assert.ThrowsExactly<IOException>(() => store.TryRetry("one", "a", "b", "committed", false));
        Assert.ThrowsExactly<IOException>(() => _ = store.LastSequence);
        Assert.AreEqual("committed", (string?)new MailboxStore(path, sqliteDatabase: db).Find("one")!["text"]);
    }

    [TestMethod]
    public void StaleWriterCannotOverwriteACommittedMailbox()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var first = new MailboxStore(path, sqliteDatabase: db);
        var stale = new MailboxStore(path, sqliteDatabase: db);
        first.Accept("first", "a", "b", "kept");
        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Accept("second", "a", "b", "stale"));
        var reopened = new MailboxStore(path, sqliteDatabase: db);
        Assert.AreEqual("kept", (string?)reopened.Find("first")!["text"]);
        Assert.IsNull(reopened.Find("second"));
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void StaleMailboxCannotSkipAnUnchangedDelta()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "mailbox.json"); var db = Path.Combine(dir, "gorynych.db");
        var first = new MailboxStore(path, sqliteDatabase: db);
        var message = first.Accept("first", "a", "b", "message");
        var stale = new MailboxStore(path, sqliteDatabase: db);
        first.MarkDelivered("first", "b");

        Assert.ThrowsExactly<InvalidOperationException>(() => stale.ReleaseSteerBatch([message]));
        Assert.IsTrue((bool?)new MailboxStore(path, sqliteDatabase: db).Find("first")!["delivered"]);
    }
}
