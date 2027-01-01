using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeFollowTests
{
    static NativeSessionUpdate Frame(int index, string id = "root") =>
        new(id, null, new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = index.ToString() });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TheRetainedWireSizeIncludesBothAddressesAndPreservesNullPatches(bool child)
    {
        const string root = "r\u00f8ot";
        var id = child ? "c\u00e9" : root;
        var owner = child ? root : null;
        var patch = JsonNode.Parse("""
            {"sessionUpdate":"session_info_update","title":"\u0416\ud83d\udc09\n<&>","_meta":{"note":null,"n":1.20},"providers":[null,"x"]}
            """)!.AsObject();
        var original = patch.ToJsonString();
        int Bytes(string text) => System.Text.Encoding.UTF8.GetByteCount(text);
        var length = Bytes(id) + Bytes(owner ?? "") + Bytes(original);
        var fits = new NativeIngress(3, length);
        var shortByOne = new NativeIngress(3, length - 1);
        var update = new NativeSessionUpdate(id, owner, patch);
        fits.Append(update);
        shortByOne.Append(update);
        patch["_meta"]!["note"] = "later";
        patch.Remove("title");

        var batch = fits.Read(root);
        Assert.IsFalse(batch.Gap);
        var retained = batch.Updates.Single();
        Assert.AreEqual(id, retained.SessionId);
        Assert.AreEqual(owner, retained.OwnerSessionId);
        Assert.AreEqual(original, retained.Update.ToJsonString());
        retained.Update.Remove("_meta");
        Assert.AreEqual(original, fits.Read(root).Updates.Single().Update.ToJsonString());
        Assert.IsTrue(shortByOne.Read(root).Gap);
    }

    [TestMethod]
    public async Task HistoryAndLiveTrafficHaveIndependentBudgets()
    {
        var stream = new NativeIngress(4, 1024);
        var accept = stream.BeginReplay("root", out var from, follow: true);
        for (int i = 0; i < 5000; i++)
        {
            stream.Append(Frame(i));
            if (i % 3 == 0) stream.Append(Frame(i, "other"));
        }
        accept();
        var cursor = from!.Value;
        Assert.IsTrue(stream.Read("root", cursor).Gap);
        var page = stream.Follow(cursor);
        var end = page.Through;
        Assert.IsTrue(page.Batch.Next.Position < end);
        // New traffic arrives before the last history page has left the host.
        stream.Append(Frame(5000));
        stream.Append(Frame(5001, "other"));
        int n = 0;
        while (true)
        {
            Assert.AreEqual(end, page.Through);
            Assert.IsFalse(page.Batch.Gap);
            Assert.IsGreaterThan(cursor.Position, page.Batch.Next.Position);
            foreach (var row in page.Batch.Updates) Assert.AreEqual((n++).ToString(), (string?)row.Update["messageId"]);
            cursor = page.Batch.Next;
            if (cursor.Position == end) break;
            Assert.IsNull(page.Changed);
            page = stream.Follow(cursor, end);
        }
        Assert.AreEqual(5000, n);
        Assert.IsTrue(await page.Changed!);
        var live = stream.Follow(cursor);
        Assert.HasCount(1, live.Batch.Updates);
        Assert.AreEqual("5000", (string?)live.Batch.Updates[0].Update["messageId"]);
        Assert.IsFalse(live.Changed!.IsCompleted);
        stream.Append(Frame(5002, "other"));
        var skip = stream.Follow(live.Batch.Next);
        Assert.IsEmpty(skip.Batch.Updates);
        Assert.AreEqual(live.Batch.Next.Position + 1, skip.Batch.Next.Position);
        Assert.IsFalse(await live.Changed);
        stream.Append(Frame(5003));
        Assert.IsTrue(await skip.Changed!);
        Assert.IsTrue(stream.Follow(from.Value).Batch.Gap);
    }

    [TestMethod]
    [DataRow("evicted")]
    [DataRow("forgotten")]
    [DataRow("reopened")]
    [DataRow("oversized")]
    public async Task AResetCannotSupplyAnOrphanedTail(string mode)
    {
        var stream = new NativeIngress(4, 1024);
        var accept = stream.BeginReplay("root", out var from, follow: true);
        stream.Append(Frame(0));
        accept();
        var first = stream.Follow(from!.Value);
        switch (mode)
        {
            case "forgotten": stream.Forget("root"); break;
            case "reopened": stream.BeginReplay("root", out _, follow: true)(); break;
            case "oversized": stream.Append(new("root", null, new() { ["x"] = new string('x', 2048) })); break;
            default: for (int i = 1; i <= 5; i++) stream.Append(Frame(i)); break;
        }
        Assert.IsTrue(await first.Changed!.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsTrue(stream.Follow(first.Batch.Next).Batch.Gap);
    }

    [TestMethod]
    public async Task ReplyPrecedesTheFirstPullAndDoesNotSwallowTheFirstLiveRow()
    {
        var stream = new NativeIngress(4, 1024);
        var accept = stream.BeginReplay("root", out var from, follow: true);
        var start = from!.Value;
        for (int i = 0; i < 300; i++) stream.Append(Frame(i));
        var end = stream.Boundary().Position;
        Assert.IsFalse(stream.SealFollowReply(start with { Position = 0 }));
        Assert.IsTrue(stream.SealFollowReply(start));
        accept();
        stream.Append(Frame(300));
        Assert.IsFalse(stream.SealFollowReply(start));
        Assert.IsTrue(stream.Follow(start, end + 1).Batch.Gap);
        var first = stream.Follow(start);
        Assert.AreEqual(end, first.Through);
        Assert.HasCount(256, first.Batch.Updates);
        var last = stream.Follow(first.Batch.Next, first.Through);
        Assert.HasCount(44, last.Batch.Updates);
        Assert.AreEqual(end, last.Batch.Next.Position);
        Assert.IsTrue(await last.Changed!.WaitAsync(TimeSpan.FromSeconds(2)));
        var live = stream.Follow(last.Batch.Next);
        Assert.HasCount(1, live.Batch.Updates);
        Assert.AreEqual("300", (string?)live.Batch.Updates.Single().Update["messageId"]);
    }

    [TestMethod]
    public void ReleasingARejectedOpeningCannotEvictANewerReplayOrTheLiveRing()
    {
        var stream = new NativeIngress(4, 1024);
        stream.BeginReplay("root", out var obsolete, follow: true);
        stream.Append(Frame(-1));
        var accepted = stream.BeginReplay("root", out var start, follow: true);
        for (int i = 0; i < 600; i++) stream.Append(Frame(i));
        Assert.IsTrue(stream.SealFollowReply(start!.Value));
        accepted();
        var first = stream.Follow(start.Value);
        Assert.HasCount(256, first.Batch.Updates);
        void Discard(NativeIngress.Cursor cursor) => NativeHostRead.Reply(stream, cursor.Root, new()
        {
            ["root"] = cursor.Root, ["connection"] = cursor.Connection.ToString("D"),
            ["position"] = cursor.Position, ["discardOpening"] = true,
        });

        Discard(obsolete!.Value);
        Discard(start.Value with { Connection = Guid.NewGuid() });
        Discard(start.Value with { Root = "other" });
        Discard(first.Batch.Next);
        var second = stream.Follow(first.Batch.Next, first.Through);
        Assert.HasCount(256, second.Batch.Updates);
        Discard(start.Value);
        Discard(start.Value);
        Assert.IsTrue(stream.Follow(second.Batch.Next, first.Through).Batch.Gap);
        var ring = stream.Read("root", start.Value with { Position = first.Through - 1 });
        Assert.IsFalse(ring.Gap);
        Assert.AreEqual("599", (string?)ring.Updates.Single().Update["messageId"]);
    }

    [TestMethod]
    public void TheOldWindowCanNeverClaimANewConnection()
    {
        var first = new NativeIngress(8, 1024);
        var next = new NativeIngress(8, 1024);
        var start = first.Boundary();
        next.Append(Frame(0));
        Assert.IsTrue(next.Follow(new(start.Connection, "root", start.Position)).Batch.Gap);
        var cursor = new NativeIngress.Cursor(next.Boundary().Connection, "root", 0);
        Assert.IsTrue(next.Follow(cursor, 3).Batch.Gap);
        var frame = new JsonObject
        {
            ["connection"] = cursor.Connection.ToString("D"), ["position"] = 0L, ["follow"] = true,
        };
        var reply = NativeHostRead.Reply(next, "root", frame, out var signal);
        Assert.IsNotNull(signal);
        Assert.AreEqual(1L, (long)reply["_meta"]![NativeHostRead.Key]!["through"]!);
        Assert.IsFalse(NativeHostRead.Decode(reply, "root", cursor)!.Gap);
        next.Disarm("root", signal);
    }
}
