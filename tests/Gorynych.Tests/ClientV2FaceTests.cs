using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed partial class ClientV2FaceTests
{
    const string Session = "v2-face-session";

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task StopReachesAgentEvenWhenHoldWriteFails()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWrite = new ManualResetEventSlim();
        var agent = new ScriptedAdapter("codex", (host, req, _) =>
        {
            if (req.Method == AcpMethods.Agent.Initialize)
            {
                host.Rpc.NotificationHandler = (method, _) => { if (method == AcpMethods.Agent.SessionCancel) cancelled.TrySetResult(); return Task.CompletedTask; };
                return Task.FromResult<JsonNode?>(ScriptedAgent.Init());
            }
            return Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = Session });
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service" }, [agent]);
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } });
        var writer = service.Store.BeforeWriteForTests;
        service.Store.BeforeWriteForTests = _ => { writeEntered.TrySetResult(); releaseWrite.Wait(TimeSpan.FromSeconds(15)); throw new IOException("injected hold write fault"); };
        try
        {
            var stop = Task.Run(() => service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session }));
            await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual("user", service.Store.Get(Session)?.Hold?.Owner);
            releaseWrite.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { releaseWrite.Set(); service.Store.BeforeWriteForTests = writer; }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ClosingIdleV2SessionDoesNotHoldLaterPeerMail()
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex", (host, req, _) =>
        {
            JsonNode? result = req.Method switch
            {
                AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
                AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
                AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionClose => new JsonObject(),
                AcpMethods.Agent.SessionPrompt => new JsonObject { ["stopReason"] = "end_turn" },
                _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
            };
            if (req.Method == AcpMethods.Agent.SessionPrompt && ((string?)req.Params?["prompt"]?[0]?["text"])?.Contains("peer mail") == true)
                delivered.TrySetResult();
            return Task.FromResult(result);
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() });
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("initial"));
        await LinkHarness.Until(() => !service.Feed(Session).TurnRunning, "initial turn ended");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session });
        Assert.IsNull(service.Store.Get(Session)?.Hold);
        var result = await service.AcceptMailboxAsync("outside:test", Session, "peer mail", "after-close", false, CancellationToken.None);
        Assert.AreEqual("accepted", (string?)result?["status"]);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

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
            Assert.IsInstanceOfType<JsonObject>(client.Init?["capabilities"]?["session"]);
            Assert.IsNull(client.Init?["capabilities"]?["_meta"]?[GorynychProtocol.CapLink]);
            Assert.AreEqual(1, (int?)client.Init?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSessionState]);
            Assert.IsNull(client.Init?["_meta"]?[GorynychProtocol.MetaSessionState]);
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
        var promptCount = 0;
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
                    if (Interlocked.Increment(ref promptCount) > 1)
                        return JsonNode.Parse("""{"stopReason":"end_turn"}""");
                    await Publish("""{"sessionUpdate":"plan","entries":[{"content":"First","priority":"medium","status":"in_progress"}]}""");
                    await Publish("""{"sessionUpdate":"tool_call","toolCallId":"tool","title":"Test tool","status":"pending"}""");
                    await Publish("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed"}""");
                    await Publish("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Output"}}""");
                    await Publish("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/foregroundState":"requires_action"}}""");
                    started.TrySetResult();
                    await cancelled.Task.WaitAsync(token);
                    await Publish("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/foregroundState":"running"}}""");
                    await Publish("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/foregroundState":"idle"}}""");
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
        Assert.IsNull(opened?["_meta"]?[GorynychProtocol.MetaSessionState]);
        var unsupported = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => v2.Rpc.SendRequestAsync("tool_call/cancel",
            new JsonObject { ["sessionId"] = Session, ["toolCallId"] = "tool" }, ct));
        Assert.AreEqual(JsonRpcException.MethodNotFound, unsupported.Code);
        CollectionAssert.DoesNotContain(agent.Methods, "tool_call/cancel");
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
        await LinkHarness.Until(() => v2.Rows.Any(row => (string?)row["state"] == "requires_action"), "the first client sees the foreground transition");
        // Even while awaiting its result, this foreground has a conductor journal owner.
        await service.Feed(Session).PublishV2HostStoppedAsync(service.Agents["codex"].RouteOf(Session)!.Rpc);
        await using var waiting = await ConnectAsync(service, 2, ct);
        var joined = await waiting.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.IsNull(joined?["_meta"]?[GorynychProtocol.MetaSessionState]);
        Assert.AreEqual("requires_action", (string?)waiting.Rows.Single(u => (string?)u["sessionUpdate"] == "state_update")["state"]);
        var held = await waiting.Rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, JsonNode.Parse("""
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
        CollectionAssert.AreEqual(new[] { "running", "requires_action", "running", "idle" }, live
            .Where(u => (string?)u["sessionUpdate"] == "state_update").Select(u => (string?)u["state"]).ToArray());
        Assert.AreEqual(1, Volatile.Read(ref promptCount));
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
        Assert.IsNull(resumed?["_meta"]?[GorynychProtocol.MetaSessionState]);
        Assert.IsNotNull(beforeAnswer);
        Assert.AreEqual("replay_complete", (string?)beforeAnswer[^2]["sessionUpdate"]);
        Assert.AreEqual("idle", (string?)beforeAnswer[^1]["state"]);
        Assert.HasCount(1, beforeAnswer.Where(u => UpdateMetadata.Text(u["sessionUpdate"]) == "state_update"));
        var replayed = beforeAnswer.Where(u => (string?)u["messageId"] == id).ToArray();
        Assert.AreEqual("user_message", (string?)replayed[0]["sessionUpdate"]);
        Assert.HasCount(0, replayed[0]["content"]!.AsArray());
        CollectionAssert.AreEqual(new[] { "one", "two" }, replayed.Skip(1).Select(u => (string?)u["content"]?["text"]).ToArray());

        var afterCancel = await waiting.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Later"), ct);
        Assert.IsNotNull(afterCancel?["messageId"]);
        await LinkHarness.Until(() => waiting.Rows.Any(u => (string?)u["stopReason"] == "end_turn"), "prompt submitted after the cancel runs");
        Assert.AreEqual(2, Volatile.Read(ref promptCount));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task V2CancelOrCloseDropsHeldV2PromptsAndPreservesAHeldV1Prompt(bool close)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var reachedAgent = new ConcurrentQueue<string>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("claude", async (host, req, token) =>
        {
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init();
                case AcpMethods.Agent.SessionNew:
                    host.Rpc.NotificationHandler = (method, _) =>
                    {
                        if (method == AcpMethods.Agent.SessionCancel) cancelled.TrySetResult();
                        return Task.CompletedTask;
                    };
                    return new JsonObject { ["sessionId"] = Session };
                case AcpMethods.Agent.SessionPrompt:
                    var text = (string)req.Params!["prompt"]![0]!["text"]!;
                    reachedAgent.Enqueue(text);
                    if (text == "active")
                    {
                        await cancelled.Task.WaitAsync(token);
                        return new JsonObject { ["stopReason"] = "cancelled" };
                    }
                    return new JsonObject { ["stopReason"] = "end_turn" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var sender = await ConnectAsync(service, 2, ct);
        await using var v2 = await ConnectAsync(service, 2, ct);
        await using var v1 = await TestClient.ConnectAsync(service);
        await sender.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        await v1.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }, ct);

        var active = await sender.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("active"), ct);
        Assert.IsNotNull(active?["messageId"]);
        await LinkHarness.Until(() => reachedAgent.Contains("active"), "the active prompt reached the agent");
        var heldV2 = await v2.Rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("held v2"), ct);
        var heldV1 = await v1.Rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("held v1"), ct);
        await LinkHarness.Until(() => service.Feed(Session).PromptsInProgress().Count() == 3, "both clients have a held prompt");
        if (close)
        {
            await sender.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct);
            Assert.IsTrue(sender.Rows.Any(u => (string?)u["stopReason"] == "cancelled"), "terminal state precedes the close response");
            var inactive = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                sender.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("closed"), ct));
            Assert.AreEqual(-32002, inactive.Code);
            await sender.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct);
        }
        else
            await sender.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = Session });

        var rejected = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => heldV2);
        Assert.AreEqual(JsonRpcException.RequestCancelled, rejected.Code);
        Assert.AreEqual("end_turn", (string?)(await heldV1)?["stopReason"]);
        CollectionAssert.AreEqual(new[] { "active", "held v1" }, reachedAgent.ToArray());
        await LinkHarness.Until(() => sender.Rows.Any(u => (string?)u["stopReason"] == "cancelled"), "the v2 client sees the active work cancel");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClosingV2WithdrawsTheApprovalBeforeAnswering(bool refusedFirst)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("claude", async (host, req, token) =>
        {
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init();
                case AcpMethods.Agent.SessionNew: return new JsonObject { ["sessionId"] = Session };
                case AcpMethods.Agent.SessionPrompt:
                    var answer = await host.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, JsonNode.Parse("""
                        {"sessionId":"v2-face-session","toolCall":{"toolCallId":"permission","title":"Test approval"},
                         "options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}
                        """), token);
                    Assert.AreEqual("cancelled", (string?)answer?["outcome"]?["outcome"]);
                    return new JsonObject { ["stopReason"] = "cancelled" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken approval = default;
        client.Rpc.RequestHandler = async (req, token) =>
        {
            CheckPermission(req, "permission");
            approval = token;
            asked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) withdrawn.TrySetResult(); }
            return null;
        };
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Ask before closing"), ct);
        await asked.Task.WaitAsync(ct);
        if (refusedFirst)
        {
            // Keep the second attachment passive so its default answer cannot withdraw the V2 approval.
            await using var shared = await TestClient.ConnectAsync(service, takesRequests: false);
            await shared.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
            service.Feed(Session).PinBackground();
            var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
                AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct));
            StringAssert.Contains(failed.Message, "still has background work");
            Assert.IsFalse(approval.IsCancellationRequested);
            service.Feed(Session).ReleaseBackground();
        }
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.IsTrue(client.Rows.Any(row => (string?)row["stopReason"] == "cancelled"));
        Assert.IsTrue(approval.IsCancellationRequested, "the permission is withdrawn before the close response");
        await withdrawn.Task.WaitAsync(ct);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task KeyedPromptCoalescesAndSurvivesAServiceRestart(bool writeV2)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        var data = TestDirs.New();
        Conductor Start() => new(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "test-service", AcpV2 = true, WriteV2JournalRecords = writeV2,
        }, [agent]);
        var cwd = Path.GetTempPath();
        string session;
        string? insertedId;
        await using (var first = Start())
        {
            await using var a = await ConnectAsync(first, 2, ct);
            await using var b = await ConnectAsync(first, 2, ct);
            var created = await a.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd }, ct);
            session = (string)created!["sessionId"]!;
            await b.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session, ["cwd"] = cwd }, ct);
            var input = Keyed(session, "durable-key", "keep me");
            var aResult = a.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, input.DeepClone(), ct);
            var bResult = b.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, input, ct);
            insertedId = (string?)(await aResult)?["messageId"];
            Assert.IsNotNull(insertedId);
            Assert.AreEqual(insertedId, (string?)(await bResult)?["messageId"]);
            await LinkHarness.Until(() => a.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "first turn ended");
            Assert.HasCount(1, agent.Prompts);
        }
        await using var next = Start();
        await using var client = await ConnectAsync(next, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        {
            ["sessionId"] = session, ["cwd"] = cwd, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["type"] = "stdio", ["name"] = "client-mcp", ["command"] = "test", ["args"] = new JsonArray(), ["env"] = new JsonArray(),
            }),
        }, ct);
        var retry = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Keyed(session, "durable-key", "keep me"), ct);
        Assert.AreEqual(insertedId, (string?)retry?["messageId"]);
        Assert.HasCount(1, agent.Prompts);
        Assert.HasCount(1, client.Rows.Where(row => (string?)row["sessionUpdate"] == "replay_complete"));
        var chunks = client.Rows.Where(row => (string?)row["sessionUpdate"] == "user_message_chunk").ToArray();
        Assert.AreEqual(insertedId, (string?)chunks.Single()["messageId"]);
        Assert.IsFalse(client.Rows.Any(row => row.ToJsonString().Contains("durable-key", StringComparison.Ordinal)));
        Assert.IsTrue(agent.Resumes.Any(row => ((JsonArray?)row["mcpServers"])?.Any(server => (string?)server?["name"] == "client-mcp") == true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task KeyedAckWaitsForHandoffOrKnownCancellationAfterJournaling(bool closeBeforeHandoff)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var session = (string)created!["sessionId"]!;
        var feed = service.Feed(session);
        var prompt = Keyed(session, "two-blocks", "first");
        prompt["prompt"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "second" });
        await feed.ForwardGate.WaitAsync(ct);
        Task<JsonNode?> ack;
        Task<JsonNode?>? close = null;
        try
        {
            ack = await client.Rpc.StartRequestAsync(AcpMethods.Agent.SessionPrompt, prompt, ct);
            await LinkHarness.Until(() => client.Rows.Count(row => (string?)row["sessionUpdate"] == "user_message_chunk") == 2,
                "both blocks were journaled");
            Assert.IsFalse(ack.IsCompleted);
            Assert.IsEmpty(agent.Prompts);
            if (closeBeforeHandoff)
            {
                var epoch = feed.PromptCancelEpoch;
                close = await client.Rpc.StartRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = session }, ct);
                await LinkHarness.Until(() => feed.PromptCancelEpoch != epoch, "close cancelled the pending work");
            }
        }
        finally { feed.ForwardGate.Release(); }
        var result = await ack.WaitAsync(ct);
        var messageId = (string?)result?["messageId"];
        Assert.IsNotNull(messageId);
        Assert.IsTrue(client.Rows.Where(row => (string?)row["sessionUpdate"] == "user_message_chunk")
            .All(row => (string?)row["messageId"] == messageId));
        var stopReason = closeBeforeHandoff ? "cancelled" : "end_turn";
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == stopReason), "the inserted turn ended");
        Assert.HasCount(closeBeforeHandoff ? 0 : 1, agent.Prompts);
        if (close is not null)
        {
            await close.WaitAsync(ct);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session }, ct);
            var retry = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, prompt.DeepClone(), ct);
            Assert.AreEqual(messageId, (string?)retry?["messageId"]);
            Assert.IsEmpty(agent.Prompts);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("two-blocks")));
            Assert.AreEqual(SessionJournal.PromptReceiptState.Cancelled, feed.Journal.ReservePromptReceipt(digest, DateTimeOffset.UtcNow).State);
        }
    }

    [TestMethod]
    public async Task FaultedKeyedJournalAppendLeavesAnUncertainReceipt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var result = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var session = (string)result!["sessionId"]!;
        var journal = service.Feed(session).Journal;
        journal.BeforeWrite = updates =>
        {
            if (updates.Any(row => (string?)row["sessionUpdate"] == "user_message_chunk"))
                throw new IOException("injected first write failure");
        };
        var malformed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
            AcpMethods.Agent.SessionPrompt, Keyed(session, new string('x', 256), "test"), ct));
        Assert.AreEqual(JsonRpcException.InvalidParams, malformed.Code);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
            AcpMethods.Agent.SessionPrompt, Keyed(session, "fault-key", "test"), ct));
        Assert.IsEmpty(agent.Prompts);

        journal.BeforeWrite = null;
        var uncertain = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
            AcpMethods.Agent.SessionPrompt, Keyed(session, "fault-key", "test"), ct));
        StringAssert.Contains(uncertain.Message, "handoff is uncertain");
        Assert.IsEmpty(agent.Prompts);
        var accepted = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Keyed(session, "fresh-key", "test"), ct);
        Assert.IsNotNull(accepted?["messageId"]);
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "retry completed exactly one turn");
        Assert.HasCount(1, agent.Prompts);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task PendingReceiptIsUncertainAfterRestartWithPartialOrCompleteJournal(int writtenBlocks)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        var data = TestDirs.New();
        Conductor Start() => new(new ConductorOptions { DataDirectory = data, ServiceId = "test-service", AcpV2 = true }, [agent]);
        var cwd = Path.GetTempPath();
        string session;
        await using (var first = Start())
        {
            await using var a = await ConnectAsync(first, 2, ct);
            var created = await a.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd }, ct);
            session = (string)created!["sessionId"]!;
            first.Store.Update(session, "turns", row => row.Draft = false);
            var journal = first.Feed(session).Journal;
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pending-key")));
            var pending = journal.ReservePromptReceipt(digest, DateTimeOffset.UtcNow);
            for (var index = 0; index < writtenBlocks; index++)
                journal.AppendMany([UserChunk(pending.MessageId, $"block {index}")]);
        }

        await using var next = Start();
        await using var b = await ConnectAsync(next, 2, ct);
        await b.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session, ["cwd"] = cwd }, ct);
        var retry = Keyed(session, "pending-key", "block 0");
        retry["prompt"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "block 1" });
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => b.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, retry, ct));
        StringAssert.Contains(error.Message, "handoff is uncertain");
        Assert.IsEmpty(agent.Prompts);
    }

    [TestMethod]
    public void KeyedReceiptOutlivesTrimAndAForgottenKeyGetsAFreshMessageId()
    {
        var path = Path.Combine(TestDirs.New(), "receipt-test.jsonl");
        const int maxEntries = 16;
        var journal = new SessionJournal(path, maxEntries);
        var now = DateTimeOffset.UtcNow;
        var first = journal.ReservePromptReceipt("key", now);
        journal.AppendMany([UserChunk(first.MessageId, "original")]);
        var retention = SessionJournal.PromptReceiptRetention;
        journal.UpdatePromptReceipt("key", first.MessageId, now, SessionJournal.PromptReceiptState.Handed);
        var retainedHit = now + retention + TimeSpan.FromMinutes(1);
        Assert.AreEqual(first.MessageId, journal.ReservePromptReceipt("key", retainedHit).MessageId, "a retained message still keeps its key");
        for (var i = 0; i < maxEntries * 4; i++) journal.AppendMany([UserChunk($"new-{i}", $"new {i}")]);
        Assert.IsFalse(journal.ReadAll().Any(row => (string?)row["messageId"] == first.MessageId), "the original message is trimmed");

        var reopened = new SessionJournal(path, maxEntries);
        var nearExpiry = retainedHit + retention - TimeSpan.FromSeconds(1);
        var recent = reopened.ReservePromptReceipt("key", nearExpiry);
        Assert.IsTrue(recent is { Accepted: true, Existing: true });
        Assert.AreEqual(first.MessageId, recent.MessageId);

        reopened = new SessionJournal(path, maxEntries);
        var retryTime = nearExpiry + TimeSpan.FromMinutes(1);
        var retry = reopened.ReservePromptReceipt("key", retryTime);
        Assert.IsTrue(retry is { Accepted: true, Existing: true });
        Assert.AreEqual(first.MessageId, retry.MessageId, "an ack lost near expiry can still be retried after reconnect");

        var forgotten = reopened.ReservePromptReceipt("key", retryTime + retention + TimeSpan.FromMinutes(1));
        Assert.IsFalse(forgotten.Existing);
        Assert.AreNotEqual(first.MessageId, forgotten.MessageId);
    }

    static JsonObject UserChunk(string messageId, string text) => new()
    {
        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = messageId,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    [TestMethod]
    public async Task CancellingACoalescedWaiterWithdrawsThePendingSubmission()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "cancel-keyed.jsonl"), 16);
        var feed = new SessionFeed("session", journal);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leader = feed.InsertKeyedPromptAsync("key", async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "unused";
        }, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        using var cancel = new CancellationTokenSource();
        var waiter = feed.InsertKeyedPromptAsync("key", _ => throw new AssertFailedException("the duplicate dispatched"), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(deadline.Token));
        var outcome = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => leader.WaitAsync(deadline.Token));
        Assert.AreEqual(JsonRpcException.RequestCancelled, outcome.Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task V2CloseKeepsTheAttachmentWhenItCannotStopBackground(bool shared)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        await using var watcher = await TestClient.ConnectAsync(service);
        var result = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var session = (string)result!["sessionId"]!;
        if (shared)
            await watcher.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session }, ct);
        var feed = service.Feed(session);
        feed.PinBackground();
        var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(
            AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = session }, ct));
        StringAssert.Contains(failed.Message, "still has background work");
        Assert.IsTrue(feed.HasBackgroundWork);
        Assert.HasCount(shared ? 2 : 1, feed.Clients());
        feed.ReleaseBackground();
    }

    [TestMethod]
    public async Task V2CloseReleasesBackgroundAfterTheNativeV2Close()
    {
        const string name = "claude-acp";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            "session/close" => new JsonObject(),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
        }, [new V2Upstream(agent)]);
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        {
            ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name },
        }, ct);
        var feed = service.Feed(Session);
        feed.PinBackground();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct);
        CollectionAssert.Contains(agent.Methods, "session/close");
        Assert.IsFalse(feed.HasBackgroundWork);
        Assert.IsEmpty(feed.Clients());
    }

    [TestMethod]
    public async Task V2ListWatcherSeesActivityOfASessionItHasNotOpened()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "sidebar-state", AcpV2 = true,
        }, [agent]);
        await using var observer = await ConnectAsync(service, 2, ct);
        var activity = new ConcurrentQueue<JsonObject>();
        observer.Rpc.NotificationHandler = (method, parameters) =>
        {
            if (method == GorynychProtocol.MethodSessionState && parameters is JsonObject snapshot)
                activity.Enqueue(snapshot);
            return Task.CompletedTask;
        };
        await using var actor = await ConnectAsync(service, 2, ct);
        var cwd = Path.GetTempPath();
        var opened = await actor.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd }, ct);
        var id = (string)opened!["sessionId"]!;
        agent.ListedSessions.Enqueue(new SessionInfo { SessionId = id, Cwd = cwd });
        await actor.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("sidebar activity", id), ct);
        await LinkHarness.Until(() => activity.Any(snapshot => (string?)snapshot["sessionId"] == id &&
            (string?)snapshot["state"] == "running"), "the list-only connection sees running");
        await LinkHarness.Until(() => service.Store.Get(id) is { Draft: false }, "the session appears in the list");

        var listing = await observer.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject(), ct);
        var row = listing!["sessions"]!.AsArray().Single(item => (string?)item?["sessionId"] == id);
        Assert.AreEqual("running", (string?)row?["_meta"]?[GorynychProtocol.MetaSessionState]?["state"]);
        agent.Release();
        await LinkHarness.Until(() => activity.LastOrDefault() is { } snapshot && (string?)snapshot["sessionId"] == id &&
            (string?)snapshot["state"] == "idle", "the list-only connection sees idle");
        Assert.IsTrue(actor.Rows.Any(row => (string?)row["sessionUpdate"] == "state_update"));
    }

    [TestMethod]
    public async Task V2ListUsesPagingAndKeepsOnlyTheExactFolderAndVisibleMetadata()
    {
        var cwd = Path.GetFullPath(Path.GetTempPath());
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionList => new JsonObject
            {
                ["sessions"] = new JsonArray(Row("one", cwd), Row("two", cwd), Row("different", Path.Combine(cwd, "nested"))),
            },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        static JsonObject Row(string id, string folder) => new() { ["sessionId"] = id, ["cwd"] = folder, ["title"] = id };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true, ListPageSize = 1,
        }, [agent]);
        service.Store.Update("one", "claude", r => { r.Cwd = cwd; r.Title = "first"; });
        service.Store.Update("two", "claude", r => { r.Cwd = cwd; r.Title = "second"; });
        service.Store.Update("different", "claude", r => r.Cwd = Path.Combine(cwd, "nested"));
        await using var client = await ConnectAsync(service, 2);
        var page = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject { ["cwd"] = cwd });
        Assert.IsNotNull(page?["nextCursor"]);
        var second = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList,
            new JsonObject { ["cwd"] = cwd, ["cursor"] = page["nextCursor"]!.DeepClone() });
        var rows = new[] { page["sessions"]![0]!, second!["sessions"]![0]! };
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, rows.Select(row => (string?)row["sessionId"]).ToArray());
        Assert.IsNull(second["nextCursor"]);
        foreach (var row in rows)
        {
            Assert.IsInstanceOfType<JsonObject>(row["_meta"]?[GorynychProtocol.MetaSessionState]);
            Assert.AreEqual("claude", (string?)row["_meta"]?[GorynychProtocol.MetaAgent]);
        }
    }

    static JsonObject Keyed(string session, string key, string text)
    {
        var parameters = Prompt(text, session);
        parameters["idempotencyKey"] = key;
        return parameters;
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

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task FailedEndMarkerPublishesLiveV2OutcomeAndReleasesForeground(bool writeV2, bool agentError)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("codex", (_, req, _) => req.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(ScriptedAgent.Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = Session }),
            AcpMethods.Agent.SessionPrompt when agentError => Task.FromException<JsonNode?>(new JsonRpcException(-32001, "Fake turn failure")),
            AcpMethods.Agent.SessionPrompt => Task.FromResult<JsonNode?>(new JsonObject { ["stopReason"] = "max_tokens" }),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        });
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true, WriteV2JournalRecords = writeV2,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } }, ct);
        var feed = service.Feed(Session);
        var failures = 0;
        feed.Journal.BeforeWrite = updates =>
        {
            if (updates.Any(update => (string?)update["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"))
            {
                Interlocked.Increment(ref failures);
                throw new IOException("injected turn-end write fault");
            }
        };

        var ack = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Fault on the end mark"), ct);
        Assert.IsNotNull(ack?["messageId"]);
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["state"] == "idle"), "the failed journal write still ends the live turn");
        var idle = client.Rows.Single(row => (string?)row["state"] == "idle");
        Assert.AreEqual(agentError ? "error" : "max_tokens", (string?)idle["stopReason"]);
        if (agentError) Assert.AreEqual(-32001, (int?)idle["error"]?["code"]);
        Assert.AreEqual(1, Volatile.Read(ref failures));
        Assert.IsEmpty(feed.Journal.EndMarkedPromptIds());

        await State("running");
        await State("idle");
        await LinkHarness.Until(() => client.Rows.Count(row => (string?)row["state"] == "idle") == 2, "subsequent upstream work can also end");
        CollectionAssert.AreEqual(new[] { "running", "idle", "running", "idle" },
            client.Rows.Where(row => (string?)row["sessionUpdate"] == "state_update").Select(row => (string?)row["state"]).ToArray());
        Assert.IsEmpty(feed.Journal.EndMarkedPromptIds());

        Task State(string state) => agent.Current!.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
        {
            ["sessionId"] = Session, ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { [GorynychProtocol.MetaForegroundState] = state },
            },
        });
    }

    [TestMethod]
    public async Task ReportAdmissionFaultAfterInsertionEndsV2TurnWithoutCommittingALegacyEndMark()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        service.Store.Update("parent", "claude", record => record.Hold = new SessionHold());
        service.Store.Update(Session, "claude", record => { record.ParentSessionId = "parent"; record.ReportToParent = true; });
        service.ReportStorage.BeforePublishForTests = _ => throw new IOException("report reserve fault");

        var ack = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Retain the insertion"), ct);
        Assert.IsNotNull(ack?["messageId"]);
        await LinkHarness.Until(() => client.Rows.Any(x => UpdateMetadata.Text(x["stopReason"]) == "error"), "idle after report admission failed");
        var idle = client.Rows.Single(u => (string?)u["stopReason"] == "error");
        Assert.AreEqual("idle", (string?)idle["state"]);
        Assert.AreEqual(JsonRpcException.InternalError, (int?)idle["error"]?["code"]);
        StringAssert.Contains((string?)idle["error"]?["message"], "report reserve fault");
        Assert.IsEmpty(service.Feed(Session).Journal.EndMarkedPromptIds());
        CollectionAssert.DoesNotContain(agent.Methods, AcpMethods.Agent.SessionPrompt);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task V2ProjectionOfNativeV2ForegroundReachesNewlyAttachedAndExistingClients(bool hosted, bool hostLost)
    {
        const string name = "claude-acp";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var native = new TaskCompletionSource<ScriptedAgent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter(name, (transport, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"}}"""),
            "session/new" => Open(transport),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var adapter = new V2Upstream(agent);
        var hosts = hosted ? new InProcessHosts(_ => adapter) : null;
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        if (hosts is not null) hosts.Service = service;
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name } }, ct);
        var upstream = (await native.Task.WaitAsync(ct)).Rpc;
        await State("running");
        await State("requires_action");
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["state"] == "requires_action"), "native v2 foreground");
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.AreEqual("requires_action", (string?)watcher.Rows.Single()["state"]);
        if (hostLost)
        {
            if (hosts is not null) await hosts.KillAsync(name);
            else await upstream.DisposeAsync();
        }
        else
            await State("idle", "end_turn");
        await LinkHarness.Until(() => watcher.Rows.Any(row => (string?)row["state"] == "idle") &&
            client.Rows.Any(row => (string?)row["state"] == "idle"), "both clients see native foreground end");
        var reason = hostLost ? "cancelled" : "end_turn";
        foreach (var rows in new[] { watcher.Rows, client.Rows })
            Assert.AreEqual(reason, (string?)rows.Single(row => (string?)row["state"] == "idle")["stopReason"]);
        Assert.IsFalse(service.Feed(Session).Journal.ReadModel().Any(row => (string?)row["sessionUpdate"] == "state_update"));

        JsonNode Open(ScriptedAgent transport)
        {
            native.TrySetResult(transport);
            return new JsonObject { ["sessionId"] = Session };
        }

        Task State(string state, string? stopReason = null) => upstream.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
        {
            ["sessionId"] = Session,
            ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["stopReason"] = stopReason },
        });
    }

    [TestMethod]
    public async Task AdoptedV2TurnKeepsItsRecoveredOutcomeWhenTheHostDisconnects()
    {
        const string name = "claude-acp", prompt = "adopted-prompt";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name } }, ct);
        service.Store.Update("parent", name, r => { r.Hold = new SessionHold(); r.Draft = false; });
        service.Store.Update(Session, name, r => { r.ParentSessionId = "parent"; r.ReportToParent = true; r.Draft = false; });

        var host = service.Agents[name];
        var route = host.RouteOf(Session)!;
        var feed = service.Feed(Session);
        var id = service.ReportStorage.Reserve(new ReportIdentity("adopted-v2-turn", Session, "parent", ReportCause.User,
            prompt, HostId: route.HostId)).ReportId;
        await service.AdoptAsync(host, route, new JsonObject
        {
            ["turns"] = new JsonArray(new JsonObject { ["sessionId"] = Session, ["promptId"] = prompt }),
        }, ct);
        Assert.AreEqual(id, feed.Adopted?.ReportId);
        await agent.Current!.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, JsonNode.Parse("""
            {"sessionId":"v2-face-session","update":{"sessionUpdate":"state_update","state":"running","background":[]}}
            """));
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["state"] == "running"), "the adopted turn is visible");
        hosts.Service = null;
        await hosts.KillAsync(name);
        await LinkHarness.Until(() => !host.IsLive(Session) && feed.Activity.Snapshot()["background"] is null, "the host disconnected");
        // Exercise the same reset before the report receives producer evidence.
        await feed.PublishV2HostStoppedAsync(route.Rpc);
        Assert.IsNotNull(feed.Adopted, "the reserved report is still awaiting producer evidence");

        using (var capture = service.ReportStorage.OpenCapture(id))
        {
            capture.Append("successful recovered result");
            capture.Seal("ended");
            service.ReportStorage.Commit(id, capture);
        }
        await service.ReconcileReportInventoryAsync();
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "the recovered outcome is published");
        CollectionAssert.AreEqual(new[] { "end_turn" }, client.Rows.Where(row => (string?)row["state"] == "idle")
            .Select(row => (string?)row["stopReason"]).ToArray());
        Assert.IsTrue(feed.Journal.EndMarkedPromptIds().Contains(prompt));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateHostLossYieldsOnlyToAnObservedReplacementForeground(bool replacementReported)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var replacement = service.Agents["claude"].RouteOf(Session)!.Rpc;
        var (input, output) = new DuplexLink().AgentEnd;
        await using var old = new JsonRpcConnection(input, output, "closed previous route");
        var feed = service.Feed(Session);
        await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = "running" }, old);
        await old.DisposeAsync();
        if (replacementReported)
            await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = "requires_action" }, replacement);
        await feed.PublishV2HostStoppedAsync(old);
        // Resume also drains the client's preceding notifications, before its response.
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        var states = client.Rows.Select(row => (string?)row["state"]).ToArray();
        CollectionAssert.AreEqual(replacementReported ? new[] { "running", "requires_action", "requires_action" } :
            new[] { "running", "idle", "idle" }, states);
        Assert.AreEqual(!replacementReported, client.Rows.Any(row => (string?)row["stopReason"] == "cancelled"));
    }

    [TestMethod]
    public async Task V2PermissionFallbackCarriesTitleAndSubject()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var answered = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("claude", async (host, req, token) =>
        {
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init();
                case AcpMethods.Agent.SessionNew: return new JsonObject { ["sessionId"] = Session };
                case AcpMethods.Agent.SessionPrompt:
                    answered.SetResult(await host.Rpc.SendRequestAsync(AcpMethods.Client.ElicitationCreate, JsonNode.Parse("""
                        {"mode":"form","message":"Pick a color","sessionId":"v2-face-session","toolCallId":"pick",
                         "requestedSchema":{"type":"object","properties":{
                           "color":{"type":"string","title":"Color","enum":["red","blue"]},
                           "shape":{"type":"string","title":"Shape","enum":["circle","square"]}},"required":["color","shape"]}}
                        """), token));
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        var ids = new HashSet<string>();
        await using var client = await ConnectAsync(service, 2, ct, req =>
        {
            CheckPermission(req, "pick");
            var id = (string?)req.Params?["_meta"]?[GorynychProtocol.MetaQuestionId];
            Assert.IsNotNull(id);
            Assert.IsTrue(ids.Add(id));
            return Select("choice:0");
        });
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Ask me"), ct);
        var content = (await answered.Task.WaitAsync(ct))?["content"];
        Assert.AreEqual("red", (string?)content?["color"]);
        Assert.AreEqual("circle", (string?)content?["shape"]);
        Assert.HasCount(2, ids);
    }

    [TestMethod]
    public async Task SpawnApprovalOnV2UsesTheSamePermissionShape()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        }, [claude.Adapter, kimi.Adapter]);
        await using var client = await ConnectAsync(service, 2, ct, req =>
        {
            CheckPermission(req);
            Assert.AreEqual("Start a kimi session", (string?)req.Params?["title"]);
            var reject = req.Params!["options"]!.AsArray().Single(option => (string?)option?["kind"] == "reject_once");
            return Select((string)reject!["optionId"]!);
        });
        var open = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "claude" } }, ct);
        var parent = (string)open!["sessionId"]!;
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("Coordinate", parent), ct);
        await LinkHarness.Until(() => client.Rows.Any(u => (string?)u["stopReason"] == "end_turn"), "parent promoted");
        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn,
            new JsonObject { ["agent"] = "kimi", ["prompt"] = "work", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = claude.Tokens[parent] } }, ct));
        StringAssert.Contains(refused.Message, "user declined");
        Assert.AreEqual(0, kimi.Adapter.Starts);
    }

    [TestMethod]
    [DataRow("old\n", "new", "modify", "-old\n", "+new\n\\ No newline at end of file\n")]
    [DataRow(null, "created\n", "add", "--- /dev/null\n", "+created\n")]
    public void V2DiffCarriesGitPatchWhileTheJournalStillKeepsTheV1Texts(string? before, string after, string operation,
        string expectedOld, string expectedNew)
    {
        var legacy = new JsonObject
        {
            ["sessionUpdate"] = "tool_call", ["title"] = "Edit", ["toolCallId"] = "edit",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = @"C:\src\file.cs", ["oldText"] = before, ["newText"] = after }),
        };
        var model = new V1ToV2Updates().Convert(legacy);
        var item = V2ClientProjection.Update(model, history: false)!["content"]![0]!;
        Assert.AreEqual(operation, (string?)item["changes"]?[0]?["operation"]);
        Assert.AreEqual("git_patch", (string?)item["patch"]?["format"]);
        StringAssert.Contains((string?)item["patch"]?["text"], expectedOld);
        StringAssert.Contains((string?)item["patch"]?["text"], expectedNew);
        Assert.IsNull(item["_meta"]?["gorynych/v1Diff"]);
        Assert.IsTrue(JsonNode.DeepEquals(legacy["content"], new V2ToV1Updates().Convert(model)!["content"]));
    }

    static void CheckPermission(JsonRpcRequest request, string? tool = null)
    {
        Assert.AreEqual(AcpMethods.Client.SessionRequestPermission, request.Method);
        Assert.IsFalse(string.IsNullOrWhiteSpace((string?)request.Params?["title"]));
        Assert.IsNull(request.Params?["toolCall"]);
        Assert.AreEqual("tool_call", (string?)request.Params?["subject"]?["type"]);
        var id = (string?)request.Params?["subject"]?["toolCall"]?["toolCallId"];
        Assert.IsFalse(string.IsNullOrEmpty(id));
        if (tool is not null) Assert.AreEqual(tool, id);
    }

    static JsonObject Select(string option) => new()
    {
        ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option },
    };

    static JsonObject Prompt(string text, string session = Session) => new()
    {
        ["sessionId"] = session,
        ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    internal sealed class V2Upstream(ScriptedAdapter adapter, Action<NativeSessionUpdate>? observe = null,
        Gorynych.Service.Hosts.NativeHostShadow? shadow = null, NativeIngress? ingress = null,
        bool relaySteering = false) : IAgentAdapter
    {
        public string Name => adapter.Name;
        public string DisplayName => adapter.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
            UpstreamV2Adapter.Project(await adapter.StartAsync(ct), Name, observeNative: observe, shadow: shadow, ingress: ingress, relaySteering: relaySteering);
    }

    static async Task<V2Wire> ConnectAsync(Conductor service, int protocol, CancellationToken ct = default,
        Func<JsonRpcRequest, JsonObject>? answer = null, string? agent = null, bool serviceGroups = false, bool pendingSteering = false,
        AgentHost.NativeWriter? diagnostic = null, Action<string, string>? trace = null)
    {
        var link = new DuplexLink();
        var (input, output) = link.AgentEnd;
        var serving = service.ServeClientAsync(input, output, "v2 face test", diagnostic, trace);
        var (from, to) = link.ClientEnd;
        var rpc = new JsonRpcConnection(from, to, "v2 wire");
        var rows = new ConcurrentQueue<JsonObject>();
        var notifications = new ConcurrentQueue<string>();
        var routedRows = new ConcurrentQueue<(string SessionId, JsonObject Update)>();
        if (answer is not null) rpc.RequestHandler = (req, _) => Task.FromResult<JsonNode?>(answer(req));
        rpc.NotificationHandler = (method, parameters) =>
        {
            notifications.Enqueue(method);
            if (method == AcpMethods.Client.SessionUpdate && parameters?["update"] is JsonObject row)
            {
                rows.Enqueue(row);
                routedRows.Enqueue(((string)parameters["sessionId"]!, row));
            }
            return Task.CompletedTask;
        };
        rpc.Start();
        var info = new JsonObject { ["name"] = "v2 tests", ["version"] = "1" };
        var initialize = new JsonObject { ["protocolVersion"] = protocol, ["info"] = info, ["clientInfo"] = info.DeepClone() };
        if (serviceGroups) initialize["capabilities"] = new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.CapServiceGroups] = true } };
        if (pendingSteering)
        {
            initialize["capabilities"] ??= new JsonObject { ["_meta"] = new JsonObject() };
            initialize["capabilities"]!["_meta"]![Conductor.PendingCapability] = true;
        }
        if (agent is not null) initialize["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = agent };
        var init = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, initialize, ct);
        return new V2Wire(rpc, serving, init, rows, notifications, routedRows);
    }

    sealed record V2Wire(JsonRpcConnection Rpc, Task Serving, JsonNode? Init, ConcurrentQueue<JsonObject> Rows,
        ConcurrentQueue<string> Notifications, ConcurrentQueue<(string SessionId, JsonObject Update)> RoutedRows) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Rpc.DisposeAsync();
            await Serving;
        }
    }
}
