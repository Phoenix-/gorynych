using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamV2HoldMailboxTests
{
    sealed class Projected(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) => UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RefusalStorageFailureDoesNotBlockHostReader()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var native = new ScriptedAdapter("claude-acp", async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") cancelled.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = Interlocked.Increment(ref sessions) == 1 ? "target" : "other" };
                case "session/prompt":
                    if ((string?)req.Params?["sessionId"] == "other")
                    {
                        req.AfterResult(async () =>
                        {
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "other", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "other", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn" } });
                        });
                        return new JsonObject { ["messageId"] = Guid.NewGuid().ToString("D") };
                    }
                    entered.TrySetResult(); await cancelled.Task.WaitAsync(ct);
                    throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" } });
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" } });
        Assert.AreSame(service.Agents["claude-acp"].RouteOf("target")!.Rpc, service.Agents["claude-acp"].RouteOf("other")!.Rpc);
        await service.AcceptMailboxAsync("outside:test", "target", "mail", "mail-fault", false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var writer = service.ReplyMailbox.WriteFile;
        service.ReplyMailbox.WriteFile = (_, _) => { failedWrite.TrySetResult(); throw new IOException("injected mailbox failure"); };
        try
        {
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "target" });
            await failedWrite.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var answer = await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = "other", Prompt = [new TextContent { Text = "other session" }] }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(StopReason.EndTurn, answer.StopReason);
        }
        finally { service.ReplyMailbox.WriteFile = writer; }
        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("mail-fault")?["started"] != true, "refusal recovered after storage returned").WaitAsync(TimeSpan.FromSeconds(15));
    }

    [TestMethod]
    public void CorrelatedRefusalReleasesWholeBatchAndIsIdempotent()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json"); var mailbox = new MailboxStore(path);
        mailbox.Accept("one", "sender", "target", "first", delegation: true);
        mailbox.Accept("two", "sender", "target", "second", expectReply: true);
        var batch = mailbox.ReadManagedQueue("target", 10);
        Assert.IsTrue(mailbox.TryStartCoordinatorBatch(batch, attemptPrompt: "prompt-1"));
        Assert.IsFalse(mailbox.ReleaseV2Uninserted("target", "other", "one"));
        Assert.IsFalse(mailbox.ReleaseV2Uninserted("target", "prompt-1", "foreign"));
        Assert.IsTrue(mailbox.ReleaseV2Uninserted("target", "prompt-1", "one"));
        Assert.IsFalse(mailbox.ReleaseV2Uninserted("target", "prompt-1", "one"));
        var recovered = new MailboxStore(path);
        var rows = recovered.ReadManagedQueue("target", 10);
        CollectionAssert.AreEqual(new[] { "one", "two" }, rows.Select(r => (string)r["id"]!).ToArray());
        Assert.IsTrue(rows.All(r => (bool?)r["started"] != true && (bool?)r["delivered"] != true && (long?)r["notInsertedAttempts"] == 1));
        Assert.AreEqual("queued", (string?)recovered.FindAssignment("one", "sender")?["delivery"]);
        Assert.AreEqual("queued", (string?)recovered.ListReplyWaits("sender", 0, 10)["items"]![0]!["requestDelivery"]);
    }

    [TestMethod]
    public void CorrelatedRefusalReleasesPeerTurnClaim()
    {
        var mailbox = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"));
        var item = mailbox.Accept("one", "sender", "target", "first");
        var peer = new PeerTurnIdentity("one", (long)item["sequence"]!, "sender", "target", "prompt-1");
        Assert.IsTrue(mailbox.TryMarkStarted("one", "target", (long)item["sequence"]!, peer, onlyUnstarted: true, attemptPrompt: "prompt-1"));
        Assert.IsTrue(mailbox.ReleaseV2Uninserted("target", "prompt-1", "one"));
        var row = mailbox.Find("one")!;
        Assert.IsNull(row["peerTurn"]); Assert.AreNotEqual(true, (bool?)row["started"]);
    }

    [TestMethod]
    public void RefusedClaimAndNoticeCommitTogetherAcrossRestart()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var mailbox = new MailboxStore(path);
        mailbox.Accept("claimed", "outside:one", "target", "first");
        mailbox.Accept("waiting", "outside:one", "target", "second");
        mailbox.Accept("other", "outside:two", "target", "third");
        var hold = new SessionHold { Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = mailbox.LastSequence };
        Assert.IsTrue(mailbox.TryMarkStarted("claimed", "target", attemptPrompt: "prompt"));
        Assert.IsTrue(mailbox.TryMarkStarted("other", "target", attemptPrompt: "prompt"));
        mailbox.EnqueueHoldNotices("target", hold);
        mailbox = new MailboxStore(path);
        Assert.IsTrue(mailbox.ReleaseV2Uninserted("target", "prompt", "claimed", hold, out var notified));
        CollectionAssert.AreEqual(new[] { "outside:two" }, notified);
        mailbox = new MailboxStore(path);
        Assert.AreNotEqual(true, (bool?)mailbox.Find("claimed")?["started"]);
        Assert.AreNotEqual(true, (bool?)mailbox.Find("other")?["started"]);
        Assert.AreEqual(1, mailbox.Read("outside:one", 0, 10).Count(e => (string?)e["sender"] == "service"));
        Assert.AreEqual(1, mailbox.Read("outside:two", 0, 10).Count(e => (string?)e["sender"] == "service"));
        Assert.IsFalse(mailbox.ReleaseV2Uninserted("target", "prompt", "claimed", hold, out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RefusedClaimNotifiesSenderOncePerHold(bool alreadyWaiting)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refuse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new ScriptedAdapter("claude-acp", async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") cancelled.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = "target" };
                case "session/prompt":
                    entered.TrySetResult(); await cancelled.Task.WaitAsync(ct); await refuse.Task.WaitAsync(ct);
                    throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" } });
        await service.AcceptMailboxAsync("outside:test", "target", "claimed", "claimed-before-stop", false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (alreadyWaiting) service.ReplyMailbox.Accept("also-waiting", "outside:test", "target", "waiting");
        try
        {
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "target" });
            await LinkHarness.Until(() => service.Store.Get("target")?.Hold is not null, "hold saved").WaitAsync(TimeSpan.FromSeconds(15));
            if (alreadyWaiting)
                await LinkHarness.Until(() => service.ReplyMailbox.Read("outside:test", 0, 20).Count(e => (string?)e["sender"] == "service") == 1, "initial notice").WaitAsync(TimeSpan.FromSeconds(15));
            refuse.TrySetResult();
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("claimed-before-stop")?["started"] != true, "claim released").WaitAsync(TimeSpan.FromSeconds(15));
            await LinkHarness.Until(() => service.ReplyMailbox.Read("outside:test", 0, 20).Count(e => (string?)e["sender"] == "service") == 1, "one notice").WaitAsync(TimeSpan.FromSeconds(15));
            await Task.Delay(150);
            Assert.AreEqual(1, service.ReplyMailbox.Read("outside:test", 0, 20).Count(e => (string?)e["sender"] == "service"));
        }
        finally { refuse.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedUninsertedRefusalSurvivesConductorRestart(bool reportToParent)
    {
        const string name = "claude-acp"; var directory = TestDirs.New();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var native = new ScriptedAdapter(name, async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") cancelled.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = "target" };
                case "session/resume":
                    await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" } });
                    return new JsonObject();
                case "session/prompt":
                    var text = (string?)req.Params?["prompt"]?[0]?["text"] ?? "";
                    if (text.Contains("restart mail") && Interlocked.Increment(ref attempts) == 1)
                    {
                        entered.TrySetResult(); await cancelled.Task.WaitAsync(ct); await release.Task.WaitAsync(ct);
                        throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                    }
                    req.AfterResult(async () =>
                    {
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn" } });
                    });
                    return new JsonObject { ["messageId"] = Guid.NewGuid().ToString("D") };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        var service = hosts.Conductor(directory, adapter); hosts.Service = service;
        var client = await TestClient.ConnectAsync(service);
        try
        {
            await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
            if (reportToParent)
            {
                service.Store.Update("parent", name, r => { r.Cwd = Path.GetTempPath(); r.Draft = false; });
                service.Store.Update("target", name, r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
            }
            await service.AcceptMailboxAsync("outside:test", "target", "restart mail", "mail-restart", false, CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "target" });
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts); await client.DisposeAsync();
            release.TrySetResult();
            service = hosts.Conductor(directory, adapter); hosts.Service = service;
            client = await TestClient.ConnectAsync(service);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
                AcpJson.ToNode(new LoadSessionRequest { SessionId = "target", Cwd = Path.GetTempPath(), McpServers = [] })).WaitAsync(TimeSpan.FromSeconds(15));
            try { await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("mail-restart")?["started"] != true, "retained refusal replayed").WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { Assert.Fail($"row: {service.ReplyMailbox.Find("mail-restart")}; host: {string.Join(" | ", hosts.Said)}; journal: {string.Join(" | ", HostTests.Journal(service, "target").Select(x => x.ToJsonString()))}"); }
            Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("mail-restart")?["delivered"]);
            if (reportToParent)
                Assert.AreEqual(0, service.ReportStorage.Inventory(null, 100).Items.Count(r => r.Identity.Child == "target"), "an uninserted attempt leaves no child report");
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = "target", Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(TimeSpan.FromSeconds(15));
            await LinkHarness.Until(() => Volatile.Read(ref attempts) == 2, "mail delivered after resume").WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { release.TrySetResult(); await client.DisposeAsync(); await service.DisposeAsync(); }
    }

    [TestMethod]
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", false, true)]
    [DataRow("codex-acp", false, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CancelledHeldPromptIsRetriedOnlyWhenNotInserted(string name, bool inserted, bool reportToParent)
    {
        var seen = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var native = new ScriptedAdapter(name, async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") stopped.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = "target" };
                case "session/prompt":
                    var text = (string?)req.Params?["prompt"]?[0]?["text"] ?? "";
                    seen.Enqueue(text);
                    var id = Guid.NewGuid().ToString("D");
                    if (text.Contains("queued mail") && Interlocked.Increment(ref count) == 1)
                    {
                        if (!inserted)
                        {
                            entered.TrySetResult();
                            await stopped.Task.WaitAsync(ct);
                            throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                        }
                        req.AfterResult(async () =>
                        {
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                            entered.TrySetResult();
                            await stopped.Task.WaitAsync(ct);
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "cancelled" } });
                        });
                        return new JsonObject { ["messageId"] = id };
                    }
                    req.AfterResult(async () =>
                    {
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn" } });
                    });
                    return new JsonObject { ["messageId"] = id };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
        if (reportToParent)
        {
            service.Store.Update("parent", name, r => { r.Cwd = Path.GetTempPath(); r.Draft = false; });
            service.Store.Update("target", name, r => { r.ParentSessionId = "parent"; r.ReportToParent = true; });
        }
        await service.AcceptMailboxAsync("outside:test", "target", "queued mail", "mail-test", false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "target" });
        await LinkHarness.Until(() => service.Store.Get("target")?.Hold is not null, "held").WaitAsync(TimeSpan.FromSeconds(15));
        await LinkHarness.Until(() => service.Feed("target").TurnGate.CurrentCount == 1, "cancelled turn finished").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(inserted, (bool?)service.ReplyMailbox.Find("mail-test")?["delivered"] == true);
        if (!inserted && reportToParent)
            Assert.AreEqual(0, service.ReportStorage.Inventory(null, 100).Items.Count(r => r.Identity.Child == "target"), "an uninserted attempt leaves no child report reservation");
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = "target", Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(TimeSpan.FromSeconds(15));
        if (!inserted) await LinkHarness.Until(() => seen.Count(t => t.Contains("queued mail")) == 2, "mail retried").WaitAsync(TimeSpan.FromSeconds(15));
        else await Task.Delay(200);
        Assert.AreEqual(inserted ? 1 : 2, seen.Count(t => t.Contains("queued mail")));
        var mailRows = service.Feed("target").Journal.ReadAll().OfType<JsonObject>()
            .Where(row => (string?)row["_meta"]?[GorynychProtocol.MetaMailboxMessage] == "mail-test" && (string?)row["sessionUpdate"] == "user_message_chunk").ToArray();
        Assert.AreEqual(1, mailRows.Length, "a refused insertion is not journaled a second time");
        Assert.AreEqual("mailbox-mail-test", (string?)mailRows[0]["messageId"]);
    }
}
