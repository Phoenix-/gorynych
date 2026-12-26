using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeRootReserveTests
{
    const int KiB = 1024;
    static readonly NativeScope Busy = new("test", "busy");
    static readonly NativeScope Peer = new("other", "busy");

    sealed class Lab
    {
        readonly string path = Path.Combine(TestDirs.New(), "capture.db");
        readonly long limit;

        public Lab(int extra = 640)
        {
            _ = new SqliteNativeIngressStore(path, 8 * 1024 * KiB, 128 * KiB, 128 * KiB);
            limit = Scalar("PRAGMA page_count") * Scalar("PRAGMA page_size") + extra * KiB;
        }

        public SqliteNativeIngressStore Open() => new(path, limit, 128 * KiB, 128 * KiB);

        long Scalar(string query)
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            return (long)StorageDatabase.Scalar(db, query)!;
        }

        public long Remaining(NativeScope scope)
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT pages FROM native_root_reserves WHERE adapter=$a AND root=$r";
            cmd.Parameters.AddWithValue("$a", scope.Adapter);
            cmd.Parameters.AddWithValue("$r", scope.Root);
            return cmd.ExecuteScalar() is long pages ? pages * Scalar("PRAGMA page_size") : -1;
        }

        public NativeRouteChange Attach(NativeScope scope)
        {
            var store = Open();
            var route = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, Guid.NewGuid());
            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
            return route;
        }

        public NativeIngress.Cursor Write(NativeRouteChange route, int size)
        {
            var store = Open();
            var previous = store.ReadCheckpoint(route.Scope);
            var next = new NativeIngress.Cursor(route.Connection!.Value, route.Scope.Root, (previous?.Position ?? 0) + 1);
            Assert.AreEqual(NativeCommitResult.Committed, store.Bind(route.Scope, route.Token).TryCommit(
                route.Scope, previous, new(next, false, [Patch(route.Scope, size)]), "host"));
            return next;
        }
    }

    static NativeSessionUpdate Patch(NativeScope scope, int size) =>
        new(scope.Root, null, new JsonObject { ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = "t", ["rawOutput"] = new string('x', size * KiB) });

    [TestMethod]
    public void HeavyRootBorrowsPoolButCannotSpendPeerPagesOrReplacementSpace()
    {
        var lab = new Lab();
        var busy = lab.Attach(Busy);
        var peer = lab.Attach(Peer);
        var peerFirst = lab.Write(peer, 144);
        Assert.AreEqual(128L * KiB, lab.Remaining(Peer));
        var first = lab.Write(busy, 208);
        Assert.IsTrue(lab.Remaining(Busy) < 64 * KiB);
        Assert.AreEqual(128L * KiB, lab.Remaining(Peer));
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => lab.Write(busy, 80));
        Assert.AreEqual(first, lab.Open().ReadCheckpoint(Busy));
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => lab.Write(peer, 200));
        Assert.AreEqual(128L * KiB, lab.Remaining(Peer));
        Assert.AreEqual(peerFirst, lab.Open().ReadCheckpoint(Peer));
        lab.Write(peer, 96);
        long left = lab.Remaining(Peer);
        Assert.IsTrue(left >= 0 && left < 64 * KiB);
        var next = lab.Attach(Peer);
        Assert.AreEqual(left, lab.Remaining(Peer));
        var store = lab.Open();
        Assert.AreEqual(NativeCommitResult.Conflict, store.ChangeRoute(new(Peer, peer.Token, null)));
        Assert.AreEqual(left, lab.Remaining(Peer));
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(new(Peer, next.Token, null)));
        Assert.AreEqual(-1L, lab.Remaining(Peer));
    }

    [TestMethod]
    public async Task SimultaneousAdmissionsCannotPromiseTheSamePages()
    {
        var lab = new Lab(320);
        using var barrier = new Barrier(2);
        Task<NativeRouteChange?> Race(NativeScope scope) => Task.Run(() =>
        {
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
            try { return lab.Attach(scope); }
            catch (SqliteNativeIngressStore.CapacityExceededException) { return null; }
        });
        var results = await Task.WhenAll(Race(Busy), Race(Peer));
        var winner = results.OfType<NativeRouteChange>().Single();
        var loser = winner.Scope == Busy ? Peer : Busy;
        Assert.IsNull(lab.Open().ReadRoute(loser));
        Assert.AreEqual(-1L, lab.Remaining(loser));
        Assert.AreEqual(NativeCommitResult.Committed, lab.Open().ChangeRoute(new(winner.Scope, winner.Token, null)));
        lab.Attach(loser);
    }

    [TestMethod]
    public void ReplacementCannotSpendPromisedHeadroomAndPeerCanUseItAfterCut()
    {
        var lab = new Lab();
        var busy = lab.Attach(Busy);
        var peer = lab.Attach(Peer);
        var store = lab.Open();
        NativeCommitResult Install(int size) => store.InstallBase(Busy, busy.Token, null,
            new(new(busy.Connection!.Value, Busy.Root, 2), [Patch(Busy, size),
                new(Busy.Root, null, new JsonObject { ["sessionUpdate"] = "state_update",
                    ["state"] = "idle", ["background"] = new JsonArray() })]), "host");
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => Install(448));
        Assert.IsNull(store.ReadCheckpoint(Busy));
        Assert.AreEqual(NativeCommitResult.Committed, Install(320));
        lab.Write(peer, 96);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => lab.Write(peer, 64));
        Assert.AreEqual(128L * KiB, lab.Remaining(Busy));
    }

    [TestMethod]
    public void DialogueAndDiagnosticTailCannotBypassOrLeakReservations()
    {
        var lab = new Lab();
        var busy = lab.Attach(Busy);
        lab.Attach(Peer);
        var cursor = lab.Write(busy, 248);
        var store = lab.Open();
        long left = lab.Remaining(Busy);
        bool Save(int size, string? expected) => store.SaveDialogueData(Busy, busy.Token, cursor,
            expected, new(new string('x', size * KiB), $"id-{size}"));
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => Save(400, null));
        Assert.IsNull(store.ReadDialogueData(Busy));
        Assert.AreEqual(left, lab.Remaining(Busy));
        Assert.IsTrue(Save(48, null));
        Assert.IsTrue(lab.Remaining(Busy) < left);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => Save(400, "id-48"));
        Assert.AreEqual("id-48", store.ReadDialogueData(Busy)!.Digest);
        var end = cursor with { Position = cursor.Position + 1 };
        NativeCommitResult Append(int size) => store.AppendTail(Busy, busy.Token, cursor, null,
            new(end, false, [Patch(Busy, size)]) { DiagnosticAfter = cursor.Position }, "host");
        left = lab.Remaining(Busy);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => Append(400));
        Assert.AreEqual(left, lab.Remaining(Busy));
        Assert.IsNull(store.ReadTailEnd(Busy, cursor));
        Assert.AreEqual(NativeCommitResult.Committed, Append(32));
        Assert.IsTrue(lab.Remaining(Busy) < left);
        Assert.AreEqual(128L * KiB, lab.Remaining(Peer));
    }
}
