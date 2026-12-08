using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class CodexAcpV2Tests
{
    const string Name = "codex-acp";
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedV2AdvertisesOnlyNativeSteeringAndRelaysChildPermission(bool steers)
    {
        const string session = "codex-root";
        const string child = "codex-child";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var native = new ScriptedAdapter(Name, async (agent, req, _) =>
        {
            Task Update(string owner, JsonObject update) => agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                new JsonObject { ["sessionId"] = owner, ["update"] = update });
            switch (req.Method)
            {
                case "initialize":
                    Assert.AreEqual(2, (int?)req.Params?["protocolVersion"]);
                    return new JsonObject
                    {
                        ["protocolVersion"] = 2,
                        ["info"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                        ["capabilities"] = new JsonObject { ["session"] = new JsonObject() },
                        ["_meta"] = new JsonObject
                        {
                            [GorynychProtocol.MetaSteering] = new JsonObject { ["supported"] = steers },
                            [GorynychProtocol.CapPeerTerminalAdapter] = true,
                        },
                    };
                case "session/new":
                    return new JsonObject { ["sessionId"] = session };
                case GorynychProtocol.MethodSteering:
                    Assert.AreEqual("promptRequired", (string?)req.Params?["_meta"]?[GorynychProtocol.MetaSteering]?["idleBehavior"]);
                    return Row("""{"outcome":"promptRequired","reason":"noRunningTurn"}""");
                case "session/prompt":
                    await Update(session, Row("""{"sessionUpdate":"state_update","state":"running","background":[]}"""));
                    await Update(session, Row("""{"sessionUpdate":"user_message_chunk","messageId":"codex-message","content":{"type":"text","text":"work"}}"""));
                    req.AfterResult(async () =>
                    {
                        await Update(session, Row("""{"sessionUpdate":"subagent_update","sessionId":"codex-child","state":{"state":"running"},"capabilities":{"cancel":{}}}"""));
                        await Update(child, Row("""{"sessionUpdate":"agent_message_chunk","messageId":"child-output","content":{"type":"text","text":"from child"}}"""));
                        var result = await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Row("""
                            {"sessionId":"codex-child","title":"Child permission","subject":{"type":"tool_call","toolCall":{"toolCallId":"child-tool"}},
                             "options":[{"optionId":"allow","name":"Allow once","kind":"allow_once"},{"optionId":"reject","name":"Reject","kind":"reject_once"}]}
                            """), ct);
                        Assert.AreEqual("allow", (string?)result?["outcome"]?["optionId"]);
                        await Update(session, Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}"""));
                    });
                    return new JsonObject { ["messageId"] = "codex-message" };
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true };
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;

        await using var client = await TestClient.ConnectAsync(service, agent: Name, subagents: true);
        client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "allow" });
        var opened = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] }, ct);
        Assert.AreEqual(steers, (bool?)opened.Meta?[GorynychProtocol.MetaSessionSteering] == true);
        Assert.IsNull(service.Agents[Name].RouteOf(session)?.Info.Meta?[GorynychProtocol.CapHostPeerTerminal]);

        var steerRequest = Row("""
            {"sessionId":"codex-root","prompt":[{"type":"text","text":"steer"}],
             "_meta":{"steering":{"idleBehavior":"promptRequired"}}}
            """);
        if (steers)
        {
            var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, steerRequest, ct);
            Assert.AreEqual("promptRequired", (string?)result?["outcome"]);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, steerRequest, ct));
            Assert.AreEqual("notSupported", (string?)error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
        }
        Assert.AreEqual(steers, native.Methods.Contains(GorynychProtocol.MethodSteering));
        Assert.IsFalse(native.Methods.Contains(AcpMethods.Agent.SessionPrompt));

        var response = await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = session, Prompt = [new TextContent { Text = "work" }] }, ct);
        Assert.AreEqual(StopReason.EndTurn, response.StopReason);
        Assert.AreEqual(session, client.Approvals.Single().SessionId);
        Assert.AreEqual(session, service.RootOfSubagent(child));
        lock (client.Updates)
        {
            var declaration = client.Updates.Single(update => (string?)update["sessionUpdate"] == "subagent_update");
            Assert.IsNull(declaration["capabilities"], "the v1 subagent view exposes a read-only transcript");
            Assert.IsTrue(client.SessionUpdates.Any(update => update.SessionId == child &&
                (string?)update.Update["content"]?["text"] == "from child"));
        }
        Assert.IsTrue(service.Feed(session).Journal.ReadAll().Any(update =>
            (string?)update["_meta"]?[SubagentRouting.MetaSession] == child));
    }

    [TestMethod]
    public void UpstreamGitPatchIsPreservedInAV1ToolUpdate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "UpstreamV2", "codex-diff-edit.json");
        var native = Row(File.ReadAllText(path));
        var patch = (string)native["content"]![0]!["patch"]!["text"]!;
        var projection = new UpstreamV2Session().Updates(native).Single().Update;
        Assert.AreEqual("tool_call", (string?)projection["sessionUpdate"]);
        Assert.AreEqual(patch, (string?)projection["content"]?[0]?["content"]?["text"]);
    }

    sealed class ProjectedAdapter(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
            UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }
}
