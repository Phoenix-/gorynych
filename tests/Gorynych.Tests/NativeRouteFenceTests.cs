using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeRouteFenceTests
{
    static readonly NativeScope Scope = new("test", "root");
    static string Database() => Path.Combine(TestDirs.New(), "ingress.db");

    [TestMethod]
    public void RevocationAndReattachmentRejectDelayedChangesAfterRestart()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var connection = Guid.NewGuid();
        var first = new NativeRouteChange(Scope, null, connection);
        var lateFirst = new NativeRouteChange(Scope, null, connection);
        store.ChangeRoute(first); // response lost
        var next = new SqliteNativeIngressStore(path);
        Assert.AreEqual(first.Token, next.ReadRoute(Scope)?.Token);
        Assert.AreEqual(NativeCommitResult.Unchanged, next.ChangeRoute(first));
        var delayed = new NativeRouteChange(Scope, first.Token, Guid.NewGuid());
        var revoke = new NativeRouteChange(Scope, first.Token, null);
        Assert.AreEqual(NativeCommitResult.Committed, next.ChangeRoute(revoke));
        Assert.IsNull(store.ReadRoute(Scope)?.Connection);
        Assert.AreEqual(revoke.Token, store.ReadRoute(Scope)?.Token);
        Assert.AreEqual(NativeCommitResult.Conflict, store.ChangeRoute(lateFirst));
        Assert.AreEqual(NativeCommitResult.Conflict, store.ChangeRoute(first));
        var reattach = new NativeRouteChange(Scope, revoke.Token, connection);
        Assert.AreEqual(NativeCommitResult.Committed, next.ChangeRoute(reattach));
        Assert.AreEqual(NativeCommitResult.Conflict, store.ChangeRoute(delayed));
        Assert.AreEqual(NativeCommitResult.Conflict, store.ChangeRoute(revoke));
        Assert.AreEqual(reattach.Token, store.ReadRoute(Scope)?.Token);
    }

    [TestMethod]
    public void AStaleWriterCannotEvenConfirmAnEmptyRetry()
    {
        var store = new SqliteNativeIngressStore(Database());
        var stream = new NativeIngress(4, 4096);
        var first = stream.Read(Scope.Root);
        var bind = new NativeRouteChange(Scope, null, first.Next.Connection);
        store.ChangeRoute(bind);
        var writer = store.Bind(Scope, bind.Token);
        Assert.AreEqual(NativeCommitResult.Conflict, store.TryCommit(Scope, null, first, "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, writer.TryCommit(Scope, null,
            new NativeIngress(4, 4096).Read(Scope.Root), "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, writer.TryCommit(new("other", "root"), null, first, "host"));
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, null, first, "host"));
        Assert.AreEqual(NativeCommitResult.Unchanged, writer.TryCommit(Scope, first.Next, first, "host"));
        var off = new NativeRouteChange(Scope, bind.Token, null);
        store.ChangeRoute(off);
        Assert.AreEqual(NativeCommitResult.Conflict, writer.TryCommit(Scope, first.Next, first, "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, store.Bind(Scope, off.Token).TryCommit(Scope, first.Next, first, "host"));
        Assert.AreEqual(NativeCommitResult.Conflict, store.TryCommit(Scope, first.Next, first, "host"));
        Assert.AreEqual(first.Next, store.ReadCheckpoint(Scope));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedRotationLeavesCurrentWriterUsableAndCandidateBlocked(bool ignored)
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(4, 4096);
        var first = stream.Read(Scope.Root);
        var current = new NativeRouteChange(Scope, null, first.Next.Connection);
        store.ChangeRoute(current);
        var writer = store.Bind(Scope, current.Token);
        var proposed = new NativeRouteChange(Scope, current.Token, current.Connection);
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, ignored ? """
            CREATE TRIGGER fault BEFORE UPDATE ON native_routes
            BEGIN SELECT RAISE(IGNORE); END;
            """ : """
            CREATE TRIGGER fault AFTER UPDATE ON native_routes
            BEGIN SELECT RAISE(ABORT,'rotation fault'); END;
            """);
        if (ignored) Assert.ThrowsExactly<InvalidDataException>(() => store.ChangeRoute(proposed));
        else Assert.ThrowsExactly<IOException>(() => store.ChangeRoute(proposed));
        var reopened = new SqliteNativeIngressStore(path);
        Assert.AreEqual(current.Token, reopened.ReadRoute(Scope)?.Token);
        var candidate = reopened.Bind(Scope, proposed.Token);
        Assert.AreEqual(NativeCommitResult.Conflict, candidate.TryCommit(Scope, null, first, "host"));
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, null, first, "host"));
        StorageDatabase.Execute(db, "DROP TRIGGER fault");
        Assert.AreEqual(NativeCommitResult.Committed, reopened.ChangeRoute(proposed));
        Assert.AreEqual(NativeCommitResult.Conflict, writer.TryCommit(Scope, first.Next, first, "host"));
        Assert.AreEqual(NativeCommitResult.Unchanged, candidate.TryCommit(Scope, first.Next, first, "host"));
    }

    [TestMethod]
    public async Task OnlyOneConcurrentChangeOwnsTheNextRevision()
    {
        var path = Database();
        var a = new SqliteNativeIngressStore(path);
        var b = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(4, 4096);
        var first = stream.Read(Scope.Root);
        var initial = new NativeRouteChange(Scope, null, first.Next.Connection);
        a.ChangeRoute(initial);
        var left = new NativeRouteChange(Scope, initial.Token, first.Next.Connection);
        var right = new NativeRouteChange(Scope, initial.Token, first.Next.Connection);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<NativeCommitResult> Apply(SqliteNativeIngressStore store, NativeRouteChange change)
        {
            await gate.Task;
            return store.ChangeRoute(change);
        }
        var tasks = new[] { Apply(a, left), Apply(b, right) };
        gate.SetResult();
        var results = await Task.WhenAll(tasks);
        CollectionAssert.AreEquivalent(new[] { NativeCommitResult.Conflict, NativeCommitResult.Committed }, results);
        var winner = results[0] == NativeCommitResult.Committed ? left : right;
        var loser = winner == left ? right : left;
        Assert.AreEqual(winner.Token, b.ReadRoute(Scope)?.Token);
        Assert.AreEqual(NativeCommitResult.Conflict, a.Bind(Scope, loser.Token).TryCommit(Scope, null, first, "host"));
        Assert.AreEqual(NativeCommitResult.Committed, b.Bind(Scope, winner.Token).TryCommit(Scope, null, first, "host"));
    }
}
