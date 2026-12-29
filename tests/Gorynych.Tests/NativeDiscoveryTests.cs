using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeDiscoveryTests
{
    static NativeSessionUpdate Row(string root, int index = 0, bool child = false) => new(
        child ? "child" : root, child ? root : null,
        new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = index.ToString() });

    static NativeIngress.Cursor Finish(NativeIngress source, string root)
    {
        var accept = source.BeginReplay(root, out var from, follow: true);
        source.Append(Row(root));
        var cursor = from!.Value;
        Assert.IsTrue(source.SealFollowReply(cursor));
        accept();
        source.RememberOpening(cursor, root);
        return source.Follow(cursor).Batch.Next;
    }

    [TestMethod]
    public async Task WorkspaceHintsBelongToTheirListingConnection()
    {
        await using var old = new JsonRpcConnection(Stream.Null, Stream.Null, "old");
        await using var next = new JsonRpcConnection(Stream.Null, Stream.Null, "next");
        var selection = new NativeDiscovery("test", ["one", "two"]);
        var cwd = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var other = Path.Combine(cwd, "other");
        selection.Remember(old, new(), new() { Sessions = [new() { SessionId = "one", Cwd = cwd }] });
        selection.Remember(old, new() { Cursor = "" }, new() { Sessions = [new() { SessionId = "two", Cwd = other }] });
        Assert.IsNull(selection.ListedWorkspace(next, "one"));
        Assert.IsNull(selection.ListedWorkspace(next, "two"));
        Assert.AreEqual(cwd, selection.ListedWorkspace(old, "one"));
        Assert.AreEqual(other, selection.ListedWorkspace(old, "two"));
        selection.Remember(old, new() { Cwd = cwd + Path.DirectorySeparatorChar }, new());
        Assert.IsNull(selection.ListedWorkspace(old, "one"));
        Assert.AreEqual(other, selection.ListedWorkspace(old, "two"));
        selection.Remember(old, new(), new());
        Assert.IsNull(selection.ListedWorkspace(old, "two"));
    }

    [TestMethod]
    public void FullSelectionStillAllowsReopeningOneOfItsRoots()
    {
        var source = new NativeIngress(64, 4096);
        var cursors = Enumerable.Range(0, NativeDiscovery.Limit).Select(i => Finish(source, $"root-{i}")).ToArray();
        source.BeginReplay("outside", out var extra, follow: true);
        Assert.IsNull(extra);
        foreach (var cursor in cursors) Assert.IsNotNull(source.RetainedOpening(cursor));
        var again = Finish(source, cursors[0].Root);
        Assert.IsTrue(source.Follow(cursors[0]).Batch.Gap);
        Assert.IsNotNull(source.RetainedOpening(again));
        source.Forget(again.Root);
        Assert.IsNotNull(source.RetainedOpening(Finish(source, "outside")));
        foreach (var cursor in cursors.Skip(1)) Assert.IsNotNull(source.RetainedOpening(cursor));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PendingBudgetIsSharedAndReleasedByPageOrDiscard(bool discard)
    {
        var source = new NativeIngress(4, 4096);
        source.BeginReplay("a", out var a, follow: true);
        source.BeginReplay("b", out var b, follow: true);
        for (var i = 0; i < NativeIngress.FollowMaxRows - 1; i++) source.Append(Row("a", i));
        source.Append(Row("b"));
        Assert.IsTrue(source.SealFollowReply(a!.Value));
        source.Append(Row("b", 1));
        Assert.IsFalse(source.SealFollowReply(b!.Value), "The overflow must invalidate the offending opening.");
        if (discard) source.DiscardOpening(a.Value);
        else Assert.HasCount(256, source.Follow(a.Value).Batch.Updates);
        source.BeginReplay("b", out var replacement, follow: true);
        source.DiscardOpening(b.Value); // A late discard cannot release the replacement.
        var count = discard ? NativeIngress.FollowMaxRows : 257;
        for (var i = 0; i < count; i++) source.Append(Row("b", i));
        Assert.IsTrue(source.SealFollowReply(replacement!.Value));
        Assert.HasCount(256, source.Follow(replacement.Value).Batch.Updates);
    }

    [TestMethod]
    public void PendingBytesAreSharedAcrossRootsIncludingChildren()
    {
        const int size = 1 << 20;
        var source = new NativeIngress(4, size * 2);
        source.BeginReplay("a", out var a, follow: true);
        source.BeginReplay("b", out var b, follow: true);
        var first = Row("a");
        var second = Row("b", child: true);
        // Each serialized update also carries a few bytes of JSON and address.
        var payload = new string('x', size);
        first.Update["payload"] = payload;
        second.Update["payload"] = payload;
        for (var i = 0; i < NativeIngress.FollowMaxBytes / size - 1; ++i)
            source.Append(i % 2 == 0 ? first : second);
        source.Append(second);
        Assert.IsFalse(source.SealFollowReply(b!.Value));
        source.Append(first);
        Assert.IsTrue(source.SealFollowReply(a!.Value));
        Assert.HasCount(1, source.Follow(a.Value).Batch.Updates);
    }

    [TestMethod]
    public void OverlappingPagesStayBoundToTheirOwnOpeningAndReply()
    {
        var source = new NativeIngress(1024, 1 << 20);
        var first = source.BeginReplay("a", out var a, follow: true);
        source.Append(Row("a", -1));
        var second = source.BeginReplay("b", out var b, follow: true);
        for (var i = 0; i < 300; i++)
        {
            source.Append(Row("b", i));
            source.Append(Row("a", i));
        }
        Assert.IsTrue(source.SealFollowReply(b!.Value));
        second();
        source.RememberOpening(b.Value, "second");
        source.Append(Row("b", 300));
        Assert.IsTrue(source.SealFollowReply(a!.Value));
        first();
        source.RememberOpening(a.Value, "first");
        var a1 = source.Follow(a.Value);
        var b1 = source.Follow(b.Value);
        Assert.IsTrue(b1.Through < a1.Through);
        Assert.IsNull(source.RetainedOpening(a1.Batch.Next));
        Assert.IsNull(source.RetainedOpening(b1.Batch.Next));
        var b2 = source.Follow(b1.Batch.Next, b1.Through);
        var a2 = source.Follow(a1.Batch.Next, a1.Through);
        Assert.HasCount(45, a2.Batch.Updates);
        Assert.HasCount(44, b2.Batch.Updates);
        Assert.IsTrue(a1.Batch.Updates.Concat(a2.Batch.Updates).All(r => r.SessionId == "a"));
        Assert.IsTrue(b1.Batch.Updates.Concat(b2.Batch.Updates).All(r => r.SessionId == "b"));
        Assert.AreEqual("300", (string?)source.Follow(b2.Batch.Next).Batch.Updates.Single().Update["messageId"]);
        Assert.AreEqual("first", source.RetainedOpening(a2.Batch.Next)?.Answer);
        Assert.AreEqual("second", source.RetainedOpening(b2.Batch.Next)?.Answer);
        source.Forget("a");
        Assert.IsNull(source.RetainedOpening(a2.Batch.Next));
        Assert.AreEqual("second", source.RetainedOpening(b2.Batch.Next)?.Answer);
        Assert.IsTrue(source.Follow(a2.Batch.Next).Batch.Gap);
        Assert.IsFalse(source.Follow(b2.Batch.Next).Batch.Gap);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IdleSubscriptionSurvivesOnlyUnrelatedEviction(bool child)
    {
        var source = new NativeIngress(4, 1024);
        var cursor = Finish(source, "quiet");
        var last = source.Follow(cursor);
        for (var i = 0; i < 20; i++) source.Append(Row("busy", i));
        Assert.IsFalse(last.Changed!.IsCompleted);
        // No recovery of a discarded prefix or general-purpose cursor.
        Assert.IsNull(source.RetainedOpening(cursor));
        Assert.IsTrue(source.Read("quiet", cursor).Gap);
        Assert.IsFalse(source.CoversInput(cursor));
        Assert.IsFalse(source.Unchanged(cursor));
        var next = source.Follow(cursor);
        Assert.IsFalse(next.Batch.Gap);
        Assert.IsEmpty(next.Batch.Updates);
        Assert.IsFalse(source.Unchanged(cursor), "A refresh must not renew an old close request.");
        Assert.IsTrue(source.Unchanged(next.Batch.Next));
        source.Append(Row("quiet", child: child));
        Assert.IsTrue(await next.Changed!.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(source.Unchanged(next.Batch.Next));
        var actual = source.Follow(cursor);
        Assert.IsFalse(actual.Batch.Gap);
        Assert.HasCount(1, actual.Batch.Updates);
        for (var i = 0; i < 20; i++) source.Append(Row("busy", i));
        Assert.IsTrue(source.Follow(cursor).Batch.Gap);
        Assert.IsFalse(source.Follow(actual.Batch.Next).Batch.Gap);
        source.Forget("quiet");
        for (var i = 0; i < 20; i++) source.Append(Row("busy", i));
        Assert.IsTrue(source.Follow(actual.Batch.Next).Batch.Gap);
        Assert.IsFalse(source.Unchanged(actual.Batch.Next));
    }
}
