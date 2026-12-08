using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ClientV2FaceTests
{
    const string Session = "v2-face-session";

    [TestMethod]
    [DataRow(false, 2, 1)]
    [DataRow(true, 1, 1)]
    [DataRow(true, 2, 2)]
    public async Task NegotiatesOnlyWhenTheServiceAndClientAllowV2(bool enabled, int offer, int expected)
    {
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = enabled },
            [new ScriptedAdapter("claude", (_, _, _) => Task.FromResult(ScriptedAgent.Init()))]);
        await using var client = await ConnectAsync(service, offer);
        Assert.AreEqual(expected, (int?)client.Init?["protocolVersion"]);
        Assert.IsNotNull(client.Init?[expected == 2 ? "info" : "agentInfo"]);
        Assert.IsNull(client.Init?[expected == 2 ? "agentInfo" : "info"]);
        if (expected == 2)
        {
            Assert.IsNull(client.Init?["capabilities"]?["session"]);
            Assert.IsNull(client.Init?["capabilities"]?["_meta"]?[GorynychProtocol.CapLink]);
            Assert.AreEqual(true, (bool?)client.Init?["_meta"]?[GorynychProtocol.MetaSteering]?["supported"]);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task AcceptsFromTheJournalAndReplaysV2WhileAV1WatcherStillGetsV1()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex", async (host, req, token) =>
        {
            Task Publish(string data) => host.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(data) });
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize:
                    return ScriptedAgent.Init();
                case AcpMethods.Agent.SessionNew:
                    Assert.AreEqual("stdio-server", (string?)req.Params?["mcpServers"]?[0]?["name"]);
                    Assert.IsNull(req.Params?["mcpServers"]?[0]?["type"]);
                    host.Rpc.NotificationHandler = (method, _) =>
                    {
                        if (method == AcpMethods.Agent.SessionCancel) cancelled.TrySetResult();
                        return Task.CompletedTask;
                    };
                    return JsonNode.Parse("""
                        {"sessionId":"v2-face-session","modes":{"currentModeId":"ask","availableModes":[]},
                         "configOptions":[{"type":"select","id":"mode","name":"Mode","category":"mode","currentValue":"ask","options":[]}]}
                        """);
                case AcpMethods.Agent.SessionPrompt:
                    await Publish("""{"sessionUpdate":"plan","entries":[{"content":"First","priority":"medium","status":"in_progress"}]}""");
                    await Publish("""{"sessionUpdate":"tool_call","toolCallId":"tool","title":"Test tool","status":"pending"}""");
                    await Publish("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed"}""");
                    await Publish("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Output"}}""");
                    started.TrySetResult();
                    await cancelled.Task.WaitAsync(token);
                    return JsonNode.Parse("""{"stopReason":"cancelled"}""");
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var v2 = await ConnectAsync(service, 2, ct);
        var opened = await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, JsonNode.Parse("""
            {"cwd":"C:/test","_meta":{"gorynych/agent":"codex"},"mcpServers":[{"type":"stdio","name":"stdio-server","command":"tool","args":[],"env":[]}]}
            """), ct);
        Assert.AreEqual(Session, (string?)opened?["sessionId"]);
        Assert.IsNull(opened?["modes"]);
        Assert.AreEqual("mode", (string?)opened?["configOptions"]?[0]?["configId"]);

        await using var v1 = await TestClient.ConnectAsync(service);
        await v1.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = "C:/test", ["mcpServers"] = new JsonArray() }, ct);
        var response = await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, JsonNode.Parse("""
            {"sessionId":"v2-face-session","prompt":[{"type":"text","text":"one"},{"type":"text","text":"two"}]}
            """), ct);
        var id = (string?)response?["messageId"];
        Assert.IsFalse(string.IsNullOrEmpty(id));
        Assert.IsNull(response?["stopReason"]);
        Assert.IsFalse(cancelled.Task.IsCompleted);
        await started.Task.WaitAsync(ct);
        var held = await v2.Rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, JsonNode.Parse("""
            {"sessionId":"v2-face-session","prompt":[{"type":"text","text":"Never inserted"}]}
            """), ct);
        await LinkHarness.Until(() => service.Feed(Session).PromptsInProgress().Count() == 2, "second prompt waits for the first turn");
        Assert.IsFalse(held.IsCompleted);
        await v2.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = Session });
        var rejected = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => held);
        Assert.AreEqual(JsonRpcException.RequestCancelled, rejected.Code);
        await LinkHarness.Until(() => v2.Rows.Any(u => (string?)u["stopReason"] == "cancelled"), "idle cancellation");
        await LinkHarness.Until(() => v1.Snapshot().Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaStopReason] == "cancelled"), "v1 turn end");
        var live = v2.Rows.ToArray();
        CollectionAssert.AreEqual(new[] { "one", "two" }, live.Where(u => (string?)u["messageId"] == id)
            .Select(u => (string?)u["content"]?["text"]).ToArray());
        Assert.IsTrue(live.Any(u => (string?)u["state"] == "running"));
        Assert.HasCount(2, live.Where(u => (string?)u["sessionUpdate"] == "user_message_chunk"));
        Assert.HasCount(2, live.Where(u => UpdateMetadata.Text(u["sessionUpdate"]) == "tool_call_update"));
        Assert.IsTrue(live.Any(u => (string?)u["plan"]?["type"] == "items"));
        Assert.IsTrue(live.All(u => u[JournalUpdateFormat.Marker] is null && u["_meta"]?[GorynychProtocol.MetaPromptId] is null &&
            u["_meta"]?[GorynychProtocol.MetaPosition] is null && u["_meta"]?[GorynychProtocol.MetaAgentTurn] is null));
        CollectionAssert.Contains(v1.Kinds(), "tool_call");
        CollectionAssert.Contains(v1.Kinds(), "plan");
        CollectionAssert.DoesNotContain(v1.Kinds(), "state_update");

        await LinkHarness.Until(() => UpdateMetadata.Text(service.Feed(Session).Activity.Snapshot()["state"]) == "idle", "the service has released the turn");
        await using var replay = await ConnectAsync(service, 2, ct);
        JsonObject[]? beforeAnswer = null;
        var rpcResult = await replay.Rpc.StartRequestWithResultObserverAsync(AcpMethods.Agent.SessionResume, JsonNode.Parse("""
            {"sessionId":"v2-face-session","replayFrom":{"type":"start"}}
            """), _ => beforeAnswer = replay.Rows.ToArray(), ct);
        var resumed = await rpcResult;
        Assert.IsNull(resumed?["_meta"]?[GorynychProtocol.MetaPosition]);
        Assert.IsNotNull(beforeAnswer);
        Assert.AreEqual("replay_complete", (string?)beforeAnswer[^2]["sessionUpdate"]);
        Assert.AreEqual("idle", (string?)beforeAnswer[^1]["state"]);
        Assert.HasCount(1, beforeAnswer.Where(u => UpdateMetadata.Text(u["sessionUpdate"]) == "state_update"));
        var replayed = beforeAnswer.Where(u => (string?)u["messageId"] == id).ToArray();
        Assert.AreEqual("user_message", (string?)replayed[0]["sessionUpdate"]);
        Assert.HasCount(0, replayed[0]["content"]!.AsArray());
        CollectionAssert.AreEqual(new[] { "one", "two" }, replayed.Skip(1).Select(u => (string?)u["content"]?["text"]).ToArray());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FailureAfterInsertionIsAnIdleUpdateAndNoHistoryResumeHasNoReplayComplete()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("claude", (_, req, _) => req.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(ScriptedAgent.Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = Session }),
            AcpMethods.Agent.SessionPrompt => Task.FromException<JsonNode?>(new JsonRpcException(-32001, "Fake failure")),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var parameters = new JsonObject { ["cwd"] = Path.GetTempPath() };
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, parameters, ct);
        var response = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, JsonNode.Parse("""
            {"sessionId":"v2-face-session","prompt":[{"type":"text","text":"Fail after insertion"}]}
            """), ct);
        Assert.IsNotNull(response?["messageId"]);
        await LinkHarness.Until(() => client.Rows.Any(x => UpdateMetadata.Text(x["stopReason"]) == "error"), "idle error");
        Assert.AreEqual(-32001, (int?)client.Rows.Single(u => (string?)u["stopReason"] == "error")["error"]?["code"]);

        await using var replay = await ConnectAsync(service, 2, ct);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.HasCount(1, replay.Rows);
        Assert.AreEqual("state_update", (string?)replay.Rows.Single()["sessionUpdate"]);
        var unknown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            JsonNode.Parse("""{"sessionId":"v2-face-session","replayFrom":{"type":"future"}}"""), ct));
        Assert.AreEqual(JsonRpcException.InvalidParams, unknown.Code);
    }

    static async Task<V2Wire> ConnectAsync(Conductor service, int protocol, CancellationToken ct = default)
    {
        var link = new DuplexLink();
        var (input, output) = link.AgentEnd;
        var serving = service.ServeClientAsync(input, output, "v2 face test");
        var (from, to) = link.ClientEnd;
        var rpc = new JsonRpcConnection(from, to, "v2 wire");
        var rows = new ConcurrentQueue<JsonObject>();
        rpc.NotificationHandler = (method, parameters) =>
        {
            if (method == AcpMethods.Client.SessionUpdate && parameters?["update"] is JsonObject row)
                rows.Enqueue(row);
            return Task.CompletedTask;
        };
        rpc.Start();
        var info = new JsonObject { ["name"] = "v2 tests", ["version"] = "1" };
        var init = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize,
            new JsonObject { ["protocolVersion"] = protocol, ["info"] = info, ["clientInfo"] = info.DeepClone() }, ct);
        return new V2Wire(rpc, serving, init, rows);
    }

    sealed record V2Wire(JsonRpcConnection Rpc, Task Serving, JsonNode? Init, ConcurrentQueue<JsonObject> Rows) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Rpc.DisposeAsync();
            await Serving;
        }
    }
}
