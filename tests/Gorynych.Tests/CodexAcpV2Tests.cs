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

    static JsonObject Initialize(bool steering = false) => new()
    {
        ["protocolVersion"] = 2,
        ["info"] = new JsonObject { ["name"] = Name, ["version"] = "2.13.0" },
        ["capabilities"] = new JsonObject { ["session"] = new JsonObject() },
        ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteering] = new JsonObject { ["supported"] = steering } },
    };

    static Task Update(ScriptedAgent agent, string session, JsonObject update) =>
        agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject { ["sessionId"] = session, ["update"] = update });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AirStaysOnV1AndV2ForwardsNativeDelete(bool fallback)
    {
        const string id = "codex-delete-probe";
        var versions = new List<int>();
        var deleted = false;
        var native = new ScriptedAdapter(Name, (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    var version = (int)request.Params!["protocolVersion"]!;
                    versions.Add(version);
                    Assert.AreEqual("asyncTasks", (string?)request.Params["clientCapabilities"]?["_meta"]?["jetbrains"]?["air"]?["capabilities"]?[0]);
                    if (version == 1) return Task.FromResult(ScriptedAgent.Init(delete: true));
                    Assert.IsNull(request.Params["capabilities"]?["_meta"]?["jetbrains"]?["air"]);
                    if (fallback) throw new JsonRpcException(-32022, "Unsupported protocol version");
                    var response = Initialize();
                    response["capabilities"]!["session"]!["delete"] = new JsonObject();
                    return Task.FromResult<JsonNode?>(response);
                case AcpMethods.Agent.SessionDelete:
                    Assert.AreEqual(id, (string?)request.Params?["sessionId"]);
                    deleted = true;
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        service.Store.Update(id, Name, record => record.Cwd = Path.GetTempPath());
        await using var client = await TestClient.ConnectAsync(service, agent: Name);
        if (fallback)
        {
            await service.Agents[Name].GetAsync(CancellationToken.None);
            CollectionAssert.AreEqual(new[] { 2, 1 }, versions);
            return;
        }
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id });
        CollectionAssert.AreEqual(new[] { 2 }, versions);
        Assert.IsTrue(deleted, "the service sent session/delete to the native v2 adapter");
        Assert.IsNull(service.Store.Get(id), "native deletion removes the record without a tombstone");
    }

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
                    var initialized = Initialize(steers);
                    initialized["_meta"]![GorynychProtocol.CapPeerTerminalAdapter] = true;
                    return initialized;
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
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", false, true)]
    [DataRow("claude-acp", true, true)]
    [DataRow(Name, false, false)]
    [DataRow(Name, true, false)]
    [DataRow(Name, false, true)]
    [DataRow(Name, true, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedV2JournalsASteerIntoANativeTurnOnce(string adapterName, bool echoBeforeResult, bool ids)
    {
        const string session = "codex-root";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        static Task Echo(ScriptedAgent agent, string id, string text) => Update(agent, session, new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        });
        async Task SteerEcho(ScriptedAgent agent)
        {
            await Echo(agent, "codex-steer-uuid", ids ? "normalized" : "steer the goal turn");
            await Echo(agent, "codex-steer-uuid", "second block");
        }

        var native = new ScriptedAdapter(adapterName, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    var init = Initialize(steering: true);
                    init["info"]!["name"] = adapterName;
                    if (ids)
                    {
                        Assert.IsTrue((bool?)req.Params?["capabilities"]?["_meta"]?["gorynych/steeringMessageId"] == true);
                        init["_meta"]!["gorynych/steeringMessageId"] = true;
                    }
                    return init;
                case "session/new":
                    return new JsonObject { ["sessionId"] = session };
                case GorynychProtocol.MethodSteering:
                    var first = (string?)req.Params?["prompt"]?[0]?["text"] == "steer the goal turn";
                    if (echoBeforeResult && first) await SteerEcho(agent);
                    if (ids)
                    {
                        if (!first) await Echo(agent, "independent", "dropped steer");
                        return new JsonObject
                        {
                            ["outcome"] = "injected",
                            ["_meta"] = new JsonObject { ["gorynych/steeringMessageId"] = first ? "codex-steer-uuid" : "never-landed" },
                        };
                    }
                    return Row("""{"outcome":"injected"}""");
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;

        await using var client = await TestClient.ConnectAsync(service, agent: adapterName);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] }, ct);
        var agent = native.Current!;
        const string running = """{"sessionUpdate":"state_update","state":"running","background":[]}""";
        await Update(agent, session, Row(running));
        await Echo(agent, "codex-unrelated", "native input");
        await LinkHarness.Until(() => client.Snapshot().Any(u => (string?)u["messageId"] == "codex-unrelated"),
            "the native foreground is running before the steer");
        var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, Row("""
            {"sessionId":"codex-root","prompt":[{"type":"text","text":"steer the goal turn"},{"type":"text","text":"second block"}],
             "_meta":{"steering":{"idleBehavior":"promptRequired"}}}
            """), ct);
        Assert.AreEqual("injected", (string?)result?["outcome"]);
        Assert.IsNull(result?["_meta"]?["gorynych/steeringMessageId"]);
        if (!echoBeforeResult) await SteerEcho(agent);

        var dropped = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, Row("""
            {"sessionId":"codex-root","prompt":[{"type":"text","text":"dropped steer"}],
             "_meta":{"steering":{"idleBehavior":"promptRequired"}}}
            """), ct);
        Assert.AreEqual("injected", (string?)dropped?["outcome"]);
        await Update(agent, session, Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}"""));
        await Update(agent, session, Row(running));
        await Echo(agent, "codex-next-input", "dropped steer");
        await LinkHarness.Until(() => client.Snapshot().Any(u => (string?)u["messageId"] == "codex-next-input"),
            "an independent native message with the same text still appears");

        var journal = service.Feed(session).Journal.ReadAll().Where(u => (string?)u["sessionUpdate"] == "user_message_chunk").ToArray();
        Assert.AreEqual(ids, journal.Any(u => (string?)u["messageId"] == "independent"));
        CollectionAssert.AreEqual(ids
            ? new[] { "native input", "steer the goal turn", "second block", "dropped steer", "dropped steer", "dropped steer" }
            : new[] { "native input", "steer the goal turn", "second block", "dropped steer", "dropped steer" },
            journal.Select(u => (string?)u["content"]?["text"]).ToArray());
        var steered = journal.Where(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true).ToArray();
        Assert.HasCount(3, steered);
        Assert.AreEqual((string?)steered[0]["messageId"], (string?)steered[1]["messageId"]);
        Assert.AreEqual("codex-next-input", (string?)journal[^1]["messageId"]);
        Assert.IsFalse(journal.Any(u => (string?)u["messageId"] == "codex-steer-uuid"));
        Assert.IsFalse(native.Methods.Contains(AcpMethods.Agent.SessionPrompt));
    }

    [TestMethod]
    [DataRow("foreign-before-injected", "injected", "native:first,agent:between,native:different,agent:done")]
    [DataRow("prompt-required", "promptRequired", "native:first,agent:between,native:second,agent:done")]
    [DataRow("mismatch-after-injected", "injected", "native:first,agent:between,native:different,agent:done")]
    [DataRow("error", "error", "native:first,agent:between,native:second,agent:done")]
    [DataRow("turn-end", "injected", "native:first,agent:between,agent:done")]
    [DataRow("missing-id", "injected", "native:first,agent:between,native:second,agent:done")]
    [DataRow("rejected-id", "error", "native:first,agent:between,native:second,agent:done")]
    [DataRow("extra-block", "injected", "native:first,native:second,native:extra,agent:done")]
    [DataRow("match-across-injected", "injected", "agent:between,agent:done")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task V2SteerBufferPreservesNativeChunksInOrder(string scenario, string outcome, string expected)
    {
        const string session = "codex-root";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        static Task Chunk(ScriptedAgent agent, string id, string text, bool user = true) => Update(agent, session, new JsonObject
        {
            ["sessionUpdate"] = user ? "user_message_chunk" : "agent_message_chunk", ["messageId"] = id,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        });

        var native = new ScriptedAdapter(Name, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    var init = Initialize(steering: true);
                    if (scenario is "missing-id" or "rejected-id") init["_meta"]!["gorynych/steeringMessageId"] = true;
                    return init;
                case "session/new":
                    return new JsonObject { ["sessionId"] = session };
                case GorynychProtocol.MethodSteering:
                    var id = scenario == "match-across-injected" ? "echo" : "native";
                    await Chunk(agent, id, "first");
                    if (scenario is "mismatch-after-injected" or "match-across-injected")
                    {
                        req.AfterResult(async () =>
                        {
                            await Chunk(agent, "agent", "between", user: false);
                            await Chunk(agent, id, scenario == "match-across-injected" ? "second" : "different");
                            if (scenario == "mismatch-after-injected")
                            {
                                await Chunk(agent, "echo", "first");
                                await Chunk(agent, "echo", "second");
                            }
                            await Chunk(agent, "agent", "done", user: false);
                        });
                    }
                    else if (scenario == "extra-block")
                    {
                        await Chunk(agent, id, "second");
                        await Chunk(agent, id, "extra");
                        await Chunk(agent, "echo", "first");
                        await Chunk(agent, "echo", "second");
                        await Chunk(agent, "agent", "done", user: false);
                    }
                    else
                    {
                        await Chunk(agent, "agent", "between", user: false);
                        if (scenario == "turn-end")
                            await Update(agent, session, Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}"""));
                        else if (scenario == "foreign-before-injected")
                        {
                            await Chunk(agent, id, "different");
                            await Chunk(agent, "echo", "first");
                            await Chunk(agent, "echo", "second");
                        }
                        else
                            await Chunk(agent, id, "second");
                        await Chunk(agent, "agent", "done", user: false);
                    }
                    if (outcome == "error") throw new JsonRpcException(JsonRpcException.InvalidParams, "test steer rejected");
                    return new JsonObject { ["outcome"] = outcome };
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });

        await using var projected = await new ProjectedAdapter(native).StartAsync(ct);
        await using var client = new JsonRpcConnection(projected.Input, projected.Output, "codex v1 projection");
        var observed = new List<string>();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationHandler = (_, parameters) =>
        {
            if (parameters?["update"] is JsonObject row && (string?)row["content"]?["text"] is { } text)
            {
                lock (observed) observed.Add($"{(string?)row["messageId"]}:{text}");
                if (text == "barrier") complete.TrySetResult();
            }
            return Task.CompletedTask;
        };
        client.Start();
        await client.SendRequestAsync("initialize", Row("""
            {"protocolVersion":1,"clientInfo":{"name":"steering-test","version":"1"}}
            """), ct);
        await client.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }, ct);
        await Update(native.Current!, session, Row("""{"sessionUpdate":"state_update","state":"running"}"""));
        var steering = client.SendRequestAsync(GorynychProtocol.MethodSteering, Row("""
            {"sessionId":"codex-root","prompt":[{"type":"text","text":"first"},{"type":"text","text":"second"}],
             "_meta":{"gorynych/messageId":"service-steer","steering":{"idleBehavior":"promptRequired"}}}
            """), ct);
        if (outcome == "error")
        {
            var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steering);
            Assert.AreEqual(JsonRpcException.InvalidParams, failure.Code);
        }
        else
            Assert.AreEqual(outcome, (string?)(await steering)?["outcome"]);

        await LinkHarness.Until(() => { lock (observed) return observed.Contains("agent:done"); }, "the projection released the earlier frames");
        await Chunk(native.Current!, "agent", "barrier", user: false);
        await complete.Task.WaitAsync(ct);
        lock (observed)
            CollectionAssert.AreEqual(expected.Split(',').Append("agent:barrier").ToArray(), observed.ToArray());
    }

    [TestMethod]
    [DataRow("timeout")]
    [DataRow("identified")]
    [DataRow("upstream-eof")]
    [DataRow("host-exit")]
    [DataRow("dispose")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task V2SteerBufferReleasesHeldChunksOnDeadlineOrClose(string trigger)
    {
        const string session = "codex-root";
        const string other = "other-session";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var time = new ManualTime();
        var admit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nativeExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static Task Chunk(ScriptedAgent agent, string owner, string id, string text, bool user = false) => Update(agent, owner, new JsonObject
        {
            ["sessionUpdate"] = user ? "user_message_chunk" : "agent_message_chunk", ["messageId"] = id,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        });

        var native = new ScriptedAdapter(Name, async (agent, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    var init = Initialize(steering: true);
                    if (trigger == "identified") init["_meta"]!["gorynych/steeringMessageId"] = true;
                    return init;
                case "session/new":
                    return new JsonObject { ["sessionId"] = session };
                case GorynychProtocol.MethodSteering:
                    await Chunk(agent, session, "native", "first", user: true);
                    if (trigger == "identified")
                    {
                        await Chunk(agent, other, "witness", "ready");
                        await admit.Task.WaitAsync(token);
                        return Row("""{"outcome":"injected","_meta":{"gorynych/steeringMessageId":"native"}}""");
                    }
                    await Chunk(agent, session, "agent", "after");
                    await Chunk(agent, other, "witness", "ready");
                    if (trigger == "timeout") await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new JsonObject { ["outcome"] = "injected" };
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var process = await native.StartAsync(ct);
        await using var projected = UpstreamV2Adapter.Project(
            new AgentInstance(process.Input, process.Output, nativeExited.Task, process.DisposeAsync), Name, time);
        await using var client = new JsonRpcConnection(projected.Input, projected.Output, "codex v1 projection");
        var observed = new List<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationHandler = (_, parameters) =>
        {
            if (parameters?["update"] is JsonObject row && (string?)row["content"]?["text"] is { } text)
            {
                if ((string?)parameters["sessionId"] == session)
                    lock (observed) observed.Add($"{(string?)row["messageId"]}:{text}");
                else if (text == "ready") ready.TrySetResult();
                else if (text == "still-open") stillOpen.TrySetResult();
            }
            return Task.CompletedTask;
        };
        client.Start();
        await client.SendRequestAsync("initialize", Row("""
            {"protocolVersion":1,"clientInfo":{"name":"steering-test","version":"1"}}
            """), ct);
        await client.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }, ct);
        var agent = native.Current!;
        await Update(agent, session, Row("""{"sessionUpdate":"state_update","state":"running"}"""));
        var steering = client.SendRequestAsync(GorynychProtocol.MethodSteering, Row("""
            {"sessionId":"codex-root","prompt":[{"type":"text","text":"first"},{"type":"text","text":"second"}],
             "_meta":{"gorynych/messageId":"service-steer","steering":{"idleBehavior":"promptRequired"}}}
            """), ct);
        await ready.Task.WaitAsync(ct);
        if (trigger == "identified")
        {
            Assert.AreEqual(0, time.Waiting);
            time.Advance(TimeSpan.FromSeconds(7));
            admit.SetResult();
            Assert.AreEqual("injected", (string?)(await steering)?["outcome"]);
            await Chunk(agent, session, "native", "second", user: true);
            await Chunk(agent, other, "witness", "still-open");
            await stillOpen.Task.WaitAsync(ct);
            Assert.AreEqual(0, time.Waiting);
            time.Advance(TimeSpan.FromSeconds(7));
            await Chunk(agent, session, "agent", "later");
            await LinkHarness.Until(() => { lock (observed) return observed.Contains("agent:later"); }, "later output flows");
            lock (observed) CollectionAssert.AreEqual(new[] { "agent:later" }, observed.ToArray());
            return;
        }
        Assert.AreEqual(1, time.Waiting);
        if (trigger != "timeout") Assert.AreEqual("injected", (string?)(await steering)?["outcome"]);
        lock (observed) Assert.HasCount(0, observed, "the ambiguous prefix is holding later updates");

        if (trigger == "timeout")
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Chunk(agent, session, "agent", "later");
            await Chunk(agent, other, "witness", "still-open");
            await stillOpen.Task.WaitAsync(ct);
            lock (observed) Assert.HasCount(0, observed);
            time.Advance(TimeSpan.FromSeconds(1));
            await LinkHarness.Until(() => { lock (observed) return observed.Count >= 3; }, "the first held chunk bounds the wait");
            lock (observed)
                CollectionAssert.AreEqual(new[] { "native:first", "agent:after", "agent:later" }, observed.ToArray());
            Assert.IsFalse(steering.IsCompleted, "no steering reply or turn end was needed");
            await projected.DisposeAsync();
            await Assert.ThrowsAsync<Exception>(() => steering);
            return;
        }

        // Keep the manual clock frozen so only ending the link can release the held frames.
        switch (trigger)
        {
            case "upstream-eof":
                await agent.Rpc.DisposeAsync();
                break;
            case "host-exit":
                nativeExited.TrySetResult();
                break;
            case "dispose":
                await projected.DisposeAsync();
                break;
        }
        await projected.Exited.WaitAsync(ct);
        await client.Completion.WaitAsync(ct);
        lock (observed)
            CollectionAssert.AreEqual(new[] { "native:first", "agent:after" }, observed.ToArray());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedV2LoadKeepsCompactionInHistoryOrder()
    {
        const string session = "codex-compaction";
        var native = new ScriptedAdapter(Name, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize": return Initialize();
                case "session/resume":
                    await Update(agent, session, Row("""{"sessionUpdate":"user_message_chunk","messageId":"u1","content":{"type":"text","text":"First"}}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"agent_message_chunk","messageId":"m1","content":{"type":"text","text":"Done"}}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"compaction_update","compactionId":"c1","status":"completed"}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"user_message_chunk","messageId":"u2","content":{"type":"text","text":"Next"}}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"agent_message_chunk","messageId":"m2","content":{"type":"text","text":"Done"}}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"replay_complete"}"""));
                    return new JsonObject();
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        service.Store.Update(session, Name, r => r.Cwd = Path.GetTempPath());
        await using var client = await TestClient.ConnectAsync(service, agent: Name);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var rows = service.Feed(session).Journal.ReadAll().Where(x => (string?)x["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk" or "compaction_update").ToArray();
        CollectionAssert.AreEqual(new[] { "user_message_chunk", "agent_message_chunk", "compaction_update", "user_message_chunk", "agent_message_chunk" }, rows.Select(x => (string)x["sessionUpdate"]!).ToArray());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task HostedV2SendsCurrentStateAfterLoadAndResumeAnswers(string adapterName)
    {
        const string session = "codex-root";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var native = new ScriptedAdapter(adapterName, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    var init = Initialize();
                    init["info"]!["name"] = adapterName;
                    return init;
                case "session/resume":
                    await Update(agent, session, Row("""{"sessionUpdate":"subagent_update","sessionId":"child"}"""));
                    await Update(agent, "child", Row("""{"sessionUpdate":"replay_complete"}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"replay_complete"}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"subagent_update","sessionId":"child","state":{"state":"running"}}"""));
                    await Update(agent, session, Row("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"subagent","sessionId":"child"}]}"""));
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        service.Store.Update(session, adapterName, r => r.Cwd = Path.GetTempPath());

        await CheckClient(AcpMethods.Agent.SessionLoad);
        await CheckClient(AcpMethods.Agent.SessionResume);
        Assert.AreEqual(1, native.Methods.Count(method => method == "session/resume"), "resume on the open route uses retained state");
        Assert.IsFalse(service.Feed(session).Journal.ReadAll().Any(u =>
            (string?)u["sessionUpdate"] == "subagent_update" && u["state"] is not null), "the snapshot remains transient");

        async Task CheckClient(string open)
        {
            await using var client = await TestClient.ConnectAsync(service, agent: adapterName, subagents: true);
            var activeChild = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var background = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answered = false;
            var observe = client.Rpc.NotificationHandler!;
            client.Rpc.NotificationHandler = (method, args) =>
            {
                if (method == AcpMethods.Client.SessionUpdate && (string?)args?["update"]?["state"]?["state"] == "running")
                    activeChild.TrySetResult(answered);
                if (answered && method == GorynychProtocol.MethodSessionState && args?["background"] is JsonArray { Count: 1 })
                    background.TrySetResult(true);
                return observe(method, args);
            };
            var response = await client.Rpc.StartRequestWithResultObserverAsync(open,
                new JsonObject { ["sessionId"] = session, ["cwd"] = Path.GetTempPath() }, _ => answered = true, ct);
            await response;
            Assert.IsTrue(await activeChild.Task.WaitAsync(ct), "the child state must arrive as live state");
            Assert.IsTrue(await background.Task.WaitAsync(ct), "the background inventory must arrive as live state");
        }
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
