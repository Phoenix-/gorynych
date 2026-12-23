using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamV2PeerTurnTests
{
    const string Name = "claude-acp";
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow("automatic", "automatic_reply_accepted")]
    [DataRow("explicit", "explicit_reply_accepted")]
    [DataRow("subagent", "explicit_reply_accepted")]
    [DataRow("resumed-subagent", "explicit_reply_accepted")]
    [DataRow("previous", "automatic_reply_accepted")]
    [DataRow("unresolved", "outcome_unknown")]
    [DataRow("cancel", "cancelled")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedV2SealsPeerTurnOnlyAtItsOrderedIdle(string scenario, string expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = Guid.NewGuid().ToString("N");
        const string childId = "declared-child";
        const string launchChild = "Launch the child in this earlier prompt.";
        var resumesChild = scenario == "resumed-subagent";
        var usesChild = scenario == "subagent" || resumesChild;
        string? recipient = null;
        string? accepted = null;
        Func<string, Task<JsonNode?>> replyMessage = null!;
        var native = new ScriptedAdapter(Name, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, p) =>
                    {
                        if (method == "session/cancel" && (string?)p?["sessionId"] == recipient) cancelled.TrySetResult();
                        return Task.CompletedTask;
                    };
                    Assert.IsNull(req.Params?["_meta"]?[GorynychProtocol.CapPeerTerminalReceiver]);
                    return Row("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Guid.NewGuid().ToString("D") };
                case "session/prompt":
                    Assert.IsNull(req.Params?["_meta"]?[GorynychProtocol.MetaPeerTerminal]);
                    var session = (string)req.Params!["sessionId"]!;
                    var message = Guid.NewGuid().ToString("D");
                    var firstChildPrompt = resumesChild && (string?)req.Params?["prompt"]?[0]?["text"] == launchChild;
                    Task Update(JsonObject update, string? owner = null) => agent.Rpc.SendNotificationAsync("session/update",
                        new JsonObject { ["sessionId"] = owner ?? session, ["update"] = update });
                    if (session == recipient && scenario == "previous")
                    {
                        // This output is still public but it belongs to the preceding foreground.
                        await Update(Row("""{"sessionUpdate":"state_update","state":"running"}"""));
                        await Update(Row("""{"sessionUpdate":"agent_message_chunk","messageId":"old-chunk","content":{"type":"text","text":"old streamed text"}}"""));
                        await Update(Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}"""));
                        // The projector buffers complete messages until it can rule out duplicate chunks.
                        await Update(Row("""{"sessionUpdate":"agent_message","messageId":"old-message","content":[{"type":"text","text":"old buffered text"}]}"""));
                    }
                    req.AfterResult(async () =>
                    {
                        if (session == recipient && !firstChildPrompt)
                        {
                            await Update(Row("""{"sessionUpdate":"session_info_update","title":"Before foreground work"}"""));
                            await Update(Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"tool_call","toolCallId":"background"}]}"""));
                            await finish.Task.WaitAsync(ct);
                        }
                        await Update(Row("""{"sessionUpdate":"state_update","state":"running"}"""));
                        await Update(new JsonObject { ["sessionUpdate"] = "user_message", ["messageId"] = message });
                        if (session == recipient && scenario == "cancel") await cancelled.Task.WaitAsync(ct);
                        if (firstChildPrompt)
                        {
                            await Update(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = childId });
                            await Update(Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}"""), childId);
                        }
                        else if (session == recipient && (usesChild || scenario is "explicit" or "unresolved"))
                        {
                            var child = usesChild ? childId : null;
                            if (child is not null && !resumesChild)
                                await Update(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child });
                            if (resumesChild)
                                await Update(Row("""{"sessionUpdate":"state_update","state":"running"}"""), childId);
                            Task ReplyUpdate(JsonObject update)
                            {
                                if (child is not null)
                                    update["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["parentToolUseId"] = "task-tool" } };
                                return Update(update, child);
                            }
                            await ReplyUpdate(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"reply","name":"mcp__gorynych__reply_message","status":"pending","title":"reply","rawInput":{}}"""));
                            await ReplyUpdate(new JsonObject
                            {
                                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "reply",
                                ["rawInput"] = new JsonObject { ["message_id"] = source, ["text"] = "explicit answer" },
                            });
                            if (scenario != "unresolved")
                            {
                                var receipt = await replyMessage(source);
                                accepted = (string)receipt!["messageId"]!;
                                await ReplyUpdate(new JsonObject
                                {
                                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "reply", ["status"] = "completed",
                                    ["rawOutput"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = receipt.ToJsonString() }),
                                });
                            }
                        }
                        if (scenario != "cancel" || session != recipient)
                            await Update(Row("""{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"foreground answer"}}"""));
                        await Update(new JsonObject
                        {
                            ["sessionUpdate"] = "state_update", ["state"] = "idle",
                            ["stopReason"] = session == recipient && scenario == "cancel" ? "cancelled" : "end_turn", ["background"] = new JsonArray(),
                        });
                    });
                    return new JsonObject { ["messageId"] = message };
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "claude-acp-peer",
            Hosts = hosts, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service, agent: Name);
        async Task<string> NewSession()
        {
            var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>("session/new",
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] }, ct)).SessionId;
            service.Store.Update(id, Name, r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
            return id;
        }
        var parent = await NewSession();
        recipient = await NewSession();
        if (resumesChild)
        {
            var first = await client.Rpc.RequestAsync<PromptRequest, PromptResponse>("session/prompt",
                new PromptRequest { SessionId = recipient, Prompt = [new TextContent { Text = launchChild }] }, ct);
            Assert.AreEqual(StopReason.EndTurn, first.StopReason);
        }
        replyMessage = async id =>
        {
            await using var peer = await TestClient.ConnectAsync(service, agent: Name);
            var route = new PeersServer.ServiceRoute(_ => Task.FromResult(peer.Rpc), "fixture");
            using var http = new HttpClient();
            var mcp = await PeersServer.CallAsync(route, service.Store.Get(recipient)!.PeerToken, "reply_message",
                new JsonObject { ["message_id"] = id, ["text"] = "explicit answer" }, ct, peerTurnReplies: true);
            return JsonNode.Parse((string)mcp["content"]![0]!["text"]!);
        };
        var acceptedMail = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
        {
            ["sessionId"] = recipient, ["text"] = "work",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(parent)!.PeerToken,
                [GorynychProtocol.MetaMessageRequestId] = source },
        }, ct);
        Assert.AreEqual("accepted", (string?)acceptedMail?["status"]);
        var feed = service.Feed(recipient);
        await LinkHarness.Until(() => feed.HasBackgroundWork, "the background-only idle reached the conductor").WaitAsync(ct);
        var reserved = service.ReportStorage.List(recipient).Items.Single();
        Assert.AreEqual("reserved", reserved.Status);
        Assert.IsFalse(reserved.ProducerAck);
        Assert.IsNotNull(reserved.Identity.PeerRoute);
        Assert.IsFalse(feed.HasEndMark(reserved.Identity.PromptId!));
        var host = service.Agents[Name].RouteOf(recipient)!;
        var turn = new SessionFeed.AgentTurnBoundary(reserved.Identity.PromptId!, host.HostId!,
            (bool?)host.Info.Meta?[GorynychProtocol.CapHostPeerTerminal] == true);
        // Seed an existing v1 insertion at the host's checkpoint. V2 steering remains refused.
        var checkpoint = feed.Journal.ReadAll().Single(row => (string?)row["title"] == "Before foreground work");
        var inserted = new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteered] = true,
                [GorynychProtocol.MetaHostSeq] = checkpoint["_meta"]![GorynychProtocol.MetaHostSeq]!.DeepClone() },
        };
        feed.Journal.Append(inserted);
        var position = SessionJournal.FormatPosition(SessionJournal.PositionOf(inserted));
        Assert.IsNull(feed.AgentStepAfter(position, turn));
        finish.TrySetResult();
        if (scenario == "cancel")
            await client.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = recipient });
        await LinkHarness.Until(() => service.ReportStorage.GetReport(reserved.ReportId).Status == "retained",
            "the peer turn settles from the hosted report").WaitAsync(ct);
        await LinkHarness.Until(() => feed.HasEndMark(turn.PromptId), "the host terminal is journaled").WaitAsync(ct);
        Assert.AreEqual(scenario != "cancel", feed.AgentStepAfter(position, turn));
        Assert.IsNull(feed.AgentStepAfter(position, turn with { HasP7 = false }));
        var report = service.ReportStorage.GetReport(reserved.ReportId);
        Assert.AreEqual(expected, (string?)service.ReplyMailbox.Find(source)?["peerTurn"]?["state"],
            $"Producer evidence: {report.PeerEvidence}");
        Assert.IsTrue(report.ProducerAck);
        Assert.AreEqual(scenario == "cancel" ? "cancelled" : "ended", report.Outcome);
        if (usesChild || scenario is "automatic" or "explicit" or "previous")
        {
            Assert.IsNotNull(report.PeerEvidence);
            Assert.AreEqual(reserved.Identity.PromptId, report.PeerEvidence.PromptId);
            Assert.AreEqual(accepted, report.PeerEvidence.AcceptedMessageId);
            Assert.AreEqual("foreground answer", service.ReportStorage.Read(report.ReportId, parent).Text);
            var reply = service.ReplyMailbox.Read(parent, 0, 100, false).Single(row => (string?)row["replyTo"] == source);
            Assert.AreEqual(accepted is null ? "foreground answer" : "explicit answer", (string?)reply["text"]);
            if (scenario == "previous")
            {
                var journal = feed.Journal.ReadAll();
                Assert.IsTrue(journal.Any(row => (string?)row["content"]?["text"] == "old streamed text"));
                Assert.IsTrue(journal.Any(row => (string?)row["content"]?["text"] == "old buffered text"));
            }
        }
        else Assert.IsNull(report.PeerEvidence);
    }

    [TestMethod]
    [DataRow("other-message", true)]
    [DataRow("current-message", false)]
    [DataRow(null, false)]
    public void UnfinishedSubagentReplyBlocksOnlyWhenItMayTargetCurrentMessage(string? trigger, bool complete)
    {
        var receipt = new UpstreamV2PeerReceipt("current-message");
        var update = new JsonObject
        {
            ["toolCallId"] = "reply", ["name"] = "mcp__gorynych__reply_message", ["status"] = "pending",
            ["rawInput"] = new JsonObject { ["message_id"] = trigger },
        };
        receipt.ObserveTool("background-child", update);
        Assert.AreEqual(complete, receipt.TryGetAcceptedMessage(out var accepted));
        Assert.IsNull(accepted);
    }

    [TestMethod]
    [DataRow("user", true)]
    [DataRow("parent", true)]
    [DataRow("unknown", false)]
    public void HeldReplyEvidenceRequiresKnownOwner(string owner, bool valid)
    {
        var id = Guid.NewGuid().ToString("N");
        var receipt = new UpstreamV2PeerReceipt("current-message");
        receipt.ObserveTool(null, new JsonObject { ["toolCallId"] = "reply", ["name"] = "mcp__gorynych__reply_message", ["status"] = "completed",
            ["rawInput"] = new JsonObject { ["message_id"] = "current-message", ["text"] = "answer" },
            ["rawOutput"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject
                { ["messageId"] = id, ["status"] = "held", ["heldBy"] = owner, ["delivery"] = "queue", ["queueReason"] = "hold", ["session_id"] = "destination" }.ToJsonString() }) });
        Assert.AreEqual(valid, receipt.TryGetAcceptedMessage(out var accepted));
        if (valid) Assert.AreEqual(id, accepted);
    }

    [TestMethod]
    [DataRow("hold", true)]
    [DataRow("notSupported", true)]
    [DataRow("unknown", false)]
    public void QueuedReceiptReasonKeepsReplyEvidence(string reason, bool valid)
    {
        var id = Guid.NewGuid().ToString("N");
        var receipt = new UpstreamV2PeerReceipt("current-message");
        receipt.ObserveTool(null, new JsonObject { ["toolCallId"] = "reply", ["name"] = "mcp__gorynych__reply_message", ["status"] = "completed",
            ["rawInput"] = new JsonObject { ["message_id"] = "current-message", ["text"] = "answer" },
            ["rawOutput"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject
                { ["messageId"] = id, ["status"] = "accepted", ["delivery"] = "queue", ["queueReason"] = reason }.ToJsonString() }) });
        Assert.AreEqual(valid, receipt.TryGetAcceptedMessage(out var accepted));
        if (valid) Assert.AreEqual(id, accepted);
    }

    [TestMethod]
    [DataRow(false, true, true, false)]
    [DataRow(true, false, true, false)]
    [DataRow(true, true, false, false)]
    [DataRow(true, true, true, true)]
    public async Task HostCapabilityRequiresTheFlagNativeV2AndPeerTurnReplies(bool flag, bool v2, bool peerReplies, bool expected)
    {
        const string session = "capability-test";
        var native = new ScriptedAdapter(Name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" when v2 && (int?)req.Params?["protocolVersion"] == 2 =>
                Row("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"2"},"capabilities":{"session":{}}}"""),
            "initialize" => ScriptedAgent.Init(steering: true),
            "session/new" => new JsonObject { ["sessionId"] = session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        IAgentAdapter adapter = flag ? new ProjectedAdapter(native) : native;
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = peerReplies, Generations = true };
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service, agent: Name);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>("session/new",
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] }).WaitAsync(TimeSpan.FromSeconds(15));
        var link = service.Agents[Name].RouteOf(session)!;
        Assert.AreEqual(expected, (bool?)link.Info.Meta?[GorynychProtocol.CapHostPeerTerminal] == true);
        Assert.AreEqual(!(flag && v2), AcpSteering.Supports(link.Info));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LoadedClaudeSessionExposesNegotiatedSteeringToClients(bool supported)
    {
        const string session = "loaded-claude";
        var init = Row("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"2"},"capabilities":{"session":{}}}""");
        if (supported) init["_meta"] = Row("""{"steering":{"supported":true}}""");
        var native = new ScriptedAdapter(Name, async (agent, req, _) =>
        {
            if (req.Method == "initialize") return init.DeepClone();
            if (req.Method != "session/resume") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = session, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
            });
            return new JsonObject();
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter) { Generations = true };
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        service.Store.Update(session, Name, record => record.Cwd = Path.GetTempPath());
        await using var client = await TestClient.ConnectAsync(service, agent: Name);
        var loaded = await client.Rpc.SendRequestAsync("session/load", new JsonObject
        {
            ["sessionId"] = session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(supported, (bool?)loaded?["_meta"]?[GorynychProtocol.MetaSessionSteering]);
    }

    sealed class ProjectedAdapter(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
            UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }
}
