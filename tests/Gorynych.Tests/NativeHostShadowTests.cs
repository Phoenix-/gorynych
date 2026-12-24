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
