using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHostShadowTests
{
    [TestMethod]
    public async Task OverflowLeavesAGapAndDoesNotMutateThePatch()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new NativeHostShadow.Subscription();
        var patch = JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"a","title":null,"future":[2,1]}""")!.AsObject();
        void Publish() => source.Publish(new("child", "root", patch.DeepClone().AsObject()) { History = true });
        for (int i = 0; i < 33; i++) Publish();
        var received = new List<long>();
        await source.DrainAsync(frame =>
        {
            var decoded = NativeHostShadow.Decode("adapter", "host", frame)!.Value;
            Assert.AreEqual(source.Attachment, decoded.Attachment);
            Assert.AreEqual("root", decoded.Observation.OwnerSessionId);
            Assert.AreEqual("child", decoded.Observation.SessionId);
            Assert.IsTrue(decoded.Observation.History);
            Assert.IsTrue(JsonNode.DeepEquals(patch, decoded.Observation.Update));
            received.Add(decoded.Sequence);
            if (received.Count == 1) Publish();
            return Task.FromResult(received.Count < 33);
        }, limit.Token);
        CollectionAssert.AreEqual(Enumerable.Range(1, 32).Select(n => (long)n).Append(34L).ToArray(), received.ToArray());
    }

    [TestMethod]
    public void NativeReadRejectsStaleOrPartialBatchesAndFencesReopenedRoots()
    {
        var ingress = new NativeIngress(12, 4096);
        ingress.Claim();
        Assert.ThrowsExactly<InvalidOperationException>(() => ingress.Claim());
        var before = ingress.Read("root").Next;
        var other = ingress.Read("other").Next;
        var interval = Guid.NewGuid();
        ingress.Append(new("child", "root", new() { ["sessionUpdate"] = "future" })
            { History = true, ForegroundInterval = interval });
        var reply = NativeHostRead.Reply(ingress, "root", new());
        var decoded = NativeHostRead.Decode(reply, "root", before)!;
        Assert.AreEqual("root", decoded.Updates.Single().OwnerSessionId);
        Assert.IsTrue(decoded.Updates.Single().History);
        Assert.AreEqual(interval, decoded.Updates.Single().ForegroundInterval);
        Assert.IsNull(NativeHostRead.Decode(reply, "other", null));
        Assert.IsNull(NativeHostRead.Decode(reply, "root", before with { Connection = Guid.NewGuid() }));
        Assert.IsNull(NativeHostRead.Decode(reply, "root", decoded.Next));
        reply["_meta"]![NativeHostRead.Key]!["rows"]![0]!["history"] = null;
        Assert.IsNull(NativeHostRead.Decode(reply, "root", before));
        ingress.Forget("root");
        ingress.Append(new("root", null, new() { ["sessionUpdate"] = "future" }));
        Assert.IsTrue(ingress.Read("root", decoded.Next).Gap);
        Assert.IsFalse(ingress.Read("other", other).Gap);
        Assert.IsTrue(ingress.Read("root").Gap);
    }

    [TestMethod]
    public void NativeConnectionRequiresExplicitSupportAndValidIdentity()
    {
        var id = Guid.NewGuid();
        var meta = new JsonObject { [NativeHostRead.ConnectionKey] = id.ToString("D") };
        Assert.IsNull(NativeHostRead.ConnectionId(meta));
        meta[NativeHostRead.Key] = true;
        Assert.AreEqual(id, NativeHostRead.ConnectionId(meta));
        meta[NativeHostRead.ConnectionKey] = Guid.Empty.ToString("D");
        Assert.IsNull(NativeHostRead.ConnectionId(meta));
        meta.Remove(NativeHostRead.ConnectionKey);
        Assert.IsNull(NativeHostRead.ConnectionId(meta));
    }

    [TestMethod]
    public void ReattachmentCannotInheritAnObservedInterval()
    {
        var session = new UpstreamV2Session();
        var running = JsonNode.Parse("""{"sessionUpdate":"state_update","state":"running"}""")!.AsObject();
        var first = Guid.NewGuid();
        var active = session.ObserveInterval(running, false, first);
        Assert.IsNotNull(active.Interval);
        Assert.AreEqual(active.Interval, session.ObserveInterval(new(), false, first).Interval);
        Assert.IsNull(session.ObserveInterval(new(), false, Guid.NewGuid()).Interval);
    }
}
