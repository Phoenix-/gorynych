using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeIngressTailTests
{
    static NativeSessionUpdate End() => new("r", null, new() { ["sessionUpdate"] = "replay_complete" });
    static NativeSessionUpdate Patch(int length = 5) => new("r", null,
        new() { ["sessionUpdate"] = "future", ["text"] = new string('a', length) });

    [TestMethod]
    public void LargeHistoryNeedsOnlyAConfirmedRootEndForObservation()
    {
        var stream = new NativeIngress(3, 4096);
        var accept = stream.BeginReplay("r");
        for (int i = 0; i < 10; i++) stream.Append(Patch(2048) with { History = true });
        stream.Append(End());
        stream.Append(Patch());
        var pending = stream.Read("r");
        Assert.IsTrue(pending.ResumePending);
        Assert.IsNull(pending.DiagnosticAfter);
        accept();
        Assert.IsNull(stream.ReadReplay("r"));
        var gap = NativeHostRead.Decode(NativeHostRead.Reply(stream, "r", new()), "r", null)!;
        Assert.IsTrue(gap.Gap);
        Assert.AreEqual(12L, gap.DiagnosticAfter);
        var origin = new NativeIngress.Cursor(stream.ConnectionId, "r", 12);
        Assert.HasCount(1, stream.Read("r", origin).Updates);
        for (int i = 0; i < 4; i++) stream.Append(Patch());
        Assert.IsTrue(stream.Read("r", origin).Gap);
        Assert.AreEqual(12L, stream.Read("r").DiagnosticAfter, "never reset to an arbitrary surviving suffix");
    }

    [TestMethod]
    public void OnlyOneMatchingSuccessfulReplayCanSupplyABoundary()
    {
        var stream = new NativeIngress(10, 4096);
        var first = stream.BeginReplay("r");
        stream.Append(End() with { SessionId = "child", OwnerSessionId = "r" });
        first();
        Assert.IsNull(stream.Read("r").DiagnosticAfter);
        var duplicate = stream.BeginReplay("r");
        stream.Append(End());
        stream.Append(End());
        duplicate();
        Assert.IsNull(stream.Read("r").DiagnosticAfter);
        var late = stream.BeginReplay("r");
        stream.Append(End());
        var replacement = stream.BeginReplay("r");
        late();
        Assert.IsNull(stream.Read("r").DiagnosticAfter);
        stream.Append(End());
        replacement();
        var reply = NativeHostRead.Reply(stream, "r", new());
        Assert.IsNotNull(stream.Read("r").DiagnosticAfter);
        reply["_meta"]![NativeHostRead.Key]!["diagnosticAfter"] = 9999L;
        Assert.IsNull(NativeHostRead.Decode(reply, "r", null));
        stream.Forget("r");
        Assert.IsNull(stream.Read("r").DiagnosticAfter);
    }

    [TestMethod]
    public void DiagnosticSegmentsAreFencedBoundedAndNeverAdvanceRecovery()
    {
        var path = Path.Combine(TestDirs.New(), "ingress.db");
        var db = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(20, 512 * 1024);
        var scope = new NativeScope("codex-acp", "r");
        var first = new NativeRouteChange(scope, null, stream.ConnectionId);
        db.ChangeRoute(first);
        var accept = stream.BeginReplay("r");
        stream.Append(End());
        accept();
        var origin = stream.Read("r").Next;
        var empty = stream.Read("r", origin);
        Assert.AreEqual(NativeCommitResult.Committed, db.AppendTail(scope, first.Token, origin, null, empty, "host"));
        stream.Append(Patch());
        var next = stream.Read("r", origin);
        Assert.AreEqual(NativeCommitResult.Gap, db.Bind(scope, first.Token).TryCommit(scope, null, next, "host"));
        Assert.IsNull(db.ReadCheckpoint(scope));
        Assert.AreEqual(NativeCommitResult.Committed, db.AppendTail(scope, first.Token, origin, origin.Position, next, "host"));
        db = new SqliteNativeIngressStore(path);
        Assert.AreEqual(next.Next.Position, db.ReadTailEnd(scope, origin));
        Assert.AreEqual(NativeCommitResult.Conflict, db.AppendTail(scope, first.Token, origin, origin.Position, next, "host"));
        var second = new NativeRouteChange(scope, first.Token, stream.ConnectionId);
        db.ChangeRoute(second);
        stream.Append(Patch(128 * 1024));
        var big = stream.Read("r", next.Next);
        Assert.AreEqual(NativeCommitResult.Conflict, db.AppendTail(scope, first.Token, origin, next.Next.Position, big, "host"));
        using var sql = StorageDatabase.OpenReadOnly(path);
        long bytes = (long)StorageDatabase.Scalar(sql, "PRAGMA page_size")! *
            (long)StorageDatabase.Scalar(sql, "PRAGMA page_count")!;
        var limited = new SqliteNativeIngressStore(path, bytes + 4096);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            limited.AppendTail(scope, second.Token, origin, next.Next.Position, big, "host"));
        Assert.AreEqual(next.Next.Position, db.ReadTailEnd(scope, origin));
        Assert.AreEqual(NativeCommitResult.Committed, db.AppendTail(scope, second.Token, origin, next.Next.Position, big, "host"));
        Assert.IsNull(db.ReadCheckpoint(scope));
        Assert.AreEqual(0L, StorageDatabase.Scalar(sql, "SELECT count(*) FROM native_patches"));
        Assert.AreEqual(3L, StorageDatabase.Scalar(sql, "SELECT count(*) FROM native_diagnostic_tail WHERE incomplete=1"));
    }
}
