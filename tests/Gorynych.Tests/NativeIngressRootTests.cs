using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeIngressRootTests
{
    static NativeSessionUpdate Patch(string root, string text, string? child = null) =>
        new(child ?? root, child == null ? null : root, new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
        });

    [TestMethod]
    public void HeavyResumeDoesNotBreakAnIdleRootOrALaterNewRoot()
    {
        var stream = new NativeIngress(4096, 4 * 1024 * 1024);
        var db = new SqliteNativeIngressStore(Path.Combine(TestDirs.New(), "ingress.db"));
        var scope = new NativeScope("codex-acp", "idle");
        stream.Append(Patch("idle", "saved"));
        var first = stream.Read("idle");
        Assert.AreEqual(NativeCommitResult.Committed, db.TryCommit(scope, null, first, "host"));
        var accept = stream.BeginReplay("busy");
        for (int i = 0; i < 80; i++)
            stream.Append(Patch("busy", new string('x', 65536)) with { History = true });
        accept();
        Assert.IsTrue(stream.Read("busy").Gap);
        Assert.IsNull(stream.ReadReplay("busy"));
        var idle = stream.Read("idle", first.Next);
        Assert.IsFalse(idle.Gap, "all lost idle events were already committed");
        Assert.IsEmpty(idle.Updates);
        Assert.AreEqual(NativeCommitResult.Committed, db.TryCommit(scope, first.Next, idle, "host"));
        Assert.IsTrue(stream.Read("idle").Gap, "a cold reader really lost the saved row");
        stream.Append(Patch("new", "one"));
        stream.Append(Patch("idle", "two"));
        var cold = NativeHostRead.Decode(NativeHostRead.Reply(stream, "new", new()), "new", null);
        Assert.IsNotNull(cold);
        Assert.IsFalse(cold.Gap);
        Assert.AreEqual("one", (string?)cold.Updates.Single().Update["content"]!["text"]);
        var tail = stream.Read("idle", db.ReadCheckpoint(scope));
        Assert.IsFalse(tail.Gap);
        Assert.AreEqual("two", (string?)tail.Updates.Single().Update["content"]!["text"]);
    }

    [TestMethod]
    public void EvictedChildBelongsToOwnerAndEqualityIsSafe()
    {
        var stream = new NativeIngress(1, 4096);
        var before = stream.Read("parent").Next;
        stream.Append(Patch("parent", "first", "child"));
        var after = stream.Read("parent").Next;
        stream.Append(Patch("other", "second"));
        stream.Append(Patch("parent", "third"));
        Assert.IsTrue(stream.Read("parent", before).Gap);
        Assert.IsFalse(stream.Read("parent", after).Gap);
        Assert.IsFalse(stream.Read("unrelated").Gap);
        Assert.IsTrue(stream.Read("parent", after with { Position = -1 }).Gap);
    }

    [TestMethod]
    public void OversizedPatchInvalidatesOnlyItsOwner()
    {
        var stream = new NativeIngress(8, 1024);
        stream.Append(Patch("quiet", "still here"));
        stream.Append(Patch("busy", new string('x', 2048), "child"));
        Assert.IsTrue(stream.Read("busy").Gap);
        Assert.HasCount(1, stream.Read("quiet").Updates);
    }

    [TestMethod]
    public void NewRootCanProveOpeningAcrossUnrelatedEviction()
    {
        var stream = new NativeIngress(2, 2048);
        var start = stream.BeforeNew();
        stream.Append(Patch("other", "lost"));
        stream.Append(Patch("other", "kept"));
        stream.Append(new("fresh", null, new() { ["sessionUpdate"] = "state_update",
            ["state"] = "idle", ["background"] = new JsonArray() }));
        stream.Created("fresh", start);
        Assert.IsNotNull(stream.Capture("fresh"));
        Assert.IsFalse(stream.Read("fresh").Gap);
    }

    [TestMethod]
    public void LosingBookkeepingNeverGrantsAccessToAnUnprovenSuffix()
    {
        var stream = new NativeIngress(1, 4096);
        stream.Append(Patch("first", "lost"));
        var safe = stream.Read("quiet").Next;
        for (int i = 0; i <= NativeIngress.MaxLossRoots; i++)
            stream.Append(Patch($"r{i}", "noise"));
        Assert.AreEqual("unknown-eviction", stream.Read("first").GapReason);
        Assert.IsTrue(stream.Read("quiet").Gap);
        Assert.IsFalse(stream.Read("quiet", safe).Gap);
        Assert.IsTrue(stream.Read("r0", safe with { Root = "r0" }).Gap);
    }

    [TestMethod]
    public void ResumeStillRequiresABaseEvenWhenAllHistoryFits()
    {
        var stream = new NativeIngress(4, 4096);
        var accept = stream.BeginReplay("r");
        stream.Append(Patch("r", "history") with { History = true });
        stream.Append(new("r", null, new() { ["sessionUpdate"] = "replay_complete" }));
        accept();
        stream.Append(Patch("r", "tail"));
        string? reason = null;
        var reply = NativeHostRead.Reply(stream, "r", new(), message => reason = message);
        StringAssert.Contains(reason!, "gap resume");
        Assert.IsTrue(NativeHostRead.Decode(reply, "r", null)!.Gap);
        var slice = stream.ReadReplay("r");
        Assert.IsNotNull(slice);
        Assert.HasCount(1, stream.Read("r", slice.End).Updates);
        stream.Append(Patch("other", "noise"));
        Assert.IsNull(stream.ReadReplay("r"));
        Assert.AreEqual("root-eviction", stream.Read("r").GapReason);
        Assert.IsFalse(stream.Read("other").Gap);
    }

    [TestMethod]
    public void MixedReadsMatchAnIndependentPositionTrace()
    {
        const int capacity = 7;
        var stream = new NativeIngress(capacity, 65536);
        var random = new Random(207);
        string[] roots = ["a", "b", "c", "d", "new"];
        var trace = new List<(string Root, bool Marker, long Position)>();
        for (int position = 1; position <= 500; position++)
        {
            var owner = roots[random.Next(4)];
            var marker = random.Next(12) == 0;
            if (marker) stream.Forget(owner);
            else stream.Append(new(position % 2 == 0 ? owner + "-child" : owner, position % 2 == 0 ? owner : null,
                new() { ["sessionUpdate"] = "future", ["sequence"] = position }));
            trace.Add((owner, marker, position));
            foreach (var root in roots)
            {
                var after = random.Next(Math.Max(0, position - 25), position + 1);
                var expected = trace.Where(row => row.Root == root && row.Position > after).ToArray();
                var gap = expected.Any(row => row.Marker || row.Position <= position - capacity);
                var batch = stream.Read(root, new NativeIngress.Cursor(stream.ConnectionId, root, after));
                Assert.AreEqual(gap, batch.Gap);
                Assert.AreEqual((long)position, batch.Next.Position);
                if (gap) Assert.IsEmpty(batch.Updates);
                else CollectionAssert.AreEqual(expected.Select(row => row.Position).ToArray(),
                    batch.Updates.Select(row => (long)row.Update["sequence"]!).ToArray());
            }
        }
    }

    [TestMethod]
    public void OversizedOwnerAndLossOfCloseEvidenceNeverAllowAColdRestart()
    {
        var stream = new NativeIngress(2, 1024);
        stream.Forget("old");
        stream.Append(Patch("other", "x"));
        stream.Append(Patch("other", "y"));
        Assert.IsTrue(stream.Read("old").Gap);
        var current = stream.Read("fresh").Next;
        stream.Append(Patch(new string('x', 1025), "too big"));
        Assert.AreEqual("unknown-eviction", stream.Read("fresh", current).GapReason);
        Assert.IsTrue(stream.Read("other").Gap);
    }
}
