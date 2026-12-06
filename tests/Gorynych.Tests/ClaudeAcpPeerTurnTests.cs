using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class ClaudeAcpPeerTurnTests
{
    [TestMethod]
    public void PostToolHookIsIdempotentAndLateParentRevokesReceipt()
    {
        var source = Guid.NewGuid().ToString("N"); var receipt = Guid.NewGuid().ToString("N");
        var evidence = new ClaudeAcpPeerTurn(source);
        JsonObject Meta(bool child = false) => new() { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message", ["parentToolUseId"] = child ? "parent" : null } };
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "x", ["title"] = "gorynych: reply_message", ["rawInput"] = new JsonObject { ["message_id"] = source }, ["_meta"] = Meta() });
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["status"] = "completed", ["rawOutput"] = new JsonObject { ["status"] = "accepted", ["messageId"] = receipt }, ["_meta"] = Meta() });
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["_meta"] = Meta() });
        Assert.IsTrue(evidence.Complete(out var accepted)); Assert.AreEqual(receipt, accepted);
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["_meta"] = Meta(true) });
        Assert.IsTrue(evidence.Complete(out accepted)); Assert.IsNull(accepted);
    }

    [TestMethod]
    [DataRow("pending")]
    [DataRow("failed")]
    public void TerminalCallRejectsStatusRegression(string status)
    {
        var source = Guid.NewGuid().ToString("N"); var evidence = new ClaudeAcpPeerTurn(source);
        var meta = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } };
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "x", ["title"] = "gorynych: reply_message", ["rawInput"] = new JsonObject { ["message_id"] = source }, ["_meta"] = meta.DeepClone() });
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["status"] = "completed", ["rawOutput"] = new JsonObject { ["status"] = "accepted", ["messageId"] = Guid.NewGuid().ToString("N") } });
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["status"] = status, ["_meta"] = meta.DeepClone() });
        Assert.IsFalse(evidence.Complete(out _));
    }

    [TestMethod]
    public void TerminalCallRejectsAnotherReceipt()
    {
        var source = Guid.NewGuid().ToString("N"); var evidence = new ClaudeAcpPeerTurn(source);
        evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "x", ["title"] = "gorynych: reply_message", ["rawInput"] = new JsonObject { ["message_id"] = source }, ["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } } });
        JsonObject Update(string id) => new() { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["status"] = "completed", ["rawOutput"] = new JsonObject { ["status"] = "accepted", ["messageId"] = id } };
        evidence.Observe(Update(Guid.NewGuid().ToString("N")));
        evidence.Observe(Update(Guid.NewGuid().ToString("N")));
        Assert.IsFalse(evidence.Complete(out _));
    }

    [TestMethod]
    [DataRow("accepted")]
    [DataRow("accepted_hook")]
    [DataRow("none")]
    [DataRow("failed")]
    [DataRow("nested")]
    [DataRow("nested_late")]
    [DataRow("cancelled")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedUpstreamPeerTurnSettles(string scenario)
    {
        var source = Guid.NewGuid().ToString("N");
        var recipient = Guid.NewGuid().ToString("D");
        const string outside = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Conductor? service = null;
        var adapter = new ScriptedAdapter("claude-acp", async (agent, request, ct) =>
        {
            var sid = (string?)request.Params?["sessionId"] ?? recipient;
            async Task Update(JsonObject update) => await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                new JsonObject { ["sessionId"] = sid, ["update"] = update });
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    var caps = request.Params!["clientCapabilities"]!.AsObject();
                    Assert.IsNull(caps["subagents"]); Assert.IsNull(caps["session"]); Assert.IsNull(caps["_meta"]);
                    return ScriptedAgent.Init(load: true, close: true);
                case AcpMethods.Agent.SessionNew: return new JsonObject { ["sessionId"] = recipient };
                case AcpMethods.Agent.SessionList: return new JsonObject { ["sessions"] = new JsonArray(new JsonObject { ["sessionId"] = recipient, ["cwd"] = Path.GetTempPath() }) };
                case AcpMethods.Agent.SessionClose: return new JsonObject();
                case AcpMethods.Agent.SessionLoad: return new JsonObject();
                case AcpMethods.Agent.SessionPrompt:
                {
                    if (scenario is "accepted" or "accepted_hook" or "failed" or "nested" or "nested_late")
                    {
                        var meta = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } };
                        if (scenario == "nested") meta["claudeCode"]!["parentToolUseId"] = "parent";
                        await Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "call", ["title"] = "gorynych: reply_message", ["status"] = "pending", ["rawInput"] = new JsonObject(), ["_meta"] = meta.DeepClone() });
                        await Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call", ["rawInput"] = new JsonObject { ["message_id"] = source, ["text"] = "explicit" }, ["_meta"] = meta.DeepClone() });
                        JsonNode? output;
                        if (scenario is "accepted" or "accepted_hook")
                        {
                            var route = new PeersServer.ServiceRoute(async _ => (await TestClient.ConnectAsync(service!)).Rpc, "fixture");
                            using var http = new HttpClient();
                            var response = await PeersServer.CallAsync(http, route, service!.Store.Get(sid)!.PeerToken, null, "reply_message",
                                new JsonObject { ["message_id"] = source, ["text"] = "explicit" }, ct, peerTurnReplies: true);
                            output = response["content"]!.DeepClone();
                        }
                        else if (scenario is "nested" or "nested_late") output = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["status"] = "accepted", ["messageId"] = Guid.NewGuid().ToString("N") }.ToJsonString() });
                        else output = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "refused" });
                        await Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call", ["status"] = scenario == "failed" ? "failed" : "completed", ["rawOutput"] = output, ["_meta"] = meta.DeepClone() });
                        if (scenario == "nested_late") meta["claudeCode"]!["parentToolUseId"] = "parent";
                        if (scenario is "accepted_hook" or "nested_late") await Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call", ["_meta"] = meta.DeepClone() });
                    }
                    await Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "final answer" } });
                    return new JsonObject { ["stopReason"] = scenario == "cancelled" ? "cancelled" : "end_turn" };
                }
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "upstream-peer-test",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true, PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        service = conductor; hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" } });
        conductor.Store.Update(recipient, "claude-acp", r => r.Draft = false, durable: true);
        var sent = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodMcpMessage, new JsonObject {
            ["serverId"] = "gorynych-outside", ["requestId"] = Guid.NewGuid().ToString("N"), ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "send_message", ["arguments"] = new JsonObject { ["session_id"] = recipient, ["text"] = "work" } },
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaOutsideMailbox] = outside, [GorynychProtocol.MetaMessageRequestId] = source } });
        Assert.IsFalse((bool?)sent?["result"]?["isError"] == true);
        var expected = scenario is "accepted" or "accepted_hook" ? "explicit_reply_accepted" : scenario == "cancelled" ? "cancelled" : "automatic_reply_accepted";
        await LinkHarness.Until(() => (string?)conductor.ReplyMailbox.Find(source)?["peerTurn"]?["state"] == expected, "peer turn settled").WaitAsync(TimeSpan.FromSeconds(30));
        var replies = conductor.ReplyMailbox.Read("outside:" + outside, 0, 100, false).Where(x => (string?)x["replyTo"] == source).ToArray();
        Assert.AreEqual(scenario == "cancelled" ? 0 : 1, replies.Length);
        if (replies.Length != 0) Assert.AreEqual(scenario is "accepted" or "accepted_hook" ? "explicit" : "final answer", (string?)replies[0]["text"]);
        var report = conductor.ReportStorage.List(recipient).Items.Single(r => r.Identity.MessageId == source);
        if (scenario == "cancelled") Assert.IsNull(report.PeerEvidence, "a cancelled turn never proves absence");
        else { Assert.IsTrue(report.PeerEvidence!.HostObservedAcp); Assert.AreEqual(scenario is "accepted" or "accepted_hook" ? (string?)replies[0]["id"] : null, report.PeerEvidence.AcceptedMessageId); }
    }

    [TestMethod]
    public void ReplyEvidenceFailsClosedForMissingIdentityAndMalformedReceipt()
    {
        var source = Guid.NewGuid().ToString("N");
        var missing = new ClaudeAcpPeerTurn(source);
        missing.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "x", ["title"] = "gorynych: reply_message" });
        Assert.IsFalse(missing.Complete(out _));
        var untracked = new ClaudeAcpPeerTurn(source);
        untracked.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } } });
        Assert.IsFalse(untracked.Complete(out _));
        var malformed = new ClaudeAcpPeerTurn(source);
        malformed.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "x", ["title"] = "gorynych: reply_message", ["rawInput"] = new JsonObject { ["message_id"] = source }, ["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } } });
        malformed.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "x", ["status"] = "completed", ["rawOutput"] = "bad" });
        Assert.IsFalse(malformed.Complete(out _));
    }

    [TestMethod]
    public void ReplyEvidenceAcceptsContentReceiptAndRejectsConflictingCalls()
    {
        var source = Guid.NewGuid().ToString("N"); var accepted = Guid.NewGuid().ToString("N");
        var evidence = new ClaudeAcpPeerTurn(source);
        void Start(string id) => evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = id, ["title"] = "gorynych: reply_message", ["rawInput"] = new JsonObject { ["message_id"] = source }, ["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["toolName"] = "mcp__gorynych__reply_message" } } });
        void Finish(string id, string receipt) => evidence.Observe(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["status"] = "completed", ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = receipt } }) });
        Start("one"); Finish("one", new JsonObject { ["status"] = "accepted", ["messageId"] = accepted }.ToJsonString());
        Assert.IsTrue(evidence.Complete(out var result)); Assert.AreEqual(accepted, result);
        Start("two"); Finish("two", new JsonObject { ["status"] = "accepted", ["messageId"] = Guid.NewGuid().ToString("N") }.ToJsonString());
        Assert.IsFalse(evidence.Complete(out _));
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task UnsupportedOrDisabledHostDoesNotNegotiate(string name, bool enabled)
    {
        var adapter = new ScriptedAdapter(name, (agent, request, ct) => Task.FromResult(ScriptedAgent.Init()));
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = enabled };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "no-peer-test", Hosts = hosts,
            HostToken = InProcessHosts.Token, PeerTurnReplies = enabled, PeerServerCommand = ["fixture", "peers"] }, [adapter]);
        hosts.Service = conductor;
        var host = conductor.Agents[name];
        await host.GetAsync(CancellationToken.None);
        Assert.IsFalse((bool?)host.Links.Single().Info.Meta?[GorynychProtocol.CapHostPeerTerminal] == true);
    }
}
