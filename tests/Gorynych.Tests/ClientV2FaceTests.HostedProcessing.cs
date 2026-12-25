using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("early", false)]
    [DataRow("early", true)]
    [DataRow("late", false)]
    [DataRow("late", true)]
    [DataRow("lost", false)]
    [DataRow("lost", true)]
    [DataRow("reopened", false)]
    [DataRow("reopened", true)]
    [DataRow("unsupported", false)]
    [DataRow("unsupported", true)]
    [DataRow("missing", true)]
    [DataRow("wrong", true)]
    public async Task HostedProcessingIsFencedBySourceAndAttempt(string scenario, bool advertised)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string name = "claude-acp";
        var dir = TestDirs.New();
        var queue = new SqliteInputQueue(Path.Combine(dir, "gorynych.db"));
        var chat = new InputChat(Session, Session, "first");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        const string key = UpstreamV2Connection.SteeringAttempt;
        bool negotiated = advertised && scenario != "unsupported";
        var attempts = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string>();
        var result = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        JsonObject Notice(Guid native) => new()
        {
            ["sessionId"] = Session, ["messageId"] = native.ToString("D"), ["resultId"] = result.ToString("D")
        };
        async Task Notify(JsonRpcConnection rpc, Guid native, string barrier, string? token = null)
        {
            var notice = Notice(native);
            if (negotiated && token != "")
                notice["_meta"] = new JsonObject { [key] = token ?? attempts[native] };
            await rpc.SendNotificationAsync(UpstreamV2Connection.ProcessedMethod, notice);
            await rpc.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = Session,
                ["update"] = new JsonObject { ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = barrier, ["title"] = "barrier", ["status"] = "completed" },
            });
        }
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    Assert.IsTrue((bool?)req.Params?["capabilities"]?["_meta"]?[UpstreamV2Connection.Processed] == true);
                    Assert.IsTrue((bool?)req.Params?["capabilities"]?["_meta"]?[key] == true);
                    var init = JsonNode.Parse("""
                        {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},
                         "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}
                        """)!;
                    init["_meta"]![UpstreamV2Connection.Processed] = scenario != "unsupported";
                    init["_meta"]![key] = advertised;
                    return init;
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case GorynychProtocol.MethodSteering:
                    Assert.IsNull(req.Params?["_meta"]?[UpstreamV2Connection.Processed]);
                    var id = Interlocked.Increment(ref calls) switch { 1 => first, 2 => second, _ => third };
                    var attempt = (string?)req.Params?["_meta"]?[key];
                    if (negotiated)
                    {
                        Assert.IsTrue(Guid.TryParseExact(attempt, "N", out _));
                        attempts[id] = attempt!;
                    }
                    else Assert.IsNull(attempt);
                    if (id == first && scenario != "late")
                    {
                        await Notify(transport.Rpc, id, "early");
                        await release.Task.WaitAsync(token);
                    }
                    var meta = new JsonObject { [UpstreamV2Connection.SteeringMessageId] = id.ToString("D") };
                    if (negotiated && scenario != "missing")
                        meta[key] = scenario == "wrong" ? Guid.NewGuid().ToString("N") : attempt;
                    return new JsonObject
                    {
                        ["outcome"] = "injected",
                        ["_meta"] = meta,
                    };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent, relaySteering: true);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "processing", AcpV2 = true, HostedSteeringQueue = queue,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var wire = await ConnectAsync(service, 2, ct);
        await wire.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        var client = feed.Clients().Single();
        var host = service.Agent(name);
        var route = host.RouteOf(Session)!;
        var rpc = agent.Current!.Rpc;
        HostedInput Read(string key) => queue.Read(chat, receipts: true).Single(r => r.Id == key);
        Task<Conductor.HostedDispatch?> Dispatch(HostedInput row) =>
            service.TryDispatchHostedAsync(queue, chat, row.Revision, row.Kind, "actor", client, 1, ct);
        async Task Barrier(string title)
        {
            await LinkHarness.Until(() => wire.Rows.Any(r => (string?)r["toolCallId"] == title), title).WaitAsync(ct);
            await LinkHarness.Until(() => service.PendingProcessing == 0, "processing drained").WaitAsync(ct);
        }
        var a = queue.Set(chat, "a", "actor", InputKind.Steering, Prompt("same").ToJsonString())!;
        var b = queue.Set(chat, "b", "actor", InputKind.Steering, a.Envelope)!;
        void DismissA()
        {
            var item = HostedPending.Restore(queue, chat, "actor").Ordered.Single(i => i.Id == "a");
            Assert.IsTrue(item.Confirmation!.Confirm(queue, chat, "actor"));
            Assert.IsTrue(Read("a").Dismissed);
            Assert.AreEqual("", Read("a").Envelope);
            Assert.AreEqual("b", HostedPending.Restore(queue, chat, "actor").Ordered.Single().Id);
        }

        var pending = Dispatch(a);
        try
        {
            if (scenario != "late")
            {
                await Barrier("early");
                Assert.AreEqual(InputState.Claimed, Read("a").State);
                Assert.IsNull(Read("a").Proof);
            }
            if (negotiated && scenario is "early" or "lost") DismissA();
            if (scenario == "lost") await hosts.KillAsync(name);
            if (scenario == "reopened")
            {
                host.MarkClosed(Session, route.Rpc);
                host.MarkLive(Session, route.Rpc);
            }
        }
        finally { release.TrySetResult(); }
        var sent = await pending.WaitAsync(ct);
        Assert.IsNotNull(sent);
        Assert.AreEqual(sent.Claim, Read("a").Claim);
        if (negotiated) Assert.AreEqual(sent.Claim.Attempt, attempts[first]);
        if (scenario is "lost" or "reopened")
        {
            Assert.AreEqual(Conductor.InsertOutcome.Uncertain, sent.Steering!.Outcome);
            Assert.AreEqual(InputState.Claimed, Read("a").State);
            Assert.IsNull(Read("a").Proof);
            Assert.IsNull(await Dispatch(a));
            Assert.AreEqual(1, calls);
            return;
        }

        Assert.AreEqual(Conductor.InsertOutcome.Injected, sent.Steering!.Outcome);
        if (scenario is "missing" or "wrong")
        {
            Assert.AreEqual(InputState.Handed, Read("a").State);
            Assert.IsNull(Read("a").NativeId);
            Assert.IsNull(Read("a").Proof);
            Assert.IsNull(await Dispatch(a));
            Assert.AreEqual(1, calls);
            return;
        }
        Assert.AreEqual(scenario == "early" ? InputState.Consumed : InputState.Handed, Read("a").State);
        if (negotiated && scenario == "late") DismissA();
        var next = await Dispatch(b);
        Assert.IsNotNull(next);
        Assert.AreNotEqual(next.Claim.Attempt, sent.Claim.Attempt);
        Assert.AreEqual(InputState.Handed, Read("b").State);
        await Notify(rpc, first, "repeat");
        await Barrier("repeat");
        Assert.AreEqual(InputState.Handed, Read("b").State);
        if (scenario == "unsupported")
        {
            Assert.AreEqual(InputState.Handed, Read("a").State);
            Assert.IsNull(Read("a").Proof);
            return;
        }
        Assert.AreEqual(InputState.Consumed, Read("a").State);
        Assert.AreEqual(negotiated, Read("a").Dismissed);
        Assert.IsNull(await Dispatch(a));
        Assert.AreEqual(new InputProof(InputProofKind.ProviderConsumption, $"{result:D}/{first:D}"), Read("a").Proof);
        var old = host.BindSteeringRoute(chat, route)!;
        host.MarkClosed(Session, route.Rpc);
        host.MarkLive(Session, route.Rpc);
        var replacement = host.BindSteeringRoute(chat, route)!;
        Assert.AreNotEqual(old.Token, replacement.Token);
        var stale = Notice(second);
        stale["_meta"] = new JsonObject { [UpstreamV2Connection.Processed] = old.Token.ToString("D") };
        await service.OnAgentNotificationAsync(host, UpstreamV2Connection.ProcessedMethod, stale, route.Rpc, route.HostId);
        await LinkHarness.Until(() => service.PendingProcessing == 0, "processing drained").WaitAsync(ct);
        Assert.AreEqual(InputState.Handed, Read("b").State);
        Assert.IsFalse(wire.Notifications.Contains(UpstreamV2Connection.ProcessedMethod));
        Assert.IsEmpty(Directory.GetFiles(dir, "*.prompt-receipts.json", SearchOption.AllDirectories));
        Assert.AreEqual(2, calls);

        // A new send on the same upstream session cannot relabel a
        // delayed UUID-only notification as belonging to the new route.
        var c = queue.Set(chat, "c", "actor", InputKind.Steering, a.Envelope)!;
        Assert.IsNotNull(await Dispatch(c));
        if (negotiated)
        {
            foreach (var invalid in new[] { "", "bad", attempts[second], attempts[third].ToUpperInvariant() + "!" })
            {
                var barrier = Guid.NewGuid().ToString("N");
                await Notify(rpc, third, barrier, invalid);
                await Barrier(barrier);
                Assert.AreEqual(InputState.Handed, Read("c").State);
                Assert.IsNull(Read("c").Proof);
            }
        }
        await Notify(rpc, third, "rotated");
        await Barrier("rotated");
        Assert.AreEqual(negotiated ? InputState.Consumed : InputState.Handed, Read("c").State);
        Assert.AreEqual(negotiated ? new InputProof(InputProofKind.ProviderConsumption, $"{result:D}/{third:D}") : null,
            Read("c").Proof);
        Assert.AreEqual(InputState.Handed, Read("b").State);
        Assert.AreEqual(3, calls);
    }
}
