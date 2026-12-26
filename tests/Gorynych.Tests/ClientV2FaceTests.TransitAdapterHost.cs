using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("early")]
    [DataRow("late-echo")]
    [DataRow("idle-first")]
    [DataRow("missing-id")]
    [DataRow("overflow")]
    [DataRow("cancel-before")]
    [DataRow("lost-host")]
    public async Task TransitAdapterHost(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        const string name = "codex-acp";
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true)
        {
            TransitProbe = true, TransitObserved = row =>
            {
                if ((string?)row["sessionUpdate"] == "agent_message_chunk") arrived.TrySetResult();
            }
        };
        int requests = 0;
        Task Send(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        Task Idle(JsonRpcConnection rpc) => Send(rpc,
            """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
        var agent = new ScriptedAdapter(name, async (transport, request, _) =>
        {
            if (request.Method == "initialize")
                return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
            if (request.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (request.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            Interlocked.Increment(ref requests);
            Assert.IsNull(request.Params?["_meta"]?[GorynychProtocol.MetaMessageId]);
            await Send(transport.Rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
            if (scenario != "late-echo") await Send(transport.Rpc, """{"sessionUpdate":"user_message_chunk","messageId":"issued","content":{"type":"text","text":"hello"}}""");
            if (scenario == "overflow")
                await Send(transport.Rpc, """{"sessionUpdate":"agent_thought_chunk","messageId":"large","content":{"type":"text","text":"BODY"}}"""
                    .Replace("BODY", new string('x', 1 << 20)));
            await Send(transport.Rpc, """{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"world"}}""");
            if (scenario == "idle-first") await Idle(transport.Rpc);
            await release.Task.WaitAsync(ct);
            return scenario == "missing-id" ? new JsonObject() : new JsonObject { ["messageId"] = "issued" };
        });
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        try
        {
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = TestDirs.New(), ServiceId = "stock-probe", AcpV2 = true, Hosts = hosts,
                HostToken = InProcessHosts.Token, TransitProbe = true
            }, [adapter]);
            hosts.Service = service;
            await using var client = await ConnectAsync(service, 2, ct);
            await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            var feed = service.Feed(Session);
            var offset = client.Rows.Count;
            string[] Messages() => client.Rows.Skip(offset)
                .Where(r => (string?)r["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk")
                .Select(r => (string)r["messageId"]!).ToArray();
            var prompt = Prompt("hello");
            prompt["_meta"] = new JsonObject { [GorynychProtocol.MetaMessageId] = "forged" };
            if (scenario == "cancel-before") await feed.ForwardGate.WaitAsync(ct);
            var reply = await client.Rpc.StartRequestAsync("session/prompt", prompt, ct);
            if (scenario == "cancel-before")
            {
                try
                {
                    await LinkHarness.Until(() => feed.ClientTurn, "turn gate").WaitAsync(ct);
                    var epoch = feed.PromptCancelEpoch;
                    await client.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                    await LinkHarness.Until(() => feed.PromptCancelEpoch != epoch, "cancel").WaitAsync(ct);
                }
                finally { feed.ForwardGate.Release(); }
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply.WaitAsync(ct));
                Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
                Assert.AreEqual(0, requests);
                Assert.IsEmpty(Messages());
                Assert.IsFalse(feed.Journal.CaptureReplay().Events(Session).Any(x => x.IsInput));
                return;
            }
            await arrived.Task.WaitAsync(ct);
            Assert.IsFalse(reply.IsCompleted);
            Assert.IsEmpty(Messages());
            Assert.IsFalse(feed.Journal.CaptureReplay().Events(Session).Any(x => x.IsInput));
            if (scenario == "lost-host") hosts.BreakAll();
            release.TrySetResult();
            if (scenario is "missing-id" or "lost-host" or "overflow")
            {
                await Assert.ThrowsAsync<JsonRpcException>(() => reply.WaitAsync(ct));
                Assert.IsEmpty(Messages());
                Assert.IsFalse(feed.Journal.CaptureReplay().Events(Session).Any(x => x.IsInput));
            }
            else
            {
                Assert.AreEqual("issued", (string?)(await reply.WaitAsync(ct))!["messageId"]);
                if (scenario == "late-echo")
                {
                    Assert.AreEqual("issued", feed.Journal.CaptureReplay().Events(Session).Single(x => x.IsInput).MessageId);
                    await Send(agent.Current!.Rpc, """{"sessionUpdate":"user_message_chunk","messageId":"issued","content":{"type":"text","text":"hello"}}""");
                }
                if (scenario is "early" or "late-echo") await Idle(agent.Current!.Rpc);
                await LinkHarness.Until(() => client.Rows.Skip(offset).Any(r => r["stopReason"] != null), "idle").WaitAsync(ct);
                CollectionAssert.AreEqual(new[] { "issued", "answer" }, Messages());
                Assert.AreEqual("issued", feed.Journal.CaptureReplay().Events(Session).Single(x => x.IsInput).MessageId);
            }
            Assert.AreEqual(1, requests);
        }
        finally
        {
            release.TrySetResult();
            hosts.BreakAll();
        }
    }
}
