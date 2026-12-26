using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// The conductor's shared ACP v1 steering extension (docs/steering.md): capability, validation,
/// forwarding, journaling, the legacy idle fallback and uncertain outcomes. Adapter-specific
/// behaviour is in ClaudeHeadlessTests and CodexAdapterTests.
/// </summary>
[TestClass]
public sealed class SteeringTests
{
    static JsonNode? NewSession(string id) => AcpJson.ToNode(new NewSessionResponse { SessionId = id, Meta = null });

    static JsonNode? Init(bool steering = true) => ScriptedAgent.Init(steering: steering);

    static Task<JsonNode?> Steer(TestClient client, string sessionId, string text, bool promptRequired = true, string? promptId = null,
        JsonNode? content = null)
    {
        var meta = new JsonObject();
        if (promptRequired) meta[GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = "promptRequired" };
        if (promptId is not null) meta[GorynychProtocol.MetaPromptId] = promptId;
        return client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = content ?? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["_meta"] = meta,
        });
    }

    static Task<PromptResponse> Prompt(TestClient client, string sessionId, string text) =>
        client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] });

    static async Task<string> NewAsync(TestClient client, string agent = "a")
    {
        var response = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } });
        return response.SessionId;
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMailWaitsForReplayCoverage(bool step, bool evict, bool loseReply)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        var adapter = new ScriptedAdapter("codex", async (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("window");
                case AcpMethods.Agent.SessionPrompt:
                    if (Interlocked.Increment(ref prompts) > 1)
                    {
                        retry.TrySetResult((string?)request.Params?["prompt"]?[0]?["text"]);
                        return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                    }
                    await agent.Update("window", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "before" } });
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    if (step) await agent.Update("window", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "inside" } });
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter);
        if (evict) hosts.BufferBytes = 1; // Only the latest numbered frame survives.
        var data = TestDirs.New();
        var conductor = hosts.Conductor(data, adapter);
        Conductor? next = null;
        hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client, "codex");
        var wait = TimeSpan.FromSeconds(10);
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = session, Prompt = [new TextContent { Text = "work" }],
                Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = "outer" } });
        try
        {
            await started.Task.WaitAsync(wait);
            var running = hosts["codex"];
            var original = hosts.WireOf(running);
            await conductor.AcceptMailboxAsync("outside:sender", session, "correction", "letter", false,
                CancellationToken.None, requestedDelivery: "steer");
            var mailbox = conductor.ReplyMailbox;
            await LinkHarness.Until(() => (bool?)mailbox.Find("letter")?["readCheck"]?["awaitingResponse"] == false,
                "confirmed insertion").WaitAsync(wait);
            var replay = new System.Collections.Concurrent.ConcurrentQueue<string>();
            hosts.HoldBack = line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return false;
                var frame = JsonNode.Parse(line);
                if (frame?["method"] is JsonValue method) replay.Enqueue((string)method!);
                return frame?["result"] is JsonObject result && result.ContainsKey("trimmed");
            };
            hosts.ConnectGate = reconnect;
            await HostTests.RestartAsync(conductor);
            await HostTests.GoneAsync(conductor, null, hosts);
            release.TrySetResult();
            await LinkHarness.Until(() => running.Host.Report()["turns"] is JsonArray { Count: 0 },
                "terminal while disconnected").WaitAsync(wait);
            next = HostTests.Next(data, hosts, null, adapter);
            reconnect.SetResult();
            try
            {
                await LinkHarness.Until(() => hosts.WireOf(running) != original &&
                    replay.Contains(GorynychProtocol.MethodTurnEnded), "replayed terminal").WaitAsync(wait);
            }
            catch (TimeoutException) { Assert.Fail(hosts.Log() + string.Join(",", replay)); }
            Assert.AreEqual(1, hosts.Launches);
            Assert.AreEqual(step && !evict, replay.Contains(AcpMethods.Client.SessionUpdate));
            await LinkHarness.Until(() => next.Feed(session).HasEndMark("outer"), "terminal before replay reply").WaitAsync(wait);
            Assert.IsNotNull(next.ReplyMailbox.Find("letter")?["readCheck"]?["replayPending"]);
            Assert.IsFalse(retry.Task.IsCompleted);
            if (loseReply) hosts.WireOf(running).Break();
            else await hosts.LetGoAsync();
            await LinkHarness.Until(() => next.ReplyMailbox.Find("letter")?["steerReadResult"] != null,
                "settlement").WaitAsync(wait);
            Assert.AreEqual(evict || loseReply ? "unknown" : step ? "step" : "noStep",
                (string?)next.ReplyMailbox.Find("letter")!["steerReadResult"], hosts.Log());
            if (!step && !evict && !loseReply)
            {
                var body = await retry.Task.WaitAsync(wait);
                StringAssert.Contains(body, "Unread message inserted in the previous turn");
                StringAssert.Contains(body, "correction");
            }
            if (evict) await LinkHarness.Until(() => next.Feed(session).Journal.Trimmed, "trim reported").WaitAsync(wait);
            Assert.AreEqual(step || evict || loseReply ? 1 : 2, prompts);
        }
        finally
        {
            reconnect.TrySetResult();
            release.TrySetResult();
            if (next != null) await next.DisposeAsync();
            else if (!conductor.ShutdownRequested.IsCancellationRequested) await conductor.DisposeAsync();
            await hosts.KillAsync("codex");
            await client.Rpc.DisposeAsync();
            try { await prompt.WaitAsync(wait); } catch (Exception e) when (e is IOException or JsonRpcException or OperationCanceledException) { }
        }
    }

    static string? Outcome(JsonNode? result) => (string?)result?["outcome"];

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReadCheckSaveFailureDoesNotHoldTheTurnGate()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("claude", async (_, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("save-fault");
                case AcpMethods.Agent.SessionPrompt:
                    started.TrySetResult(); await release.Task.WaitAsync(ct);
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client, "claude");
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sid, Prompt = [new TextContent { Text = "work" }],
                Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = "save-fault-turn" } });
        var write = conductor.ReplyMailbox.SqliteForTests.BeforeCommitForTests;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await conductor.AcceptMailboxAsync("outside:sender", sid, "correction", "save-fault-mail", false, CancellationToken.None, requestedDelivery: "steer");
            await LinkHarness.Until(() => (bool?)conductor.ReplyMailbox.Find("save-fault-mail")?["readCheck"]?["awaitingResponse"] == false,
                "steer confirmed").WaitAsync(TimeSpan.FromSeconds(10));
            conductor.ReplyMailbox.SqliteForTests.BeforeCommitForTests = () => throw new IOException("injected settlement failure");
            release.TrySetResult(); await prompt.WaitAsync(TimeSpan.FromSeconds(10));
            await LinkHarness.Until(() => conductor.Feed(sid).TurnGate.CurrentCount == 1, "turn gate released").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsNotNull(conductor.ReplyMailbox.Find("save-fault-mail")?["readCheck"]);
        }
        finally { conductor.ReplyMailbox.SqliteForTests.BeforeCommitForTests = write; release.TrySetResult(); }
    }

    [TestMethod]
    public void ReportSenderUsesMachinePeerLabel()
    {
        var method = typeof(Conductor).GetMethod("ReportMailboxSender", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var item = new JsonObject { ["sender"] = "outside:private-token", ["machineOrigin"] = new JsonObject { ["sessionId"] = "remote" } };
        Assert.AreEqual("machine_peer", (string?)method.Invoke(null, [item]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostLossEndClearsReadCheckWithoutReplay(bool awaitingResponse)
    {
        var adapter = new ScriptedAdapter("a", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        var mailbox = conductor.ReplyMailbox;
        mailbox.Accept("host-loss", "alice", "session", "text", delivery: "steer");
        var batch = mailbox.SteerCandidates("session");
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        mailbox.MarkSteerBatchDelivered(batch, "session", new("turn", "host", "1", awaitingResponse));
        var method = typeof(Conductor).GetMethod("MarkPromptEndAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(conductor, [conductor.Feed("session"), "turn", null, new IOException("host lost"), null])!;
        Assert.AreEqual(0, mailbox.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, mailbox.Read("session", 0, 10, pendingOnly: true).Count);
    }

    [TestMethod]
    public async Task HostLossWhileSteeringEventuallySettlesReadCheck()
    {
        var adapter = new ScriptedAdapter("a", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        var feed = conductor.Feed("session"); var mailbox = conductor.ReplyMailbox;
        mailbox.Accept("host-loss-in-flight", "alice", "session", "text", delivery: "steer");
        var batch = mailbox.SteerCandidates("session");
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        mailbox.MarkSteerBatchDelivered(batch, "session", new("turn", "host", "1", true));
        var steering = feed.BeginSteering();
        var method = typeof(Conductor).GetMethod("MarkPromptEndAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        try
        {
            await (Task)method.Invoke(conductor, [feed, "turn", null, new IOException("host lost"), null])!;
            Assert.AreEqual(1, mailbox.PendingSteerReadChecks().Count);
        }
        finally { steering.Dispose(); }
        await LinkHarness.Until(() => mailbox.PendingSteerReadChecks().Count == 0, "host loss read check").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, mailbox.Read("session", 0, 10, pendingOnly: true).Count);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReplayedMailboxAcceptanceStaysUncertainAndOutOfReport()
    {
        ScriptedAdapter Adapter() => new("claude", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("replay-session")),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
        var data = TestDirs.New(); string sid, report;
        await using (var first = TestDirs.Conductor(data, Adapter()))
        await using (var client = await TestClient.ConnectAsync(first))
        {
            sid = await NewAsync(client, "claude");
            first.Feed(sid).Journal.Append(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "replay-turn" } });
            report = first.ReportStorage.Reserve(new ReportIdentity("replay-turn-key", sid, "parent", ReportCause.User, "replay-turn", HostId: "host")).ReportId;
            first.ReplyMailbox.Accept("mail-id", "outside:replay-secret", sid, "text", delivery: "steer");
            var batch = first.ReplyMailbox.SteerCandidates(sid);
            Assert.IsTrue(first.ReplyMailbox.ClaimSteerBatch(batch));
        }
        await using var conductor = TestDirs.Conductor(data, Adapter());
        await LinkHarness.Until(() => (bool?)conductor.ReplyMailbox.Find("mail-id")?["delivered"] == true, "uncertain restarted handoff").WaitAsync(TimeSpan.FromSeconds(10));
        var record = new JsonObject { ["sessionId"] = sid, ["messageId"] = "mailbox-mail-id",
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "text" }),
            ["mailboxMeta"] = new JsonObject { [GorynychProtocol.MetaMailboxMessage] = "mail-id", [GorynychProtocol.MetaSender] = "outside_agent" },
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = "host/5" } };
        var host = conductor.Agents["claude"];
        await conductor.OnAgentNotificationAsync(host, GorynychProtocol.MethodSteerAccepted, record);
        await conductor.OnAgentNotificationAsync(host, GorynychProtocol.MethodSteerAccepted, record);
        using (var capture = conductor.ReportStorage.OpenCapture(report))
        { capture.Append("done"); capture.Seal("ended"); conductor.ReportStorage.Commit(report, capture); }
        Assert.IsNull(conductor.ReportStorage.Read(report, "parent").SteeredMessages);
        Assert.AreEqual(1, conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().Count(row => (string?)row["messageId"] == "mailbox-mail-id"));
        Assert.IsNull(conductor.ReplyMailbox.Find("mail-id")!["readCheck"]);
        Assert.AreEqual(0, conductor.ReplyMailbox.Read(sid, 0, 10, pendingOnly: true).Count);
        var notices = conductor.ReplyMailbox.Read("outside:replay-secret", 0, 10);
        Assert.AreEqual(1, notices.Count);
        StringAssert.Contains((string?)notices[0]["text"], "uncertain");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RestartClearsReadCheckWhenTurnCannotBeFound()
    {
        var data = TestDirs.New();
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(data, "mailbox.json")));
        mailbox.Accept("orphaned", "alice", "missing-session", "text", delivery: "steer");
        var batch = mailbox.SteerCandidates("missing-session");
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        mailbox.MarkSteerBatchDelivered(batch, "missing-session", new("missing-turn", "host", "1"));
        var adapter = new ScriptedAdapter("a", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = data, ServiceId = "read-check-recovery" }, [adapter]);
        Assert.AreEqual(0, conductor.ReplyMailbox.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, conductor.ReplyMailbox.Read("missing-session", 0, 10, pendingOnly: true).Count);
        Assert.AreEqual("unknown", (string?)conductor.ReplyMailbox.Find("orphaned")!["steerReadResult"]);
    }

    [TestMethod]
    [DataRow("match", "noStep")]
    [DataRow("legacy", "noStep")]
    [DataRow("differentMessage", "unknown")]
    [DataRow("differentSequence", "unknown")]
    [DataRow("responseOnly", "unknown")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RestartFindsUnreadSteerInFinishedJournal(string scenario, string expected)
    {
        var data = TestDirs.New(); var recipient = "missing-session";
        var journal = new SessionJournal(Path.Combine(data, "journal", SessionJournal.FileNameFor(recipient)), 100);
        var steered = new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["messageId"] = scenario == "differentMessage" ? "mailbox-other" : "mailbox-recovered", ["_meta"] = new JsonObject
        { [GorynychProtocol.MetaSteered] = true, [GorynychProtocol.MetaHostSeq] = "host/2" } };
        journal.AppendMany([new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "turn" } },
            steered, new JsonObject { ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject
            { [GorynychProtocol.MetaPromptId] = "turn", [GorynychProtocol.MetaAgentTurn] = "ended", [GorynychProtocol.MetaHostSeq] = "host/3" } }]);
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(scenario == "legacy" ? TestDirs.New() : data, "mailbox.json")));
        mailbox.Accept("recovered", "service", recipient, "text", delivery: "steer");
        var batch = mailbox.SteerCandidates(recipient);
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        var stamp = scenario switch { "differentSequence" => "host/1", "responseOnly" => null, _ => "host/2" };
        mailbox.MarkSteerBatchDelivered(batch, recipient, new("turn", "host",
            SessionJournal.FormatPosition(SessionJournal.PositionOf(steered)), HostSeq: stamp));
        if (scenario == "legacy")
        {
            var snapshot = mailbox.SnapshotForImport();
            snapshot["entries"]![0]!["readCheck"]!.AsObject().Remove("hostSeq");
            File.WriteAllText(Path.Combine(data, "mailbox.json"), snapshot.ToJsonString());
            MailboxStorage.Open(data); // The service entry point imports before constructing the conductor.
        }
        var adapter = new ScriptedAdapter("a", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = data, ServiceId = "read-check-ended" }, [adapter]);
        var recovered = conductor.ReplyMailbox.Find("recovered")!;
        Assert.IsNull(recovered["readCheck"]);
        Assert.AreEqual(expected, (string?)recovered["steerReadResult"]);
        Assert.AreEqual(expected == "noStep" ? "recovered" : null, (string?)recovered["unreadBatch"]);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RestartDoesNotReplaySteeredBatchWhoseResponseWasLost()
    {
        var data = TestDirs.New();
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(data, "mailbox.json")));
        mailbox.Accept("one", "outside:alice", "missing-session", "first", delivery: "queue");
        mailbox.Accept("two", "outside:alice", "missing-session", "second", delivery: "steer");
        var batch = mailbox.SteerCandidates("missing-session");
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        mailbox.MarkSteerBatchDelivered(batch, "missing-session", new("missing-turn", "host", "1", AwaitingResponse: true));
        var adapter = new ScriptedAdapter("a", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = data, ServiceId = "read-check-uncertain" }, [adapter]);
        Assert.AreEqual(0, conductor.ReplyMailbox.PendingSteerReadChecks().Count);
        Assert.AreEqual(0, conductor.ReplyMailbox.Read("missing-session", 0, 10, pendingOnly: true).Count);
        var notices = conductor.ReplyMailbox.Read("outside:alice", 0, 10);
        Assert.AreEqual(1, notices.Count);
        StringAssert.Contains((string?)notices[0]["text"], "uncertain");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_WithoutP7DoesNotRetryOrListMessages()
    {
        var ids = 0; var prompts = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("claude-acp", async (_, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("upstream-" + Interlocked.Increment(ref ids));
                case AcpMethods.Agent.SessionPrompt:
                    Interlocked.Increment(ref prompts); started.TrySetResult(); await release.Task.WaitAsync(ct);
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var parent = await NewAsync(client, "claude-acp"); var child = await NewAsync(client, "claude-acp");
        conductor.Store.Update(child, "claude-acp", r => { r.ParentSessionId = parent; r.ReportToParent = true; });
        conductor.Store.Update(parent, "claude-acp", r => r.Hold = new SessionHold());
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child, Prompt = [new TextContent { Text = "work" }] });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await conductor.AcceptMailboxAsync(parent, child, "correction", "upstream-mail", false, CancellationToken.None, requestedDelivery: "steer");
            await LinkHarness.Until(() => (bool?)conductor.ReplyMailbox.Find("upstream-mail")?["delivered"] == true, "upstream insertion").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsNull(conductor.ReplyMailbox.Find("upstream-mail")?["readCheck"]);
            release.TrySetResult(); await prompt.WaitAsync(TimeSpan.FromSeconds(10));
            var report = conductor.ReportStorage.List(child).Items.Single();
            Assert.IsNull(conductor.ReportStorage.Read(report.ReportId, parent).SteeredMessages);
            Assert.AreEqual(1, Volatile.Read(ref prompts));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow("claude", false, false)]
    [DataRow("claude", true, false)]
    [DataRow("codex", false, false)]
    [DataRow("codex", true, false)]
    [DataRow("claude", true, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_FastTurnEndWaitsForReportAdmission(string name, bool stepAfter, bool outside)
    {
        var ids = 0; var prompts = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? retryText = null; string? retryMessageId = null;
        using var continueCallback = new ManualResetEventSlim();
        var adapter = new ScriptedAdapter(name, async (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("fast-" + Interlocked.Increment(ref ids));
                case AcpMethods.Agent.SessionPrompt:
                    var number = Interlocked.Increment(ref prompts);
                    if (number == 2) { retryText = (string?)request.Params?["prompt"]?[0]?["text"]; retryMessageId = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaMessageId]; }
                    started.TrySetResult(); await release.Task.WaitAsync(ct);
                    if (number == 1 && stepAfter) await agent.Update((string)request.Params!["sessionId"]!, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "step" } });
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var parent = await NewAsync(client, name); var child = await NewAsync(client, name);
        conductor.Store.Update(child, name, r => { r.ParentSessionId = parent; r.ReportToParent = true; });
        conductor.Store.Update(parent, name, r => r.Hold = new SessionHold());
        conductor.BeforeSteerJournalCallbackForTests = () =>
        {
            release.TrySetResult(); inCallback.TrySetResult();
            if (!continueCallback.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("callback was not released");
        };
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child, Prompt = [new TextContent { Text = "work" }],
                Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = "fast-turn" } });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var sender = outside ? "outside:secret-bearer-address" : parent;
            await conductor.AcceptMailboxAsync(sender, child, "correction", "fast-mail", false, CancellationToken.None, requestedDelivery: "steer");
            await inCallback.Task.WaitAsync(TimeSpan.FromSeconds(10));
            continueCallback.Set();
            await prompt.WaitAsync(TimeSpan.FromSeconds(10));
            var report = conductor.ReportStorage.List(child).Items.Single(r => r.Identity.PromptId == "fast-turn");
            var page = conductor.ReportStorage.Read(report.ReportId, parent);
            Assert.AreEqual("fast-mail", page.SteeredMessages!.Single().MessageId);
            Assert.AreEqual(outside ? "outside_agent" : parent, page.SteeredMessages!.Single().Sender);
            if (outside)
            {
                Assert.IsFalse(conductor.ReportEnvelope(report.ReportId, parent).Contains(sender, StringComparison.Ordinal));
                Assert.IsFalse(string.Join("\n", conductor.Feed(child).Journal.ReadAll().Select(e => e.ToJsonString())).Contains(sender, StringComparison.Ordinal));
                var read = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodReadReport, new JsonObject
                { ["reportId"] = report.ReportId, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = conductor.Store.Get(parent)!.PeerToken } });
                Assert.IsFalse(read!.ToJsonString().Contains(sender, StringComparison.Ordinal));
            }
            await LinkHarness.Until(() => conductor.ReplyMailbox.PendingSteerReadChecks().Count == 0, "read check settled").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(stepAfter ? "step" : "noStep", (string?)conductor.ReplyMailbox.Find("fast-mail")!["steerReadResult"]);
            if (!stepAfter)
            {
                await LinkHarness.Until(() => retryText is not null, "unread mail turn").WaitAsync(TimeSpan.FromSeconds(10));
                StringAssert.Contains(retryText, "Unread message inserted in the previous turn");
                Assert.AreEqual("mailbox-fast-mail", retryMessageId);
            }
            else Assert.AreEqual(1, Volatile.Read(ref prompts));
            Assert.AreEqual(1, conductor.Feed(child).Journal.ReadAll().OfType<JsonObject>().Count(row => (string?)row["messageId"] == "mailbox-fast-mail" && (string?)row["sessionUpdate"] == "user_message_chunk"));
        }
        finally { continueCallback.Set(); release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReusedUnreadSteerIdDispatchesDistinctPromptAndReport()
    {
        const string reusedId = "reused-unread";
        const string headId = "queued-before-steer";
        var wait = TimeSpan.FromSeconds(10);
        var ids = 0;
        var turns = new Dictionary<string, (TaskCompletionSource Started, TaskCompletionSource Release)>(StringComparer.Ordinal);
        var replayPrompts = new System.Collections.Concurrent.ConcurrentQueue<(string Child, string? PromptId, string? MessageId, string? MailboxId, string Text)>();
        var adapter = new ScriptedAdapter("claude", async (_, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("reuse-" + Interlocked.Increment(ref ids));
                case AcpMethods.Agent.SessionPrompt:
                    var prompt = request.ParamsAs<PromptRequest>();
                    var text = ((TextContent)prompt.Prompt[0]).Text;
                    if (text == "work")
                    {
                        var turn = turns[prompt.SessionId];
                        turn.Started.TrySetResult();
                        await turn.Release.Task.WaitAsync(ct);
                    }
                    else replayPrompts.Enqueue((prompt.SessionId, (string?)prompt.Meta?[GorynychProtocol.MetaPromptId],
                        (string?)prompt.Meta?[GorynychProtocol.MetaMessageId], (string?)prompt.Meta?[GorynychProtocol.MetaMailboxMessage], text));
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });

        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var parent = await NewAsync(client, "claude");
        conductor.Store.Update(parent, "claude", r => r.Hold = new SessionHold());
        var firstChild = await NewAsync(client, "claude");
        var secondChild = await NewAsync(client, "claude");
        foreach (var child in new[] { firstChild, secondChild })
        {
            conductor.Store.Update(child, "claude", r => { r.ParentSessionId = parent; r.ReportToParent = true; });
            turns.Add(child, (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)));
        }
        var mailbox = conductor.ReplyMailbox;

        Task<JsonNode?> Send(string child, string id, string text, string delivery) =>
            client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
            {
                ["sessionId"] = child, ["text"] = text, ["delivery"] = delivery,
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = conductor.Store.Get(parent)!.PeerToken,
                    [GorynychProtocol.MetaMessageRequestId] = id },
            }).WaitAsync(wait);

        async Task<(long Sequence, ReportInfo Report)> ReplayAsync(string child, string correction, bool withQueuedHead)
        {
            var turn = turns[child];
            var initial = Prompt(client, child, "work");
            long sequence;
            try
            {
                await turn.Started.Task.WaitAsync(wait);
                if (withQueuedHead) await Send(child, headId, "earlier correction", "queue");
                Assert.AreEqual(reusedId, (string?)(await Send(child, reusedId, correction, "steer"))?["messageId"]);
                sequence = (long)mailbox.Find(withQueuedHead ? headId : reusedId)!["sequence"]!;
                await LinkHarness.Until(() => (bool?)mailbox.Find(reusedId)?["readCheck"]?["awaitingResponse"] == false,
                    "steer accepted before the initial turn ends").WaitAsync(wait);
            }
            finally
            {
                turn.Release.TrySetResult();
                await initial.WaitAsync(wait);
            }
            await LinkHarness.Until(() => !conductor.MailboxRunningForTests(child), "unread replay settled").WaitAsync(wait);
            Assert.AreEqual(true, (bool?)mailbox.Find(reusedId)?["delivered"]);
            Assert.IsNull(mailbox.Find(reusedId)?["error"], (string?)mailbox.Find(reusedId)?["error"]);
            var replay = replayPrompts.Single(p => p.Child == child);
            StringAssert.Contains(replay.Text, correction);
            if (withQueuedHead)
            {
                StringAssert.Contains(replay.Text, "earlier correction");
                Assert.IsTrue(replay.Text.IndexOf("earlier correction", StringComparison.Ordinal) < replay.Text.IndexOf(correction, StringComparison.Ordinal));
            }
            Assert.AreEqual("mailbox-" + reusedId, replay.MessageId);
            Assert.AreEqual(reusedId, replay.MailboxId);
            await LinkHarness.Until(() => conductor.ReportStorage.List(child).Items.Any(r => r.Identity.PromptId == replay.PromptId && r.ProducerAck),
                "replay report captured").WaitAsync(wait);
            return (sequence, conductor.ReportStorage.List(child).Items.Single(r => r.Identity.PromptId == replay.PromptId));
        }

        var first = await ReplayAsync(firstChild, "first version", withQueuedHead: true);
        mailbox.CapacityForTests = 1;
        mailbox.Accept("filler", parent, firstChild, "terminal filler");
        mailbox.MarkDelivered("filler", firstChild);
        Assert.IsNull(mailbox.Find(reusedId));
        mailbox.CapacityForTests = 3;
        Assert.AreEqual(first.Report.ReportId, conductor.ReportStorage.GetReport(first.Report.ReportId).ReportId);

        var second = await ReplayAsync(secondChild, "second version", withQueuedHead: false);
        Assert.IsTrue(second.Sequence > first.Sequence);
        Assert.AreEqual($"service-unread-replay-{first.Sequence}", first.Report.Identity.PromptId);
        Assert.AreEqual($"service-unread-replay-{second.Sequence}", second.Report.Identity.PromptId);
        Assert.AreEqual($"unread-replay:{first.Sequence}", first.Report.Identity.TurnKey);
        Assert.AreEqual($"unread-replay:{second.Sequence}", second.Report.Identity.TurnKey);
        Assert.AreNotEqual(first.Report.ReportId, second.Report.ReportId);
        Assert.AreEqual(first.Report.Identity, conductor.ReportStorage.GetReport(first.Report.ReportId).Identity);

        Assert.AreEqual(reusedId, (string?)(await Send(secondChild, reusedId, "second version", "steer"))?["messageId"]);
        await LinkHarness.Until(() => !conductor.MailboxRunningForTests(secondChild), "retained-row retry settled").WaitAsync(wait);
        Assert.AreEqual(second.Sequence, (long?)mailbox.Find(reusedId)?["sequence"]);
        Assert.AreEqual(2, replayPrompts.Count);
        Assert.AreEqual(1, conductor.ReportStorage.List(secondChild).Items.Count(r => r.Identity.TurnKey == second.Report.Identity.TurnKey));
    }

    [TestMethod]
    [DataRow("claude", true, false)]
    [DataRow("claude", false, false)]
    [DataRow("codex", true, false)]
    [DataRow("codex", false, false)]
    [DataRow("claude", true, true)]
    [DataRow("codex", false, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedSteer_AgentStepAfterUsesTheOrderedTurn(string name, bool stepAfter, bool writeV2Records)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter(name, async (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Init();
                case AcpMethods.Agent.SessionNew: return NewSession("step-session");
                case AcpMethods.Agent.SessionPrompt:
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    if (stepAfter) await agent.Update("step-session", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "step" } });
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter) { WriteV2JournalRecords = writeV2Records };
        await using var conductor = hosts.Conductor(TestDirs.New(), adapter); hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client, name);
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sid, Prompt = [new TextContent { Text = "work" }],
                Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = "ordered-turn" } });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            SessionFeed.SteeredTurn? seenTurn = null; string? seenPosition = null; var calls = 0;
            var inserted = await conductor.InsertMessageAsync(new Conductor.InsertRequest(sid,
                [new TextContent { Text = "correction" }], "steer-callback", new Conductor.MailboxInsertOrigin("mail"),
                Conductor.InsertIdleBehavior.PromptRequired, IdempotencyKey: "request-key", OnJournaled: (turn, position) =>
                { seenTurn = turn; seenPosition = position; calls++; }), CancellationToken.None);
            Assert.AreEqual(Conductor.InsertOutcome.Injected, inserted.Outcome);
            Assert.AreEqual(1, calls);
            Assert.AreEqual("ordered-turn", seenTurn?.PromptId);
            Assert.AreEqual(seenPosition, inserted.JournalPosition);
            Assert.AreEqual(seenTurn, inserted.Turn);
            release.TrySetResult(); await prompt.WaitAsync(TimeSpan.FromSeconds(10));
            var feed = conductor.Feed(sid);
            await LinkHarness.Until(() => feed.HasEndMark("ordered-turn"), "turn end");
            var row = feed.Journal.ReadAll().OfType<JsonObject>().Single(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true);
            var hostId = conductor.Agents[name].RouteOf(sid)!.HostId!;
            var turn = new SessionFeed.AgentTurnBoundary("ordered-turn", hostId, true);
            Assert.AreEqual(stepAfter, feed.AgentStepAfter((string)row["_meta"]![GorynychProtocol.MetaPosition]!, turn));
            Assert.IsNull(feed.AgentStepAfter((string)row["_meta"]![GorynychProtocol.MetaPosition]!, turn with { HasP7 = false }));
            var evidence = feed.Journal.ReadModel().Single(m => (string?)m["messageId"] == "steer-callback")
                [JournalUpdateFormat.Marker]!["insertion"]!;
            Assert.AreEqual("steer-callback", (string?)evidence["messageId"]);
            Assert.AreEqual(writeV2Records ? "response" : null, (string?)evidence["evidence"]);
            Assert.AreEqual(writeV2Records ? "request-key" : null, (string?)evidence["idempotencyKey"]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task MailboxSteer_HostRecoveryPreservesProvenance(bool writeV2Records)
    {
        var data = TestDirs.New();
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("a", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("mail-host")),
            GorynychProtocol.MethodSteering => Wait(),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
        Task<JsonNode?> Wait() { entered.TrySetResult(); return release.Task; }
        var hosts = new InProcessHosts(_ => agent) { WriteV2JournalRecords = writeV2Records };
        var service = hosts.Conductor(data, agent);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        var sid = await NewAsync(client);
        hosts.WireOf(hosts["a"]).HoldBackFromService(_ => true);
        var insertion = service.InsertMessageAsync(new Conductor.InsertRequest(sid,
            [new TextContent { Text = "mail text" }], "mailbox-recovery", new Conductor.MailboxInsertOrigin("mail-id"),
            Conductor.InsertIdleBehavior.PromptRequired, IdempotencyKey: "mail-id", Meta: new JsonObject
            {
                [GorynychProtocol.MetaMailboxMessage] = "mail-id", [GorynychProtocol.MetaOrigin] = "peer",
                [GorynychProtocol.MetaSender] = "sender", [GorynychProtocol.MetaFromSessionId] = "sender",
            }), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult(AcpSteering.Result(AcpSteering.Injected));
        await LinkHarness.Until(() => (hosts["a"].Host.Report()["buffered"] as JsonArray)?.Any(n => (string?)n == sid) == true,
            "host acceptance buffered");
        var restart = await HostTests.RestartAsync(service);
        Assert.AreEqual(true, (bool?)restart["restarted"]);
        await HostTests.GoneAsync(service, null, hosts);
        await using var next = HostTests.Next(data, hosts, null, agent);
        await LinkHarness.Until(() => next.Feed(sid).Journal.SteeredMessageIds().Contains("mailbox-recovery"), "recovered mailbox steer");
        var row = next.Feed(sid).Journal.ReadAll().OfType<JsonObject>().Single(e => (string?)e["messageId"] == "mailbox-recovery");
        Assert.AreEqual("mail-id", (string?)row["_meta"]?[GorynychProtocol.MetaMailboxMessage]);
        Assert.AreEqual("peer", (string?)row["_meta"]?[GorynychProtocol.MetaOrigin]);
        Assert.AreEqual("sender", (string?)row["_meta"]?[GorynychProtocol.MetaSender]);
        Assert.AreEqual("sender", (string?)row["_meta"]?[GorynychProtocol.MetaFromSessionId]);
        Assert.AreEqual(true, (bool?)row["_meta"]?[GorynychProtocol.MetaSteered]);
        var evidence = next.Feed(sid).Journal.ReadModel().Single(m => (string?)m["messageId"] == "mailbox-recovery")
            [JournalUpdateFormat.Marker]!["insertion"]!;
        Assert.AreEqual("mailbox-recovery", (string?)evidence["messageId"]);
        Assert.AreEqual(writeV2Records ? "recovered" : null, (string?)evidence["evidence"]);
        Assert.AreEqual(writeV2Records ? "mail-id" : null, (string?)evidence["idempotencyKey"]);
        _ = insertion;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Steering_PreservesNonObjectAdapterErrorData(bool array)
    {
        var dir = TestDirs.New();
        JsonNode data = array ? new JsonArray("details", 42) : JsonValue.Create("details")!;
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("error-data")),
            GorynychProtocol.MethodSteering => throw new JsonRpcException(JsonRpcException.InvalidParams, "adapter details", data.DeepClone()),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Steer(client, sid, "test"));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual("adapter details", error.Message);
        Assert.IsTrue(JsonNode.DeepEquals(data, error.ErrorData));
    }

    [TestMethod]
    [DataRow("injected")]
    [DataRow("promptRequired")]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task InsertMessage_WithMailboxOrigin_WithoutAnyClient(string outcome)
    {
        var dir = TestDirs.New();
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("no-client")),
            GorynychProtocol.MethodSteering => Task.FromResult<JsonNode?>(AcpSteering.Result(outcome)),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        }));
        string sid;
        await using (var client = await TestClient.ConnectAsync(conductor))
        {
            sid = await NewAsync(client);
            conductor.Store.Update(sid, "a", record => record.Draft = false, durable: true);
        }
        await LinkHarness.Until(() => conductor.Feed(sid).Clients().Length == 0, "client disconnected");
        Assert.AreEqual(0, conductor.Feed(sid).Clients().Length);
        var result = await conductor.InsertMessageAsync(new Conductor.InsertRequest(sid,
            [new TextContent { Text = "mail" }], "no-client-mail", new Conductor.MailboxInsertOrigin("mail-ref"),
            Conductor.InsertIdleBehavior.PromptRequired), CancellationToken.None);
        Assert.AreEqual(outcome == "injected" ? Conductor.InsertOutcome.Injected : Conductor.InsertOutcome.PromptRequired, result.Outcome);
        Assert.AreEqual(0, conductor.Feed(sid).Clients().Length);
        var rows = conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().ToList();
        if (outcome == "injected")
        {
            var row = rows.Single();
            Assert.AreEqual((string?)row["_meta"]?[GorynychProtocol.MetaPosition], result.JournalPosition);
            Assert.IsNotNull(result.JournalPosition);
        }
        else
        {
            Assert.IsNull(result.JournalPosition);
            Assert.AreEqual(0, rows.Count);
        }
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task InsertMessage_LegacyIdle_ReturnsStartedPromptAndPosition()
    {
        var dir = TestDirs.New();
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) => Task.FromResult(request.Method switch
        {
            AcpMethods.Agent.Initialize => Init(),
            AcpMethods.Agent.SessionNew => NewSession("insert-idle"),
            GorynychProtocol.MethodSteering => AcpSteering.PromptRequiredResult(),
            AcpMethods.Agent.SessionPrompt => AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }),
            _ => new JsonObject(),
        } as JsonNode)));
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        var connection = conductor.Feed(sid).Clients().Single();
        var result = await conductor.InsertMessageAsync(new Conductor.InsertRequest(sid,
            [new TextContent { Text = "idle" }], "idle-id", new Conductor.ClientInsertOrigin(connection, 0),
            Conductor.InsertIdleBehavior.StartTurn), CancellationToken.None);
        Assert.AreEqual(Conductor.InsertOutcome.StartedNewTurn, result.Outcome);
        Assert.AreEqual("service-idle-id", result.PromptId);
        var row = conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().Single(u => (string?)u["messageId"] == "idle-id");
        Assert.AreEqual((string?)row["_meta"]?[GorynychProtocol.MetaPosition], result.JournalPosition);
        Assert.IsNotNull(result.JournalPosition);
    }

    [TestMethod]
    [DataRow("injected")]
    [DataRow("promptRequired")]
    [DataRow("notSupported")]
    [DataRow("turnNotSteerable")]
    [DataRow("uncertain")]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task InsertMessage_WithMailboxOrigin_ReturnsAdapterOutcome(string outcome)
    {
        var dir = TestDirs.New();
        JsonNode? forwarded = null;
        var calls = 0;
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(Init(outcome != "notSupported"));
            if (request.Method == AcpMethods.Agent.SessionNew) return Task.FromResult(NewSession("insert"));
            if (request.Method == GorynychProtocol.MethodSteering)
            {
                calls++;
                forwarded = request.Params?.DeepClone();
                if (outcome == "turnNotSteerable") throw AcpSteering.Refused(outcome, "refused");
                if (outcome == "uncertain") throw new JsonRpcException(JsonRpcException.InternalError, "lost");
                return Task.FromResult<JsonNode?>(AcpSteering.Result(outcome));
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        var result = await conductor.InsertMessageAsync(new Conductor.InsertRequest(sid,
            [new TextContent { Text = "mail" }], "mail-id", new Conductor.MailboxInsertOrigin("mail-ref"),
            Conductor.InsertIdleBehavior.PromptRequired, IdempotencyKey: "not-on-wire",
            Meta: new JsonObject { ["custom"] = "value" }), CancellationToken.None);
        Assert.AreEqual("mail-id", result.MessageId);
        var expected = outcome switch
        {
            "injected" => Conductor.InsertOutcome.Injected,
            "promptRequired" => Conductor.InsertOutcome.PromptRequired,
            "uncertain" => Conductor.InsertOutcome.Uncertain,
            _ => Conductor.InsertOutcome.Refused,
        };
        Assert.AreEqual(expected, result.Outcome);
        if (expected == Conductor.InsertOutcome.Refused) Assert.AreEqual(outcome, result.Reason);
        Assert.AreEqual(outcome == "notSupported" ? 0 : 1, calls);
        if (forwarded is not null)
        {
            Assert.AreEqual("promptRequired", (string?)forwarded["_meta"]?[GorynychProtocol.MetaSteering]?["idleBehavior"]);
            Assert.AreEqual("value", (string?)forwarded["_meta"]?["custom"]);
            Assert.IsFalse(forwarded.ToJsonString().Contains("not-on-wire"));
        }
        var rows = conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().ToList();
        if (outcome == "injected")
        {
            var row = rows.Single();
            Assert.AreEqual((string?)row["_meta"]?[GorynychProtocol.MetaPosition], result.JournalPosition);
            Assert.IsNotNull(result.JournalPosition);
            await LinkHarness.Until(() => client.Snapshot().Any(u => (string?)u["content"]?["text"] == "mail"), "mail broadcast");
        }
        else Assert.AreEqual(0, rows.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task InsertMessage_ReturnsPositionOfEarlierHostAcceptance()
    {
        var dir = TestDirs.New();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("insert-host")),
            GorynychProtocol.MethodSteering => Wait(),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        }));
        Task<JsonNode?> Wait() { entered.TrySetResult(); return release.Task; }
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        var insert = conductor.InsertMessageAsync(new Conductor.InsertRequest(sid,
            [new TextContent { Text = "host first" }], "host-first", new Conductor.MailboxInsertOrigin("ref"),
            Conductor.InsertIdleBehavior.PromptRequired), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var host = conductor.Agents["a"];
        await conductor.OnAgentNotificationAsync(host, GorynychProtocol.MethodSteerAccepted, new JsonObject
        {
            ["sessionId"] = sid, ["messageId"] = "host-first",
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "host first" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = "host/1" },
        }, host.RouteOf(sid)?.Rpc);
        var row = conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().Single();
        release.SetResult(AcpSteering.Result(AcpSteering.Injected));
        var result = await insert;
        Assert.AreEqual((string?)row["_meta"]?[GorynychProtocol.MetaPosition], result.JournalPosition);
        Assert.IsNotNull(result.JournalPosition);
        Assert.AreEqual(1, conductor.Feed(sid).Journal.ReadAll().Count);
    }

    [TestMethod]
    public async Task CapabilityAndSessionFlag_AreAdvertisedOnlyWhenTheAgentSteers()
    {
        var dir = TestDirs.New();
        await using var conductor = TestDirs.Conductor(dir,
            new ScriptedAdapter("yes", (_, request, _) => Task.FromResult(request.Method == AcpMethods.Agent.Initialize ? Init() : NewSession("s1"))),
            new ScriptedAdapter("no", (_, request, _) => Task.FromResult(request.Method == AcpMethods.Agent.Initialize ? Init(steering: false) : NewSession("s2"))));
        await using var client = await TestClient.ConnectAsync(conductor);
        Assert.IsTrue((bool?)client.Initialized?.Meta?[GorynychProtocol.MetaSteering]?["supported"]);

        var yes = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = dir, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "yes" } });
        var no = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = dir, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "no" } });
        Assert.AreEqual(true, (bool?)yes.Meta?[GorynychProtocol.MetaSessionSteering]);
        Assert.AreEqual(false, (bool?)no.Meta?[GorynychProtocol.MetaSessionSteering]);

        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Steer(client, "s2", "late"));
        Assert.AreEqual(JsonRpcException.InvalidRequest, refused.Code);
        Assert.AreEqual("notSupported", (string?)refused.ErrorData?[GorynychProtocol.MetaSteerRefused]);
    }

    [TestMethod]
    public async Task InvalidSteeringParams_AreRefusedBeforeTheAdapter()
    {
        var calls = 0;
        var dir = TestDirs.New();
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(Init());
            if (request.Method == GorynychProtocol.MethodSteering) Interlocked.Increment(ref calls);
            return Task.FromResult(NewSession("s"));
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client);

        static JsonObject Params(string sessionId, JsonNode prompt, JsonNode? idle = null) => new()
        {
            ["sessionId"] = sessionId, ["prompt"] = prompt,
            ["_meta"] = idle is null ? new JsonObject() : new JsonObject { [GorynychProtocol.MetaSteering] = idle },
        };

        var empty = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, Params(session, new JsonArray())));
        Assert.AreEqual(JsonRpcException.InvalidParams, empty.Code);

        var image = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering,
            Params(session, new JsonArray(new JsonObject { ["type"] = "image", ["data"] = "aGk=", ["mimeType"] = "image/png" }))));
        Assert.AreEqual(JsonRpcException.InvalidParams, image.Code);

        var unknown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering,
            Params(session, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hi" }), new JsonObject { ["idleBehavior"] = "now" })));
        Assert.AreEqual(JsonRpcException.InvalidParams, unknown.Code);

        var noPrompt = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering,
            new JsonObject { ["sessionId"] = session, ["_meta"] = new JsonObject() }));
        Assert.AreEqual(JsonRpcException.InvalidParams, noPrompt.Code);
        Assert.AreEqual(0, calls, "nothing malformed reached the adapter");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task InjectedSteer_IsJournaledOnceBeforeTheTurnEnd_AndNotEchoedToItsSender()
    {
        var dir = TestDirs.New();
        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("a", (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(Init());
                case AcpMethods.Agent.SessionNew: return Task.FromResult(NewSession("s"));
                case AcpMethods.Agent.SessionPrompt:
                    promptStarted.TrySetResult();
                    return release.Task;
                case GorynychProtocol.MethodSteering:
                    return Task.FromResult<JsonNode?>(AcpSteering.Result(AcpSteering.Injected));
                default: return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });
        await using var conductor = TestDirs.Conductor(dir, adapter);
        await using var sender = await TestClient.ConnectAsync(conductor, "sender");
        var session = await NewAsync(sender);
        await using var watcher = await TestClient.ConnectAsync(conductor, "watcher");
        await watcher.Rpc.RequestAsync<ResumeSessionRequest, ResumeSessionResponse>(AcpMethods.Agent.SessionResume,
            new ResumeSessionRequest { SessionId = session, Cwd = dir, McpServers = [] });

        var prompt = Prompt(sender, session, "work");
        await promptStarted.Task;
        var steered = await Steer(sender, session, "turn left", promptId: "client-p1");
        Assert.AreEqual(AcpSteering.Injected, Outcome(steered));

        await Task.Delay(100); // live publishing is asynchronous to the answer's writer
        var chunks = conductor.Feed(session).Journal.ReadAll().OfType<JsonObject>()
            .Where(u => (string?)u["sessionUpdate"] == "user_message_chunk").ToList();
        var steerChunk = chunks.Single(u => (string?)u["content"]?["text"] == "turn left");
        Assert.AreEqual(true, (bool?)steerChunk["_meta"]?[GorynychProtocol.MetaSteered]);
        Assert.AreEqual("client-p1", (string?)steerChunk["_meta"]?[GorynychProtocol.MetaPromptId]);
        Assert.IsNull(sender.Snapshot().FirstOrDefault(u => (string?)u["content"]?["text"] == "turn left"), "the sender already has its text");
        Assert.IsTrue(watcher.Snapshot().Any(u => (string?)u["content"]?["text"] == "turn left"), "the other client sees the steered message live");

        release.TrySetResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        Assert.AreEqual(StopReason.EndTurn, (await prompt).StopReason);
        var journal = conductor.Feed(session).Journal.ReadAll().OfType<JsonObject>().ToList();
        var steerAt = journal.FindIndex(u => (string?)u["content"]?["text"] == "turn left");
        var endAt = journal.FindIndex(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended");
        Assert.IsTrue(steerAt >= 0 && endAt > steerAt, $"the steered message is before its turn's end ({steerAt} < {endAt})");
        Assert.AreEqual(1, journal.Count(u => (string?)u["content"]?["text"] == "turn left"), "journaled once");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task OptedInIdleSteer_AnswersPromptRequired_AndJournalsNothing()
    {
        var dir = TestDirs.New();
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) =>
        {
            return Task.FromResult(request.Method switch
            {
                AcpMethods.Agent.Initialize => Init(),
                AcpMethods.Agent.SessionNew => NewSession("s"),
                GorynychProtocol.MethodSteering => AcpSteering.PromptRequiredResult(),
                _ => new JsonObject(),
            } as JsonNode);
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client);
        var result = await Steer(client, session, "too late");
        Assert.AreEqual(AcpSteering.PromptRequired, Outcome(result));
        Assert.AreEqual(AcpSteering.NoRunningTurn, (string?)result?["reason"]);
        Assert.AreEqual(0, conductor.Feed(session).Journal.ReadAll().Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task LegacyIdleSteer_StartsTheTurn_WithItsClientPromptIdAndAnswersOnceHanded()
    {
        var dir = TestDirs.New();
        var prompt = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(Init());
                case AcpMethods.Agent.SessionNew: return Task.FromResult(NewSession("s"));
                case AcpMethods.Agent.SessionPrompt:
                    prompt.TrySetResult((JsonObject)request.Params!.DeepClone());
                    return Task.FromResult<JsonNode?>(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
                case GorynychProtocol.MethodSteering:
                    return Task.FromResult<JsonNode?>(AcpSteering.PromptRequiredResult());
                default: return Task.FromResult<JsonNode?>(new JsonObject());
            }
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client);
        var result = await Steer(client, session, "start after all", promptRequired: false);
        Assert.AreEqual(AcpSteering.StartedNewTurn, Outcome(result));
        var got = await prompt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var messageId = (string?)got["_meta"]?[GorynychProtocol.MetaMessageId];
        var promptId = (string?)got["_meta"]?[GorynychProtocol.MetaPromptId];
        Assert.AreEqual("service-" + messageId, promptId);
        var journal = conductor.Feed(session).Journal.ReadAll().OfType<JsonObject>().ToList();
        var chunk = journal.Single(u => (string?)u["sessionUpdate"] == "user_message_chunk");
        Assert.AreEqual(messageId, (string?)chunk["messageId"]);
        Assert.AreEqual(promptId, (string?)chunk["_meta"]?[GorynychProtocol.MetaPromptId]);
        Assert.IsNull(chunk["_meta"]?[GorynychProtocol.MetaSteered], "the fallback is an ordinary prompt, not a steered message");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnAcceptanceKeptByTheHost_IsJournaledByTheNextConductor_BeforeTheTurnEnd(bool nativeEndFirst)
    {
        var data = TestDirs.New();
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerRelease = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("a", (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(Init());
                case AcpMethods.Agent.SessionNew: return Task.FromResult(NewSession("s-host"));
                case AcpMethods.Agent.SessionPrompt:
                    started.TrySetResult();
                    return release.Task;
                case GorynychProtocol.MethodSteering:
                    steerEntered.TrySetResult();
                    return steerRelease.Task;
                default: return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });
        var hosts = new InProcessHosts(_ => agent);
        var service = hosts.Conductor(data, agent);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        var sid = await NewAsync(client);
        var prompt = Prompt(client, sid, "work");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        hosts.WireOf(hosts["a"]).HoldBackFromService(_ => true);
        var steering = Steer(client, sid, "kept by the host", promptId: "recover-p1");
        await steerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (nativeEndFirst)
        {
            release.TrySetResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
            await Task.Delay(150); // let the host read the terminal response before the steering response
        }
        steerRelease.TrySetResult(AcpSteering.Result(AcpSteering.Injected));
        await Task.Delay(300); // the host accepted it, and its conductor has not read the record yet
        Assert.IsTrue((hosts["a"].Host.Report()["buffered"] as JsonArray)?.Any(n => (string?)n == sid) == true,
            "the host keeps the acceptance in its numbered buffer");
        var restart = await HostTests.RestartAsync(service);
        Assert.AreEqual(true, (bool?)restart["restarted"]);
        await HostTests.GoneAsync(service, null, hosts);

        await using var next = HostTests.Next(data, hosts, null, agent);
        try
        {
            await LinkHarness.Until(() => next.Feed(sid).Journal.SteeredMessageIds().Count > 0, "the replay of the host's acceptance", 5000);
        }
        catch (Exception e)
        {
            var lines = string.Join("\n", next.Feed(sid).Journal.ReadAll().Select(u => u.ToJsonString()));
            Assert.Fail($"{e.Message}\nhosts:\n{hosts.Log()}\njournal:\n{lines}\nbuffered: {hosts["a"].Host.Report()["buffered"]?.ToJsonString()}");
        }
        release.TrySetResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        await LinkHarness.Until(() => next.Feed(sid).Journal.ReadAll().OfType<JsonObject>()
            .Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"), "the turn end");
        var journal = next.Feed(sid).Journal.ReadAll().OfType<JsonObject>().ToList();
        Assert.AreEqual(1, journal.Count(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true), "the record and its response journal one message");
        var steeredAt = journal.FindIndex(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true);
        var endAt = journal.FindIndex(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended");
        Assert.IsTrue(steeredAt >= 0 && endAt > steeredAt, $"the recovered message is before the end marker ({steeredAt} < {endAt})");
        _ = steering; // the old service's answer went with it; the record is what recovers acceptance
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ANativeTurnEnd_ThatBeatsTheSteerAnswer_StillJournalsTheSteerFirst()
    {
        var dir = TestDirs.New();
        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptRelease = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerRelease = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("a", (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(Init());
                case AcpMethods.Agent.SessionNew: return Task.FromResult(NewSession("s-race"));
                case AcpMethods.Agent.SessionPrompt:
                    promptStarted.TrySetResult();
                    return promptRelease.Task;
                case GorynychProtocol.MethodSteering:
                    return steerRelease.Task;
                default: return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });
        await using var conductor = TestDirs.Conductor(dir, adapter);
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client);
        var prompt = Prompt(client, session, "work");
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var steering = Steer(client, session, "accepted but late", promptId: "race-p1");
        await Task.Delay(100); // the steer is in flight in the conductor
        promptRelease.TrySetResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        await Task.Delay(200); // the native turn end is read before the steer's answer
        steerRelease.TrySetResult(AcpSteering.Result(AcpSteering.Injected));
        Assert.AreEqual(AcpSteering.Injected, Outcome(await steering));
        Assert.AreEqual(StopReason.EndTurn, (await prompt).StopReason);
        var journal = conductor.Feed(session).Journal.ReadAll().OfType<JsonObject>().ToList();
        var steeredAt = journal.FindIndex(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true);
        var endAt = journal.FindIndex(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended");
        Assert.IsTrue(steeredAt >= 0 && endAt > steeredAt, $"the steer acceptance is journaled before the end ({steeredAt} < {endAt})");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task CancelledLegacyFallback_DoesNotStartAfterThePreviousTurnEnds()
    {
        var dir = TestDirs.New();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        var adapter = new ScriptedAdapter("a", (_, request, _) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(Init());
            if (request.Method == AcpMethods.Agent.SessionNew) return Task.FromResult(NewSession("fallback"));
            if (request.Method == GorynychProtocol.MethodSteering) return Task.FromResult<JsonNode?>(AcpSteering.PromptRequiredResult());
            if (request.Method == AcpMethods.Agent.SessionPrompt)
            {
                Interlocked.Increment(ref prompts);
                started.TrySetResult();
                return release.Task;
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        await using var conductor = TestDirs.Conductor(dir, adapter);
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        var first = Prompt(client, sid, "existing work");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var fallback = conductor.SteeringAsync(conductor.Feed(sid).Clients().Single(), new JsonRpcRequest(JsonValue.Create(999)!, GorynychProtocol.MethodSteering,
            new JsonObject { ["sessionId"] = sid, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "withdraw me" }) }), cancel.Token);
        await LinkHarness.Until(() => conductor.Feed(sid).PromptsInProgress().Count() == 2, "the fallback waiting for the first turn");
        cancel.Cancel();
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fallback);
        Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
        release.TrySetResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        await first;
        await Task.Delay(150);
        Assert.AreEqual(1, prompts, "a withdrawn fallback must never reach the agent");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task OwnTurnEnd_WaitsForTheSteeringAcceptance(bool hosted)
    {
        var dir = TestDirs.New();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonNode?> WaitForAcceptance() { entered.TrySetResult(); return accepted.Task; }
        var adapter = new ScriptedAdapter("a", (_, request, _) => request.Method switch
        {
            AcpMethods.Agent.Initialize => Task.FromResult(Init()),
            AcpMethods.Agent.SessionNew => Task.FromResult(NewSession("own")),
            GorynychProtocol.MethodSteering => WaitForAcceptance(),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = hosted ? hosts.Conductor(dir, adapter) : TestDirs.Conductor(dir, adapter);
        hosts.Service = conductor;
        await using var client = await TestClient.ConnectAsync(conductor);
        var sid = await NewAsync(client);
        await adapter.Current!.Update(sid, new SessionInfoUpdate
        {
            Meta = new JsonObject { [GorynychProtocol.MetaAgentTurn] = "started" },
        });
        var steer = Steer(client, sid, "own-turn input");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await adapter.Current.Update(sid, new SessionInfoUpdate
        {
            Meta = new JsonObject { [GorynychProtocol.MetaAgentTurn] = "ended" },
        });
        await Task.Delay(150);
        accepted.SetResult(AcpSteering.Result(AcpSteering.Injected));
        await steer;
        await LinkHarness.Until(() => conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>()
            .Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"), "the own turn end");
        var journal = conductor.Feed(sid).Journal.ReadAll().OfType<JsonObject>().ToList();
        Assert.IsTrue(journal.FindIndex(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true)
            < journal.FindIndex(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task DefiniteRefusals_AndUncertainFailures_AreNotJournaledOrRetried()
    {
        var dir = TestDirs.New();
        var steeringCalls = 0;
        var fail = true;
        await using var conductor = TestDirs.Conductor(dir, new ScriptedAdapter("a", (_, request, _) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(Init());
                case AcpMethods.Agent.SessionNew: return Task.FromResult(NewSession("s"));
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref steeringCalls);
                    if (fail) throw new JsonRpcException(JsonRpcException.InternalError, "the native side went away");
                    throw AcpSteering.Refused("turnNotSteerable", "this turn cannot take a steer");
                default: return Task.FromResult<JsonNode?>(new JsonObject());
            }
        }));
        await using var client = await TestClient.ConnectAsync(conductor);
        var session = await NewAsync(client);

        var uncertain = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Steer(client, session, "maybe"));
        StringAssert.Contains(uncertain.Message, "unknown", uncertain.Message);
        Assert.AreEqual(1, steeringCalls);
        Assert.AreEqual(0, conductor.Feed(session).Journal.ReadAll().Count);

        fail = false;
        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Steer(client, session, "no"));
        Assert.AreEqual(JsonRpcException.InvalidRequest, refused.Code);
        Assert.AreEqual("turnNotSteerable", (string?)refused.ErrorData?[GorynychProtocol.MetaSteerRefused]);
        Assert.AreEqual(2, steeringCalls);
        Assert.AreEqual(0, conductor.Feed(session).Journal.ReadAll().Count);
    }
}
