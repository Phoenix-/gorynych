using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;
using Data = Gorynych.Service.SqliteNativeIngressStore.DialogueData;

namespace Gorynych.Tests;

// Storage treats the serialized input and its Runtime digest as opaque.
// Check both halves of a commit independently, including SQLite side effects.
[TestClass]
public sealed class NativeAtomicStorageTests
{
    static readonly NativeScope Scope = new("test", "atomic");
    static readonly Data Initial = new("[]", "initial");
    const int KiB = 1024;
    readonly string path = Path.Combine(TestDirs.New(), "capture.db");
    readonly NativeIngress stream = new(64, 2 * 1024 * KiB);
    readonly NativeRouteChange route;

    public NativeAtomicStorageTests()
    {
        stream.Created(Scope.Root, stream.BeforeNew());
        stream.Append(new(Scope.Root, null, new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray()
        }));
        route = new(Scope, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, Open().ChangeRoute(route));
    }

    SqliteNativeIngressStore Open() => new(path, 1024 * KiB, 128 * KiB, 128 * KiB);

    NativeIngress.HostCut Cut() => NativeHostRead.DecodeBase(
        NativeHostRead.Reply(stream, Scope.Root, new() { ["capture"] = true }),
        new(stream.ConnectionId, Scope.Root, 0))!;

    NativeIngress.Batch Pull(NativeIngress.Cursor after) => NativeHostRead.Decode(
        NativeHostRead.Reply(stream, Scope.Root, new()
        {
            ["connection"] = after.Connection.ToString("D"), ["position"] = after.Position
        }), Scope.Root, after)!;

    void Append(int kb) => stream.Append(new(Scope.Root, null, new JsonObject
    {
        ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t",
        ["rawOutput"] = new string('x', kb * KiB)
    }));

    void Execute(string sql)
    {
        using var db = StorageDatabase.Open(path);
        StorageDatabase.Execute(db, sql);
    }

    long Count(string query)
    {
        using var db = StorageDatabase.OpenReadOnly(path);
        return (long)StorageDatabase.Scalar(db, query)!;
    }

    [TestMethod]
    public void InitialInputsCannotBorrowTheBaseReplacementAllowance()
    {
        Append(540);
        var cut = Cut();
        NativeCommitResult Start(Data? input) =>
            Open().InstallDialogue(Scope, route.Token, null, cut, "host", null, input);
        var large = new Data(new string('x', 156 * KiB), "large");
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() => Start(large));
        Assert.IsNull(Open().ReadCheckpoint(Scope));
        Assert.IsNull(Open().ReadDialogueData(Scope));
        Assert.AreEqual(0L, Count("SELECT count(*) FROM native_bases"));
        Assert.AreEqual(128L * KiB, Count("SELECT pages FROM native_root_reserves") * Count("PRAGMA page_size"));
        Assert.AreEqual(NativeCommitResult.Committed, Start(null));
        Assert.AreEqual(NativeCommitResult.Conflict, Start(Initial));
        var poll = Pull(cut.End);
        Assert.AreEqual(NativeCommitResult.Committed, Open().CommitDialogue(Scope, route.Token,
            cut.End, poll, "host", null, Initial));
        Assert.AreEqual(Initial, Open().ReadDialogueView(Scope)!.Inputs);
        Assert.AreEqual(NativeCommitResult.Conflict, Open().CommitDialogue(Scope, route.Token,
            cut.End, poll, "host", Initial.Digest, null));
    }

    [TestMethod]
    [DataRow("native_dialogue_v1")]
    [DataRow("native_root_reserves")]
    public void AbortAndRetryKeepTheArchiveBalanceAndVerifiedPrefixTogether(string table)
    {
        var cut = Cut();
        Assert.AreEqual(NativeCommitResult.Committed, Open().InstallDialogue(Scope, route.Token,
            null, cut, "host", null, Initial));
        var other = new NativeEnduranceTests.Producer(Open(), "other", 0);
        other.Turn(0, new JsonObject { ["payload"] = new string('y', 128 * KiB) });
        Assert.IsTrue(other.Flush(Open()));
        var current = new NativeEnduranceTests.Producer(Open(), "other", 1);
        var before = Open().ReadDialogueView(Scope)!;
        Append(256);
        var batch = Pull(cut.End);
        var update = new Data(new string('d', 156 * KiB), "next");
        NativeCommitResult Save() => Open().CommitDialogue(Scope, route.Token, cut.End,
            batch, "host", Initial.Digest, update);
        Execute($"""
            CREATE TRIGGER interrupt AFTER UPDATE ON {table}
            BEGIN SELECT RAISE(ABORT,'stop after write'); END;
            """);
        var error = Assert.ThrowsExactly<IOException>(() => Save());
        StringAssert.Contains(error.InnerException!.Message, "stop after write");
        var reopened = Open().ReadDialogueView(Scope)!;
        Assert.AreEqual(cut.End, reopened.Checkpoint);
        Assert.AreEqual(before.DialogueChain, reopened.DialogueChain);
        Assert.AreEqual(Initial, reopened.Inputs);
        Assert.IsEmpty(reopened.Tail);
        Assert.AreEqual(1L, Count("SELECT count(*) FROM native_retired_views"));
        Assert.AreEqual(3L, Count("SELECT count(*) FROM native_retired_patches"));
        Assert.AreEqual(1L, Count("SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
        Assert.AreEqual(0L, Count("SELECT count(*) FROM native_ranges WHERE retired_view=0"));
        Assert.AreEqual(256L * KiB, Count("SELECT sum(pages) FROM native_root_reserves") * Count("PRAGMA page_size"));
        Execute("DROP TRIGGER interrupt");
        Assert.AreEqual(NativeCommitResult.Committed, Save());
        Assert.AreEqual(NativeCommitResult.Conflict, Save());
        var after = Open().ReadDialogueView(Scope)!;
        Assert.AreEqual(batch.Next, after.Checkpoint);
        Assert.AreEqual(update, after.Inputs);
        Assert.AreNotEqual(before.DialogueChain, after.DialogueChain);
        Assert.IsTrue(JsonNode.DeepEquals(batch.Updates.Single().Update, after.Tail.Single().Update));
        Assert.AreEqual(0L, Count("SELECT count(*) FROM native_retired_views"));
        Assert.AreEqual(1L, Count("SELECT count(*) FROM native_ranges"));
        Assert.IsTrue(Count("SELECT pages FROM native_root_reserves WHERE root='atomic'") * Count("PRAGMA page_size") < 128 * KiB);
        Assert.AreEqual(128L * KiB, Count("SELECT pages FROM native_root_reserves WHERE root='other'") * Count("PRAGMA page_size"));
        current.Verify(Open());
    }

    [TestMethod]
    public void InputOnlyRetryChecksBothThePredecessorAndTheBytes()
    {
        var cut = Cut();
        Assert.AreEqual(NativeCommitResult.Committed, Open().InstallDialogue(Scope, route.Token,
            null, cut, "host", null, Initial));
        var poll = Pull(cut.End);
        NativeCommitResult Save(string expected, Data input) =>
            Open().CommitDialogue(Scope, route.Token, cut.End, poll, "host", expected, input);
        var next = new Data("[1]", "next");
        Assert.AreEqual(NativeCommitResult.Committed, Save(Initial.Digest, next));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(Initial.Digest, next));
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(next.Digest, next));
        var inconsistent = next with { Json = "[2]" };
        Assert.AreEqual(NativeCommitResult.Conflict, Save(next.Digest, inconsistent));
        Assert.IsFalse(Open().SaveDialogueData(Scope, route.Token, cut.End, next.Digest, inconsistent));
        Assert.AreEqual(next, Open().ReadDialogueView(Scope)!.Inputs);
    }

    [TestMethod]
    [DataRow("UPDATE", "native_dialogue_v1")]
    [DataRow("UPDATE", "native_checkpoints")]
    [DataRow("INSERT", "native_ranges")]
    [DataRow("INSERT", "native_patches")]
    public void IgnoredWriteCannotPublishANewCheckpoint(string operation, string table)
    {
        var cut = Cut();
        Assert.AreEqual(NativeCommitResult.Committed, Open().InstallDialogue(Scope, route.Token,
            null, cut, "host", null, Initial));
        Execute($"""
            CREATE TRIGGER skip_inputs BEFORE {operation} ON {table}
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Append(1);
        var batch = Pull(cut.End);
        Assert.ThrowsExactly<InvalidDataException>(() => Open().CommitDialogue(Scope, route.Token, cut.End,
            batch, "host", Initial.Digest, new("[1]", "changed")));
        var view = Open().ReadDialogueView(Scope)!;
        Assert.AreEqual(Initial, view.Inputs);
        Assert.AreEqual(cut.End, view.Checkpoint);
        Assert.IsEmpty(view.Tail);
    }

    [TestMethod]
    public void SkippedBaseCannotLeaveOrphanedInputs()
    {
        Execute("""
            CREATE TRIGGER skip_base BEFORE INSERT ON native_bases
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        var cut = Cut();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Open().InstallDialogue(Scope, route.Token, null, cut, "host", null, Initial));
        Assert.IsNull(Open().ReadCheckpoint(Scope));
        Assert.IsNull(Open().ReadDialogueData(Scope));
    }
}
