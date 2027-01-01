using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeRetakeTests
{
    const string Answer = """{"sessionId":"root","configOptions":[]}""";
    static NativeSessionUpdate Row(string id = "root") =>
        new(id, null, new JsonObject { ["sessionUpdate"] = "usage_update" });

    [TestMethod]
    public void IdleViewerCloseIncludesChildActivityButIgnoresOtherRoots()
    {
        var source = new NativeIngress(4, 1024);
        source.BeginReplay("root", out var from, follow: true)();
        var cursor = from!.Value;
        Assert.IsTrue(source.Unchanged(cursor));
        Assert.IsFalse(source.Unchanged(cursor with { Connection = Guid.NewGuid() }));
        Assert.IsFalse(source.Unchanged(cursor with { Position = cursor.Position + 1 }));
        source.Append(Row("other"));
        Assert.IsTrue(source.Unchanged(cursor));
        source.Append(new("child", "root", new JsonObject { ["sessionUpdate"] = "usage_update" }));
        Assert.IsFalse(source.Unchanged(cursor));
        var latest = source.Read("root", cursor).Next;
        Assert.IsTrue(source.Unchanged(latest));
        source.Forget("root");
        Assert.IsFalse(source.Unchanged(latest));
        for (int i = 0; i < 4; i++) source.Append(Row("other"));
        Assert.IsFalse(source.Unchanged(latest), "The ring no longer covers the interval.");
    }

    [TestMethod]
    public async Task OnlyTheExactHostTerminalEndsTheAdoptedTurn()
    {
        await using var rpc = new JsonRpcConnection(Stream.Null, Stream.Null, "owner");
        await using var other = new JsonRpcConnection(Stream.Null, Stream.Null, "other");
        var turn = new SessionFeed.AdoptedTurn(1, "attempt", "agent", 9, "first") { NativeOwner = rpc };
        var row = new JsonObject
        {
            ["turn"] = 9L, ["promptId"] = "attempt", ["result"] = new JsonObject(),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = "first/10" },
        };
        bool Matches() => turn.MatchesNativeEnd("agent", "first", rpc, row);
        Assert.IsTrue(Matches());
        Assert.IsFalse(turn.MatchesNativeEnd("agent", "first", other, row));
        Assert.IsFalse(turn.MatchesNativeEnd("agent", "second", rpc, row));
        Assert.IsFalse(turn.MatchesNativeEnd("other", "first", rpc, row));
        row["error"] = new JsonObject();
        Assert.IsFalse(Matches());
        row.Remove("result");
        Assert.IsTrue(Matches());
        row["promptId"] = "other";
        Assert.IsFalse(Matches());
        row["promptId"] = "attempt";
        row["turn"] = 10L;
        Assert.IsFalse(Matches());
        row["turn"] = 9L;
        foreach (var stamp in new[] { null, "other/10", "first/0", "first/" })
        {
            row["_meta"]![GorynychProtocol.MetaHostSeq] = stamp;
            Assert.IsFalse(Matches());
        }
    }

    [TestMethod]
    public void PilotCreationRetakeIncludesZeroAndStopsAtAnyGap()
    {
        var source = new NativeIngress(3, 4096);
        var start = new NativeIngress.Cursor(source.Boundary().Connection, "root", 0);
        Assert.IsFalse(source.RememberCreation(start with { Connection = Guid.NewGuid() }, 0, Answer));
        Assert.IsFalse(source.RememberCreation(start, 1, Answer));
        Assert.IsFalse(source.RememberCreation(start, 0, new string('x', 512 * 1024 + 1)));
        Assert.IsTrue(source.RememberCreation(start, 0, Answer));
        Assert.IsFalse(source.RememberCreation(start, 0, "another"));
        var empty = source.RetainedOpening(start);
        Assert.IsTrue(empty is { Creation: true, Through: 0, Answer: Answer });
        source.Append(Row());
        source.Append(Row("other"));
        source.Append(Row());
        var at = start with { Position = 3 };
        Assert.AreEqual(empty, source.RetainedOpening(at));
        Assert.AreEqual(2, source.Follow(start).Batch.Updates.Count);
        source.Append(Row("other"));
        Assert.IsNull(source.RetainedOpening(at));
        Assert.IsTrue(source.Follow(start).Batch.Gap);

        var next = start with { Position = 4 };
        source.Forget("root");
        Assert.IsFalse(source.RememberCreation(next, 5, Answer));
        var fresh = next with { Position = 5 };
        source.Append(Row());
        Assert.IsTrue(source.RememberCreation(fresh, 6, Answer));
        Assert.IsNull(source.RetainedOpening(fresh));
        Assert.IsNotNull(source.RetainedOpening(fresh with { Position = 6 }));
        source.BeginReplay("root", out _, follow: true)();
        Assert.IsNull(source.RetainedOpening(fresh with { Position = 7 }));
    }

    [TestMethod]
    public void RetakeStartsAtTheOriginalAcceptedReplyAndRequiresEveryPage()
    {
        var source = new NativeIngress(512, 1 << 20);
        var accept = source.BeginReplay("root", out var from, follow: true);
        var start = from!.Value;
        for (int i = 0; i < 301; i++) source.Append(Row());
        var reply = start with { Position = source.Boundary().Position };
        Assert.IsTrue(source.SealFollowReply(start));
        source.Append(Row());
        accept();
        source.RememberOpening(start, Answer);
        var first = source.Follow(start);
        Assert.IsEmpty(source.CompletedBoundaries());
        Assert.IsNull(source.RetainedOpening(reply));
        var last = source.Follow(first.Batch.Next, first.Through);
        Assert.AreEqual(reply, last.Batch.Next);
        Assert.AreEqual(reply, source.CompletedBoundaries().Single());
        var saved = source.RetainedOpening(reply);
        Assert.IsNotNull(saved);
        Assert.AreEqual(start, saved.Start);
        Assert.AreEqual(reply.Position, saved.Through);
        Assert.AreEqual(Answer, saved.Answer);
        var live = source.Follow(reply);
        Assert.HasCount(1, live.Batch.Updates);
        Assert.AreEqual(saved, source.RetainedOpening(live.Batch.Next));
        Assert.IsNull(source.RetainedOpening(start));
        Assert.IsNull(source.RetainedOpening(reply with { Connection = Guid.NewGuid() }));
        Assert.IsNull(source.RetainedOpening(reply with { Root = "other" }));
        Assert.IsNull(source.RetainedOpening(reply with { Position = live.Batch.Next.Position + 1 }));
        source.Forget("other");
        Assert.AreEqual(saved, source.RetainedOpening(reply));
        source.Forget("root");
        Assert.IsEmpty(source.CompletedBoundaries());
        Assert.IsNull(source.RetainedOpening(reply));
    }

    [TestMethod]
    [DataRow("unsealed")]
    [DataRow("unaccepted")]
    [DataRow("foreign")]
    [DataRow("oversized")]
    [DataRow("discarded")]
    [DataRow("evicted")]
    [DataRow("reopened")]
    public void MissingRetakeEvidenceCannotBeRepairedByALaterRow(string fault)
    {
        var source = new NativeIngress(4, 1024);
        var accept = source.BeginReplay("root", out var from, follow: true);
        var start = from!.Value;
        source.Append(Row());
        if (fault != "unsealed") Assert.IsTrue(source.SealFollowReply(start));
        if (fault != "unaccepted") accept();
        source.RememberOpening(fault == "foreign" ? start with { Root = "another" } : start,
            fault == "oversized" ? new string('\u03c0', (256 << 10) + 1) : Answer);
        if (fault == "discarded") source.DiscardOpening(start);
        var input = source.Follow(start).Batch.Next;
        source.Append(Row());
        if (fault == "evicted")
        {
            source.Append(Row("other"));
            source.Append(Row("other"));
            Assert.IsTrue(source.Covers(input), "The suffix alone would still be readable.");
        }
        if (fault == "reopened") source.BeginReplay("root", out _, follow: true)();
        Assert.IsEmpty(source.CompletedBoundaries());
        Assert.IsNull(source.RetainedOpening(input));
        Assert.AreEqual(0, NativeHostRead.RetakeReply(source, input).Count);
    }
}
