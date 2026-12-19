using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Codex;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CodexPeerEndToEndTests
{
    [TestMethod]
    [DataRow("open")]
    [DataRow("completed")]
    [DataRow("failed")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task PeerTurnWithParentSteerDeliversBothResults(string assignmentOutcome)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { PeerTurnGuids = true, HoldSharedPeerTurn = release };
        var adapter = new CodexAdapter(new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", HostedPeerTerminal = true,
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "shared-peer-e2e",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } })).SessionId;
        var peer = await New(); var parent = await New(); var child = await New();
        service.Store.Update(child, "codex", r => { r.Draft = false; r.ParentSessionId = parent; r.ReportToParent = true; }, durable: true);
        service.Store.CommitSpawnAssignment(child, "shared-assignment");
        async Task Send(string sender, string id, string body) => await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
            new JsonObject { ["sessionId"] = child, ["text"] = body, ["_meta"] = new JsonObject {
                [GorynychProtocol.MetaPeerToken] = service.Store.Get(sender)!.PeerToken, [GorynychProtocol.MetaMessageRequestId] = id } });
        try
        {
            await Send(peer, "peer-request", "shared-peer-gate");
            await LinkHarness.Until(() => fake.All("turn/start").Any(p => (string?)p["threadId"] == child), "peer turn started").WaitAsync(TimeSpan.FromSeconds(20));
            await Send(parent, "parent-steer", "new direction");
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("parent-steer")?["delivered"] == true, "parent steer delivered").WaitAsync(TimeSpan.FromSeconds(20));
            if (assignmentOutcome != "open")
                await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateAssignment, new JsonObject {
                    ["source"] = "spawn", ["assignmentId"] = "shared-assignment", ["outcome"] = assignmentOutcome,
                    ["summary"] = "result of this turn", ["operationId"] = "finish", ["_meta"] = new JsonObject {
                        [GorynychProtocol.MetaPeerToken] = service.Store.Get(child)!.PeerToken } });
            release.TrySetResult();
            await LinkHarness.Until(() => service.ReportStorage.List(child).Items.Any(r => r.Identity.Cause == ReportCause.Spawn && r.Identity.MessageId == "parent-steer" && r.Status == "completed"), "parent report delivered").WaitAsync(TimeSpan.FromSeconds(20));
            await LinkHarness.Until(() => (string?)service.ReplyMailbox.Find("peer-request")?["peerTurn"]?["state"] == "automatic_reply_accepted", "peer reply settled").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual(1, service.ReplyMailbox.Read(peer, 0, 100, false).Count(e => (string?)e["replyTo"] == "peer-request"));
            Assert.AreEqual(1, service.ReportStorage.List(child).Items.Count(r => r.Identity.Cause == ReportCause.Spawn && r.Identity.MessageId == "parent-steer"));
            var report = service.ReportStorage.List(child).Items.Single(r => r.Identity.Cause == ReportCause.Spawn && r.Identity.MessageId == "parent-steer");
            Assert.AreEqual(assignmentOutcome == "open" ? null : assignmentOutcome, report.Identity.AssignmentOutcome);
            Assert.AreEqual(assignmentOutcome == "open" ? null : "result of this turn", report.Identity.AssignmentSummary);
            Assert.AreEqual(assignmentOutcome == "open" ? null : 2L, report.Identity.AssignmentRevision);
            Assert.AreEqual(0, service.ReplyMailbox.Read(parent, 0, 100, false).Count(e => e["assignmentOutcomeNotice"] is not null));
        }
        finally { release.TrySetResult(); }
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
            return (JsonObject)await PeersServer.CallAsync(route, service.Store.Get(session)!.PeerToken, "reply_message",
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
            await LinkHarness.Until(() => service.ReportStorage.List(recipient).Items.Any(r => r.Identity.MessageId == id && r.Status == "completed"),
                "parent completes the separate child report turn").WaitAsync(TimeSpan.FromSeconds(30));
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
