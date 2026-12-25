using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteNativeBaseTests
{
    static readonly NativeScope Scope = new("test", "root");
    static readonly Guid Interval = Guid.NewGuid();
    static string Database() => Path.Combine(TestDirs.New(), "ingress.db");
    static NativeIngress.Cursor At(Guid connection, long position) => new(connection, Scope.Root, position);
    static NativeSessionUpdate State(string id = "root") => new(id, id == "root" ? null : "root",
        new() { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray() })
        { ForegroundInterval = Interval };
    static NativeIngress.HostCut Cut(Guid connection, long position) => new(At(connection, position), [State()]);
    static NativeRouteChange Attach(SqliteNativeIngressStore store, Guid connection)
    {
        var change = new NativeRouteChange(Scope, store.ReadRoute(Scope)?.Token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(change));
        return change;
    }

    sealed class CaptureCopy : IDisposable
    {
        public string Path { get; }

        public CaptureCopy()
        {
            var source = Environment.GetEnvironmentVariable("GORYNYCH_NATIVE_CUT_PROBE");
            if (string.IsNullOrEmpty(source))
                Assert.Inconclusive("Set GORYNYCH_NATIVE_CUT_PROBE to a native capture database.");
            Path = Database();
            try
            {
                using var original = StorageDatabase.OpenReadOnly(source);
                using var target = StorageDatabase.Open(Path);
                original.BackupDatabase(target);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            File.Delete(Path);
            File.Delete(Path + "-wal");
            File.Delete(Path + "-shm");
        }
    }

    [TestMethod]
    public void InventoryNativeReplayInputsBeforeAnySyntheticInstall()
    {
        using var copy = new CaptureCopy();
        var path = copy.Path;
        var store = new SqliteNativeIngressStore(path);
        using var db = StorageDatabase.OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH scopes AS (
                SELECT adapter,root FROM native_routes UNION
                SELECT adapter,root FROM native_checkpoints UNION
                SELECT adapter,root FROM native_bases UNION
                SELECT adapter,root FROM native_diagnostic_tail
            )
            SELECT adapter,root,c.position IS NOT NULL,b.position IS NOT NULL,
                   EXISTS(SELECT 1 FROM native_diagnostic_tail d
                          WHERE d.adapter=s.adapter AND d.root=s.root)
            FROM scopes s LEFT JOIN native_checkpoints c USING(adapter,root)
                          LEFT JOIN native_bases b USING(adapter,root)
            """;
        using var rows = cmd.ExecuteReader();
        List<(string Adapter, string Kind, int Patches, bool Diagnostic)> inventory = [];
        while (rows.Read())
        {
            var scope = new NativeScope(rows.GetString(0), rows.GetString(1));
            var view = store.ReadView(scope);
            Assert.AreEqual(rows.GetBoolean(2), view != null);
            Assert.AreEqual(rows.GetBoolean(3), view?.Base != null);
            // Even a restorable base still needs identity and publication checks at the feed.
            var kind = view is null ? "no-checkpoint" : view.Base is not { } cut ? "no-base" :
                NativeIngress.RestoreProjection(cut, view.Tail) is null ? "unsupported" : "restorable";
            inventory.Add((scope.Adapter, kind, view?.Tail.Count ?? 0, rows.GetBoolean(4)));
        }
        foreach (var group in inventory.GroupBy(x => (x.Adapter, x.Kind)).OrderBy(g => g.Key))
            Console.WriteLine($"{group.Key.Adapter} {group.Key.Kind} roots={group.Count()} " +
                $"patches={group.Sum(x => x.Patches)} withDiagnostic={group.Count(x => x.Diagnostic)}");
        if (inventory.Count == 0) Assert.Inconclusive("No recorded routes or capture data.");
    }

    [TestMethod]
    public void CapturedDatabaseReopensAndArchivesOnAnIsolatedCopy()
    {
        using var copy = new CaptureCopy();
        var path = copy.Path;
        var store = new SqliteNativeIngressStore(path);
        using var db = StorageDatabase.OpenReadOnly(path);
        var diagnostic = StorageDatabase.Scalar(db, "SELECT count(*) FROM native_diagnostic_tail");
        List<NativeScope> scopes = [];
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT adapter,root FROM native_checkpoints";
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) scopes.Add(new(rows.GetString(0), rows.GetString(1)));
        }
        int installed = 0;
        foreach (var scope in scopes)
        {
            var original = store.ReadView(scope)!;
            if (original.Base != null) continue;
            // A fresh synthetic producer owns the test projection. Never
            // claim an offline reconstruction is a cut of the real host.
            var stream = new NativeIngress(4096, 8 * 1024 * 1024);
            stream.Created(scope.Root, stream.BeforeNew());
            foreach (var patch in original.Tail) stream.Append(patch);
            if (stream.Capture(scope.Root) is not { } cut) continue;
            var route = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, stream.ConnectionId);
            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
            Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, route.Token, original.Checkpoint, cut, "probe"));
            var view = new SqliteNativeIngressStore(path).ReadView(scope)!;
            Assert.AreEqual(cut.End, view.Checkpoint);
            Assert.IsEmpty(view.Tail);
            Assert.IsTrue(JsonNode.DeepEquals(NativeHostRead.EncodeBase(cut), NativeHostRead.EncodeBase(view.Base!)));
            Assert.AreEqual((long)original.Tail.Count, StorageDatabase.Scalar(db,
                "SELECT count(*) FROM native_retired_patches WHERE view_id=(SELECT max(id) FROM native_retired_views)"));
            installed++;
        }
        Assert.IsGreaterThan(0, installed);
        Assert.AreEqual(diagnostic, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_diagnostic_tail"));
    }

    [TestMethod]
    public void ReopenRestoresOrderedRowsAndEmptyAdvanceWithoutRewindingOnRetry()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        Assert.IsNull(store.ReadView(Scope));
        var connection = Guid.NewGuid();
        var route = Attach(store, connection);
        var writer = store.Bind(Scope, route.Token);
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, null,
            new(At(connection, 1), false, [State()]), "host"));
        var before = store.ReadView(Scope)!;
        Assert.IsNull(before.Base);
        Assert.HasCount(1, before.Tail);
        var cut = new NativeIngress.HostCut(At(connection, 6), [
            new("root", null, new() { ["sessionUpdate"] = "subagent_update", ["sessionId"] = "child" }),
            State("child"), State()]);
        AgentHost.NativeWriter.InstallBase install = store.InstallBase;
        Assert.AreEqual(NativeCommitResult.Committed, install(Scope, route.Token, before.Checkpoint, cut, "host"));
        var child = State("child") with { History = true };
        child.Update["future"] = new JsonArray(null, 7);
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, cut.End,
            new(At(connection, 9), false, []), "host"));
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, At(connection, 9),
            new(At(connection, 15), false, [child, State(), child]), "host"));
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, At(connection, 15),
            new(At(connection, 16), false, []), "host"));

        store = new(path);
        Assert.AreEqual(NativeCommitResult.Unchanged, store.InstallBase(Scope, route.Token, before.Checkpoint, cut, "host"));
        var view = store.ReadView(Scope)!;
        Assert.AreEqual(At(connection, 16), view.Checkpoint);
        Assert.IsTrue(JsonNode.DeepEquals(NativeHostRead.EncodeBase(cut), NativeHostRead.EncodeBase(view.Base!)));
        CollectionAssert.AreEqual(new[] { "child", "root", "child" }, view.Tail.Select(r => r.SessionId).ToArray());
        Assert.IsTrue(view.Tail[0].History);
        Assert.AreEqual(Interval, view.Tail[0].ForegroundInterval);
        Assert.AreEqual("root", view.Tail[0].OwnerSessionId);
        Assert.IsTrue(JsonNode.DeepEquals(child.Update, view.Tail[0].Update));
        view.Base!.Rows[0].Update.Clear();
        view.Tail[0].Update.Clear();
        Assert.IsTrue(JsonNode.DeepEquals(child.Update, store.ReadView(Scope)!.Tail[0].Update));
        cut.Rows[1].Update["state"] = "running";
        Assert.AreEqual(NativeCommitResult.Conflict, store.InstallBase(Scope, route.Token, view.Checkpoint, cut, "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, store.InstallBase(Scope, route.Token, view.Checkpoint, Cut(connection, 12), "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, store.InstallBase(Scope, route.Token, before.Checkpoint, Cut(connection, 17), "host"));
    }

    [TestMethod]
    public void ReturningToSameConnectionKeepsRetiredPositionsAndDiagnosticsSeparate()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var other = new NativeScope("other", Scope.Root);
        Assert.AreEqual(NativeCommitResult.Committed, store.TryCommit(other, null, new(At(a, 2), false, [State()]), "other"));
        foreach (var connection in new[] { a, b, a })
        {
            var route = Attach(store, connection);
            var cut = Cut(connection, 1);
            Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, store.ReadCheckpoint(Scope), cut, "host"));
            Assert.AreEqual(NativeCommitResult.Committed, store.Bind(Scope, route.Token).TryCommit(Scope, cut.End,
                new(At(connection, 2), false, [State()]), "host"));
            if (connection == b)
                Assert.AreEqual(NativeCommitResult.Committed, store.AppendTail(Scope, route.Token, At(b, 5), null,
                    new(At(b, 6), false, [State()]) { DiagnosticAfter = 5 }, "host"));
            var view = store.ReadView(Scope)!;
            Assert.AreEqual(cut.End, view.Base!.End);
            Assert.HasCount(1, view.Tail);
            Assert.AreEqual(At(connection, 2), view.Checkpoint);
        }
        Assert.HasCount(1, store.ReadView(other)!.Tail);
        using var db = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT count(snapshot) FROM native_retired_views"));
        Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT count(DISTINCT view_id) FROM native_retired_patches WHERE next_position=2"));
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_diagnostic_tail"));
    }

    [TestMethod]
    public void FenceAndBudgetPrecedeNoOpAndCapacityRollbackKeepsTail()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var id = Guid.NewGuid();
        var first = Attach(store, id);
        var cut = Cut(id, 1);
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, first.Token, null, cut, "host"));
        var next = Attach(store, id);
        Assert.AreEqual(NativeCommitResult.Conflict, store.InstallBase(Scope, first.Token, null, cut, "host"));
        var limited = new SqliteNativeIngressStore(path, 1);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            limited.InstallBase(Scope, next.Token, null, cut, "host"));
        Assert.AreEqual(NativeCommitResult.Committed, store.Bind(Scope, next.Token).TryCommit(Scope, cut.End,
            new(At(id, 2), false, [State()]), "host"));
        using var db = StorageDatabase.OpenReadOnly(path);
        long bytes = (long)StorageDatabase.Scalar(db, "PRAGMA page_size")! *
            (long)StorageDatabase.Scalar(db, "PRAGMA page_count")!;
        var large = Cut(id, 3);
        large.Rows[0].Update["extra"] = new string('x', 128 * 1024);
        limited = new(path, bytes + 32768);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            limited.InstallBase(Scope, next.Token, At(id, 2), large, "host"));
        Assert.AreEqual(cut.End, store.ReadView(Scope)!.Base!.End);
        Assert.HasCount(1, store.ReadView(Scope)!.Tail);
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_retired_views"));
    }

    [TestMethod]
    public void FailureAtCheckpointRollsBackArchiveAndBase()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var id = Guid.NewGuid();
        var first = Attach(store, id);
        store.Bind(Scope, first.Token).TryCommit(Scope, null, new(At(id, 1), false, [State()]), "host");
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, """
            CREATE TRIGGER fault BEFORE UPDATE ON native_checkpoints
            BEGIN SELECT RAISE(ABORT,'checkpoint fault'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => store.InstallBase(Scope, first.Token, At(id, 1), Cut(id, 2), "host"));
        var old = new SqliteNativeIngressStore(path).ReadView(Scope)!;
        Assert.IsNull(old.Base);
        Assert.AreEqual(At(id, 1), old.Checkpoint);
        Assert.HasCount(1, old.Tail);
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_retired_patches"));
        StorageDatabase.Execute(db, "UPDATE native_patches SET ordinal=3");
        Assert.ThrowsExactly<InvalidDataException>(() => store.ReadView(Scope));
    }

    [TestMethod]
    public async Task ReadersNeverMixAdjacentViews()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var reader = new SqliteNativeIngressStore(path);
        var id = Guid.NewGuid();
        var route = Attach(store, id);
        store.InstallBase(Scope, route.Token, null, Cut(id, 1), "host");
        var writer = store.Bind(Scope, route.Token);
        using var barrier = new Barrier(2);
        var writes = Task.Run(() =>
        {
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
            for (int i = 1; i < 32; i += 2)
            {
                Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, At(id, i),
                    new(At(id, i + 1), false, [State()]), "host"));
                Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token,
                    At(id, i + 1), Cut(id, i + 2), "host"));
            }
        });
        Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
        for (int i = 0; i < 48; i++)
        {
            var view = reader.ReadView(Scope)!;
            Assert.AreEqual(1L, view.Base!.End.Position % 2);
            Assert.AreEqual(view.Checkpoint.Position, view.Base.End.Position + view.Tail.Count);
        }
        await writes;
        Assert.AreEqual(33L, reader.ReadView(Scope)!.Checkpoint.Position);
    }
}
