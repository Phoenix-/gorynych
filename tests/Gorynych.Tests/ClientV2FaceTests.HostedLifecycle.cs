using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    public async Task HostedLifecycleDismissalAndExplicitDelete(bool canDelete, bool missing, bool abortDrain)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        const string name = "claude-acp";
        var dir = TestDirs.New();
        var queue = new SqliteInputQueue(Path.Combine(dir, "gorynych.db"));
        var actor = "local";
        int calls = 0, deletes = 0;
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    var init = JsonNode.Parse("""
                        {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},
                         "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true,
                           "gorynych/steeringProcessed":true,"gorynych/steeringAttempt":true}}
                        """)!;
                    if (canDelete) init["capabilities"]!["session"]!["delete"] = new JsonObject();
                    return init;
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/resume":
                    await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                    {
                        ["sessionId"] = Session, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" }
                    });
                    return new JsonObject { ["sessionId"] = Session };
                case "session/delete" when missing: throw new JsonRpcException(JsonRpcException.ResourceNotFound, "missing");
                case "session/delete":
                    Interlocked.Increment(ref deletes);
                    return new JsonObject();
                case "session/close": return new JsonObject();
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref calls);
                    Assert.IsNull(req.Params?["_meta"]?[Conductor.PendingCapability]);
                    var attempt = (string)req.Params!["_meta"]![UpstreamV2Connection.SteeringAttempt]!;
                    return new JsonObject
                    {
                        ["outcome"] = "injected",
                        ["_meta"] = new JsonObject
                        {
                            [UpstreamV2Connection.SteeringMessageId] = Guid.NewGuid().ToString("D"),
                            [UpstreamV2Connection.SteeringAttempt] = attempt
                        }
                    };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent, relaySteering: true);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "pending", AcpV2 = true, HostedSteeringQueue = queue,
            HostedActor = _ => actor, Hosts = hosts, HostToken = InProcessHosts.Token
        }, [adapter]);
        hosts.Service = service;
        JsonObject SessionKey() => new() { ["sessionId"] = Session };
        Task<JsonNode?> List(V2Wire wire) => wire.Rpc.SendRequestAsync(Conductor.PendingList, SessionKey(), ct);
        Task<JsonNode?> Dismiss(V2Wire wire, string token, bool confirmed = true)
        {
            var args = SessionKey();
            args["id"] = "a";
            args["confirmed"] = confirmed;
            args["confirmation"] = token;
            return wire.Rpc.SendRequestAsync(Conductor.PendingDismiss, args, ct);
        }
        try
        {
            await using var plain = await ConnectAsync(service, 2, ct);
            Assert.IsNull(plain.Init?["capabilities"]?["_meta"]?[Conductor.PendingCapability]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => List(plain));
            await using var first = await ConnectAsync(service, 2, ct, pendingSteering: true);
            Assert.IsTrue((bool?)first.Init?["capabilities"]?["_meta"]?[Conductor.PendingCapability] == true);
            await first.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            var view = await List(first);
            var incarnation = (string)view!["incarnation"]!;
            var chat = new InputChat(Session, Session, incarnation);
            Assert.AreEqual(incarnation, new SessionStore(Path.Combine(dir, "gorynych.db")).Get(Session)!.HostedInputIncarnation);
            var send = Prompt("same");
            send["_meta"] = new JsonObject
            {
                ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
                [Conductor.PendingCapability] = new JsonObject { ["id"] = "a", ["incarnation"] = incarnation }
            };
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => plain.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, send.DeepClone(), ct));
            var invalid = send.DeepClone();
            invalid["prompt"]![0]!["text"] = null;
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, invalid, ct));
            var stale = send.DeepClone();
            stale["_meta"]![Conductor.PendingCapability]!["incarnation"] = "previous";
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, stale, ct));
            Assert.IsEmpty(queue.Read(chat, true));
            var reply = await first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, send.DeepClone(), ct);
            Assert.AreEqual("injected", (string?)reply?["outcome"]);
            var active = await List(first);
            var row = active!["items"]!.AsArray().Single()!;
            Assert.AreEqual("Handed", (string?)row["state"]);
            Assert.AreEqual("same", (string?)row["prompt"]![0]!["text"]);
            var stored = queue.Read(chat).Single();
            Assert.IsFalse(active.ToJsonString().Contains(stored.Claim!.Attempt));
            var token = (string)row["confirmation"]!;
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Dismiss(first, token, false));
            actor = "other";
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Dismiss(first, token));
            actor = "local";
            await using var next = await ConnectAsync(service, 2, ct, pendingSteering: true);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => List(next));
            await next.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["replayFrom"] = new JsonObject { ["type"] = "start" }
            }, ct);
            await first.Rpc.SendRequestAsync("session/close", SessionKey(), ct);
            var reopened = await List(next);
            Assert.AreEqual(incarnation, (string?)reopened!["incarnation"]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Dismiss(next, token));
            var fresh = (string)reopened["items"]![0]!["confirmation"]!;
            var removed = await Dismiss(next, fresh);
            Assert.IsEmpty(removed!["items"]!.AsArray());
            Assert.IsTrue(queue.Read(chat, true).Single().Dismissed);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => next.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, send.DeepClone(), ct));
            Assert.AreEqual(1, calls);
            if (abortDrain)
            {
                using (var db = StorageDatabase.Open(Path.Combine(dir, "gorynych.db")))
                    StorageDatabase.Execute(db, """
                        CREATE TRIGGER abort_closing BEFORE INSERT ON hosted_input_drains
                        BEGIN SELECT RAISE(ABORT,'before closing'); END;
                        """);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => next.Rpc.SendRequestAsync("session/delete", SessionKey(), ct));
                Assert.AreEqual(1, deletes);
                var copy = CopyColdRuntime(dir, capture: false, journal: false, expectReceipts: false);
                var recovered = new SqliteInputQueue(Path.Combine(copy, "gorynych.db"));
                var coldAgent = new LifecycleAgent(name, true);
                await using var cold = new Conductor(new ConductorOptions
                {
                    DataDirectory = copy, ServiceId = "cold", HostedSteeringQueue = recovered
                }, [coldAgent.Adapter]);
                Assert.IsFalse(recovered.IsClosing(chat));
                Assert.AreEqual(incarnation, cold.Store.Get(Session)!.HostedInputIncarnation);
                Assert.AreEqual(stored.Claim, recovered.Read(chat, true).Single().Claim);
                Assert.IsTrue(recovered.Read(chat, true).Single().Dismissed);
                Assert.IsEmpty(coldAgent.CallsFor(Session));
                return;
            }
            var retiring = canDelete && !missing;
            var feed = service.Feed(Session);
            Task<JsonNode?> deletion;
            using (var held = queue.EnterDispatch(chat))
            {
                Assert.IsNotNull(held);
                deletion = next.Rpc.SendRequestAsync("session/delete", SessionKey(), ct);
                if (retiring)
                {
                    await LinkHarness.Until(() => queue.IsClosing(chat), "admission fenced").WaitAsync(ct);
                    Assert.IsNull(queue.EnterDispatch(chat));
                    await feed.LifeGate.WaitAsync(ct);
                    feed.LifeGate.Release();
                    Assert.IsFalse(deletion.IsCompleted);
                    Assert.HasCount(1, queue.Read(chat, true));
                }
            }
            await deletion.WaitAsync(ct);
            Assert.AreEqual(retiring, queue.IsClosing(chat));
            Assert.AreEqual(retiring ? 0 : 1, queue.Read(chat, true).Length);
            Assert.IsEmpty(queue.ClosingChats());
        }
        finally { if (hosts.Launches != 0) await hosts.KillAsync(name); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HostedLifecycleRecoversOnlyTheDeletedIncarnation(bool replacement)
    {
        var dir = TestDirs.New();
        var db = Path.Combine(dir, "gorynych.db");
        var old = new InputChat(Session, Session, "acp-steer-" + Guid.NewGuid().ToString("N"));
        var current = replacement ? old with { Incarnation = "acp-steer-" + Guid.NewGuid().ToString("N") } : old;
        var store = new SessionStore(db);
        store.Update(Session, "claude-acp", r => r.HostedInputIncarnation = current.Incarnation, durable: true);
        var queue = new SqliteInputQueue(db);
        queue.Set(old, "one", "actor", InputKind.Steering, "old");
        if (replacement) queue.Set(current, "one", "actor", InputKind.Steering, "new");
        Assert.IsTrue(queue.BeginDrain(old));
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "recover", HostedSteeringQueue = queue
        }, [new LifecycleAgent("claude-acp", true).Adapter]);
        await LinkHarness.Until(() => queue.ClosingChats().Count == 0, "retired");
        Assert.IsEmpty(queue.Read(old, true));
        Assert.IsNull(queue.Set(old, "late", "actor", InputKind.Steering, "late"));
        if (replacement)
        {
            Assert.AreEqual("new", queue.Read(current).Single().Envelope);
            Assert.AreEqual(current.Incarnation, service.Store.Get(Session)!.HostedInputIncarnation);
        }
        else Assert.IsNull(service.Store.Get(Session));
    }
}
