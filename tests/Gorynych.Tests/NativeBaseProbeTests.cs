using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeBaseProbeTests
{
    const string Root = "root";

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    public async Task PreviewBoundaryCannotInstallALiveBase(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var ingress = new NativeIngress(64, 65536);
        var observed = new ConcurrentQueue<NativeSessionUpdate>();
        var reads = 0;
        NativeIngress.Batch? atRootBoundary = null;
        var agent = new ScriptedAdapter(name, async (peer, request, token) =>
        {
            Task Emit(string id, string json) => peer.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = id, ["update"] = JsonNode.Parse(json) });
            const string done = """{"sessionUpdate":"replay_complete"}""";
            switch (request.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{"resume":{},"close":{}}},"_meta":{"sessionRead":{"supported":true}}}""");
                case "_session/read":
                    Interlocked.Increment(ref reads);
                    await Emit(Root, """{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}""");
                    await Emit(Root, done);
                    await Emit("child", """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"old"}}""");
                    await Emit("child", done);
                    await Emit(Root, """{"sessionUpdate":"state_update","state":"idle"}""");
                    return new JsonObject { ["cursorId"] = "opaque-read-cursor" };
                case "session/resume":
                    await Emit(Root, done);
                    return new JsonObject { ["sessionId"] = Root };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
        await using var instance = UpstreamV2Adapter.Project(await agent.StartAsync(ct), name,
            holder: _ => false, ingress: ingress, observeNative: row =>
            {
                observed.Enqueue(row);
                if (row.SessionId == Root && (string?)row.Update["sessionUpdate"] == "replay_complete")
                    atRootBoundary ??= ingress.Read(Root);
            });
        await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "native base probe");
        rpc.NotificationHandler = (_, _) => Task.CompletedTask;
        rpc.Start();
        await rpc.SendRequestAsync("initialize", JsonNode.Parse("""
            {"protocolVersion":1,"clientInfo":{"name":"probe","version":"1"},"clientCapabilities":{}}
            """), ct);
        Task<JsonNode?> Preview() => rpc.SendRequestAsync(GorynychProtocol.MethodCatchUp, new JsonObject
        {
            ["sessionId"] = Root, ["cwd"] = Path.GetTempPath(),
            ["_meta"] = new JsonObject { [UpstreamV2Connection.PreviewHistory] = true }
        }, ct);

        var other = ingress.Read("independent").Next;
        var before = ingress.Read(Root).Next;
        var reply = await Preview();
        Assert.AreEqual("start", (string?)reply?["_meta"]?[GorynychProtocol.MetaReplay]?["from"]);
        Assert.IsNotNull(atRootBoundary);
        Assert.IsFalse(atRootBoundary.Gap);
        Assert.IsEmpty(atRootBoundary.Updates);
        Assert.AreEqual(before, atRootBoundary.Next);
        Assert.IsFalse(ingress.Read("independent", other).Gap);
        Assert.IsNull(ingress.ReadReplay(Root));
        Assert.IsTrue(ingress.Read(Root, atRootBoundary.Next).Gap);
        var rows = observed.ToArray();
        Assert.HasCount(5, rows);
        Assert.AreEqual("replay_complete", (string?)rows[1].Update["sessionUpdate"]);
        Assert.IsTrue(rows[2].History);
        Assert.AreEqual(Root, rows[2].OwnerSessionId);
        Assert.IsFalse(rows[4].History);
        var preview = ingress.Read(Root, before);
        Assert.IsTrue(preview.Gap);
        Assert.IsEmpty(preview.Updates);

        await rpc.SendRequestAsync("session/load", new JsonObject
            { ["sessionId"] = Root, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }, ct);
        var opened = ingress.Read(Root).Next;
        var skipped = await Preview();
        Assert.IsNull(skipped?["_meta"]?[GorynychProtocol.MetaReplay]);
        Assert.AreEqual(1, reads);
        Assert.AreEqual(opened, ingress.Read(Root).Next);
    }
}
