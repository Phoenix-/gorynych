using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task NativeSessionKeysACursorCannotAuthorizeAWriteEvenWhileTheCreatorIsActive()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        var cursor = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!.InputCursor();
        await NativeKeyHostMustRefuse(lab, cursor, ct);
        Assert.AreEqual("received", await NativeKeySend(creator, "permitted", ct));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysReplayingAPrivateWriteCannotCreateAnAdapterRetry()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        var writes = new ConcurrentQueue<JsonObject>();
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).HoldBackFromLink(line =>
        {
            if (!string.IsNullOrWhiteSpace(line) && JsonNode.Parse(line) is JsonObject rpc && (string?)rpc["method"] == "session/prompt")
                writes.Enqueue(rpc["params"]!.DeepClone().AsObject());
            return false;
        });
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "same" });
        Assert.AreEqual("same", await NativeKeySend(creator, "same-key", ct));
        var stale = writes.Single();
        async Task Replay()
        {
            var n = lab.Calls.Count;
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                lab.Route.Rpc.SendRequestAsync("session/prompt", stale.DeepClone(), ct));
            Assert.AreEqual(n, lab.Calls.Count);
        }
        await Replay();
        Assert.AreEqual("same", await NativeKeySend(creator, "same-key", ct));
        await Replay();
        Assert.AreEqual(2, lab.Calls.Count);
        foreach (var call in lab.Calls)
            Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, "same-key", "the same"), call));
        lab.NoJournal();
    }
}
