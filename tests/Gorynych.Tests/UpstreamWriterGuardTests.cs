using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamWriterGuardTests
{
    const string Session = "writer-guard-target";
    static readonly string Cwd = Path.GetTempPath();

    sealed class Preview(string name, bool v2) : IAgentAdapter, IGenerationIdentity
    {
        public string Name => name;
        public string DisplayName => name;
        public PromptCapabilities PromptCapabilities { get; } = new();
        public JsonNode? Initialize;
        public string? RefuseMethod;
        public JsonRpcException? Error;
        public int Opens;
        public int Closes;
        public int AcceptedPrompts;
        public int FirstOpensToRefuse;
        public string? GenerationIdentity { get; set; }
        public void RefreshGenerationIdentity() { }

        public async Task<AgentInstance> StartAsync(CancellationToken ct)
        {
            var fake = new ScriptedAdapter(name, HandleAsync);
            var native = await fake.StartAsync(ct);
            return v2 ? UpstreamV2Adapter.Project(native, name) : native;
        }

        async Task<JsonNode?> HandleAsync(ScriptedAgent agent, JsonRpcRequest request, CancellationToken ct)
        {
            if (request.Method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
            {
                var attempt = Interlocked.Increment(ref Opens);
                if (attempt <= FirstOpensToRefuse) throw Held(codex: false, entrypoint: "sdk-ts");
            }
            if (request.Method == RefuseMethod && Error is { } refusal) throw refusal;
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    Initialize = request.Params?.DeepClone();
                    return v2 ? JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake-codex","version":"2.15.0"},"capabilities":{"session":{"prompt":{},"resume":{},"close":{}}}}""") :
                        ScriptedAgent.Init(load: true, resume: false, close: true, steering: true);
                case AcpMethods.Agent.SessionLoad:
                case AcpMethods.Agent.SessionResume:
                    if (v2) await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = Session, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                    });
                    return new JsonObject();
                case AcpMethods.Agent.SessionPrompt:
                    Interlocked.Increment(ref AcceptedPrompts);
                    return new JsonObject { ["stopReason"] = "end_turn" };
                case AcpMethods.Agent.SessionClose:
                    Interlocked.Increment(ref Closes);
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        }
    }

    static JsonRpcException Held(bool codex, string entrypoint = "cli") => new(JsonRpcException.InvalidRequest, "Upstream writer refusal", codex
        ? new JsonObject { ["reason"] = "thread_active_writer", ["threadId"] = Session, ["details"] = "active writer" }
        : new JsonObject { ["reason"] = "thread_active_writer", ["sessionId"] = Session,
            ["held"] = new JsonObject { ["entrypoint"] = entrypoint, ["status"] = "idle" } });

    static Task<JsonNode?> Load(TestClient client) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
        new JsonObject { ["sessionId"] = Session, ["cwd"] = Cwd });

    static Task<JsonNode?> Turn(TestClient client, string method) => client.Rpc.SendRequestAsync(method,
        new JsonObject { ["sessionId"] = Session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hello" }) });

    static void CheckError(JsonRpcException actual, JsonRpcException native, string holder)
    {
        Assert.AreEqual(native.Code, actual.Code);
        Assert.AreEqual($"This session is open in {holder}. Close it there and try again.", actual.Message);
        Assert.IsTrue(JsonNode.DeepEquals(native.ErrorData, actual.ErrorData));
    }

    [TestMethod]
    [DataRow("claude-acp", false, false, "Claude Code in a terminal")]
    [DataRow("claude-acp", false, true, "Claude Code in a terminal")]
    [DataRow("codex-acp", true, false, "another Codex client")]
    [DataRow("codex-acp", true, true, "another Codex client")]
    public async Task NegotiatesGuardAndNamesHeldSessionForGuiAndSender(string name, bool v2, bool hosted, string holder)
    {
        var native = Held(v2);
        var preview = new Preview(name, v2) { Error = native, RefuseMethod = v2 ? AcpMethods.Agent.SessionResume : AcpMethods.Agent.SessionLoad };
        var senderAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = hosted ? new InProcessHosts(agent => agent == name ? preview : senderAgent.Adapter) : null;
        var dir = TestDirs.New();
        await using var service = hosts?.Conductor(dir, preview, senderAgent.Adapter) ?? TestDirs.Conductor(dir, preview, senderAgent.Adapter);
        if (hosts is not null) hosts.Service = service;
        service.Store.Update(Session, name, r => r.Cwd = Cwd);
        await using var gui = await TestClient.ConnectAsync(service, agent: name);
        CheckError(await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Load(gui)), native, holder);
        Assert.IsFalse(service.Agents[name].IsLive(Session));

        Assert.AreEqual(v2 ? 2 : 1, (int?)preview.Initialize?["protocolVersion"]);
        string[] AirCaps(string field) => ((JsonArray)preview.Initialize![field]!["_meta"]!["jetbrains"]!["air"]!["capabilities"]!)
            .Select(cap => (string)cap!).ToArray();
        if (v2)
        {
            Assert.IsNull(preview.Initialize?["capabilities"]?["_meta"]?["jetbrains"]?["air"]);
            CollectionAssert.AreEqual(new[] { "asyncTasks" }, AirCaps("clientCapabilities"));
        }
        else CollectionAssert.AreEqual(new[] { "asyncTasks", "loadReplayEnd", "sessionWriterGuard" }, AirCaps("clientCapabilities"));
        Assert.IsFalse(service.Agents[name].TellsOpenElsewhere);

        await using var peer = await TestClient.ConnectAsync(service, agent: "kimi");
        var sender = await peer.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Cwd, McpServers = [] });
        var token = service.Store.Get(sender.SessionId)!.PeerToken!;
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => peer.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
            new JsonObject { ["sessionId"] = Session, ["text"] = "hello", ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = "writer-guard-send",
            } }));
        CheckError(error, native, holder);
        Assert.AreEqual(0, preview.AcceptedPrompts);

        preview.Error = null;
        await Load(gui);
        Assert.IsTrue(service.Agents[name].IsLive(Session));
        Assert.AreEqual(3, preview.Opens);
    }

    [TestMethod]
    [DataRow(AcpMethods.Agent.SessionPrompt)]
    [DataRow(GorynychProtocol.MethodSteering)]
    public async Task ExternalTakeoverOfOpenClaudeSessionClearsRouteAndNextPromptReopens(string method)
    {
        var preview = new Preview("claude-acp", v2: false);
        await using var service = TestDirs.Conductor(TestDirs.New(), preview);
        service.Store.Update(Session, preview.Name, r => r.Cwd = Cwd);
        await using var gui = await TestClient.ConnectAsync(service, agent: preview.Name);
        await Load(gui);
        var host = service.Agents[preview.Name];
        Assert.IsTrue(host.IsLive(Session));
        preview.Error = Held(codex: false);
        preview.RefuseMethod = method;
        CheckError(await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Turn(gui, method)), preview.Error, "Claude Code in a terminal");
        Assert.IsFalse(host.IsLive(Session));
        Assert.AreEqual(0, preview.AcceptedPrompts);
        preview.Error = null;
        await Turn(gui, AcpMethods.Agent.SessionPrompt);
        Assert.AreEqual(2, preview.Opens);
        Assert.AreEqual(1, preview.AcceptedPrompts);
        Assert.IsTrue(host.IsLive(Session));
    }

    [TestMethod]
    public async Task AcceptedPeerMessageAfterExternalTakeoverReportsNamedDeliveryFailure()
    {
        var preview = new Preview("claude-acp", v2: false);
        var senderAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = TestDirs.Conductor(TestDirs.New(), preview, senderAgent.Adapter);
        service.Store.Update(Session, preview.Name, r => r.Cwd = Cwd);
        await using var gui = await TestClient.ConnectAsync(service, agent: preview.Name);
        await Load(gui);
        await using var peer = await TestClient.ConnectAsync(service, agent: "kimi");
        var sender = await peer.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Cwd, McpServers = [] });
        var token = service.Store.Get(sender.SessionId)!.PeerToken!;
        preview.Error = Held(codex: false);
        preview.RefuseMethod = AcpMethods.Agent.SessionPrompt;
        const string messageId = "writer-guard-queued";
        await peer.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
            new JsonObject { ["sessionId"] = Session, ["text"] = "hello", ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = messageId,
            } });
        await LinkHarness.Until(() => service.ReplyMailbox.Find(messageId)?["error"] is not null, "named delivery failure");
        Assert.AreEqual("This session is open in Claude Code in a terminal. Close it there and try again.",
            (string?)service.ReplyMailbox.Find(messageId)?["error"]);
        Assert.IsFalse(service.Agents[preview.Name].IsLive(Session));
        Assert.AreEqual(0, preview.AcceptedPrompts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyWriterRefusalIsRetriedWhenOpeningAfterAnInternalHostMove(bool lingeringWriter)
    {
        var old = new Preview("claude-acp", v2: false) { GenerationIdentity = "old" };
        var next = new Preview(old.Name, v2: false);
        var unrelated = new JsonRpcException(JsonRpcException.InvalidRequest, "Unrelated open failure", new JsonObject { ["reason"] = "other" });
        if (lingeringWriter) next.FirstOpensToRefuse = 2;
        else { next.Error = unrelated; next.RefuseMethod = AcpMethods.Agent.SessionLoad; }
        var hosts = new InProcessHosts(_ => old.GenerationIdentity == "old" ? old : next)
        {
            Generations = true, Options = _ => [old.GenerationIdentity!],
        };
        await using var service = hosts.Conductor(TestDirs.New(), old);
        hosts.Service = service;
        service.Store.Update(Session, old.Name, r => r.Cwd = Cwd);
        await using var gui = await TestClient.ConnectAsync(service, agent: old.Name);
        await Load(gui);
        var host = service.Agents[old.Name];
        var before = host.RouteOf(Session);
        Assert.IsNotNull(before);

        old.GenerationIdentity = "new";
        Assert.IsFalse(before.Current);
        Assert.AreEqual(Conductor.Move.Done, await service.TryMoveAsync(Session, holdingTurn: false, CancellationToken.None));
        Assert.AreEqual(1, old.Closes);
        Assert.IsNull(host.RouteOf(Session));

        if (lingeringWriter)
        {
            await Load(gui);
            Assert.AreEqual(3, next.Opens);
            Assert.IsTrue(host.RouteOf(Session)?.Current == true);
            Assert.AreNotSame(before, host.RouteOf(Session));
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Load(gui));
            Assert.AreEqual(unrelated.Message, error.Message);
            Assert.AreEqual(1, next.Opens);
        }
    }

    [TestMethod]
    [DataRow(-32600, "thread_active_writer.other")]
    [DataRow(-32603, "thread_active_writer")]
    public async Task OtherOpenErrorsKeepTheirWireForm(int code, string reason)
    {
        var native = new JsonRpcException(code, "Unrelated upstream error", new JsonObject { ["reason"] = reason });
        var preview = new Preview("claude-acp", v2: false) { Error = native, RefuseMethod = AcpMethods.Agent.SessionLoad };
        await using var service = TestDirs.Conductor(TestDirs.New(), preview);
        service.Store.Update(Session, preview.Name, r => r.Cwd = Cwd);
        await using var gui = await TestClient.ConnectAsync(service, agent: preview.Name);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Load(gui));
        Assert.AreEqual(native.Code, error.Code);
        Assert.AreEqual(native.Message, error.Message);
        Assert.IsTrue(JsonNode.DeepEquals(native.ErrorData, error.ErrorData));
    }
}
