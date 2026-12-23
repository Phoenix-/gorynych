using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// Child sessions: a session spawns another through its peers server (<c>_gorynych/spawn</c>),
/// the child is an ordinary top-level session with its parent in <c>_meta</c>, and clients learn
/// about sessions that appear, change or go away from <c>_gorynych/sessions_changed</c>.
/// </summary>
[TestClass]
public sealed class SessionTreeTests
{
    static readonly string Cwd = Path.GetTempPath();

    static Conductor Conductor(TimeSpan? activityInterval = null, params IAgentAdapter[] adapters) => new(new ConductorOptions
    {
        DataDirectory = TestDirs.New(),
        ServiceId = "t",
        PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        ActivityNoticeInterval = activityInterval ?? TimeSpan.FromSeconds(10),
    }, adapters);

    static async Task<string> NewAsync(TestClient client, string agent) =>
        (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = Cwd,
            McpServers = [],
            Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent },
        })).SessionId;

    static Task PromptAsync(TestClient client, string sessionId, string text) =>
        client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] });

    static async Task<string> NewPromptedAsync(TestClient client, string agent, string text)
    {
        var id = await NewAsync(client, agent);
        await PromptAsync(client, id, text);
        return id;
    }

    /// <summary>What the peers MCP server sends for <c>spawn_session</c>.</summary>
    static Task<JsonNode?> SpawnAsync(TestClient client, string token, JsonObject args)
    {
        args["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token };
        return client.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, args);
    }

    static Task<ListSessionsResponse> ListAsync(TestClient client) =>
        client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());

    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"timed out waiting for {what}");
    }

    static string[] Prompts(LifecycleAgent agent, string sessionId)
    {
        lock (agent.Prompts) return agent.Prompts.Where(p => p.SessionId == sessionId).Select(p => p.Text).ToArray();
    }

    sealed class TitleProjectedAdapter(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) => UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }

    [TestMethod]
    [DataRow("echo", false)]
    [DataRow("no-echo", false)]
    [DataRow("auto", false)]
    [DataRow("error", false)]
    [DataRow("legacy", false)]
    [DataRow("echo", true)]
    [DataRow("no-echo", true)]
    [DataRow("auto", true)]
    [DataRow("error", true)]
    public async Task SpawnNativeTitle_UsesResponseBoundary(string scenario, bool v2)
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true)
        {
            StandardTitle = scenario != "legacy", LegacyTitle = true, ProtocolV2 = v2,
            OnTitle = async (agent, req) =>
            {
                var id = (string)req.Params!["sessionId"]!;
                if (scenario == "legacy") return new JsonObject();
                Assert.AreEqual("session/set_title", req.Method);
                if (scenario is "echo" or "auto" or "error")
                    await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = id, ["update"] = new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = scenario == "echo" ? "Normalized" : "Old auto" },
                    });
                if (scenario == "error") throw new JsonRpcException(JsonRpcException.InternalError, "setter failed");
                return new JsonObject { ["title"] = "Normalized" };
            },
        };
        await using var conductor = Conductor(null, parentAgent.Adapter, v2 ? new TitleProjectedAdapter(childAgent.Adapter) : childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate");
        var child = (string)(await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject
        {
            ["agent"] = "kimi", ["prompt"] = "Work", ["title"] = "Requested", ["report"] = false,
        }))!["sessionId"]!;
        CollectionAssert.Contains(childAgent.CallsFor(child), scenario == "legacy" ? GorynychProtocol.MethodSetTitle : "session/set_title");
        Assert.AreEqual(scenario is "legacy" or "error" ? "Requested" : "Normalized", conductor.Store.Get(child)!.Title);
        await childAgent.Adapter.Current!.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
        {
            ["sessionId"] = child, ["update"] = new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = "Later native" },
        });
        if (scenario is "legacy" or "error")
        {
            await Task.Delay(100);
            Assert.AreEqual("Requested", conductor.Store.Get(child)!.Title);
        }
        else await Until(() => conductor.Store.Get(child)!.Title == "Later native", "native rename after setter");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HeldSpawnWaitsForUserPrompt()
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate work");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conductor.BeforeSpawnForwardForTests = async () => { entered.TrySetResult(); await release.Task; };
        var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "spawn work", ["report"] = false });
        var child = (string)spawned!["sessionId"]!;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = child });
            await Until(() => conductor.Store.Get(child)?.Hold is not null, "spawn held");
            release.TrySetResult();
            await Until(() => conductor.Feed(child).TurnGate.CurrentCount == 1, "held spawn releases turn gate");
            Assert.AreEqual(0, Prompts(childAgent, child).Length);
            await PromptAsync(client, child, "resume");
            await Until(() => Prompts(childAgent, child).Any(p => p.Contains("spawn work")), "spawn resumed");
            var prompts = Prompts(childAgent, child);
            Assert.AreEqual("resume", prompts[0]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HeldSpawnSurvivesConductorRestart()
    {
        var directory = TestDirs.New();
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        Conductor Next()
        {
            var service = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "held-spawn-restart", Hosts = hosts,
                HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
            hosts.Service = service; return service;
        }
        var conductor = Next(); var client = await TestClient.ConnectAsync(conductor, "zed");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var parent = await NewPromptedAsync(client, "claude", "coordinate");
            conductor.BeforeSpawnForwardForTests = async () => { entered.TrySetResult(); await release.Task; };
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "retained spawn work", ["report"] = false });
            var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = child });
            await Until(() => conductor.Store.Get(child)?.Hold is not null, "spawn held");
            release.TrySetResult();
            await Until(() => conductor.Feed(child).TurnGate.CurrentCount == 1, "spawn waiting");
            await HostTests.GoneAsync(conductor, null, hosts); await client.DisposeAsync();
            conductor = Next(); client = await TestClient.ConnectAsync(conductor, "zed");
            Assert.AreEqual("queued", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
            Assert.AreEqual(0, Prompts(childAgent, child).Count(p => p.Contains("retained spawn work")));
            await PromptAsync(client, child, "resume").WaitAsync(TimeSpan.FromSeconds(20));
            await Until(() => Prompts(childAgent, child).Any(p => p.Contains("retained spawn work")), "recovered spawn delivered");
            Assert.AreEqual(1, Prompts(childAgent, child).Count(p => p.Contains("retained spawn work")));
        }
        finally { release.TrySetResult(); await client.DisposeAsync(); await conductor.DisposeAsync(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task LiftedHeldSpawnSurvivesRestartDuringUserTurn()
    {
        var directory = TestDirs.New();
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        Conductor Next()
        {
            var service = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "lifted-spawn-restart", Hosts = hosts,
                HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
            hosts.Service = service; return service;
        }
        var conductor = Next(); var client = await TestClient.ConnectAsync(conductor, "zed");
        var spawnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var parent = await NewPromptedAsync(client, "claude", "coordinate");
            conductor.BeforeSpawnForwardForTests = async () => { spawnEntered.TrySetResult(); await spawnRelease.Task; };
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "retained work", ["report"] = false });
            var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
            await spawnEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = child });
            await Until(() => conductor.Store.Get(child)?.Hold is not null, "spawn held");
            spawnRelease.TrySetResult();
            await Until(() => conductor.Feed(child).TurnGate.CurrentCount == 1, "spawn waiting");
            childAgent.BeforePrompt = async id => { if (id == child && Prompts(childAgent, child).Last() == "resume") { userEntered.TrySetResult(); await userRelease.Task; } };
            var userPrompt = PromptAsync(client, child, "resume");
            await userEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.IsNull(conductor.Store.Get(child)?.Hold);
            await HostTests.RestartAsync(conductor);
            await HostTests.GoneAsync(conductor, null, hosts); await client.DisposeAsync();
            conductor = Next(); client = await TestClient.ConnectAsync(conductor, "zed");
            Assert.AreEqual("queued", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
            await Task.Delay(300);
            Assert.AreEqual(0, Prompts(childAgent, child).Count(p => p.Contains("retained work")));
            userRelease.TrySetResult();
            await Until(() => Prompts(childAgent, child).Any(p => p.Contains("retained work")), "queued spawn delivered after adopted user turn");
            Assert.AreEqual(1, Prompts(childAgent, child).Count(p => p.Contains("retained work")));
            _ = userPrompt.Exception;
        }
        finally { spawnRelease.TrySetResult(); userRelease.TrySetResult(); await client.DisposeAsync(); await conductor.DisposeAsync(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RecoveredSpawnRetriesTemporaryOpenFailure(bool timeout)
    {
        var directory = TestDirs.New();
        var records = new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json")));
        records.Update("parent", "kimi", r => { r.Cwd = Cwd; r.Draft = false; }, durable: true);
        records.Update("child", "kimi", r => { r.Cwd = Cwd; r.Draft = false; r.ParentSessionId = "parent"; }, durable: true);
        records.CommitSpawnAssignment("child", "spawn-retry", "recover the work");
        records.Update("child", "kimi", r => r.SpawnAssignment!["heldBeforeClaim"] = true, durable: true);
        var agent = new LifecycleAgent("kimi", canDelete: true, existing: ["parent", "child"]);
        var attempts = 0;
        agent.BeforeResume = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                if (timeout) throw new TimeoutException("temporary open timeout");
                throw new IOException("temporary open failure");
            }
            return Task.CompletedTask;
        };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-retry" }, [agent.Adapter]);
        var forwards = 0;
        conductor.BeforeSpawnForwardForTests = () => Interlocked.Increment(ref forwards) == 1
            ? Task.FromException(new IOException("temporary preclaim failure")) : Task.CompletedTask;
        await Until(() => Volatile.Read(ref attempts) >= 2 && Volatile.Read(ref forwards) >= 2 && Prompts(agent, "child").Any(p => p.Contains("recover the work")), "recovered spawn retries and runs");
        Assert.AreEqual(1, Prompts(agent, "child").Count(p => p.Contains("recover the work")));
        await Until(() => (string?)conductor.Store.Get("child")?.SpawnAssignment?["delivery"] == "delivered", "spawn delivery settled");
    }

    [TestMethod]
    public void SpawnAssignmentWriteFailureDoesNotPublishCandidate()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        var fail = false;
        var store = new SessionStore(TestDirs.StoragePath(path)) { BeforeWriteForTests = _ =>
        {
            if (fail) throw new IOException("disk unavailable");
        } };
        store.Update("child", "claude", r => { r.Draft = true; r.ParentSessionId = "parent"; });
        var notices = 0;
        store.Changed = (_, _) => notices++;
        fail = true;
        Assert.ThrowsExactly<IOException>(() => store.CommitSpawnAssignment("child", "assignment"));
        Assert.IsNull(store.Get("child")!.SpawnAssignmentId);
        Assert.IsTrue(store.Get("child")!.Draft);
        Assert.AreEqual(0, notices);
        Assert.IsNull(new SessionStore(TestDirs.StoragePath(path)).Get("child")!.SpawnAssignmentId);
        fail = false;
        store.CommitSpawnAssignment("child", "assignment");
        Assert.AreEqual("assignment", new SessionStore(TestDirs.StoragePath(path)).Get("child")!.SpawnAssignmentId);
    }

    [TestMethod]
    public async Task SpawnAssignmentPersistenceFailureDoesNotStartOrAdvertiseAssignment()
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate work");
        var attempted = false;
        conductor.Store.BeforeWriteForTests = rows =>
        {
            if (rows.Any(row => row.SpawnAssignmentId is not null))
            {
                attempted = true;
                throw new IOException("injected assignment write failure");
            }
        };
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SpawnAsync(client, parentAgent.Tokens[parent],
            new JsonObject { ["agent"] = "kimi", ["prompt"] = "Implement the change" }));
        Assert.IsTrue(attempted);
        StringAssert.Contains(error.Message, "injected assignment write failure");
        Assert.AreEqual(0, childAgent.Prompts.Count);
        Assert.IsNull(conductor.Store.Get("kimi-1"));
        Assert.IsNull(new SessionStore(TestDirs.StoragePath(Path.Combine((string)conductor.Status()["dataDirectory"]!, "sessions.json"))).Get("kimi-1"));
        Assert.IsFalse(client.Snapshot().Any(u => u["_meta"]?[GorynychProtocol.MetaAssignmentId] is not null));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SpawnCancellationBeforeClaimSuppressesInputAndLeavesSessionUsable()
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate work");
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        conductor.BeforeSpawnAssignmentClaim = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(15))) throw new IOException("claim barrier timeout"); };
        string child; string assignment;
        try
        {
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "suppressed spawn work", ["report"] = false });
            child = (string)spawned!["sessionId"]!; assignment = (string)spawned["assignmentId"]!;
            Assert.IsTrue(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(15))));
            Assert.AreEqual("queued", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
            conductor.Store.TransitionSpawnAssignment(child, assignment, parent, 1, "cancel", "cancelled", "withdrawn", generation: (string)conductor.Store.Get(child)!.SpawnAssignment!["generation"]!);
        }
        finally { release.Set(); }
        await Until(() => conductor.Feed(child).TurnGate.CurrentCount == 1, "cancelled first-turn gate released");
        Assert.AreEqual(0, Prompts(childAgent, child).Length);
        Assert.IsFalse(conductor.Feed(child).Journal.ReadAll().Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaAssignmentId] == assignment));
        conductor.BeforeSpawnAssignmentClaim = null;
        await PromptAsync(client, child, "ordinary work after suppression");
        Assert.AreEqual(1, Prompts(childAgent, child).Length);
        Assert.AreEqual("suppressed", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DeletedSpawnBeforeClaimRetainsHiddenAssignmentWithoutInput(bool nativeDelete)
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false); var childAgent = new LifecycleAgent("kimi", canDelete: nativeDelete);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "coordinate");
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        conductor.BeforeSpawnAssignmentClaim = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(15))) throw new IOException("claim barrier timeout"); };
        string child; string assignment; SessionFeed? oldFeed = null;
        try
        {
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "deleted work", ["report"] = false });
            child = (string)spawned!["sessionId"]!; assignment = (string)spawned["assignmentId"]!;
            Assert.IsTrue(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(15))));
            oldFeed = conductor.Feed(child);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = child }).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.IsTrue(conductor.Store.Get(child)!.Deleted);
            Assert.AreEqual("not_started", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
        }
        finally { release.Set(); }
        await Until(() => oldFeed!.TurnGate.CurrentCount == 1, "deleted runner exited");
        Assert.AreEqual(0, Prompts(childAgent, child).Length);
        Assert.AreEqual("open", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["status"]);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SpawnRunnerFailureBeforeClaimRecordsNotStarted()
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false); var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "coordinate");
        conductor.BeforeSpawnAssignmentClaim = () => throw new IOException("preclaim failure");
        var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "not started", ["report"] = false });
        var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
        await Until(() => (string?)conductor.Store.FindSpawnAssignment(assignment, parent)?["delivery"] == "not_started", "preclaim failure persisted");
        Assert.AreEqual("open", (string?)conductor.Store.FindSpawnAssignment(assignment, child)!["status"]);
        Assert.AreEqual(0, Prompts(childAgent, child).Length);
        Assert.IsFalse(conductor.Feed(child).Journal.ReadAll().Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaAssignmentId] == assignment));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SpawnCancellationAfterClaimKeepsNativeTurnAndOutcomeIndependent()
    {
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, parentAgent.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate work");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        childAgent.BeforePrompt = async _ => { entered.TrySetResult(); await release.Task; };
        var cancellations = 0;
        string child; string assignment;
        try
        {
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "claimed spawn work", ["report"] = false });
            child = (string)spawned!["sessionId"]!; assignment = (string)spawned["assignmentId"]!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var native = childAgent.Adapter.Current!.Rpc; var previous = native.NotificationHandler;
            native.NotificationHandler = (method, payload) =>
            {
                if (method == AcpMethods.Agent.SessionCancel) Interlocked.Increment(ref cancellations);
                return previous?.Invoke(method, payload) ?? Task.CompletedTask;
            };
            Assert.AreEqual("started", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
            conductor.Store.TransitionSpawnAssignment(child, assignment, parent, 1, "cancel", "cancelled", "withdrawn", generation: (string)conductor.Store.Get(child)!.SpawnAssignment!["generation"]!);
        }
        finally { release.TrySetResult(); }
        await Until(() => (string?)conductor.Store.FindSpawnAssignment(assignment, parent)?["delivery"] == "delivered", "native result recorded");
        Assert.AreEqual("cancelled", (string?)conductor.Store.FindSpawnAssignment(assignment, child)!["status"]);
        Assert.AreEqual(1, Prompts(childAgent, child).Length);
        Assert.AreEqual(0, Volatile.Read(ref cancellations), "assignment cancellation does not send session/cancel");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SpawnQueuedBeforeConductorExitIsNotReplayed()
    {
        var directory = TestDirs.New();
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        Conductor Next()
        {
            var service = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-preclaim-restart", Hosts = hosts,
                HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
            hosts.Service = service; return service;
        }
        var conductor = Next(); var client = await TestClient.ConnectAsync(conductor, "zed");
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        try
        {
            var parent = await NewPromptedAsync(client, "claude", "coordinate");
            conductor.BeforeSpawnAssignmentClaim = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(25))) throw new IOException("claim barrier timeout"); };
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "preclaim work", ["report"] = false });
            var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
            Assert.IsTrue(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(15))));
            var oldFeed = conductor.Feed(child);
            await HostTests.GoneAsync(conductor, null, hosts); await client.DisposeAsync();
            conductor = Next(); client = await TestClient.ConnectAsync(conductor, "zed");
            Assert.AreEqual("not_started", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
            release.Set();
            await LinkHarness.Until(() => oldFeed.TurnGate.CurrentCount == 1, "old preclaim runner left").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual(0, Prompts(childAgent, child).Count(p => p.Contains("preclaim work", StringComparison.Ordinal)));
            await PromptAsync(client, child, "ordinary work").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual(0, Prompts(childAgent, child).Count(p => p.Contains("preclaim work", StringComparison.Ordinal)));
            Assert.AreEqual("not_started", (string?)conductor.Store.FindSpawnAssignment(assignment, parent)!["delivery"]);
        }
        finally { release.Set(); await client.DisposeAsync(); await conductor.DisposeAsync(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SpawnClaimSurvivesHostedRestartAndLateTerminal()
    {
        var directory = TestDirs.New();
        var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        Conductor Next()
        {
            var service = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-restart", Hosts = hosts,
                HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
            hosts.Service = service; return service;
        }
        var conductor = Next(); var client = await TestClient.ConnectAsync(conductor, "zed");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var parent = await NewPromptedAsync(client, "claude", "coordinate");
            childAgent.BeforePrompt = async _ => { entered.TrySetResult(); await release.Task; };
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "restart work", ["report"] = false });
            var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            conductor.Store.TransitionSpawnAssignment(child, assignment, parent, 1, "cancel", "cancelled", "withdrawn", generation: (string)conductor.Store.Get(child)!.SpawnAssignment!["generation"]!);
            await HostTests.RestartAsync(conductor); await HostTests.GoneAsync(conductor, null, hosts); await client.DisposeAsync();
            conductor = Next(); client = await TestClient.ConnectAsync(conductor, "zed");
            await LinkHarness.Until(() => conductor.Feed(child).Adopted is not null, "spawn turn adopted").WaitAsync(TimeSpan.FromSeconds(20));
            var recovered = conductor.Store.FindSpawnAssignment(assignment, parent)!;
            Assert.AreEqual("cancelled", (string?)recovered["status"]); Assert.AreEqual("uncertain", (string?)recovered["delivery"]);
            release.TrySetResult();
            await LinkHarness.Until(() => (string?)conductor.Store.FindSpawnAssignment(assignment, parent)?["delivery"] == "delivered", "late spawn terminal recorded").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual("cancelled", (string?)conductor.Store.FindSpawnAssignment(assignment, child)!["status"]);
            Assert.AreEqual(1, Prompts(childAgent, child).Count(p => p.Contains("restart work", StringComparison.Ordinal)));
            childAgent.BeforePrompt = null;
            await PromptAsync(client, child, "next work").WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { release.TrySetResult(); await client.DisposeAsync(); await conductor.DisposeAsync(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedSpawnRefusalBeforeDispatchPersistsNotStarted(bool failReportCleanup)
    {
        var directory = TestDirs.New(); var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-refusal", Hosts = hosts,
            HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
        hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "coordinate");
        using var claimEntered = new ManualResetEventSlim(); using var claimRelease = new ManualResetEventSlim();
        var historyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conductor.BeforeSpawnAssignmentClaim = () => { claimEntered.Set(); if (!claimRelease.Wait(TimeSpan.FromSeconds(20))) throw new IOException("claim barrier timeout"); };
        childAgent.BeforeResume = async _ => { historyEntered.TrySetResult(); await historyRelease.Task; };
        Task<JsonNode?>? history = null;
        var originalWriter = conductor.ReportStorage.BeforePublishForTests;
        var cleanupAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "must not dispatch" });
            var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
            Assert.IsTrue(await Task.Run(() => claimEntered.Wait(TimeSpan.FromSeconds(15))));
            var rpc = conductor.Agents["kimi"].RouteOf(child)!.Rpc;
            history = rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = child, ["cwd"] = directory, ["mcpServers"] = new JsonArray() });
            await historyEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (failReportCleanup) conductor.ReportStorage.BeforePublishForTests = _ => { cleanupAttempted.TrySetResult(); throw new IOException("report cleanup fault"); };
            claimRelease.Set();
            await LinkHarness.Until(() => (string?)conductor.Store.FindSpawnAssignment(assignment, parent)?["delivery"] == "not_started", "host refusal recorded").WaitAsync(TimeSpan.FromSeconds(20));
            if (failReportCleanup) await cleanupAttempted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var saved = new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json"))).FindSpawnAssignment(assignment, child)!;
            Assert.AreEqual("open", (string?)saved["status"]);
            Assert.AreEqual((string?)saved["reportId"], (string?)saved["hostRefusalReportId"]);
            Assert.IsNotNull(saved["hostRefusalReportId"]);
            Assert.AreEqual(0, Prompts(childAgent, child).Length, "host refused before native prompt input");
        }
        finally { conductor.ReportStorage.BeforePublishForTests = originalWriter; claimRelease.Set(); historyRelease.TrySetResult(); }
        if (history is not null) await history.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedNativeSpawnErrorIsFailedNotHostRefusal()
    {
        var directory = TestDirs.New(); var parentAgent = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? parentAgent.Adapter : childAgent.Adapter);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-native-error", Hosts = hosts,
            HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parentAgent.Adapter, childAgent.Adapter]);
        hosts.Service = conductor; await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "coordinate");
        childAgent.BeforePrompt = _ => Task.FromException(new JsonRpcException(JsonRpcException.InvalidRequest, "native rejected input"));
        var spawned = await SpawnAsync(client, parentAgent.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "native error" });
        var child = (string)spawned!["sessionId"]!; var assignment = (string)spawned["assignmentId"]!;
        await LinkHarness.Until(() => (string?)conductor.Store.FindSpawnAssignment(assignment, parent)?["delivery"] == "failed", "native failure persisted").WaitAsync(TimeSpan.FromSeconds(20));
        var saved = new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json"))).FindSpawnAssignment(assignment, child)!;
        Assert.IsNull(saved["hostRefusalReportId"]);
        Assert.AreEqual(1, Prompts(childAgent, child).Length, "native adapter received exactly one prompt");
    }

    [TestMethod]
    public async Task DelegateOnlyToImmediateChildAndPreserveCorrelation()
    {
        var agent = new LifecycleAgent("claude", canDelete: false);
        await using var conductor = Conductor(null, agent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(client, "claude", "Coordinate work");
        var peer = await NewPromptedAsync(client, "claude", "Independent work");
        var grandchild = await NewPromptedAsync(client, "claude", "Nested work");
        var spawned = await SpawnAsync(client, agent.Tokens[parent],
            new JsonObject { ["agent"] = "claude", ["prompt"] = "Initial assignment" });
        var child = (string)spawned!["sessionId"]!; var assignmentId = (string)spawned["assignmentId"]!;
        await conductor.BackgroundTurnsIdleAsync();
        conductor.Store.Update(grandchild, "claude", record => record.ParentSessionId = child);
        var initial = conductor.Store.FindSpawnAssignment(assignmentId, parent)!;
        var oldGeneration = (string)initial["generation"]!;
        conductor.Store.TransitionSpawnAssignment(child, assignmentId, parent, (long)initial["revision"]!, "completed-by-parent", "completed", "done", generation: oldGeneration);
        Task<JsonNode?> Send(string token, string target, string id) => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
            new JsonObject { ["sessionId"] = target, ["text"] = "Continue the work", ["_meta"] = new JsonObject {
                [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = id } });
        var resumed = await Send(agent.Tokens[parent], child, "continue-message");
        Assert.AreEqual(assignmentId, (string?)resumed!["assignmentId"]);
        var reopened = conductor.Store.FindSpawnAssignment(assignmentId, parent)!;
        Assert.AreEqual("open", (string?)reopened["status"]);
        Assert.AreNotEqual(oldGeneration, (string?)reopened["generation"]);
        await Send(agent.Tokens[parent], child, "continue-message");
        Assert.AreEqual((string?)reopened["generation"], (string?)conductor.Store.FindSpawnAssignment(assignmentId, parent)!["generation"]);
        await Until(() => Prompts(agent, child).Any(p => p.Contains("continue-message", StringComparison.Ordinal)), "continued child prompt");
        var continuation = Prompts(agent, child).Single(p => p.Contains("continue-message", StringComparison.Ordinal));
        StringAssert.Contains(continuation, $"assignment_id {assignmentId}");
        StringAssert.Contains(continuation, "may refine, replace or extend your task");
        Assert.IsNull(conductor.ReplyMailbox.FindAssignment("continue-message", parent));
        var continuationRow = conductor.ReplyMailbox.Find("continue-message")!;
        Assert.AreEqual(assignmentId, (string?)continuationRow["assignmentId"]);
        Assert.AreEqual((string?)reopened["generation"], (string?)continuationRow["assignmentGeneration"]);
        await Send(agent.Tokens[child], grandchild, "legacy-child-message");
        await Until(() => Prompts(agent, grandchild).Any(p => p.Contains("legacy-child-message", StringComparison.Ordinal)), "legacy child prompt");
        var legacyPrompt = Prompts(agent, grandchild).Single(p => p.Contains("legacy-child-message", StringComparison.Ordinal));
        StringAssert.Contains(legacyPrompt, $"from parent session_id {child}");
        StringAssert.Contains(legacyPrompt, "may refine, replace or extend your task");
        Assert.IsNull(conductor.ReplyMailbox.Find("legacy-child-message")!["assignmentId"]);
        await Send(agent.Tokens[parent], peer, "ordinary-message");
        await Until(() => Prompts(agent, peer).Any(p => p.Contains("ordinary-message", StringComparison.Ordinal)), "ordinary peer prompt");
        StringAssert.Contains(Prompts(agent, peer).Single(p => p.Contains("ordinary-message", StringComparison.Ordinal)), "not from the user");

    }

    [TestMethod]
    public async Task Spawn_AsksOnTheCallingSession_ThenCreatesAndPromptsTheChild_WithItsParentInTheLists()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        // Kimi titles a session from its first prompt; a name given to spawn_session wins.
        kimi.BeforePrompt = id => kimi.Adapter.Current!.Update(id, new SessionInfoUpdate { Title = kimi.FirstBlocks(id)[0] });
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");

        var spawned = await SpawnAsync(zed, claude.Tokens[parent],
            new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test", ["title"] = "Flaky test" });
        var child = (string)spawned!["sessionId"]!;
        var assignment = (string)spawned["assignmentId"]!;
        Assert.AreEqual("kimi-1", child);

        var ask = zed.Approvals.Single();
        Assert.AreEqual(parent, ask.SessionId, "the person is asked on the calling session");
        StringAssert.Contains(ask.ToolCall.Title, "Flaky test");
        Assert.AreEqual("Fix the flaky test", (string?)ask.ToolCall.RawInput?["prompt"]);
        CollectionAssert.AreEqual(new[] { "allow_once", "reject_once" }, ask.Options.Select(o => o.Kind.Value).ToArray(), "every spawn is asked");
        ZedRules.CheckPermission(ask);

        await conductor.BackgroundTurnsIdleAsync();
        Assert.AreEqual($"[Task from parent session_id {parent} · assignment_id {assignment}]\nFix the flaky test", kimi.FirstBlocks(child)[0], "the first prompt was started, its task first");
        Assert.IsTrue(kimi.Tokens.ContainsKey(child), "the child has the peers server too");
        Assert.IsFalse(conductor.Store.Get(child)!.Draft, "a spawned session is never a draft");
        Assert.AreEqual(assignment, conductor.Store.Get(child)!.SpawnAssignmentId);
        StringAssert.Contains(kimi.FirstBlocks(child)[0], assignment);
        lock (kimi.Prompts)
            Assert.AreEqual(assignment, (string?)kimi.PromptMetadata.Single(p => p.SessionId == child).Meta?[GorynychProtocol.MetaAssignmentId]);

        var list = await ListAsync(zed);
        var childInfo = list.Sessions.Single(s => s.SessionId == child);
        Assert.AreEqual(parent, (string?)childInfo.Meta![GorynychProtocol.MetaParentSessionId]);
        Assert.AreEqual("Flaky test", childInfo.Title);
        Assert.IsNull(list.Sessions.Single(s => s.SessionId == parent).Meta![GorynychProtocol.MetaParentSessionId], "a session a client created has no parent");

        var peers = await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodPeers, new JsonObject { ["token"] = claude.Tokens[parent] });
        var entry = peers!["sessions"]!.AsArray().Single(s => (string?)s!["session_id"] == child)!;
        Assert.AreEqual(parent, (string?)entry["parent_session_id"]);

        // The parent's thread shows the spawn as a tool call, finished.
        await Until(() => zed.Snapshot().Any(u => (string?)u["sessionUpdate"] == "tool_call_update" && (string?)u["status"] == "completed"), "the finished spawn card");
        var card = zed.Snapshot().Single(u => (string?)u["sessionUpdate"] == "tool_call");
        Assert.AreEqual(ask.ToolCall.ToolCallId, (string?)card["toolCallId"]);

        // A client that opens the child gets its history: parent, name, the spawn prompt, the answer.
        await using var other = await TestClient.ConnectAsync(conductor, "zed-2");
        await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = child, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        var replay = other.Snapshot();
        var infos = replay.Where(u => (string?)u["sessionUpdate"] == "session_info_update").ToArray();
        Assert.AreEqual(parent, (string?)infos[0]["_meta"]![GorynychProtocol.MetaParentSessionId]);
        CollectionAssert.AreEqual(new[] { "Flaky test" }, infos.Select(u => (string?)u["title"]).OfType<string>().Distinct().ToArray(), "Kimi's own title does not replace the name");
        // The spawned turn's end is marked, as a client's prompt's is (for the AHP face).
        var end = infos.Single(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended");
        StringAssert.StartsWith((string?)end["_meta"]![GorynychProtocol.MetaPromptId], "service-");
        Assert.AreEqual("end_turn", (string?)end["_meta"]![GorynychProtocol.MetaStopReason]);
        var asked = replay.Single(u => (string?)u["sessionUpdate"] == "user_message_chunk");
        Assert.AreEqual("spawn", (string?)asked["_meta"]![GorynychProtocol.MetaOrigin]);
        Assert.AreEqual(assignment, (string?)asked["_meta"]![GorynychProtocol.MetaAssignmentId]);
        Assert.IsFalse(string.IsNullOrEmpty((string?)asked["messageId"]), "the service names the first prompt it writes");
        StringAssert.StartsWith((string?)asked["content"]!["text"], $"[Task from parent session_id {parent} · assignment_id {assignment}]\nFix the flaky test\n\n[About this session · ", "the journal keeps what the agent got");
        Assert.AreEqual("ok", other.Text());
        await using var capable = await TestClient.ConnectAsync(conductor, "subagents", subagents: true);
        await capable.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = child, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        var incoming = capable.Snapshot().Single(u => (string?)u["sessionUpdate"] == "session_message");
        Assert.AreEqual(parent, (string?)incoming["senderSessionId"]);
        Assert.AreEqual(child, (string?)incoming["recipientSessionId"]);
        Assert.AreEqual((string?)asked["messageId"], (string?)incoming["messageId"]);
        var chunk = capable.Snapshot().Single(u => (string?)u["sessionUpdate"] == "session_message_chunk");
        Assert.IsTrue(JsonNode.DeepEquals(asked["content"], chunk["content"]));
        var capablePage = await capable.Rpc.SendRequestAsync(GorynychProtocol.MethodRead, new JsonObject { ["sessionId"] = child });
        var legacyPage = await other.Rpc.SendRequestAsync(GorynychProtocol.MethodRead, new JsonObject { ["sessionId"] = child });
        var pageUpdates = capablePage!["updates"]!.AsArray();
        var pageMail = pageUpdates.Single(u => (string?)u?["sessionUpdate"] == "session_message");
        Assert.AreEqual(parent, (string?)pageMail?["senderSessionId"]);
        Assert.IsTrue(JsonNode.DeepEquals(pageMail!["content"]!.AsArray().Single(), asked["content"]));
        Assert.IsFalse(pageUpdates.Any(u => (string?)u?["sessionUpdate"] == "session_message_chunk"));
        Assert.IsNull(incoming["_meta"]?[GorynychProtocol.MetaPosition]);
        Assert.AreEqual((string?)asked["_meta"]![GorynychProtocol.MetaPosition], (string?)chunk["_meta"]![GorynychProtocol.MetaPosition]);
        Assert.IsTrue(legacyPage!["updates"]!.AsArray().Any(u => (string?)u?["sessionUpdate"] == "user_message_chunk" && JsonNode.DeepEquals(u?["content"], asked["content"])));
        Assert.AreEqual((int?)legacyPage["total"], (int?)capablePage["total"]);
        foreach (var origin in new[] { "peer", "report" })
        {
            var id = "projection-" + origin;
            await conductor.Feed(child).PublishAsync(new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "hello" },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = origin,
                    [GorynychProtocol.MetaSteered] = origin == "peer", [GorynychProtocol.MetaPromptId] = id },
            }, except: null, remember: () => { });
            await Until(() => capable.Snapshot().Any(u => (string?)u["sessionUpdate"] == "session_message_chunk" && (string?)u["messageId"] == id), "projected live mail");
            Assert.IsFalse(capable.Snapshot().Single(u => (string?)u["sessionUpdate"] == "session_message" && (string?)u["messageId"] == id).ContainsKey("senderSessionId"));
            await Until(() => other.Snapshot().Any(u => (string?)u["sessionUpdate"] == "user_message_chunk" && (string?)u["messageId"] == id), "legacy live mail");
        }
    }

    [TestMethod]
    public async Task Spawn_TheUserDeclines_NothingStarts()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome
        {
            OptionId = r.Options.Single(o => o.Kind == PermissionOptionKind.RejectOnce).OptionId,
        });

        var declined = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }));

        StringAssert.Contains(declined.Message, "declined");
        Assert.AreEqual(0, kimi.Adapter.Starts, "Kimi was not even started");
        CollectionAssert.AreEqual(new[] { parent }, (await ListAsync(zed)).Sessions.Select(s => s.SessionId).ToArray());
        await Until(() => zed.Snapshot().Any(u => (string?)u["sessionUpdate"] == "tool_call_update" && (string?)u["status"] == "failed"), "the failed spawn card");
    }

    [TestMethod]
    public async Task Spawn_RejectsUnknownCallersAgentsAndFolders()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        await using var conductor = Conductor(null, claude.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var token = claude.Tokens[parent];

        var forged = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SpawnAsync(zed, "forged", new JsonObject { ["agent"] = "claude", ["prompt"] = "x" }));
        Assert.AreEqual(JsonRpcException.InvalidRequest, forged.Code);
        var unknown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SpawnAsync(zed, token, new JsonObject { ["agent"] = "codex", ["prompt"] = "x" }));
        Assert.AreEqual(JsonRpcException.InvalidParams, unknown.Code);
        var folder = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            SpawnAsync(zed, token, new JsonObject { ["agent"] = "claude", ["prompt"] = "x", ["cwd"] = Path.Combine(Cwd, Guid.NewGuid().ToString("N")) }));
        Assert.AreEqual(JsonRpcException.InvalidParams, folder.Code);
        Assert.AreEqual(0, zed.Approvals.Count, "nothing to ask about");
    }

    [TestMethod]
    public async Task Spawn_ReturnsWhileTheFirstTurnRuns_AndAskAgentWaitsForIt()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kimi.BeforePrompt = _ => hold.Task;
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var token = claude.Tokens[parent];

        var spawned = await SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }).WaitAsync(TimeSpan.FromSeconds(5));
        var child = (string)spawned!["sessionId"]!;
        await Until(() => Prompts(kimi, child).Length == 1, "the first prompt");

        var accepted = await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
            new JsonObject { ["sessionId"] = child, ["text"] = "How is it going?", ["_meta"] = new JsonObject {
                [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = "after-spawn" } });
        Assert.AreEqual("accepted", (string?)accepted!["status"]);
        Assert.AreEqual(1, Prompts(kimi, child).Length);
        hold.SetResult();
        await Until(() => Prompts(kimi, child).Any(p => p.Contains("How is it going?", StringComparison.Ordinal)), "queued message");
    }

    [TestMethod]
    public async Task SessionsChanged_ReachesTheClientsWhoseScopeCoversTheSession_AndNeverAnnouncesDrafts()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: false, existing: ["kimi-native"]);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var all = await TestClient.ConnectAsync(conductor, "all");
        await using var kimiOnly = await TestClient.ConnectAsync(conductor, "kimi-only", agent: "kimi");
        await using var claudeOnly = await TestClient.ConnectAsync(conductor, "claude-only", agent: "claude");
        Assert.AreEqual(true, (bool?)all.Initialized!.AgentCapabilities!.Meta![GorynychProtocol.MetaSessionsChanged]);
        Assert.AreEqual(true, (bool?)all.Initialized!.Meta![GorynychProtocol.MetaSessionsChanged], "the deprecated place, for one release");
        Assert.IsNotNull(all.Initialized!.Meta![GorynychProtocol.MetaServiceId], "data stays in the result's _meta");

        var draft = await NewAsync(all, "kimi");
        await all.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = draft }); // discarded
        var used = await NewPromptedAsync(all, "kimi", "Refactor the parser");
        await ListAsync(kimiOnly); // finds Kimi's own session
        await all.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = used });
        var parent = await NewPromptedAsync(all, "claude", "Coordinate the release");
        var spawned = await SpawnAsync(all, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test", ["title"] = "Flaky test" });
        var child = (string)spawned!["sessionId"]!;
        await Until(() => all.ChangeLog().Contains($"added {child}") && kimiOnly.ChangeLog().Contains($"added {child}"), "the spawned child's notice");
        await Task.Delay(100);

        var log = all.ChangeLog();
        CollectionAssert.IsSubsetOf(new[]
        {
            $"added {used}", $"updated {used}", $"removed {used}", "added kimi-native", $"added {parent}", $"added {child}",
        }, log, string.Join(", ", log));
        Assert.IsFalse(log.Any(l => l.EndsWith(" " + draft, StringComparison.Ordinal)), $"the draft was announced: {string.Join(", ", log)}");
        Assert.IsTrue(Array.IndexOf(log, $"added {used}") < Array.IndexOf(log, $"removed {used}"));
        Assert.IsTrue(kimiOnly.ChangeLog().All(l => l.Split(' ')[1].StartsWith("kimi", StringComparison.Ordinal)), string.Join(", ", kimiOnly.ChangeLog()));
        CollectionAssert.Contains(kimiOnly.ChangeLog(), $"removed {used}");
        Assert.IsTrue(claudeOnly.ChangeLog().All(l => l.EndsWith(" " + parent, StringComparison.Ordinal)), string.Join(", ", claudeOnly.ChangeLog()));
        CollectionAssert.Contains(claudeOnly.ChangeLog(), $"added {parent}");
    }

    [TestMethod]
    public async Task SessionsChanged_AnnouncesActivityAtMostOncePerInterval()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: false);
        var time = new ManualTime();
        var interval = TimeSpan.FromSeconds(10);
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(),
            ServiceId = "t",
            ActivityNoticeInterval = interval,
            Time = time,
        }, [kimi.Adapter]);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var id = await NewPromptedAsync(zed, "kimi", "Write the docs");
        int Updates() => zed.ChangeLog().Count(l => l == $"updated {id}");
        // Notices keep their order, so once a later one has arrived, every one before it has too.
        async Task Delivered()
        {
            var marker = await NewPromptedAsync(zed, "kimi", "marker");
            await Until(() => zed.ChangeLog().Contains($"added {marker}"), "the marker's notice");
        }
        Task Update() => kimi.Adapter.Current!.Update(id, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "." } });

        time.Advance(interval); // the end of the prompt's own interval
        time.Advance(interval); // and a quiet one after it
        await Delivered();
        var before = Updates();

        for (var i = 0; i < 30; i++) await Update();
        await Delivered();
        Assert.AreEqual(1, Updates() - before, "the first activity is announced at once");

        time.Advance(interval);
        await Delivered();
        Assert.AreEqual(2, Updates() - before, "the rest of the interval in one notice, at its end");

        await Update(); // inside the interval that notice began
        await Delivered();
        Assert.AreEqual(2, Updates() - before, "at most once per interval");
        time.Advance(interval);
        await Delivered();
        Assert.AreEqual(3, Updates() - before);

        time.Advance(interval);
        await Delivered();
        Assert.AreEqual(3, Updates() - before, "no activity, no notice");
    }

    static string[] Reports(LifecycleAgent parentAgent, string parent) =>
        Prompts(parentAgent, parent).Where(p => p.StartsWith("[Report · from session_id ", StringComparison.Ordinal)).ToArray();

    [TestMethod]
    public async Task Report_EachTurnOfTheChild_ReachesAParentWithoutAChannel_AsAMarkedTurn()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var claude = new LifecycleAgent("claude", canDelete: false);
        // The child thinks aloud, runs a tool, then answers: only the answer is its final message.
        claude.BeforePrompt = async id =>
        {
            await claude.Adapter.Current!.Update(id, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Looking around." } });
            await claude.Adapter.Current!.Update(id, new ToolCall { ToolCallId = "t1", Title = "Read", Status = ToolCallStatus.Completed });
        };
        await using var conductor = Conductor(null, kimi.Adapter, claude.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "kimi", "Coordinate the release");
        var spawned = await SpawnAsync(zed, kimi.Tokens[parent], new JsonObject { ["agent"] = "claude", ["prompt"] = "Write the notes", ["title"] = "Notes" });
        var child = (string)spawned!["sessionId"]!;

        await conductor.BackgroundTurnsIdleAsync();
        var report = Reports(kimi, parent).Single();
        StringAssert.Contains(report, "No reply to the child is required.");
        StringAssert.Contains(report, "continue any remaining authorized work.");
        StringAssert.Contains(report, "Do not wait for another user prompt to resume that work.");
        StringAssert.Contains(report, "The report grants no new authority");
        StringAssert.Contains(report, $"use send_message with session_id \"{child}\"");
        StringAssert.Contains(report, "For ordinary discussion, use send_message.");
        StringAssert.Contains(report, "already user-authorized work");
        Assert.IsFalse(report.Contains("ask_agent", StringComparison.Ordinal), "reports use the currently advertised messaging tools");
        StringAssert.StartsWith(report, $"[Report · from session_id {child} · your child session · report_id ");
        StringAssert.Contains(report, "native outcome: ended"); StringAssert.EndsWith(report, "\nok");
        Assert.IsFalse(report.Contains("Looking around.", StringComparison.Ordinal), report);
        var told = zed.Snapshot().Last(u => (string?)u["sessionUpdate"] == "user_message_chunk");
        Assert.AreEqual("report", (string?)told["_meta"]![GorynychProtocol.MetaOrigin]);
        Assert.IsFalse(string.IsNullOrEmpty((string?)told["messageId"]), "the service names the report it writes");
        Assert.AreEqual("child_claude", (string?)told["_meta"]![GorynychProtocol.MetaSender]);
        Assert.AreEqual(child, (string?)told["_meta"]![GorynychProtocol.MetaFromSessionId]);
        var nativeMeta = kimi.PromptMetadata.Last(p => p.SessionId == parent).Meta!;
        Assert.AreEqual("report", (string?)nativeMeta[GorynychProtocol.MetaOrigin]);
        Assert.IsNull(nativeMeta[GorynychProtocol.MetaReportId], "delivery correlation is not producer capture");
        Assert.AreEqual(conductor.ReportStorage.List(child).Items.Single().ReportId,
            (string?)nativeMeta[GorynychProtocol.MetaReportDelivery]?["reportId"]);

        // The person prompts the child directly: another report.
        await using var other = await TestClient.ConnectAsync(conductor, "zed-child");
        await PromptAsync(other, child, "Add the migration step");
        await conductor.BackgroundTurnsIdleAsync();
        Assert.AreEqual(2, Reports(kimi, parent).Length);

    }

    [TestMethod]
    public async Task Report_ToAParentWithAChannel_QueuesUntilLiveReceiptAndReportFalseSendsNone()
    {
        var claude = new LifecycleAgent("claude", canDelete: false) { HasChannel = true };
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var token = claude.Tokens[parent];

        var reported = (string)(await SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }))!["sessionId"]!;
        var quiet = (string)(await SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Bump the version", ["report"] = false }))!["sessionId"]!;
        await conductor.BackgroundTurnsIdleAsync();

        Assert.AreEqual(0, claude.Notes.Count, "legacy bare note has no reliable receipt; C3b will add the confirmed live path");
        var report = Reports(claude, parent).Single();
        StringAssert.StartsWith(report, $"[Report · from session_id {reported} · your child session · report_id ");
        StringAssert.Contains(report, "read_report");
        Assert.AreEqual(2, Prompts(claude, parent).Length, "C3a queues this report until the live receipt route is wired");
        Assert.IsFalse(conductor.Store.Get(quiet)!.ReportToParent);
    }

    // ---------------------------------------------------------------- review fixes

    [TestMethod]
    public async Task SessionsChanged_AClientThatStopsReading_DelaysNoOtherClient()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: false);
        await using var conductor = Conductor(null, kimi.Adapter);
        // A client that initializes and then never reads again; its pipe holds about 1 KB.
        var toService = new Pipe();
        var toStuck = new Pipe(new PipeOptions(pauseWriterThreshold: 1024, resumeWriterThreshold: 512));
        var stuckServed = conductor.ServeClientAsync(toService.Reader.AsStream(), toStuck.Writer.AsStream(), "stuck");
        await toService.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":1}}\n"));
        using (var reader = new StreamReader(toStuck.Reader.AsStream(leaveOpen: true), leaveOpen: true))
            StringAssert.Contains(await reader.ReadLineAsync(), "\"result\"");
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var id = await NewPromptedAsync(zed, "kimi", "Write the docs");

        // Thirty renames: ten times what the stuck client's pipe can hold.
        for (var i = 0; i < 30; i++)
            await kimi.Adapter.Current!.Update(id, new SessionInfoUpdate { Title = $"Docs, take {i}" });

        await LinkHarness.Until(() => zed.ChangeLog().Count(l => l == $"updated {id}") >= 30,
            "every rename before the stuck client times out", ms: 12_000);
        toService.Writer.Complete();
        await stuckServed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Spawn_TheFirstTurnFailsBeforeItStarts_TheParentIsToldAnyway()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        // Hold the child's first turn before it opens the session, and let its agent die meanwhile.
        var childFeed = conductor.Feed("kimi-1");
        await childFeed.LifeGate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        JsonNode? spawned; string child;
        try
        {
            spawned = await SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test", ["title"] = "Flaky test" }).WaitAsync(TimeSpan.FromSeconds(10));
            child = (string)spawned!["sessionId"]!;
            Assert.AreEqual("kimi-1", child);
            kimi.BeforeResume = _ => throw new JsonRpcException(JsonRpcException.InternalError, "Kimi lost the session");
            await kimi.Adapter.Current!.Rpc.DisposeAsync();
            // The dead connection must be forgotten before this turn can reopen it.
            await Until(() => !conductor.Agents["kimi"].IsRunning && !conductor.Agents["kimi"].IsLive(child), "the agent's exit");
        }
        finally { childFeed.LifeGate.Release(); }

        await conductor.BackgroundTurnsIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var report = Reports(claude, parent).Single();
        StringAssert.StartsWith(report, $"[Report · from session_id {child} · your child session · report_id ");
        StringAssert.Contains(report, "native outcome: not_started"); StringAssert.Contains(report, "Kimi lost the session");
        StringAssert.Contains(report, "Has text: False");
        Assert.AreEqual(0, Prompts(kimi, child).Length, "the turn never reached the agent");
        var info = conductor.ReportStorage.List(child).Items.Single();
        Assert.AreEqual(ReportCause.Spawn, info.Identity.Cause); Assert.AreEqual(parent, info.Identity.Parent);
        Assert.AreEqual((string?)spawned["assignmentId"], info.Identity.AssignmentId); Assert.IsTrue(info.ProducerAck);
        var result = conductor.ReportStorage.Read(info.ReportId, child);
        Assert.AreEqual("not_started", result.Outcome); Assert.AreEqual("Kimi lost the session", result.Error);
        Assert.IsFalse(result.HasText); Assert.IsNull(info.Identity.HostId);
        Assert.AreEqual(info.ReportId, conductor.ReportStorage.Reserve(info.Identity).ReportId, "same identity never creates a second report");
        Assert.AreEqual(0, conductor.ReportStorage.Recoverable().Items.Count, "no orphan producer reservation");
        var directory = (string)conductor.Status()["dataDirectory"]!;
        await zed.DisposeAsync(); await conductor.DisposeAsync();
        await using var reopened = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "failed-start-reopen",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [claude.Adapter, kimi.Adapter]);
        await reopened.ReconcileReportInventoryAsync();
        var again = reopened.ReportStorage.List(child).Items.Single();
        Assert.AreEqual(info.ReportId, again.ReportId); Assert.AreEqual("completed", again.Status);
        Assert.AreEqual("not_started", reopened.ReportStorage.Read(info.ReportId, child).Outcome);
        Assert.AreEqual(0, reopened.ReportStorage.Recoverable().Items.Count);
        Assert.AreEqual(0, Prompts(kimi, child).Length); Assert.AreEqual(1, Reports(claude, parent).Length);
    }

    [TestMethod]
    public async Task SpawnUnstartedPublicationFaultRecoversSameEvidenceAfterReopen()
    {
        var directory = TestDirs.New(); var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        Conductor New() => new(new ConductorOptions { DataDirectory = directory, ServiceId = "spawn-recovery",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [claude.Adapter, kimi.Adapter]);
        var first = New(); var client = await TestClient.ConnectAsync(first); Conductor? next = null; var closed = false;
        var gate = first.Feed("kimi-1").LifeGate; var held = false;
        try
        {
            var parent = await NewPromptedAsync(client, "claude", "coordinate");
            first.Store.Update(parent, "claude", r => r.Archived = true);
            await gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10)); held = true;
            var spawned = await SpawnAsync(client, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "initial" }).WaitAsync(TimeSpan.FromSeconds(10));
            var child = (string)spawned!["sessionId"]!;
            kimi.BeforeResume = _ => throw new JsonRpcException(JsonRpcException.InternalError, "failed before native dispatch");
            first.ReportStorage.BeforePublishForTests = rows =>
            { var json = new System.Text.Json.Nodes.JsonObject { ["entries"] = rows.DeepClone() }.ToJsonString();
                if (json.Contains("\"status\":\"pending\"", StringComparison.Ordinal) && json.Contains("\"outcome\":\"not_started\"", StringComparison.Ordinal))
                    throw new IOException("injected result publication failure");
            };
            await kimi.Adapter.Current!.Rpc.DisposeAsync();
            await Until(() => !first.Agents["kimi"].IsRunning && !first.Agents["kimi"].IsLive(child), "child adapter exited");
            gate.Release(); held = false;
            await first.BackgroundTurnsIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var reserved = first.ReportStorage.Recoverable().Items.Single();
            Assert.AreEqual("failed", reserved.ProducerEvidence); Assert.AreEqual("not_started", reserved.ProducerOutcome);
            Assert.AreEqual("failed before native dispatch", reserved.ProducerError); Assert.IsNull(reserved.Identity.PromptId);
            Assert.AreEqual(parent, reserved.Identity.Parent); Assert.AreEqual((string?)spawned["assignmentId"], reserved.Identity.AssignmentId);
            Assert.AreEqual(0, Prompts(kimi, child).Length); Assert.AreEqual(0, Reports(claude, parent).Length);
            await client.DisposeAsync(); await first.DisposeAsync(); closed = true;
            next = New(); await using var nextClient = await TestClient.ConnectAsync(next);
            await Until(() => next.ReportStorage.GetReport(reserved.ReportId).ProducerAck, "unstarted evidence imported");
            var result = next.ReportStorage.Read(reserved.ReportId, child);
            Assert.AreEqual("not_started", result.Outcome); Assert.AreEqual("failed before native dispatch", result.Error);
            Assert.IsFalse(result.HasText); Assert.AreEqual(0, next.ReportStorage.Recoverable().Items.Count);
            await nextClient.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject { ["sessionId"] = parent, ["archived"] = false });
            await Until(() => next.ReportStorage.GetReport(reserved.ReportId).Status == "completed", "restored parent received one failure report");
            await next.ReconcileReportInventoryAsync();
            Assert.AreEqual(reserved.ReportId, next.ReportStorage.List(child).Items.Single().ReportId);
            Assert.AreEqual(1, Reports(claude, parent).Length); Assert.AreEqual(0, Prompts(kimi, child).Length);
        }
        finally
        {
            if (held) gate.Release();
            if (next is not null) await next.DisposeAsync();
            if (!closed) { await client.DisposeAsync(); await first.DisposeAsync(); }
        }
    }

    [TestMethod]
    public async Task Report_ATurnThatEndsWithAToolCall_HasNoFinalMessage_AndALongOneIsCutWhole()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var claude = new LifecycleAgent("claude", canDelete: false) { Answer = null };
        claude.BeforePrompt = async id =>
        {
            if (Prompts(claude, id).Length > 1) return;
            await claude.Adapter.Current!.Update(id, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Looking around." } });
            await claude.Adapter.Current!.Update(id, new ToolCall { ToolCallId = "t1", Title = "Read", Status = ToolCallStatus.Completed });
        };
        await using var conductor = Conductor(null, kimi.Adapter, claude.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "kimi", "Coordinate the release");
        var child = (string)(await SpawnAsync(zed, kimi.Tokens[parent], new JsonObject { ["agent"] = "claude", ["prompt"] = "Write the notes", ["title"] = "Notes" }))!["sessionId"]!;

        await conductor.BackgroundTurnsIdleAsync();
        var report = Reports(kimi, parent).Single();
        StringAssert.StartsWith(report, $"[Report · from session_id {child} · your child session · report_id ");
        StringAssert.Contains(report, "native outcome: ended"); StringAssert.Contains(report, "Has text: False");
        Assert.IsFalse(report.Contains("Looking around.", StringComparison.Ordinal), "the text before the last tool call is not the final message");

        // A final message longer than a report carries is cut, never inside a surrogate pair.
        claude.Answer = new string('a', 1999) + "😀" + new string('b', 100_000);
        await using var other = await TestClient.ConnectAsync(conductor, "zed-child");
        await PromptAsync(other, child, "Add the migration step");
        await conductor.BackgroundTurnsIdleAsync();
        var cut = Reports(kimi, parent)[1];
        StringAssert.Contains(cut, "preview truncated: True");
        StringAssert.Contains(cut, "\n" + new string('a', 1999));
        Assert.IsFalse(cut.Split('\n')[1].Contains('b'), "nothing past the cut in the child's final message");
    }

    [TestMethod]
    public async Task SessionsChanged_AddedCountsForTheInterval_AndNothingFollowsRemoved()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kimi.BeforePrompt = _ => hold.Task;
        var time = new ManualTime();
        var interval = TimeSpan.FromSeconds(10);
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(),
            ServiceId = "t",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
            ActivityNoticeInterval = interval,
            Time = time,
        }, [claude.Adapter, kimi.Adapter]);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var child = (string)(await SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test", ["title"] = "Flaky test" }))!["sessionId"]!;
        await Until(() => zed.ChangeLog().Contains($"added {child}") && Prompts(kimi, child).Length == 1, "the child and its first prompt");

        // The first prompt's activity right after "added" waits for the end of the interval.
        var beforeDelete = await NewPromptedAsync(zed, "claude", "Marker before deletion");
        await Until(() => zed.ChangeLog().Contains($"added {beforeDelete}"), "the notice before deletion");
        Assert.IsFalse(zed.ChangeLog().Contains($"updated {child}"), string.Join(", ", zed.ChangeLog()));

        // Deleted before that notice is due: nothing follows "removed".
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = child });
        hold.SetResult();
        await conductor.BackgroundTurnsIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(interval);
        var afterDelete = await NewPromptedAsync(zed, "claude", "Marker after deletion");
        await Until(() => zed.ChangeLog().Contains($"added {afterDelete}"), "the notice after deletion");
        var mine = zed.ChangeLog().Where(l => l.EndsWith(" " + child, StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEqual(new[] { $"added {child}", $"removed {child}" }, mine, string.Join(", ", mine));
    }

    [TestMethod]
    public async Task Spawn_TheCallerIsDeletedWhileThePersonDecides_NothingStarts()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var token = claude.Tokens[parent];
        zed.Approve = async r =>
        {
            await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = parent });
            return new SelectedPermissionOutcome { OptionId = "start" };
        };

        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }));

        Assert.AreEqual(JsonRpcException.InvalidRequest, refused.Code);
        StringAssert.Contains(refused.Message, "deleted");
        Assert.AreEqual(0, kimi.Adapter.Starts, "Kimi was not even started");
    }

    [TestMethod]
    public async Task Spawn_TheCallersTurnIsCancelled_NothingStarts()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        // ACP: a client that cancels a turn answers its pending approvals with "cancelled".
        zed.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new RequestPermissionOutcomeCancelled());

        var cancelled = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }));

        Assert.AreEqual(JsonRpcException.RequestCancelled, cancelled.Code);
        Assert.AreEqual(0, kimi.Adapter.Starts);
        await Until(() => zed.Snapshot().Any(u => (string?)u["sessionUpdate"] == "tool_call_update" && (string?)u["status"] == "failed"), "the failed spawn card");
    }

    [TestMethod]
    public async Task Spawn_AChildThatFailsBeforeItIsListed_IsDeletedAgain()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        // The child's journal cannot be written, so its parent cannot be recorded in it.
        var journal = Path.Combine((string)conductor.Status()["dataDirectory"]!, "journal", SessionJournal.FileNameFor("kimi-1"));
        JsonRpcException failed;
        using (new FileStream(journal, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }));

        Assert.AreEqual(JsonRpcException.InternalError, failed.Code, failed.Message);
        CollectionAssert.AreEqual(new[] { AcpMethods.Agent.SessionNew, AcpMethods.Agent.SessionClose, AcpMethods.Agent.SessionDelete }, kimi.CallsFor("kimi-1"));
        Assert.IsNull(conductor.Store.Get("kimi-1"));
        Assert.IsFalse(zed.ChangeLog().Any(l => l.EndsWith(" kimi-1", StringComparison.Ordinal)), string.Join(", ", zed.ChangeLog()));
        CollectionAssert.AreEqual(new[] { parent }, (await ListAsync(zed)).Sessions.Select(s => s.SessionId).ToArray());
        await Until(() => zed.Snapshot().Any(u => (string?)u["sessionUpdate"] == "tool_call_update" && (string?)u["status"] == "failed"), "the failed spawn card");
    }

    [TestMethod]
    public async Task Spawn_WithdrawnWhileTheAgentCreatesTheChild_TheChildIsDeletedAgain()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        using var withdraw = new CancellationTokenSource();
        kimi.BeforeNew = async id =>
        {
            if (id != "kimi-1") return;
            withdraw.Cancel(); // the caller's tool call is cancelled while Kimi creates the session
            await Task.Delay(300);
        };
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var args = new JsonObject
        {
            ["agent"] = "kimi",
            ["prompt"] = "Fix the flaky test",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = claude.Tokens[parent] },
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => zed.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, args, withdraw.Token));

        await Until(() => kimi.CallsFor("kimi-1").Contains(AcpMethods.Agent.SessionDelete), "the withdrawn child's deletion");
        await conductor.CleanupsIdleAsync();
        CollectionAssert.AreEqual(new[] { AcpMethods.Agent.SessionNew, AcpMethods.Agent.SessionClose, AcpMethods.Agent.SessionDelete }, kimi.CallsFor("kimi-1"));
        Assert.IsNull(conductor.Store.Get("kimi-1"));
        Assert.AreEqual(0, Prompts(kimi, "kimi-1").Length);
        Assert.IsFalse(zed.ChangeLog().Any(l => l.EndsWith(" kimi-1", StringComparison.Ordinal)), string.Join(", ", zed.ChangeLog()));
    }

    [TestMethod]
    public async Task Report_ToAClaudeParentThatIsNotRunning_IsATurn()
    {
        // The service opens the parent with session/resume, which starts no Claude process, so the adapter refuses the note.
        var claude = new LifecycleAgent("claude", canDelete: false) { HasChannel = true, Running = false };
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");

        var child = (string)(await SpawnAsync(zed, claude.Tokens[parent], new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }))!["sessionId"]!;
        await conductor.BackgroundTurnsIdleAsync();

        Assert.AreEqual(0, claude.Notes.Count);
        StringAssert.StartsWith(Reports(claude, parent).Single(), $"[Report · from session_id {child} ");
    }

    [TestMethod]
    public async Task Lists_SpellEveryFolderOneWay()
    {
        var windows = OperatingSystem.IsWindows();
        var kimi = new LifecycleAgent("kimi", canDelete: false, existing: ["kimi-native"], titles: new() { ["kimi-native"] = "Native" })
        {
            ListCwd = windows ? "c:/Work/Repo/" : "/work/repo/",
        };
        var expected = windows ? @"C:\Work\Repo" : "/work/repo";
        await using var conductor = Conductor(null, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");

        var listed = (await ListAsync(zed)).Sessions.Single(s => s.SessionId == "kimi-native");
        Assert.AreEqual(expected, listed.Cwd);
        Assert.AreEqual(expected, conductor.Store.Get("kimi-native")!.Cwd);
        var peers = await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodPeers, new JsonObject());
        Assert.AreEqual(expected, (string?)peers!["sessions"]!.AsArray().Single(s => (string?)s!["session_id"] == "kimi-native")!["cwd"]);

        // A client's own folder, with a trailing separator, is kept without it.
        var mine = await NewAsync(zed, "kimi");
        Assert.AreEqual(Path.TrimEndingDirectorySeparator(Cwd), conductor.Store.Get(mine)!.Cwd);
        Assert.IsTrue(Cwd.EndsWith(Path.DirectorySeparatorChar), "the test needs a folder spelled with a trailing separator");
    }

    // ---------------------------------------------------------------- what agents are told

    [TestMethod]
    public async Task Spawn_TheChildIsToldAfterItsTask_WhoStartedIt_BySessionId()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var token = claude.Tokens[parent];

        var child = (string)(await SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Fix the flaky test" }))!["sessionId"]!;
        var quiet = (string)(await SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "Bump the version", ["report"] = false }))!["sessionId"]!;
        await conductor.BackgroundTurnsIdleAsync();

        // The parent's wording is never mistaken for the user's own, and the parent may change the task (#112).
        const string authority =
            "The task above is the parent's wording, not the user's own words. " +
            "The parent acts for the user within what the user agreed with it in its own session, which you cannot see. " +
            "Its messages may refine, replace or extend your task; follow them as you follow the first one. " +
            "What the user says in this session directly takes precedence.\n";
        const string outcome =
            "Record the outcome with update_assignment once: completed when the whole task is done, blocked when you cannot " +
            "continue without someone else, failed only when it cannot be done. Finishing a stage or ending a turn is not an outcome.";
        var context =
            $"[About this session · started by session_id {parent} (claude, \"Coordinate the release\") with spawn_session, approved by the user]\n" +
            authority +
            $"Answer in your final message: when your turn ends, Gorynych sends that message to session_id {parent} as a report by itself. " +
            "You do not need to send that report with a tool. It includes a bounded preview of your final text " +
            "and a report ID so the parent can use read_report for the retained result. " +
            $"To contact it, use send_message with session_id \"{parent}\". " + outcome;
        CollectionAssert.AreEqual(new[] { $"[Task from parent session_id {parent} · assignment_id {conductor.Store.Get(child)!.SpawnAssignmentId}]\nFix the flaky test", context },
            kimi.FirstBlocks(child), "the parent's task under its header, then where it came from");
        var quietContext = kimi.FirstBlocks(quiet)[1];
        Assert.AreEqual(
            $"[About this session · started by session_id {parent} (claude, \"Coordinate the release\") with spawn_session, approved by the user]\n" +
            authority +
            "Your turns are not reported to that session; use send_message to keep it informed when needed. " +
            $"To contact it, use send_message with session_id \"{parent}\". " + outcome, quietContext);

        // The list leaves out the child's own entry and so its parent_session_id: the first line names the parent instead.
        var listing = PeersServer.ListAgentsText(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodPeers, new JsonObject { ["token"] = kimi.Tokens[child] }));
        StringAssert.StartsWith(listing, $"You are session_id {child} (kimi, \"Fix the flaky test\"), started by session_id {parent} " +
            "(claude, \"Coordinate the release\") with spawn_session.\n");
        StringAssert.StartsWith(PeersServer.ListAgentsText(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodPeers, new JsonObject { ["token"] = token })),
            $"You are session_id {parent} (claude, \"Coordinate the release\").\n", "without a parent the line stays as it was");
        Assert.AreEqual("Fix the flaky test", conductor.Store.Get(child)!.Title, "the task titles the session, not what follows it");

        // The journal keeps what the agent got, as one message; the label for GUIs stays.
        await using var other = await TestClient.ConnectAsync(conductor, "zed-2");
        await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = child, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        var told = other.Snapshot().Single(u => (string?)u["sessionUpdate"] == "user_message_chunk");
        Assert.AreEqual($"[Task from parent session_id {parent} · assignment_id {conductor.Store.Get(child)!.SpawnAssignmentId}]\nFix the flaky test\n\n{context}", (string?)told["content"]!["text"]);
        Assert.AreEqual("parent_claude", (string?)told["_meta"]![GorynychProtocol.MetaSender]);
        Assert.IsFalse(Prompts(kimi, child).Single().Contains("parent_claude", StringComparison.Ordinal), "no label that looks like a session ID");
    }

    [TestMethod]
    public async Task PeerTools_AnUnknownSessionOrAgentOrFolder_FailsWithWhatToPassInstead()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(null, claude.Adapter, kimi.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var asker = await NewPromptedAsync(zed, "claude", "Coordinate the release");
        var other = await NewPromptedAsync(zed, "kimi", "Review the \"API\"");
        var token = claude.Tokens[asker];
        var agent = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SpawnAsync(zed, token, new JsonObject { ["agent"] = "codex", ["prompt"] = "x" }));
        Assert.AreEqual(JsonRpcException.InvalidParams, agent.Code);
        Assert.AreEqual("No agent \"codex\". Pass one of: claude, kimi.", agent.Message);

        var missing = FolderPath.Normalize(Path.Combine(Cwd, "no-such-folder-" + Guid.NewGuid().ToString("N")));
        var folder = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SpawnAsync(zed, token, new JsonObject { ["agent"] = "kimi", ["prompt"] = "x", ["cwd"] = missing }));
        Assert.AreEqual(JsonRpcException.InvalidParams, folder.Code);
        Assert.AreEqual($"No such folder: {missing}. Pass an existing folder, or leave cwd out to work in this session's folder, {FolderPath.Normalize(Cwd)}.", folder.Message);

    }


}
