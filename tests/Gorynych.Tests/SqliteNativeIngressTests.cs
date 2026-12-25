using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteNativeIngressTests
{
    static readonly NativeScope Scope = new("codex", "root");
    static NativeSessionUpdate Patch(string text) => new("root", null, new JsonObject
    {
        ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "same", ["text"] = text,
    });

    static string Database() => Path.Combine(TestDirs.New(), "ingress.db");

    [TestMethod]
    public async Task ConcurrentRootsShareOnePageBudget()
    {
        var path = Database();
        _ = new SqliteNativeIngressStore(path);
        using var db = StorageDatabase.OpenReadOnly(path);
        long bytes = (long)StorageDatabase.Scalar(db, "PRAGMA page_size")! *
            (long)StorageDatabase.Scalar(db, "PRAGMA page_count")!;
        var store = new SqliteNativeIngressStore(path, bytes + 192 * 1024);
        var stream = new NativeIngress(4, 1024 * 1024);
        var patch = Patch(new string('x', 128 * 1024));
        stream.Append(patch);
        stream.Append(patch with { SessionId = "other" });
        using var barrier = new Barrier(2);
        Task<bool> Write(string root) => Task.Run(() =>
        {
            var batch = stream.Read(root);
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
            try
            {
                Assert.AreEqual(NativeCommitResult.Committed,
                    store.TryCommit(new("codex", root), null, batch, "host"));
                return true;
            }
            catch (SqliteNativeIngressStore.CapacityExceededException) { return false; }
        });
        var results = await Task.WhenAll(Write("root"), Write("other"));
        Assert.AreNotEqual(results[0], results[1]);
        Assert.AreEqual(results[0], store.ReadCheckpoint(Scope) != null);
        Assert.AreEqual(results[1], store.ReadCheckpoint(new("codex", "other")) != null);
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_checkpoints"));
    }

    [TestMethod]
    public void RollbackLostAnswerAndGrowingTail()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(20, 100000);
        var interval = Guid.NewGuid();
        stream.Append(Patch("one"));
        stream.Append(Patch("other") with { SessionId = "other" });
        stream.Append(Patch("one") with { SessionId = "child", OwnerSessionId = "root", History = true, ForegroundInterval = interval });
        var batch = stream.Read("root");
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, """
            CREATE TRIGGER fault BEFORE INSERT ON native_patches WHEN NEW.ordinal=1
            BEGIN SELECT RAISE(ABORT,'fault'); END;
            """);
        Assert.ThrowsExactly<IOException>(() => store.TryCommit(Scope, null, batch, "host"));
        Assert.IsNull(store.ReadCheckpoint(Scope));
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
        StorageDatabase.Execute(db, "DROP TRIGGER fault");
        store.TryCommit(Scope, null, batch, "host"); // discard response
        var next = new SqliteNativeIngressStore(path);
        stream.Append(Patch("two"));
        Assert.AreEqual(NativeCommitResult.Conflict, next.TryCommit(Scope, null, stream.Read("root"), "host"));
        var saved = next.ReadCheckpoint(Scope);
        Assert.AreEqual(batch.Next, saved);
        Assert.AreEqual(NativeCommitResult.Committed, next.TryCommit(Scope, saved, stream.Read("root", saved), "host2"));
        Assert.AreEqual(3L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
        Assert.AreEqual(interval.ToString("D"), StorageDatabase.Scalar(db, """
            SELECT interval FROM native_patches WHERE after_position=0 AND next_position=3 AND ordinal=1
            AND host='host' AND session_id='child' AND owner='root' AND history=1
            """));
        Assert.AreEqual(Patch("two").Update.ToJsonString(), StorageDatabase.Scalar(db,
            "SELECT patch FROM native_patches WHERE after_position=3 AND next_position=4 AND ordinal=0 AND host='host2'"));
    }

    [TestMethod]
    public async Task OnlyOneConcurrentWriterCanClaimTheSameRange()
    {
        var path = Database();
        var a = new SqliteNativeIngressStore(path);
        var b = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(10, 10000);
        stream.Append(Patch("same"));
        var first = stream.Read("root");
        stream.Append(Patch("same"));
        var second = stream.Read("root");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<NativeCommitResult> Write(SqliteNativeIngressStore store, NativeIngress.Batch batch)
        {
            await gate.Task;
            return store.TryCommit(Scope, null, batch, "host");
        }
        var tasks = new[] { Write(a, first), Write(b, second) };
        gate.SetResult();
        var results = await Task.WhenAll(tasks);
        CollectionAssert.AreEquivalent(new[] { NativeCommitResult.Conflict, NativeCommitResult.Committed }, results);
        using var db = StorageDatabase.Open(path);
        Assert.AreEqual(a.ReadCheckpoint(Scope)!.Value.Position, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
    }

    [TestMethod]
    public void EmptyAdvanceGapAndScopeIsolation()
    {
        var path = Database();
        var store = new SqliteNativeIngressStore(path);
        var stream = new NativeIngress(1, 10000);
        stream.Append(Patch("other") with { SessionId = "other" });
        var batch = stream.Read("root");
        Assert.IsEmpty(batch.Updates);
        Assert.AreEqual(NativeCommitResult.Committed, store.TryCommit(Scope, null, batch, "host"));
        Assert.AreEqual(NativeCommitResult.Unchanged, store.TryCommit(Scope, batch.Next, stream.Read("root", batch.Next), "host"));
        Assert.IsNull(store.ReadCheckpoint(new("claude", "root")));
        Assert.IsNull(store.ReadCheckpoint(new("codex", "other")));
        var replaced = new NativeIngress(1, 10000);
        Assert.AreEqual(NativeCommitResult.Gap, store.TryCommit(Scope, batch.Next, replaced.Read("root", batch.Next), "new"));
        stream.Append(Patch("lost"));
        stream.Append(Patch("retained"));
        Assert.AreEqual(NativeCommitResult.Gap, store.TryCommit(Scope, batch.Next, stream.Read("root", batch.Next), "host"));
        Assert.AreEqual(batch.Next, store.ReadCheckpoint(Scope));
        using var db = StorageDatabase.Open(path);
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
    }
}
