using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeArchiveBudgetTests
{
    static readonly NativeScope Scope = new("test", "root");
    const int KiB = 1024;

    sealed class Lab
    {
        readonly string path = Path.Combine(TestDirs.New(), "capture.db");
        readonly long limit;
        public readonly SqliteNativeIngressStore Store;
        public SqliteNativeIngressStore Open() => new(path, limit, 64 * KiB);
        public void Execute(string sql)
        {
            using var db = StorageDatabase.Open(path);
            StorageDatabase.Execute(db, sql);
        }

        public long Count(string query)
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            return (long)StorageDatabase.Scalar(db, query)!;
        }

        public Lab(int extra)
        {
            _ = new SqliteNativeIngressStore(path);
            limit = Count("PRAGMA page_count") * Count("PRAGMA page_size") + extra * KiB;
            Store = Open();
        }

        public NativeIngress.Cursor Rotate(int size, bool tail = false)
        {
            var stream = new NativeIngress(64, 4 * 1024 * KiB);
            stream.Created("root", stream.BeforeNew());
            stream.Append(new("root", null, new JsonObject
            {
                ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray(),
                ["extra"] = new string('x', size * KiB)
            }));
            var route = new NativeRouteChange(Scope, Store.ReadRoute(Scope)?.Token, stream.ConnectionId);
            Assert.AreEqual(NativeCommitResult.Committed, Store.ChangeRoute(route));
            var cut = NativeHostRead.DecodeBase(NativeHostRead.Reply(stream, "root", new() { ["capture"] = true }),
                new(stream.ConnectionId, "root", 0))!;
            var prior = Store.ReadCheckpoint(Scope);
            Assert.AreEqual(NativeCommitResult.Committed, Store.InstallBase(Scope, route.Token, prior, cut, "host"));
            var end = cut.End;
            if (tail)
            {
                stream.Append(new("root", null, new JsonObject { ["sessionUpdate"] = "usage_update" }));
                var wire = NativeHostRead.Reply(stream, "root", new()
                {
                    ["connection"] = end.Connection.ToString("D"), ["position"] = end.Position
                });
                var batch = NativeHostRead.Decode(wire, "root", end)!;
                Assert.AreEqual(NativeCommitResult.Committed, Store.Bind(Scope, route.Token)
                    .TryCommit(Scope, end, batch, "host"));
                end = batch.Next;
            }
            Assert.AreEqual(NativeCommitResult.Unchanged, Store.InstallBase(Scope, route.Token, prior, cut, "host"));
            var view = Open().ReadVerifiedView(Scope, route.Token)!;
            Assert.AreEqual(end, view.Checkpoint);
            Assert.AreEqual(tail ? 1 : 0, view.Tail.Count);
            Assert.IsTrue(Count("PRAGMA page_count") * Count("PRAGMA page_size") <= limit);
            return end;
        }
    }

    [TestMethod]
    public void RotationsKeepNewestWholeArchiveAndRollBackFailedEvictions()
    {
        var lab = new Lab(360);
        var previous = lab.Rotate(128, true);
        for (int i = 0; i < 8; i++)
        {
            var latest = lab.Rotate(128, true);
            Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_views"));
            Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_views WHERE connection='" +
                previous.Connection.ToString("D") + "'"));
            Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_patches"));
            Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
            previous = latest;
        }
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => lab.Rotate(512));
        var view = lab.Open().ReadVerifiedView(Scope)!;
        Assert.AreEqual(previous, view.Checkpoint);
        Assert.AreEqual(1, view.Tail.Count);
        Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_views"));
        Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_patches"));
        Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
    }

    [TestMethod]
    public void OtherRootReclaimsOnlyRetiredRowsAndDeleteFailureIsAtomic()
    {
        var lab = new Lab(320);
        lab.Rotate(96, true);
        var live = lab.Rotate(96, true);
        var other = new NativeScope("test", "other");
        var stream = new NativeIngress(4, 1024 * KiB);
        stream.Append(new("other", null, new JsonObject
        {
            ["sessionUpdate"] = "usage_update", ["extra"] = new string('y', 96 * KiB)
        }));
        var batch = stream.Read("other");
        lab.Execute("""
            CREATE TRIGGER interrupt BEFORE DELETE ON native_retired_views
            BEGIN SELECT RAISE(ABORT,'interrupted'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => lab.Store.TryCommit(other, null, batch, "host"));
        Assert.IsNull(lab.Open().ReadCheckpoint(other));
        Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_retired_patches"));
        Assert.AreEqual(1L, lab.Count("SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
        lab.Execute("DROP TRIGGER interrupt");
        Assert.AreEqual(NativeCommitResult.Committed, lab.Store.TryCommit(other, null, batch, "host"));
        Assert.AreEqual(batch.Next, lab.Open().ReadCheckpoint(other));
        Assert.AreEqual(live, lab.Open().ReadVerifiedView(Scope)!.Checkpoint);
        Assert.AreEqual(0L, lab.Count("SELECT count(*) FROM native_retired_views"));
        Assert.AreEqual(0L, lab.Count("SELECT count(*) FROM native_retired_patches"));
        Assert.AreEqual(0L, lab.Count("SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
    }

    [TestMethod]
    public void OnlyReplacementCanSpendReserveAndDiscardSupersededView()
    {
        var lab = new Lab(192);
        var before = lab.Rotate(96, true);
        var other = new NativeScope("test", "other");
        var stream = new NativeIngress(4, 1024 * KiB);
        stream.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "usage_update", ["extra"] = new string('y', 64 * KiB) }));
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            lab.Store.TryCommit(other, null, stream.Read("other"), "host"));
        Assert.IsNull(lab.Open().ReadCheckpoint(other));
        Assert.AreEqual(before, lab.Open().ReadVerifiedView(Scope)!.Checkpoint);
        lab.Rotate(160);
        Assert.AreEqual(0L, lab.Count("SELECT count(*) FROM native_retired_views"));
        Assert.AreEqual(0L, lab.Count("SELECT count(*) FROM native_ranges"));
        lab.Rotate(64, true);
    }
}
