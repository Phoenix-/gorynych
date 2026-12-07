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

    static Task Send(ScriptedAgent agent, JsonObject update) => agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
        new JsonObject { ["sessionId"] = Session, ["update"] = update });

    static ScriptedAdapter Adapter(string name, bool sendOnLoad = false) => new(name, async (agent, req, _) =>
    {
        switch (req.Method)
        {
            case AcpMethods.Agent.Initialize:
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
                    await Send(agent, new JsonObject
                    {
                        ["sessionUpdate"] = "session_info_update",
                        ["_meta"] = new JsonObject { ["jetbrains"] = new JsonObject
                        {
                            ["air"] = new JsonObject { ["version"] = 1, ["loadReplayEnd"] = true },
                        } },
                    });
                }
                if (sendOnLoad) await Send(agent, Spawn("live", name == "claude-acp" ? "monitor" : "shell", null));
                return new JsonObject();
            case AcpMethods.Agent.SessionClose:
                return new JsonObject();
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
