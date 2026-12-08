using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class StopSessionTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    static Conductor Create(string directory, params IAgentAdapter[] agents) => new(new ConductorOptions
    {
        DataDirectory = directory, ServiceId = "parent-stop-tests", PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
    }, agents);
    static async Task<string> New(TestClient client, string agent) =>
        (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } })).SessionId;
    static Task<JsonNode?> Stop(TestClient client, string token, string child, string? reason = null) =>
        client.Rpc.SendRequestAsync(GorynychProtocol.MethodStopSession, new JsonObject { ["sessionId"] = child, ["reason"] = reason,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token } });

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentStopsOnlyOwnChildAndUserHoldTakesPrecedence()
    {
        var directory = TestDirs.New();
        var parents = new LifecycleAgent("claude", canDelete: false);
        var childAgent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(directory, parents.Adapter, childAgent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "claude"); var stranger = await New(client, "claude");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellations = 0;
        childAgent.DuringPrompt = async (agent, _) =>
        {
            agent.Rpc.NotificationHandler = (method, _) =>
            {
                if (method == AcpMethods.Agent.SessionCancel) { Interlocked.Increment(ref cancellations); cancelled.TrySetResult(); }
                return Task.CompletedTask;
            };
            entered.TrySetResult(); await cancelled.Task.WaitAsync(Wait);
        };
        var spawned = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject { ["agent"] = "kimi", ["prompt"] = "work", ["report"] = false,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parents.Tokens[parent] } });
        var child = (string)spawned!["sessionId"]!; var assignmentId = (string)spawned["assignmentId"]!;
        await entered.Task.WaitAsync(Wait);
        var before = service.Store.FindSpawnAssignment(assignmentId, parent)!;
        var denied = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Stop(client, parents.Tokens[stranger], child));
        StringAssert.Contains(denied.Message, "only stop your own immediate child");
        StringAssert.Contains(denied.Message, "ask the user");
        Assert.AreEqual(0, Volatile.Read(ref cancellations));
        var result = await Stop(client, parents.Tokens[parent], child, "wrong direction").WaitAsync(Wait);
        Assert.AreEqual("held", (string?)result?["status"]); Assert.AreEqual(true, (bool?)result?["turnRunning"]);
        Assert.AreEqual(true, (bool?)result?["cancelRequested"]); Assert.AreEqual(true, (bool?)result?["holdPersisted"]);
        await cancelled.Task.WaitAsync(Wait);
        var hold = service.Store.Get(child)!.Hold!;
        Assert.AreEqual("parent", hold.Owner); Assert.AreEqual(parent, hold.Parent); Assert.AreEqual("wrong direction", hold.Reason);
        var saved = new SessionStore(Path.Combine(directory, "sessions.json")).Get(child)!.Hold!;
        Assert.AreEqual(parent, saved.Parent); Assert.AreEqual(hold.Since, saved.Since); Assert.AreEqual(hold.Sequence, saved.Sequence);
        var after = service.Store.FindSpawnAssignment(assignmentId, parent)!;
        Assert.AreEqual((string?)before["status"], (string?)after["status"]);
        Assert.AreEqual((string?)before["generation"], (string?)after["generation"]);
        await service.AcceptMailboxAsync(parent, child, "queued after stop", "parent-held-mail", false, CancellationToken.None);
        await Task.Delay(250);
        lock (childAgent.Prompts) Assert.IsFalse(childAgent.Prompts.Any(p => p.Text.Contains("queued after stop")));
        Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("parent-held-mail")?["delivered"]);
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = child });
        await LinkHarness.Until(() => service.Store.Get(child)?.Hold?.Owner == "user", "user hold replaces parent hold").WaitAsync(Wait);
        await LinkHarness.Until(() => Volatile.Read(ref cancellations) >= 2, "user cancellation forwarded").WaitAsync(Wait);
        var userHold = service.Store.Get(child)!.Hold!;
        var priorCancels = Volatile.Read(ref cancellations);
        var blocked = await Stop(client, parents.Tokens[parent], child, "another reason");
        Assert.AreEqual("held_by_user", (string?)blocked?["status"]); Assert.AreEqual(false, (bool?)blocked?["cancelRequested"]);
        Assert.AreEqual(userHold.Since, service.Store.Get(child)!.Hold!.Since);
        Assert.AreEqual("user", service.Store.Get(child)!.Hold!.Owner);
        await Task.Delay(100); Assert.AreEqual(priorCancels, Volatile.Read(ref cancellations));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task IdleParentHoldSurvivesServiceRestartAndKeepsMailPending()
    {
        var directory = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        var service = Create(directory, agent.Adapter); var client = await TestClient.ConnectAsync(service);
        try
        {
            var parent = await New(client, "kimi"); var child = await New(client, "kimi");
            service.Store.Update(parent, "kimi", r => r.Draft = false, durable: true);
            service.Store.Update(child, "kimi", r => { r.Draft = false; r.ParentSessionId = parent; }, durable: true);
            var result = await Stop(client, agent.Tokens[parent], child);
            Assert.AreEqual("held", (string?)result?["status"]); Assert.AreEqual(false, (bool?)result?["turnRunning"]);
            Assert.AreEqual(false, (bool?)result?["cancelRequested"]);
            await service.AcceptMailboxAsync(parent, child, "held after restart", "restart-parent-hold", false, CancellationToken.None);
            await client.DisposeAsync(); await service.DisposeAsync();
            service = Create(directory, agent.Adapter); client = await TestClient.ConnectAsync(service);
            Assert.AreEqual("parent", service.Store.Get(child)?.Hold?.Owner); Assert.AreEqual(parent, service.Store.Get(child)?.Hold?.Parent);
            await Task.Delay(300);
            Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("restart-parent-hold")?["delivered"]);
            lock (agent.Prompts) Assert.IsFalse(agent.Prompts.Any(p => p.Text.Contains("held after restart")));
        }
        finally { await client.DisposeAsync(); await service.DisposeAsync(); }
    }

    [TestMethod]
    public void ParentCancellationHasReportOrigin()
    {
        Assert.AreEqual("cancelled", ReportTerminalOutcome.Normalize("cancelled:parent"));
        Assert.AreEqual("parent", ReportTerminalOutcome.CancelReason("cancelled:parent"));
    }
}
