using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Codex;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class CodexPeerEndToEndTests
{
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentAndReplyBatchOnPeerCapableHost()
    {
        var fake = new FakeAppServer { PeerTurnGuids = true };
        var adapter = new CodexAdapter(new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", HostedPeerTerminal = true,
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "parent-batch-e2e",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } })).SessionId;
        var parent = await New(); var peer = await New(); var child = await New();
        foreach (var id in new[] { parent, peer, child }) service.Store.Update(id, "codex", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        service.Store.Update(child, "codex", r => r.ParentSessionId = parent, durable: true);
        using var selected = new ManualResetEventSlim(); using var proceed = new ManualResetEventSlim();
        service.BeforeMailboxTurnGateForTests = id => { if (id == "parent-ordinary") { selected.Set(); proceed.Wait(TimeSpan.FromSeconds(15)); } };
        try
        {
            service.ReplyMailbox.Accept("parent-ordinary", parent, child, "parent instruction", parentMessage: true);
            service.QueueMailbox(child);
            Assert.IsTrue(await Task.Run(() => selected.Wait(TimeSpan.FromSeconds(15))));
            service.ReplyMailbox.Accept("child-question", child, peer, "question");
            service.ReplyMailbox.Accept("peer-reply", peer, child, "reply", replyTo: "child-question");
            proceed.Set();
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("peer-reply")?["delivered"] == true, "parent batch delivered").WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual("parent-ordinary", (string?)service.ReplyMailbox.Find("peer-reply")?["mailboxBatch"]);
            Assert.IsNull(service.ReplyMailbox.Find("parent-ordinary")?["peerTurn"]);
            Assert.AreEqual(0, service.ReplyMailbox.Read(parent, 0, 100).Count(e => (string?)e["replyTo"] == "parent-ordinary"));
        }
        finally { proceed.Set(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task PeerTurnsStayAloneAndRepliesBatchBetweenThem()
    {
        var fake = new FakeAppServer { PeerTurnGuids = true };
        var adapter = new CodexAdapter(new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", HostedPeerTerminal = true,
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "batch-peer-e2e",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } })).SessionId;
        var a = await New(); var b = await New(); var recipient = await New();
        foreach (var id in new[] { a, b, recipient }) service.Store.Update(id, "codex", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        var first = Guid.NewGuid().ToString("N"); var second = Guid.NewGuid().ToString("N");
        using var selected = new ManualResetEventSlim(); using var proceed = new ManualResetEventSlim();
        service.BeforeMailboxTurnGateForTests = id => { if (id == first) { selected.Set(); proceed.Wait(TimeSpan.FromSeconds(15)); } };
        async Task Send(string sender, string id) => await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
        { ["sessionId"] = recipient, ["text"] = "peer " + id, ["delivery"] = "queue", ["_meta"] = new JsonObject
          { [GorynychProtocol.MetaPeerToken] = service.Store.Get(sender)!.PeerToken, [GorynychProtocol.MetaMessageRequestId] = id } });
        try
        {
            await Send(a, first);
            Assert.IsTrue(await Task.Run(() => selected.Wait(TimeSpan.FromSeconds(15))));
            service.ReplyMailbox.Accept("original-a", recipient, a, "question");
            service.ReplyMailbox.Accept("original-b", recipient, b, "question");
            service.ReplyMailbox.Accept("reply-a", a, recipient, "reply one", replyTo: "original-a");
            service.ReplyMailbox.Accept("reply-b", b, recipient, "reply two", replyTo: "original-b");
            await Send(b, second); proceed.Set();
            try { await LinkHarness.Until(() => (string?)service.ReplyMailbox.Find(first)?["peerTurn"]?["state"] == "automatic_reply_accepted" &&
                (string?)service.ReplyMailbox.Find(second)?["peerTurn"]?["state"] == "automatic_reply_accepted", "both peer turns settled").WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception e) { Assert.Fail($"{e.Message}; first={service.ReplyMailbox.Find(first)}; second={service.ReplyMailbox.Find(second)}"); }
            Assert.IsNull(service.ReplyMailbox.Find(first)?["mailboxBatch"]);
            Assert.AreEqual("reply-a", (string?)service.ReplyMailbox.Find("reply-a")?["mailboxBatch"]);
            Assert.AreEqual("reply-a", (string?)service.ReplyMailbox.Find("reply-b")?["mailboxBatch"]);
            Assert.IsNull(service.ReplyMailbox.Find(second)?["mailboxBatch"]);
            foreach (var (sender, source) in new[] { (a, first), (b, second) })
                Assert.AreEqual(1, service.ReplyMailbox.Read(sender, 0, 100).Count(e => (string?)e["replyTo"] == source && (bool?)e["peerAutoReply"] == true));
        }
        finally { proceed.Set(); }
    }

    [TestMethod]
    [DataRow("automatic", false, false)]
    [DataRow("explicit", false, false)]
    [DataRow("explicit", false, true)]
    [DataRow("refused", false, false)]
    [DataRow("empty", false, false)]
    [DataRow("automatic", true, false)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedCodexReturnsPeerTurnToSender(string scenario, bool outside, bool parentChild)
    {
        var fake = new FakeAppServer { PeerTurnGuids = true };
        var adapter = new CodexAdapter(new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", HostedPeerTerminal = true,
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "codex-peer-e2e",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } })).SessionId;
        var sender = outside ? "outside:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" : await New();
        var recipient = await New();
        if (!outside) service.Store.Update(sender, "codex", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        service.Store.Update(recipient, "codex", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        if (parentChild)
        {
            service.Store.Update(recipient, "codex", r => { r.ParentSessionId = sender; r.ReportToParent = true; }, durable: true);
            service.Store.CommitSpawnAssignment(recipient, "parent-child-assignment");
        }
        var id = Guid.NewGuid().ToString("N"); fake.PeerTriggerForTests = id;
        fake.PeerReplyForTests = async session =>
        {
            var route = new PeersServer.ServiceRoute(async _ => (await TestClient.ConnectAsync(service)).Rpc, "fixture");
            using var http = new HttpClient();
            return (JsonObject)await PeersServer.CallAsync(http, route, service.Store.Get(session)!.PeerToken, null, "reply_message",
                new JsonObject { ["message_id"] = id, ["text"] = scenario == "refused" ? "" : "explicit answer" }, CancellationToken.None, peerTurnReplies: true);
        };
        var body = scenario == "explicit" ? "peer-live-reply" : scenario == "refused" ? "peer-live-reply-refused" : scenario == "empty" ? "peer-empty" : "ordinary";
        if (outside)
        {
            var accepted = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodMcpMessage, new JsonObject {
                ["serverId"] = "gorynych-outside", ["requestId"] = Guid.NewGuid().ToString("N"), ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "send_message", ["arguments"] = new JsonObject { ["session_id"] = recipient, ["text"] = body } },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaOutsideMailbox] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", [GorynychProtocol.MetaMessageRequestId] = id } });
            Assert.IsFalse((bool?)accepted?["result"]?["isError"] == true);
        }
        else
        {
            var accepted = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject { ["sessionId"] = recipient, ["text"] = body,
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(sender)!.PeerToken, [GorynychProtocol.MetaMessageRequestId] = id } });
            Assert.AreEqual("accepted", (string?)accepted?["status"]);
        }
        var expected = scenario == "explicit" ? "explicit_reply_accepted" : scenario == "empty" ? "ended_without_text" : "automatic_reply_accepted";
        if (parentChild)
        {
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find(id)?["delivered"] == true, "parent-to-child turn delivered").WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsNull(service.ReplyMailbox.Find(id)?["peerTurn"], "spawn delegation is excluded from peer-turn settlement");
            await LinkHarness.Until(() => service.ReportStorage.List(recipient).Items.Any(r => r.Identity.MessageId == id && r.Status != "reserved"), "separate child report published").WaitAsync(TimeSpan.FromSeconds(30));
            await LinkHarness.Until(() => fake.All("turn/start").Any(p => (string?)p["threadId"] == sender && p.ToJsonString().Contains("report_id", StringComparison.Ordinal)), "separate child report reaches parent").WaitAsync(TimeSpan.FromSeconds(30));
        }
        else await LinkHarness.Until(() => (string?)service.ReplyMailbox.Find(id)?["peerTurn"]?["state"] == expected, "peer turn settled").WaitAsync(TimeSpan.FromSeconds(30));
        if (outside)
        {
            var request = new JsonObject { ["serverId"] = "gorynych-outside", ["requestId"] = Guid.NewGuid().ToString("N"), ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "receive_messages", ["arguments"] = new JsonObject() },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaOutsideMailbox] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" } };
            var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodMcpMessage, request);
            var payload = JsonNode.Parse((string)result!["result"]!["content"]![0]!["text"]!)!;
            var entry = payload["messages"]!.AsArray().Single();
            Assert.AreEqual("ok", (string?)entry!["text"]); Assert.AreEqual(id, (string?)entry["replyTo"]);
        }
        else
        {
            var replies = service.ReplyMailbox.Read(sender, 0, 100, false).Where(row => (string?)row["replyTo"] == id).ToArray();
            Assert.AreEqual(scenario == "empty" ? 0 : 1, replies.Length);
            if (replies.Length != 0)
            {
                Assert.AreEqual(scenario == "explicit" ? "explicit answer" : "ok", (string?)replies[0]["text"]);
                var replyId = (string)replies[0]["id"]!;
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find(replyId)?["delivered"] == true &&
                    fake.All("turn/start").Any(p => (string?)p["threadId"] == sender), "sender received reply").WaitAsync(TimeSpan.FromSeconds(30));
                Assert.IsNull(service.ReplyMailbox.Find(replyId)?["peerTurn"], "reply does not start another automatic chain");
                if (parentChild)
                {
                    var reports = service.ReportStorage.List(recipient).Items.Where(r => r.Identity.MessageId == id).ToArray();
                    Assert.AreEqual(1, reports.Length, "the child turn publishes one report");
                    Assert.AreEqual(1, fake.All("turn/start").Count(p => (string?)p["threadId"] == sender &&
                        p.ToJsonString().Contains("report_id", StringComparison.Ordinal)), "the parent receives one report turn");
                }
            }
        }
    }
}
