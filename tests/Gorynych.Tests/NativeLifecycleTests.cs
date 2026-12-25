using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeLifecycleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void MeasureRetirementOnCaptureCopies()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIFECYCLE_COPY") is not { Length: > 0 } source)
        {
            Assert.Inconclusive("Set GORYNYCH_LIFECYCLE_COPY to an offline capture with diagnostic batches.");
            return;
        }

        using var original = StorageDatabase.OpenReadOnly(source);
        List<NativeSessionUpdate> patches = [];
        using (var cmd = original.CreateCommand())
        {
            // Use payloads only as ballast. No diagnostic observation establishes a base.
            cmd.CommandText = """
                SELECT rows_json FROM (
                    SELECT rows_json, sum(length(CAST(rows_json AS BLOB))) OVER (ORDER BY rowid) AS bytes
                    FROM native_diagnostic_tail ORDER BY rowid LIMIT 1500
                ) WHERE bytes <= 4194304 ORDER BY bytes
                """;
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
                patches.Add(new("probe", null, new JsonObject
                {
                    ["sessionUpdate"] = "state_update", ["state"] = "idle",
                    ["background"] = new JsonArray(), ["sample"] = JsonNode.Parse(rows.GetString(0))
                }));
        }
        Assert.IsNotEmpty(patches);
        var results = Path.Combine(TestDirs.New(), "native-lifecycle.tsv");
        File.WriteAllText(results, "mode\tcycle\tbaseline\tinstalled\twal\tdbPlusWal\twalAfterCleanup\tinstallMs\n");
        var scope = new NativeScope("test", "probe");
        var id = Guid.NewGuid();
        NativeIngress.Cursor At(long position) => new(id, scope.Root, position);
        var state = patches[^1].Update.DeepClone().AsObject();
        state["sample"] = new JsonArray(patches.Select(p => p.Update["sample"]!.DeepClone()).ToArray());
        var reversed = patches[^1].Update.DeepClone().AsObject();
        reversed["sample"] = new JsonArray(patches.AsEnumerable().Reverse()
            .Select(p => p.Update["sample"]!.DeepClone()).ToArray());
        var snapshot = new NativeSessionUpdate(scope.Root, null, state);
        foreach (var mode in new[] { "retain", "direct", "pinned", "direct-pinned", "prune",
                     "direct-changing", "retain-changing" })
        {
            var path = Path.Combine(TestDirs.New(), "copy.db");
            try { Measure(mode, path); }
            finally
            {
                foreach (string suffix in new[] { "-wal", "-shm", "" }) File.Delete(path + suffix);
            }
        }
        TestContext.AddResultFile(results);

        void Measure(string mode, string path)
        {
            using (var dest = StorageDatabase.Open(path)) original.BackupDatabase(dest);
            bool archive = !mode.StartsWith("direct", StringComparison.Ordinal);
            var store = new SqliteNativeIngressStore(path, archiveReplacedViews: archive);
            var route = new NativeRouteChange(scope, null, id);
            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
            var writer = store.Bind(scope, route.Token);
            using var db = StorageDatabase.Open(path);
            using var reader = StorageDatabase.OpenReadOnly(path);
            using var pin = mode is "pinned" or "direct-pinned" ? reader.BeginTransaction(deferred: true) : null;
            if (pin != null) StorageDatabase.Scalar(reader, "SELECT count(*) FROM native_checkpoints", pin);
            long Bytes() => (long)StorageDatabase.Scalar(db, "PRAGMA page_size")! *
                (long)StorageDatabase.Scalar(db, "PRAGMA page_count")!;
            long FileBytes(string suffix) => new FileInfo(path + suffix) is { Exists: true } file ? file.Length : 0;
            var baseline = Bytes();
            NativeIngress.Cursor? previous = null;
            for (int i = 1; i <= 8; i++)
            {
                var end = At((previous?.Position ?? 0) + patches.Count);
                Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(scope, previous,
                    new(end, false, patches), "test"));
                var payload = mode.EndsWith("-changing", StringComparison.Ordinal) && i % 2 == 0 ? reversed : state;
                var cut = new NativeIngress.HostCut(At(end.Position + 1), [snapshot with { Update = payload }]);
                var timer = Stopwatch.StartNew();
                Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, route.Token, end, cut, "test"));
                timer.Stop();
                var wal = FileBytes("-wal");
                var total = wal + FileBytes("");
                var installed = Bytes();
                if (mode == "prune")
                {
                    using var tx = db.BeginTransaction();
                    StorageDatabase.Execute(db, """
                        DELETE FROM native_retired_patches WHERE view_id IN
                            (SELECT id FROM native_retired_views WHERE adapter='test' AND root='probe');
                        DELETE FROM native_retired_views WHERE adapter='test' AND root='probe';
                        """, tx);
                    tx.Commit();
                }
                File.AppendAllText(results, FormattableString.Invariant(
                    $"{mode}\t{i}\t{baseline}\t{installed}\t{wal}\t{total}\t{FileBytes("-wal")}\t{timer.Elapsed.TotalMilliseconds:F2}\n"));
                previous = cut.End;
                var view = store.ReadView(scope)!;
                Assert.AreEqual(previous, view.Checkpoint);
                Assert.IsEmpty(view.Tail);
                Assert.IsTrue(JsonNode.DeepEquals(payload, view.Base!.Rows.Single().Update));
            }
            pin?.Commit();
            if (mode is "retain" or "direct")
            {
                var end = At(previous!.Value.Position + patches.Count);
                Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(scope, previous,
                    new(end, false, patches), "test"));
                var limited = new SqliteNativeIngressStore(path, Bytes(), archive);
                var oversized = snapshot.Update.DeepClone().AsObject();
                // Direct replacement can reuse the deleted tail as well as free pages.
                var free = (long)StorageDatabase.Scalar(db, "PRAGMA freelist_count")!;
                Assert.IsLessThanOrEqualTo(4096L, free, "Use a compact sample database for the capacity probe.");
                var page = (long)StorageDatabase.Scalar(db, "PRAGMA page_size")!;
                oversized["padding"] = new string('x', checked((int)((free + 2) * page + 12 * 1024 * 1024)));
                var rejected = new NativeIngress.HostCut(At(end.Position + 1), [new(scope.Root, null, oversized)]);
                Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
                    limited.InstallBase(scope, route.Token, end, rejected, "test"));
                var reopened = new SqliteNativeIngressStore(path).ReadView(scope)!;
                Assert.AreEqual(previous, reopened.Base!.End);
                Assert.AreEqual(end, reopened.Checkpoint);
                Assert.HasCount(patches.Count, reopened.Tail);
                previous = end;
            }
            StorageDatabase.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
            Assert.AreEqual(previous, new SqliteNativeIngressStore(path).ReadView(scope)!.Checkpoint);
        }
    }
}
