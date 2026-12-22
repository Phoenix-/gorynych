using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamAirTasksTests
{
    const string Session = "shared-air";

    [TestMethod]
    public async Task HostedOmpJobTurnUsesSessionCancelAndDoesNotInventAJob()
    {
        var adapter = Adapter("omp");
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        Add(service, "omp");
        await using var client = await TestClient.ConnectAsync(service, agent: "omp");
        await Load(client);
        const string id = "autonomous-turn-test";
        await Send(adapter.Current!, Spawn(id, "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "OMP turn started");
        Assert.IsNull(Known(service));
        await service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session });
        await Send(adapter.Current!, State(id, "stopped"));
        await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "OMP turn stopped");
        lock (adapter.Methods) Assert.IsFalse(adapter.Methods.Contains("_session/async_task/stop"));
    }

    [TestMethod]
    public async Task HostedOmpKeepsObservedJobsSeparateFromAutonomousTurns()
    {
        var adapter = Adapter("omp");
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        Add(service, "omp");
        await using var client = await TestClient.ConnectAsync(service, agent: "omp");
        await Load(client);
        Assert.IsNull(Known(service));
        await Send(adapter.Current!, Spawn("shell-opaque", "shell", null));
        await Send(adapter.Current!, Spawn("omp-job-worker", "task", null));
        await LinkHarness.Until(() => Known(service) == 2, "two jobs");
        Assert.IsFalse(service.Feed(Session).AgentTurnRunning);
        await Send(adapter.Current!, State("shell-opaque", "completed"));
        await LinkHarness.Until(() => Known(service) == 1, "one job");
        await Send(adapter.Current!, Spawn("autonomous-turn-worker", "turn", null));
        await Send(adapter.Current!, State("omp-job-worker", "failed"));
        await LinkHarness.Until(() => Known(service) == 0 && service.Feed(Session).AgentTurnRunning, "handoff");
        await Send(adapter.Current!, State("autonomous-turn-worker", "completed"));
        await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "released");
    }

    [TestMethod]
    public void ClaudeAutonomousTurnIsAThirdKindOfActivityNotBackgroundWork()
    {
        var reducer = new UpstreamAirTasks("claude-acp");
        var turn = "autonomous-turn-123";
        var start = reducer.Apply(Session, Spawn(turn, "turn", null));
        Assert.AreEqual("started", (string?)start?["_meta"]?[GorynychProtocol.MetaAgentTurn]);
        Assert.AreEqual(0, reducer.Snapshot(Session)?.Count ?? 0);
        Assert.IsNull(reducer.Apply(Session, Spawn(turn, "turn", null)));
        var end = reducer.Apply(Session, State(turn, "failed"));
        Assert.AreEqual("ended", (string?)end?["_meta"]?[GorynychProtocol.MetaAgentTurn]);
        Assert.AreEqual("failed", (string?)end?["_meta"]?["gorynych/nativeTurnOutcome"]);
        Assert.IsNull(reducer.Apply(Session, State(turn, "failed")));
    }

    [TestMethod]
    public void OldStopCannotEndReusedTaskId()
    {
        var reducer = new UpstreamAirTasks("claude-acp");
        const string id = "autonomous-turn-reused";
        reducer.Apply(Session, Spawn(id, "turn", null));
        var old = reducer.AutonomousTurn(Session)!.Value;
        reducer.Apply(Session, State(id, "stopped"));
        reducer.Apply(Session, Spawn(id, "turn", null));
        var next = reducer.AutonomousTurn(Session)!.Value;
        Assert.AreNotEqual(old.Generation, next.Generation);
        Assert.IsNull(reducer.CancelAutonomousTurn(Session, old));
        Assert.AreEqual(next, reducer.AutonomousTurn(Session));
    }

    static JsonObject Spawn(string id, string type, string? tool) => new()
    {
        ["sessionUpdate"] = "async_task_spawned", ["asyncTaskId"] = id, ["name"] = "background command",
        ["taskType"] = type, ["showInTranscript"] = false, ["canStop"] = type != "monitor",
        ["toolCallId"] = tool,
    };

    static JsonObject State(string id, string state) => new()
    {
        ["sessionUpdate"] = "async_task_state_update", ["asyncTaskId"] = id, ["state"] = state,
    };

    static Task Send(ScriptedAgent agent, JsonObject update, string sessionId = Session) => agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
        new JsonObject { ["sessionId"] = sessionId, ["update"] = update });

    static JsonObject AirReplayEnd() => new()
    {
        ["sessionUpdate"] = "session_info_update",
        ["_meta"] = new JsonObject { ["jetbrains"] = new JsonObject
        {
            ["air"] = new JsonObject { ["version"] = 1, ["loadReplayEnd"] = true },
        } },
    };

    static JsonObject Background(JsonArray? items) => new()
    {
        ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = items,
    };

    static JsonObject Tool(string id) => new() { ["type"] = "tool_call", ["toolCallId"] = id };

    static ScriptedAdapter Adapter(string name, bool sendOnLoad = false, string? stop = null) => new(name, async (agent, req, _) =>
    {
        switch (req.Method)
        {
            case AcpMethods.Agent.Initialize:
                if (name == "omp") Assert.IsNull(req.Params?["clientCapabilities"]?["_meta"]?["omp/asyncJobTurns"]);
                var air = req.Params?["clientCapabilities"]?["_meta"]?["jetbrains"]?["air"];
                Assert.AreEqual(1, (int?)air?["version"]);
                Assert.IsTrue(air?["capabilities"] is JsonArray caps && caps.Any(v => (string?)v == "asyncTasks"));
                if (name == "claude-acp")
                    Assert.IsTrue(air?["capabilities"] is JsonArray replayCaps && replayCaps.Any(v => (string?)v == "loadReplayEnd"));
                return ScriptedAgent.Init(load: true, resume: false, close: true);
            case AcpMethods.Agent.SessionLoad:
                if (name == "claude-acp")
                {
                    if (sendOnLoad) await Send(agent, Spawn("replayed", "shell", "old-call"));
                    await Send(agent, AirReplayEnd());
                }
                if (sendOnLoad) await Send(agent, Spawn("live", name == "claude-acp" ? "monitor" : "shell", null));
                return new JsonObject();
            case AcpMethods.Agent.SessionClose:
                return new JsonObject();
            case AcpMethods.Agent.SessionPrompt:
                return new JsonObject { ["stopReason"] = "end_turn" };
            case "_session/async_task/stop" when stop is not null:
                Assert.AreEqual(Session, (string?)req.Params?["sessionId"]);
                Assert.AreEqual("autonomous-turn-test", (string?)req.Params?["asyncTaskId"]);
                if (stop == "error") throw new JsonRpcException(JsonRpcException.InternalError, "stop failed");
                if (stop == "terminal") await Send(agent, State("autonomous-turn-test", "stopped"));
                return new JsonObject { ["stopped"] = stop != "false" };
            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
        }
    });

    static Task<JsonNode?> Load(TestClient client) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
        AcpJson.ToNode(new LoadSessionRequest { SessionId = Session, Cwd = Path.GetTempPath() }));

    static void Add(Conductor service, string name) =>
        service.Store.Update(Session, name, r => r.Cwd = Path.GetTempPath());

    static int? Known(Conductor service) => (service.Feed(Session).Activity.Snapshot()["backgroundKnown"] as JsonArray)?.Count;

    [TestMethod]
    [DataRow("terminal")]
    [DataRow("false")]
    [DataRow("error")]
    [DataRow("silent")]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task HostedStopEndsAutonomousTurn(string stop)
    {
        var adapter = Adapter("claude-acp", stop: stop);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        Add(service, "claude-acp");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        await Send(adapter.Current!, Spawn("autonomous-turn-test", "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "turn started");
        await service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session });
        await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "turn ended", 15000).WaitAsync(TimeSpan.FromSeconds(17));
        await Send(adapter.Current!, State("autonomous-turn-test", "stopped"));
        await Task.Delay(200);
        var ends = service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().Where(u =>
            (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended").ToArray();
        Assert.AreEqual(1, ends.Length);
        if (stop != "terminal") Assert.AreEqual("cancelled", (string?)ends[0]["_meta"]?["gorynych/nativeTurnOutcome"]);
        if (stop == "terminal")
        {
            await Send(adapter.Current!, Spawn("autonomous-turn-test", "turn", null));
            await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "next turn started");
            await service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session });
            await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "next turn stopped", 3000);
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task BlockedAgentWriteDoesNotPreventStopFallback()
    {
        var adapter = Adapter("claude-acp", stop: "false");
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        Add(service, "claude-acp");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        await Send(adapter.Current!, Spawn("autonomous-turn-test", "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "turn started");
        var gate = hosts["claude-acp"].Host.AgentGateForTests;
        await gate.WaitAsync();
        try
        {
            await service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session });
            await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "blocked write fallback", 15000);
        }
        finally { gate.Release(); }
    }

    [TestMethod]
    public async Task BlockedOldStopDoesNotEndReplacementTurn()
    {
        var adapter = Adapter("claude-acp", stop: "false");
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        Add(service, "claude-acp");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        const string id = "autonomous-turn-test";
        await Send(adapter.Current!, Spawn(id, "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "old turn started");
        var gate = hosts["claude-acp"].Host.AgentGateForTests;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts["claude-acp"].Host.AirStopStartedForTests = () => started.TrySetResult();
        await gate.WaitAsync();
        try
        {
            await service.CancelSessionAsync(Session, new JsonObject { ["sessionId"] = Session });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Send(adapter.Current!, State(id, "stopped"));
            await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "old turn ended");
            await Send(adapter.Current!, Spawn(id, "turn", null));
            await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "replacement started");
        }
        finally { gate.Release(); }
        await Task.Delay(500);
        Assert.IsTrue(service.Feed(Session).AgentTurnRunning);
        lock (adapter.Methods)
        {
            Assert.AreEqual(0, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionCancel), "stale cancel must not reach the replacement");
            Assert.AreEqual(0, adapter.Methods.Count(m => m == "_session/async_task/stop"), "stale AIR stop must not reach the replacement");
        }
        await Send(adapter.Current!, State(id, "stopped"));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task StaleHostStopsQuietAutonomousTurnBeforeMoving()
    {
        var adapter = Adapter("claude-acp", stop: "silent");
        var hosts = new InProcessHosts(_ => adapter) { Generations = true };
        var directory = TestDirs.New();
        var first = hosts.Conductor(directory, adapter); hosts.Service = first;
        Add(first, "claude-acp");
        await using var client = await TestClient.ConnectAsync(first, agent: "claude-acp");
        await Load(client);
        await Send(adapter.Current!, Spawn("autonomous-turn-test", "turn", null));
        await LinkHarness.Until(() => first.Feed(Session).AgentTurnRunning, "turn started");
        await HostTests.RestartAsync(first);
        await HostTests.GoneAsync(first, null, hosts);
        hosts.Build = "build-2";
        await using var service = hosts.Conductor(directory, adapter); hosts.Service = service;
        await LinkHarness.Until(() => service.Agents["claude-acp"].IsStale(Session) && service.Feed(Session).AgentTurnRunning, "stale host attached");
        Assert.AreEqual(Conductor.Move.Wait, await service.TryMoveAsync(Session, false, CancellationToken.None));
        Assert.IsTrue(service.Feed(Session).AgentTurnRunning, "a recent turn stays");
        service.Feed(Session).Active(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31));
        await Send(adapter.Current!, new JsonObject { ["sessionUpdate"] = "async_task_progress", ["asyncTaskId"] = "autonomous-turn-test" });
        await LinkHarness.Until(() => DateTimeOffset.UtcNow - service.Feed(Session).LastActivity < TimeSpan.FromMinutes(1), "AIR progress refreshed activity");
        await Send(adapter.Current!, Spawn("background", "shell", "tool"));
        await LinkHarness.Until(() => service.Feed(Session).HasBackgroundWork, "background work observed");
        service.Feed(Session).Active(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31));
        await service.TryMoveAsync(Session, false, CancellationToken.None);
        Assert.IsTrue(service.Feed(Session).AgentTurnRunning, "background work prevents a quiet-turn stop");
        await Send(adapter.Current!, State("background", "completed"));
        await LinkHarness.Until(() => !service.Feed(Session).HasBackgroundWork, "background ended");
        service.Feed(Session).Active(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31));
        await service.TryMoveAsync(Session, false, CancellationToken.None);
        await service.TryMoveAsync(Session, false, CancellationToken.None);
        await service.TryMoveAsync(Session, false, CancellationToken.None);
        await LinkHarness.Until(() => { lock (adapter.Methods) return adapter.Methods.Contains("session/cancel"); }, "cancel sent");
        lock (adapter.Methods) Assert.AreEqual(1, adapter.Methods.Count(m => m == "session/cancel"));
        Assert.IsNull(service.Store.Get(Session)!.Hold, "service stop does not hold the session");
        await Send(adapter.Current!, State("autonomous-turn-test", "stopped"));
        await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "quiet turn stopped");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedNativeTurnWithoutTextStillWakesParent(bool background)
    {
        var adapter = Adapter("claude-acp");
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        Add(service, "claude-acp");
        service.Store.Update("parent", "claude-acp", r => { r.Cwd = Path.GetTempPath(); r.Archived = true; });
        service.Store.Update(Session, "claude-acp", r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
        service.Store.CommitSpawnAssignment(Session, "empty-failure");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp"); await Load(client);
        var agent = adapter.Current!;
        if (background) { await Send(agent, Spawn("shell", "shell", "call")); await LinkHarness.Until(() => Known(service) == 1, "background observed"); }
        await Send(agent, Spawn("autonomous-turn-empty", "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "turn started");
        await LinkHarness.Until(() => service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().Any(u =>
            (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "started"), "turn start journaled");
        await Send(agent, State("autonomous-turn-empty", "failed"));
        await LinkHarness.Until(() => service.ReportStorage.List(Session).Items.Any(x => x.Identity.Cause == ReportCause.Native && x.Status == "pending"), "failed native report");
        var report = service.ReportStorage.List(Session).Items.Single(x => x.Identity.Cause == ReportCause.Native);
        Assert.AreEqual("failed", report.Outcome); Assert.AreEqual(false, report.HasText);
        service.Store.Update("parent", "claude-acp", r => r.Archived = false); service.QueueReportDeliveries("parent");
        await LinkHarness.Until(() => service.ReportStorage.GetReport(report.ReportId).Status == "completed", "parent received failure");
    }

    [TestMethod]
    [DataRow(false, false, false, "completed", "pending")]
    [DataRow(false, true, false, "completed", "retained")]
    [DataRow(false, true, false, "failed", "pending")]
    [DataRow(false, false, true, "completed", "retained")]
    [DataRow(true, false, false, "completed", "pending")]
    [DataRow(true, true, false, "completed", "retained")]
    [DataRow(true, true, false, "failed", "pending")]
    public async Task AutonomousTurnReportsRespectBackgroundAndFailure(bool hosted, bool background, bool queued, string end, string expected)
    {
        var adapter = Adapter("claude-acp");
        var dir = TestDirs.New(); var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosted ? hosts.Conductor(dir, adapter) : TestDirs.Conductor(dir, adapter); hosts.Service = service;
        Add(service, "claude-acp");
        service.Store.Update("parent", "claude-acp", r => { r.Cwd = Path.GetTempPath(); r.Archived = true; });
        service.Store.Update(Session, "claude-acp", r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
        service.Store.CommitSpawnAssignment(Session, "air-assignment");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        var agent = adapter.Current!;
        if (background)
        {
            await Send(agent, Spawn("shell", "shell", "call"));
            await LinkHarness.Until(() => Known(service) == 1, "background observed");
        }
        var turn = "autonomous-turn-123";
        await Send(agent, Spawn(turn, "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "autonomous turn started");
        if (queued) service.ReplyMailbox.Accept(Guid.NewGuid().ToString("N"), "parent", Session, "queued work");
        await Send(agent, new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "native result" } });
        await Send(agent, State(turn, end));
        await LinkHarness.Until(() => service.ReportStorage.List(Session).Items.Any(x => x.Identity.Cause == ReportCause.Native && x.Status == expected), "native report published");
        var report = service.ReportStorage.List(Session).Items.Single(x => x.Identity.Cause == ReportCause.Native);
        Assert.AreEqual(end == "failed" ? "failed" : "ended", report.Outcome);
        Assert.AreEqual("native result", service.ReportStorage.Read(report.ReportId, "parent").Text);
        if (expected == "pending")
        {
            service.Store.Update("parent", "claude-acp", r => r.Archived = false);
            service.QueueReportDeliveries("parent");
            await LinkHarness.Until(() => service.ReportStorage.GetReport(report.ReportId).Status == "completed", "parent received report");
        }
        else
        {
            if (background)
            {
                await Send(agent, State("shell", "completed"));
                await LinkHarness.Until(() => Known(service) == 0, "background cleared");
            }
            service.Store.Update("parent", "claude-acp", r => r.Archived = false);
            service.QueueReportDeliveries("parent");
            Assert.AreEqual("retained", service.ReportStorage.GetReport(report.ReportId).Status);
        }
    }

    [TestMethod]
    [DataRow("spawn", "completed", true)]
    [DataRow("spawn", "blocked", false)]
    [DataRow("delegation", "failed", true)]
    [DataRow("delegation", "completed", false)]
    public async Task NativeAssignmentOutcomeReachesParentDespiteOtherWork(string source, string outcome, bool background)
    {
        var adapter = Adapter("claude-acp");
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        Add(service, "claude-acp");
        service.Store.Update("parent", "claude-acp", r => { r.Cwd = Path.GetTempPath(); r.Archived = true; });
        service.Store.Update(Session, "claude-acp", r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
        if (source == "spawn") service.Store.CommitSpawnAssignment(Session, "air-assignment");
        else service.ReplyMailbox.Accept("air-assignment", "parent", Session, "work", delegation: true, coordinatorLifecycle: true);
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        var agent = adapter.Current!;
        if (background)
        {
            await Send(agent, Spawn("shell", "shell", "call"));
            await LinkHarness.Until(() => Known(service) == 1, "unrelated background shell");
        }
        await Send(agent, Spawn("autonomous-turn-result", "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().Any(u =>
            (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "started"), "turn start journaled");
        if (!background) service.ReplyMailbox.Accept("other", "parent", Session, "queued work");
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateAssignment, new JsonObject {
            ["source"] = source, ["assignmentId"] = "air-assignment", ["outcome"] = outcome, ["summary"] = "build checked",
            ["operationId"] = "finish", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(Session)!.PeerToken! } });
        await Send(agent, State("autonomous-turn-result", "completed"));
        await LinkHarness.Until(() => service.ReportStorage.List(Session).Items.Any(x => x.ProducerAck), "published outcome");
        var report = service.ReportStorage.List(Session).Items.Single(x => x.Identity.Cause == ReportCause.Native);
        Assert.AreEqual(outcome, report.Identity.AssignmentOutcome);
        Assert.AreEqual("pending", report.Status);
        service.Store.Update("parent", "claude-acp", r => r.Archived = false);
        service.ReconcileSpawnParentNotices("parent");
        service.QueueReportDeliveries("parent");
        await LinkHarness.Until(() => service.ReportStorage.GetReport(report.ReportId).Status == "completed", "parent received outcome");
        Assert.AreEqual(0, service.ReplyMailbox.Read("parent", 0, 20).Count, "no duplicate fallback");
    }

    [TestMethod]
    [DataRow("summary")]
    [DataRow("delegation")]
    [DataRow("send")]
    [DataRow("reply")]
    [DataRow("unaccepted")]
    [DataRow("subagent")]
    [DataRow("send-outcome-empty")]
    [DataRow("summary-empty")]
    public async Task AutonomousTurnIncludesAssignmentOutcomeAndSuppressesAcceptedParentMessage(string mode)
    {
        var adapter = Adapter("claude-acp");
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        Add(service, "claude-acp");
        service.Store.Update("parent", "claude-acp", r => { r.Cwd = Path.GetTempPath(); r.Archived = true; });
        service.Store.Update(Session, "claude-acp", r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
        if (mode == "delegation") service.ReplyMailbox.Accept("air-assignment", "parent", Session, "work", delegation: true, coordinatorLifecycle: true);
        else service.Store.CommitSpawnAssignment(Session, "air-assignment");
        await using var client = await TestClient.ConnectAsync(service, agent: "claude-acp");
        await Load(client);
        var agent = adapter.Current!;
        var turn = "autonomous-turn-456";
        await Send(agent, Spawn(turn, "turn", null));
        await LinkHarness.Until(() => service.Feed(Session).AgentTurnRunning, "autonomous turn started");
        await LinkHarness.Until(() => service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().Any(u =>
            (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "started"), "turn start journaled");
        if (mode is "summary" or "delegation" or "send-outcome-empty" or "summary-empty")
        {
            var token = service.Store.Get(Session)!.PeerToken!;
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateAssignment, new JsonObject {
                ["source"] = mode == "delegation" ? "delegation" : "spawn", ["assignmentId"] = "air-assignment", ["outcome"] = "completed", ["summary"] = "work finished",
                ["operationId"] = "finish", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token } });
        }
        if (mode is not ("summary" or "delegation" or "summary-empty"))
        {
            var message = Guid.NewGuid().ToString("N");
            var trigger = Guid.NewGuid().ToString("N");
            if (mode == "reply") service.ReplyMailbox.Accept(trigger, "parent", Session, "question");
            if (mode != "unaccepted") service.ReplyMailbox.Accept(message, Session, "parent", "done", mode == "reply" ? trigger : null);
            var call = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "tool-1", ["name"] = "mcp__gorynych__" + (mode == "reply" ? "reply_message" : "send_message"),
                ["rawInput"] = mode == "reply" ? new JsonObject { ["message_id"] = trigger } : new JsonObject { ["session_id"] = "parent" } };
            if (mode == "subagent") call["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["parentToolUseId"] = "subagent" } };
            await Send(agent, call);
            await Send(agent, new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "tool-1", ["status"] = "completed",
                ["rawOutput"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["messageId"] = message, ["status"] = "accepted" }.ToJsonString() }) });
        }
        if (mode is not ("send-outcome-empty" or "summary-empty"))
            await Send(agent, new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "native result" } });
        await Send(agent, State(turn, "completed"));
        await LinkHarness.Until(() => !service.Feed(Session).AgentTurnRunning, "autonomous turn ended");
        if (mode is not ("send" or "reply" or "send-outcome-empty"))
            await LinkHarness.Until(() => service.ReportStorage.List(Session).Items.Any(x => x.Identity.Cause == ReportCause.Native && x.Status != "reserved"), "report published");
        else
            await LinkHarness.Until(() => service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().Any(u =>
                (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"), "terminal update journaled");
        var reports = service.ReportStorage.List(Session).Items.Where(x => x.Identity.Cause == ReportCause.Native).ToArray();
        if (mode is "send" or "reply" or "send-outcome-empty")
        {
            Assert.AreEqual(0, reports.Length);
            if (mode == "send-outcome-empty") Assert.AreEqual(1, service.ReplyMailbox.Read("parent", 0, 20).Count, "only the explicit message was sent");
        }
        else
        {
            Assert.AreEqual(1, reports.Length);
            if (mode is "summary" or "delegation" or "summary-empty")
            {
                Assert.AreEqual("completed", reports[0].Identity.AssignmentOutcome);
                Assert.AreEqual("work finished", reports[0].Identity.AssignmentSummary);
                if (mode == "summary-empty") Assert.AreEqual(false, reports[0].HasText);
                StringAssert.Contains(service.ReportEnvelope(reports[0].ReportId, "parent"), "work finished");
                Assert.AreEqual(0, service.ReplyMailbox.Read("parent", 0, 20).Count, "the native report replaces the fallback notice");
            }
        }
    }

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    public async Task AirUpdatesHoldDetachedSessionUntilAllKnownTasksEnd(string name)
    {
        var adapter = Adapter(name, sendOnLoad: true);
        await using var service = TestDirs.UnloadingAtOnce(TestDirs.New(), adapter);
        Add(service, name);
        await using (var client = await TestClient.ConnectAsync(service, agent: name))
        {
            var result = await Load(client);
            var activity = result?["_meta"]?[GorynychProtocol.MetaSessionState];
            Assert.IsNull(activity?["background"]);
            Assert.AreEqual(1, activity?["backgroundKnown"]?.AsArray().Count, "only the live task counts");

            var agent = adapter.Current!;
            await Send(agent, new JsonObject
            {
                ["sessionUpdate"] = "async_task_progress", ["asyncTaskId"] = "live", ["toolCallId"] = "live-call",
            });
            await Send(agent, State("live", "paused"));
            await Send(agent, Spawn("other", "shell", "other-call"));
            await Send(agent, Spawn("third", "workflow", "third-call"));
            await LinkHarness.Until(() => Known(service) == 3, "three known tasks");
            Assert.AreEqual("live-call", (string?)service.Feed(Session).Activity.Snapshot()["backgroundKnown"]?[0]?["toolCallId"]);
            Assert.IsFalse(client.Kinds().Any(k => k.StartsWith("async_task_", StringComparison.Ordinal)));
            Assert.IsFalse(service.Feed(Session).Journal.ReadAll().Any(u =>
                ((string?)u["sessionUpdate"])?.StartsWith("async_task_", StringComparison.Ordinal) == true));
        }
        await service.CleanupsIdleAsync();
        Assert.IsTrue(service.Feed(Session).HasBackgroundWork);
        Assert.IsFalse(adapter.Methods.Contains(AcpMethods.Agent.SessionClose));
        await Send(adapter.Current!, State("live", "completed"));
        await Send(adapter.Current!, State("other", "failed"));
        await LinkHarness.Until(() => Known(service) == 1, "one remaining task");
        Assert.IsTrue(service.Feed(Session).HasBackgroundWork);
        await Send(adapter.Current!, State("third", "stopped"));
        await LinkHarness.Until(() =>
        {
            lock (adapter.Methods) return adapter.Methods.Contains(AcpMethods.Agent.SessionClose);
        }, "close after the final task");
        Assert.AreEqual(0, Known(service));
        Assert.IsFalse(service.Feed(Session).HasBackgroundWork);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task HostedAirTasksRetainTheirHoldAcrossRestartAndBlockHostRotation()
    {
        const string name = "claude-acp";
        var dir = TestDirs.New();
        var adapter = Adapter(name);
        var hosts = new InProcessHosts(_ => adapter) { Generations = true };
        var service = hosts.Conductor(dir, adapter);
        hosts.Service = service;
        try
        {
            Add(service, name);
            await using (var client = await TestClient.ConnectAsync(service, agent: name))
                await Load(client);
            var first = hosts[name];
            var agent = adapter.Current!;
            await Send(agent, Spawn("shell", "shell", "bash-call"));
            await LinkHarness.Until(() => service.Feed(Session).HasBackgroundWork, "AIR task holds the old host");
            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts);
            hosts.Build = "build-2";
            service = hosts.Conductor(dir, adapter);
            hosts.Service = service;
            await LinkHarness.Until(() => service.Agents[name].IsStale(Session) && service.Feed(Session).HasBackgroundWork,
                "old host reattaches with its AIR task");
            Assert.AreEqual(Conductor.Move.Stay, await service.TryMoveAsync(Session, false, CancellationToken.None));
            Assert.AreEqual(1, Known(service));
            Assert.IsNull(service.Feed(Session).Activity.Snapshot()["background"]);

            await Send(agent, State("shell", "completed"));
            await LinkHarness.Until(() => first.Run.IsCompleted, "old host retires after the AIR task completes");
            Assert.IsFalse(service.Feed(Session).HasBackgroundWork);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    sealed class ProjectedAdapter(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
            UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }

    [TestMethod]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task HostedV2BackgroundSnapshotKeepsDetachedSessionOnItsOldHostUntilCleared(string name, bool scheduleOnly)
    {
        var dir = TestDirs.New();
        var live = scheduleOnly
            ? new JsonArray(new JsonObject { ["type"] = "_claude/scheduled", ["scheduleId"] = "check-build" })
            : new JsonArray(new JsonObject { ["type"] = "terminal", ["terminalId"] = "bash-terminal" },
                Tool("workflow"), new JsonObject { ["type"] = "subagent", ["sessionId"] = "child" },
                new JsonObject { ["type"] = "_future" });
        var native = new ScriptedAdapter(name, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return new JsonObject
                    {
                        ["protocolVersion"] = 2,
                        ["info"] = new JsonObject { ["name"] = "fake", ["version"] = "2" },
                        ["capabilities"] = new JsonObject { ["session"] = new JsonObject() },
                    };
                case "session/resume":
                    await Send(agent, Background(new JsonArray(Tool("historical"))));
                    await Send(agent, new JsonObject { ["sessionUpdate"] = "replay_complete" });
                    await Send(agent, Spawn("ignored-air", "shell", "ignored"));
                    await Send(agent, new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = "child" });
                    await Send(agent, Background(new JsonArray(Tool("inside-child"))), "child");
                    await Send(agent, Background(live.DeepClone().AsArray()));
                    return new JsonObject();
                case "session/close":
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = new InProcessHosts(_ => adapter) { Generations = true };
        var service = hosts.Conductor(dir, adapter);
        hosts.Service = service;

        try
        {
            Add(service, name);
            var notifications = new ConcurrentQueue<JsonObject>();
            await using (var client = await TestClient.ConnectAsync(service, agent: name))
            {
                var otherNotifications = client.Rpc.NotificationHandler!;
                client.Rpc.NotificationHandler = (method, args) =>
                {
                    if (method == GorynychProtocol.MethodSessionState && args is JsonObject activity)
                        notifications.Enqueue(activity);
                    return otherNotifications(method, args);
                };
                var opened = await Load(client);
                var state = opened?["_meta"]?[GorynychProtocol.MetaSessionState];
                Assert.IsTrue(JsonNode.DeepEquals(live, state?["background"]));
                Assert.IsNull(state?["backgroundKnown"]);
                await LinkHarness.Until(() => notifications.Any(n => JsonNode.DeepEquals(live, n["background"])),
                    "v1 session_state carries the native snapshot");
                Assert.IsFalse(notifications.Any(n => n["background"] is JsonArray && !JsonNode.DeepEquals(live, n["background"])),
                    "historical and child-internal state are not published as current root activity");
            }

            var first = hosts[name];
            var agent = native.Current!;
            var feed = service.Feed(Session);
            Assert.IsTrue(feed.HasBackgroundWork);
            Assert.IsNull(Known(service), "v2 ignores the AIR task inventory");
            Assert.AreEqual(scheduleOnly ? "armed" : "unknown", service.ObserveContinuation(Session).State());

            await Send(agent, Background(null));
            await LinkHarness.Until(() => feed.Activity.Snapshot()["background"] is null, "null reports unknown");
            Assert.IsTrue(feed.HasBackgroundWork);
            Assert.AreEqual("unknown", service.ObserveContinuation(Session).State(), "a retained hold is not a wake");
            await Send(agent, Background(live.DeepClone().AsArray()));
            await LinkHarness.Until(() => JsonNode.DeepEquals(live, feed.Activity.Snapshot()["background"]), "known snapshot restored");
            await Send(agent, new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle" });
            await Send(agent, new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = "observed" });
            await LinkHarness.Until(() => service.Feed(Session).Journal.ReadAll().Any(row => (string?)row["title"] == "observed"),
                "states without a background list have passed");
            Assert.IsNull(feed.Activity.Snapshot()["background"], "omission reports unknown");
            await service.CleanupsIdleAsync();
            Assert.IsTrue(service.Feed(Session).HasBackgroundWork);
            Assert.IsFalse(native.Methods.Contains("session/close"));

            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts);
            hosts.Build = "build-2";
            service = hosts.Conductor(dir, adapter);
            hosts.Service = service;
            await LinkHarness.Until(() => service.Agents[name].IsStale(Session) && service.Feed(Session).HasBackgroundWork,
                "the old v2 host reattaches with its background hold");
            Assert.IsNull(service.Feed(Session).Activity.Snapshot()["background"]);
            Assert.AreEqual(Conductor.Move.Stay, await service.TryMoveAsync(Session, false, CancellationToken.None));

            await Send(agent, Background(new JsonArray()));
            await LinkHarness.Until(() => first.Run.IsCompleted, "old host retires after the native list clears");
            Assert.IsFalse(service.Feed(Session).HasBackgroundWork);
            Assert.IsFalse(HostTests.Journal(service, Session).Any(row =>
                (string?)row["sessionUpdate"] is "state_update" or "async_task_state_update" ||
                row["_meta"] is JsonObject meta && (meta.ContainsKey(GorynychProtocol.MetaBackgroundWork) ||
                    meta.ContainsKey(GorynychProtocol.MetaBackgroundKnown))));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow("claude-acp", 2, 2, false, false)]
    [DataRow("claude-acp", 2, 2, true, false)]
    [DataRow("claude-acp", 1, 2, false, false)]
    [DataRow("claude-acp", 1, 2, true, false)]
    [DataRow("claude-acp", 2, 1, false, false)]
    [DataRow("claude-acp", 2, 1, true, false)]
    [DataRow("claude-acp", 2, 1, false, true)]
    [DataRow("claude-acp", 2, 1, true, true)]
    [DataRow("codex-acp", 2, 2, true, false)]
    [DataRow("codex-acp", 2, 2, true, true)]
    [DataRow("codex-acp", 1, 2, true, true)]
    [DataRow("codex-acp", 2, 1, false, true)]
    public async Task ReopenReplacesThePreviousProcessBackground(string name, int firstVersion, int nextVersion, bool reannounce, bool hosted)
    {
        var generation = 0;
        var native = new ScriptedAdapter(name, async (agent, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    if ((Interlocked.Increment(ref generation) == 1 ? firstVersion : nextVersion) == 1)
                        return ScriptedAgent.Init(load: true, resume: false, close: true);
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/load":
                    if (name == "claude-acp") await Send(agent, AirReplayEnd());
                    if (generation == 1) await Send(agent, Spawn("old-air", "shell", "old"));
                    else if (reannounce) await Send(agent, Spawn("new-air", "shell", "new"));
                    return new JsonObject();
                case "session/resume":
                    await Send(agent, Background(new JsonArray(Tool("historic"))));
                    await Send(agent, new JsonObject { ["sessionUpdate"] = "replay_complete" });
                    await Send(agent, Background(generation == 1 ? new JsonArray(Tool("old")) :
                        reannounce ? new JsonArray(Tool("new")) : new JsonArray()));
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new ProjectedAdapter(native);
        var hosts = hosted ? new InProcessHosts(_ => adapter) : null;
        var dir = TestDirs.New();
        await using var service = hosts?.Conductor(dir, adapter) ?? TestDirs.Conductor(dir, adapter);
        if (hosts is not null) hosts.Service = service;
        Add(service, name);
        await using var client = await TestClient.ConnectAsync(service, agent: name);
        var opened = await Load(client);
        var backgroundField = firstVersion == 1 ? "backgroundKnown" : "background";
        Assert.AreEqual("old", (string?)opened?["_meta"]?[GorynychProtocol.MetaSessionState]?[backgroundField]?[0]?["toolCallId"]);
        var feed = service.Feed(Session);
        Assert.IsTrue(feed.HasBackgroundWork);
        await native.Current!.Rpc.DisposeAsync();
        await LinkHarness.Until(() => feed.Activity.Snapshot()[backgroundField] is null, "disconnect reports unknown");
        Assert.IsTrue(feed.HasBackgroundWork, "disconnect retains the pin until the new process reports its inventory");

        var reopened = await Load(client);
        var state = reopened?["_meta"]?[GorynychProtocol.MetaSessionState];
        Assert.AreEqual(2, generation);
        Assert.IsNull(state?[nextVersion == 1 ? "background" : "backgroundKnown"]);
        Assert.IsTrue(JsonNode.DeepEquals(reannounce ? new JsonArray(Tool("new")) : new JsonArray(),
            state?[nextVersion == 1 ? "backgroundKnown" : "background"]));
        Assert.AreEqual(reannounce, feed.HasBackgroundWork);

        if (reannounce)
        {
            await Send(native.Current!, nextVersion == 1 ? State("new-air", "completed") : Background(new JsonArray()));
            await LinkHarness.Until(() => !feed.HasBackgroundWork, "completing the replacement task releases both holds");
        }
    }

    [TestMethod]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    public async Task ReopenAfterProcessExitReconcilesKnownTasks(string name, bool reannounce)
    {
        var adapter = Adapter(name, sendOnLoad: reannounce);
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        Add(service, name);
        await using var client = await TestClient.ConnectAsync(service, agent: name);
        await Load(client);
        if (!reannounce) await Send(adapter.Current!, Spawn("old", "shell", "old-call"));
        await LinkHarness.Until(() => service.Feed(Session).HasBackgroundWork, "first process has a task");
        await adapter.Current!.Rpc.DisposeAsync();
        await LinkHarness.Until(() => service.Feed(Session).Activity.Snapshot()["backgroundKnown"] is null, "lost connection reports unknown");
        Assert.IsTrue(service.Feed(Session).HasBackgroundWork, "disconnect must retain the pin");
        await Load(client);
        Assert.AreEqual(reannounce ? 1 : 0, Known(service));
        Assert.AreEqual(reannounce, service.Feed(Session).HasBackgroundWork);
    }
}
