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
        var saved = new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json"))).Get(child)!.Hold!;
        Assert.AreEqual(parent, saved.Parent); Assert.AreEqual(hold.Since, saved.Since); Assert.AreEqual(hold.Sequence, saved.Sequence);
        var after = service.Store.FindSpawnAssignment(assignmentId, parent)!;
        Assert.AreEqual((string?)before["status"], (string?)after["status"]);
        Assert.AreEqual((string?)before["generation"], (string?)after["generation"]);
        var heldReceipt = await service.AcceptMailboxAsync(stranger, child, "queued after stop", "parent-held-mail", false, CancellationToken.None);
        Assert.AreEqual("held", (string?)heldReceipt?["status"]);
        Assert.AreEqual("parent", (string?)heldReceipt?["heldBy"]);
        Assert.AreEqual(child, (string?)heldReceipt?["session_id"]);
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
            await service.AcceptMailboxAsync("outside:test", child, "held after restart", "restart-parent-hold", false, CancellationToken.None);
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

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ClientPromptLiftsParentHoldWithoutServiceLine()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        await Stop(client, agent.Tokens[parent], child, "wrong direction");
        service.Store.Update(child, "kimi", r => r.PendingStopLine = "stale stop line", durable: true);
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(child)?.Hold);
        Assert.IsNull(service.Store.Get(child)?.PendingStopLine);
        var journal = service.Feed(child).Journal.ReadAll().OfType<JsonObject>().ToArray();
        Assert.IsFalse(journal.Any(row => row.ToJsonString().Contains("Your previous turn was stopped by your parent session", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ClientPromptClearsPendingStopLineWithoutHold()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => r.PendingStopLine = "stale stop line", durable: true);
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child, Prompt = [new TextContent { Text = "user is driving" }] }).WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(child)?.PendingStopLine);
        lock (agent.Prompts) Assert.IsFalse(agent.Prompts.Any(p => p.Text.Contains("stale stop line")));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentMessageLiftsHoldAndFirstQueuedTurnStartsWithServiceLine()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var peer = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        await Stop(client, agent.Tokens[parent], child, "wrong direction");
        var held = await service.AcceptMailboxAsync(peer, child, "peer text", "peer-held", false, CancellationToken.None);
        Assert.AreEqual("held", (string?)held?["status"]); Assert.AreEqual("parent", (string?)held?["heldBy"]);
        var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject {
            ["sessionId"] = child, ["text"] = "parent text",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent], [GorynychProtocol.MetaMessageRequestId] = "parent-release" } });
        Assert.AreEqual("accepted", (string?)result?["status"]);
        await LinkHarness.Until(() => { lock (agent.Prompts) return agent.Prompts.Any(p => p.SessionId == child && p.Text.Contains("parent text")); }, "parent message delivered").WaitAsync(Wait);
        lock (agent.Prompts)
        {
            var first = agent.Prompts.First(p => p.SessionId == child).Text;
            StringAssert.StartsWith(first, $"[Your previous turn was stopped by your parent session {parent}: wrong direction]");
            StringAssert.Contains(first, "peer text");
        }
        Assert.IsNull(service.Store.Get(child)?.Hold);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("parent")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FullAccessParentMailRespectsHold(string owner)
    {
        var agent = new LifecycleAgent("kimi", canDelete: true) { ReportsModes = true };
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => { r.ParentSessionId = parent; r.Draft = false; }, durable: true);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = child, ["configId"] = "mode", ["value"] = "full" });
        if (owner == "parent") await Stop(client, agent.Tokens[parent], child);
        else await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = child });
        await LinkHarness.Until(() => service.Store.Get(child)?.Hold?.Owner == owner, "child held").WaitAsync(Wait);

        var receipt = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
        {
            ["sessionId"] = child, ["text"] = "next item",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent],
                [GorynychProtocol.MetaMessageRequestId] = "held-parent-mail" },
        }).WaitAsync(Wait);
        if (owner == "user")
        {
            Assert.AreEqual("held", (string?)receipt?["status"]);
            Assert.AreEqual("user", service.Store.Get(child)?.Hold?.Owner);
            Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find("held-parent-mail")!["delivered"]);
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = child, Prompt = [new TextContent { Text = "continue" }] }).WaitAsync(Wait);
        }
        else Assert.AreEqual("accepted", (string?)receipt?["status"]);

        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("held-parent-mail")?["delivered"] == true,
            "released parent mail delivered").WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(child)?.Hold);
        Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find("held-parent-mail")!["approvedFullAccess"]);
        lock (client.Approvals)
            Assert.IsFalse(client.Approvals.Any(a => a.ToolCall.ToolCallId.StartsWith("gorynych-confirm-", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DelegateTaskDoesNotLiftParentHold()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        await Stop(client, agent.Tokens[parent], child);
        var receipt = await LegacyDelegationFixture.AcceptAsync(service, new JsonObject {
            ["sessionId"] = child, ["text"] = "delegated work",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent], [GorynychProtocol.MetaMessageRequestId] = "held-delegation" } });
        Assert.AreEqual("held", (string?)receipt?["status"]); Assert.AreEqual("parent", (string?)receipt?["heldBy"]);
        Assert.AreEqual("parent", service.Store.Get(child)?.Hold?.Owner);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FailedHoldClearWriteStillWakesAcceptedMessage()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => { r.Draft = false; r.ParentSessionId = parent; }, durable: true);
        await Stop(client, agent.Tokens[parent], child);
        var write = service.Store.BeforeWriteForTests;
        service.Store.BeforeWriteForTests = _ => throw new IOException("injected hold write failure");
        try
        {
            var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject {
                ["sessionId"] = child, ["text"] = "resume despite failure",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent], [GorynychProtocol.MetaMessageRequestId] = "failed-hold-write" } });
            Assert.AreEqual("accepted", (string?)result?["status"]);
            await LinkHarness.Until(() => { lock (agent.Prompts) return agent.Prompts.Any(p => p.SessionId == child && p.Text.Contains("resume despite failure")); }, "accepted message delivered").WaitAsync(Wait);
        }
        finally { service.Store.BeforeWriteForTests = write; }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task NewParentSendLiftsRestoredHoldAfterEarlierReleaseWasDelivered()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(TestDirs.New(), agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        await Stop(client, agent.Tokens[parent], child, "restored");
        var oldHold = service.Store.Get(child)!.Hold!;
        Task<JsonNode?> Send(string id) => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject {
            ["sessionId"] = child, ["text"] = id, ["_meta"] = new JsonObject {
                [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent], [GorynychProtocol.MetaMessageRequestId] = id } });
        await Send("first-release");
        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("first-release")?["delivered"] == true, "first release delivered").WaitAsync(Wait);
        service.Store.Update(child, "kimi", r => { r.Hold = oldHold; r.PendingStopLine = null; }, durable: true);
        var result = await Send("second-release");
        Assert.AreEqual("accepted", (string?)result?["status"]); Assert.AreEqual("queue", (string?)result?["delivery"]);
        Assert.IsNull(service.Store.Get(child)?.Hold);
        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("second-release")?["delivered"] == true, "second release delivered").WaitAsync(Wait);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RestartRecoversAcceptedParentMessageBeforeHoldWasCleared()
    {
        var directory = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        var service = Create(directory, agent.Adapter); var client = await TestClient.ConnectAsync(service);
        try
        {
            var parent = await New(client, "kimi"); var child = await New(client, "kimi");
            service.Store.Update(parent, "kimi", r => r.Draft = false, durable: true);
            service.Store.Update(child, "kimi", r => { r.Draft = false; r.ParentSessionId = parent; }, durable: true);
            await Stop(client, agent.Tokens[parent], child, "recover");
            var line = $"[Your previous turn was stopped by your parent session {parent}: recover]";
            service.ReplyMailbox.Accept("recovery-release", parent, child, "resume after crash", parentMessage: true, delivery: "steer");
            await client.DisposeAsync(); await service.DisposeAsync();
            service = Create(directory, agent.Adapter); client = await TestClient.ConnectAsync(service);
            await LinkHarness.Until(() => { lock (agent.Prompts) return agent.Prompts.Any(p => p.SessionId == child && p.Text.Contains("resume after crash")); }, "recovered parent release").WaitAsync(Wait);
            Assert.IsNull(service.Store.Get(child)?.Hold);
            lock (agent.Prompts) StringAssert.StartsWith(agent.Prompts.First(p => p.SessionId == child).Text, line);
        }
        finally { await client.DisposeAsync(); await service.DisposeAsync(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task StopLineSurvivesRestartAfterLiftBeforeDelivery()
    {
        var directory = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        var service = Create(directory, agent.Adapter); var client = await TestClient.ConnectAsync(service);
        try
        {
            var parent = await New(client, "kimi"); var child = await New(client, "kimi");
            service.Store.Update(parent, "kimi", r => r.Draft = false, durable: true);
            service.Store.Update(child, "kimi", r => { r.Draft = false; r.ParentSessionId = parent; }, durable: true);
            await Stop(client, agent.Tokens[parent], child);
            var line = $"[Your previous turn was stopped by your parent session {parent}]";
            service.ReplyMailbox.Accept("restart-release", parent, child, "after restart", parentMessage: true, delivery: "steer");
            service.Store.Update(child, "kimi", r => { r.Hold = null; r.PendingStopLine = line; }, durable: true);
            await client.DisposeAsync(); await service.DisposeAsync();
            service = Create(directory, agent.Adapter); client = await TestClient.ConnectAsync(service);
            await LinkHarness.Until(() => { lock (agent.Prompts) return agent.Prompts.Any(p => p.SessionId == child && p.Text.Contains("after restart")); }, "restart delivery").WaitAsync(Wait);
            lock (agent.Prompts) StringAssert.StartsWith(agent.Prompts.First(p => p.SessionId == child).Text, line);
        }
        finally { await client.DisposeAsync(); await service.DisposeAsync(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task StopLineIsClearedDurablyBeforeAgentReceivesIt()
    {
        var directory = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = Create(directory, agent.Adapter);
        await using var client = await TestClient.ConnectAsync(service);
        var parent = await New(client, "kimi"); var child = await New(client, "kimi");
        service.Store.Update(child, "kimi", r => { r.Draft = false; r.ParentSessionId = parent; }, durable: true);
        await Stop(client, agent.Tokens[parent], child);
        var persisted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.DuringPrompt = (_, _) => { persisted.TrySetResult(new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json"))).Get(child)?.PendingStopLine); return Task.CompletedTask; };
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject {
            ["sessionId"] = child, ["text"] = "resume", ["_meta"] = new JsonObject {
                [GorynychProtocol.MetaPeerToken] = agent.Tokens[parent], [GorynychProtocol.MetaMessageRequestId] = "durable-clear" } });
        Assert.IsNull(await persisted.Task.WaitAsync(Wait));
        lock (agent.Prompts) StringAssert.StartsWith(agent.Prompts.First(p => p.SessionId == child).Text, "[Your previous turn was stopped by your parent session ");
    }
}
