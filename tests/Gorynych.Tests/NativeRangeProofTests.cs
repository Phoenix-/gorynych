using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeRangeProofTests
{
    static readonly NativeScope Scope = new("test", "root");

    static NativeIngress Stream()
    {
        var stream = new NativeIngress(64, 65536);
        stream.Created(Scope.Root, stream.BeforeNew());
        stream.Append(new(Scope.Root, null, JsonNode.Parse(
            """{"sessionUpdate":"state_update","state":"idle","background":[]}""")!.AsObject()));
        return stream;
    }

    static NativeIngress.HostCut Cut(NativeIngress stream)
    {
        var wire = NativeHostRead.Reply(stream, Scope.Root, new() { ["capture"] = true });
        return NativeHostRead.DecodeBase(JsonNode.Parse(wire.ToJsonString()),
            new(stream.ConnectionId, Scope.Root, 0))!;
    }

    static JsonObject Pull(NativeIngress stream, NativeIngress.Cursor after) =>
        NativeHostRead.Reply(stream, Scope.Root, new()
        {
            ["connection"] = after.Connection.ToString("D"), ["position"] = after.Position
        });

    [TestMethod]
    public async Task NativeDialogueCommitsOnlyOneInputRevisionPerExpectedDigest()
    {
        var stream = Stream();
        var cut = Cut(stream);
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var store = new SqliteNativeIngressStore(path, 1024 * 1024, 128 * 1024, 128 * 1024);
        var route = new NativeRouteChange(Scope, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        var oversized = new SqliteNativeIngressStore.DialogueData(new string('x', 1024 * 1024), "large");
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            store.InstallDialogue(Scope, route.Token, null, cut, "host", null, oversized));
        Assert.IsNull(store.ReadCheckpoint(Scope));
        Assert.IsNull(store.ReadDialogueData(Scope));

        var first = new SqliteNativeIngressStore.DialogueData("[]", "first");
        Assert.AreEqual(NativeCommitResult.Committed,
            store.InstallDialogue(Scope, route.Token, null, cut, "host", null, first));
        var unchanged = NativeHostRead.Decode(Pull(stream, cut.End), Scope.Root, cut.End)!;
        NativeCommitResult Save(Guid token, string expected, SqliteNativeIngressStore.DialogueData inputs) =>
            store.CommitDialogue(Scope, token, cut.End, unchanged, "host", expected, inputs);

        var results = await Task.WhenAll(new[] { "a", "b" }.Select(id =>
            Task.Run(() => Save(route.Token, first.Digest, new(id, id)))));
        CollectionAssert.AreEquivalent(new[] { NativeCommitResult.Committed, NativeCommitResult.Conflict }, results);
        var winner = store.ReadDialogueData(Scope)!;
        Assert.AreEqual(cut.End, store.ReadCheckpoint(Scope));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(route.Token, first.Digest, winner));
        Assert.AreEqual(NativeCommitResult.Conflict, Save(Guid.NewGuid(), winner.Digest, winner));
        Assert.AreEqual(NativeCommitResult.Unchanged, Save(route.Token, winner.Digest, winner));

        stream.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "other" }));
        var empty = NativeHostRead.Decode(Pull(stream, cut.End), Scope.Root, cut.End)!;
        Assert.IsEmpty(empty.Updates);
        Assert.ThrowsExactly<SqliteNativeIngressStore.CapacityExceededException>(() =>
            store.CommitDialogue(Scope, route.Token, cut.End, empty, "host", winner.Digest, oversized));
        Assert.AreEqual(cut.End, store.ReadVerifiedView(Scope)!.Checkpoint);
        Assert.AreEqual(winner, store.ReadDialogueData(Scope));
        var next = new SqliteNativeIngressStore.DialogueData(winner.Json, "advanced");
        Assert.AreEqual(NativeCommitResult.Committed,
            store.CommitDialogue(Scope, route.Token, cut.End, empty, "host", winner.Digest, next));
        Assert.AreEqual(NativeCommitResult.Conflict,
            store.CommitDialogue(Scope, route.Token, cut.End, empty, "host", next.Digest, next));
        var reopened = store.ReadDialogueView(Scope)!;
        Assert.AreEqual(next, reopened.Inputs);
        Assert.IsTrue(reopened.CoversPublication(cut.End));
        Assert.AreEqual(empty.Next, reopened.Checkpoint);
    }

    [TestMethod]
    public void SourceProofBindsContentPredecessorAndRouteBeforeCommit()
    {
        var stream = Stream();
        var cut = Cut(stream);
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var store = new SqliteNativeIngressStore(path);
        var route = new NativeRouteChange(Scope, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, null, cut, "host"));
        var writer = store.Bind(Scope, route.Token);
        stream.Append(new(Scope.Root, null, JsonNode.Parse(
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","rawOutput":null,"title":"\u0442\u0435\u0441\u0442 <&>"}""")!.AsObject()));
        var response = Pull(stream, cut.End);
        var decoded = NativeHostRead.Decode(JsonNode.Parse(response.ToJsonString()), Scope.Root, cut.End)!;
        Assert.IsNotNull(decoded.Proof);
        Assert.IsNull(NativeHostRead.Decode(response, Scope.Root, cut.End with { Position = 0 }));
        var payload = response["_meta"]![NativeHostRead.Key]!;
        payload["rows"]![0]!["update"]!.AsObject().Remove("rawOutput");
        Assert.IsNull(NativeHostRead.Decode(response, Scope.Root, cut.End));
        decoded.Updates[0].Update.Remove("rawOutput");
        Assert.ThrowsExactly<InvalidDataException>(() => writer.TryCommit(Scope, cut.End, decoded, "host"));
        Assert.AreEqual(cut.End, store.ReadVerifiedView(Scope)!.Checkpoint);
        var clean = NativeHostRead.Decode(Pull(stream, cut.End), Scope.Root, cut.End)!;
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, cut.End, clean, "host"));
        Assert.AreEqual(clean.Next, store.ReadVerifiedView(Scope)!.Checkpoint);
        // The last real root position inside a mixed batch cannot be
        // recovered from its count. A subsequent empty pull cannot fix it.
        void Other() => stream.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "other" }));
        stream.Append(new(Scope.Root, null, new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t", ["title"] = "later"
        }));
        var inside = clean.Next with { Position = clean.Next.Position + 1 };
        Other();
        var mixed = NativeHostRead.Decode(Pull(stream, clean.Next), Scope.Root, clean.Next)!;
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, clean.Next, mixed, "host"));
        Other();
        var suffix = NativeHostRead.Decode(Pull(stream, mixed.Next), Scope.Root, mixed.Next)!;
        Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, mixed.Next, suffix, "host"));
        var verified = store.ReadVerifiedView(Scope)!;
        Assert.IsFalse(verified.CoversPublication(inside));
        Assert.IsFalse(verified.CoversPublication(clean.Next));
        Assert.IsTrue(verified.CoversPublication(mixed.Next));
    }

    [TestMethod]
    public void LegacyRowsStayDiagnosticUntilFreshCutAndEmptyAdvanceIsAtomic()
    {
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var stream = Stream();
        var store = new SqliteNativeIngressStore(path);
        var route = new NativeRouteChange(Scope, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        var legacy = Cut(stream) with { Proof = null };
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, null, legacy, "host"));
        using (var db = StorageDatabase.Open(path)) StorageDatabase.Execute(db, "DROP TABLE native_ranges");
        store = new(path);
        Assert.AreEqual(legacy.End, store.ReadView(Scope)!.Checkpoint);
        Assert.IsNull(store.ReadVerifiedView(Scope));
        Assert.IsFalse(store.ReadView(Scope)!.CoversPublication(legacy.End));

        void AdvanceOther() => stream.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "other" }));
        AdvanceOther();
        var cut = Cut(stream);
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, legacy.End, cut, "host"));
        var writer = store.Bind(Scope, route.Token);
        var after = cut.End;
        for (int i = 0; i < 2; i++)
        {
            AdvanceOther();
            var empty = NativeHostRead.Decode(Pull(stream, after), Scope.Root, after)!;
            Assert.IsEmpty(empty.Updates);
            if (i == 0)
            {
                using var db = StorageDatabase.Open(path);
                StorageDatabase.Execute(db, """
                    CREATE TRIGGER fail_range AFTER INSERT ON native_ranges
                    BEGIN SELECT RAISE(ABORT,'abort'); END;
                    """);
                Assert.ThrowsExactly<IOException>(() => writer.TryCommit(Scope, after, empty, "host"));
                Assert.AreEqual(after, store.ReadVerifiedView(Scope)!.Checkpoint);
                StorageDatabase.Execute(db, "DROP TRIGGER fail_range");
            }
            Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(Scope, after, empty, "host"));
            Assert.AreEqual(NativeCommitResult.Conflict, writer.TryCommit(Scope, after, empty, "host"));
            after = empty.Next;
            Assert.AreEqual(after, new SqliteNativeIngressStore(path).ReadVerifiedView(Scope)!.Checkpoint);
        }
        Assert.AreEqual(NativeCommitResult.Unchanged, store.InstallBase(Scope, route.Token, legacy.End, cut, "host"));
        Assert.AreEqual(after, store.ReadVerifiedView(Scope)!.Checkpoint);
        var verified = store.ReadVerifiedView(Scope)!;
        Assert.IsTrue(verified.CoversPublication(cut.End));
        Assert.IsTrue(verified.CoversPublication(after));
        Assert.IsFalse(verified.CoversPublication(null));
        Assert.IsFalse(verified.CoversPublication(legacy.End));
        Assert.IsFalse(verified.CoversPublication(after with { Position = after.Position - 1 }));
        Assert.IsFalse(verified.CoversPublication(cut.End with { Connection = Guid.NewGuid() }));
        var next = Cut(stream);
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, after, next, "host"));
        Assert.AreEqual(next.End, store.ReadVerifiedView(Scope)!.Checkpoint);
        using var snapshot = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual(2L, StorageDatabase.Scalar(snapshot, "SELECT count(*) FROM native_ranges WHERE retired_view<>0"));
        Assert.AreEqual(0L, StorageDatabase.Scalar(snapshot, "SELECT count(*) FROM native_ranges WHERE retired_view=0"));
    }
}
