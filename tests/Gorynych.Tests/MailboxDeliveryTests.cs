using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MailboxDeliveryTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    sealed class Peer(string name)
    {
        public string Id => name + "-session";
        public string Token = "";
        public readonly ConcurrentQueue<string> Prompts = new();
        public readonly ConcurrentQueue<string> Steers = new();
        public bool SupportsSteer;
        public bool Cancelled;
        public Func<JsonRpcRequest, Task<JsonNode?>> Steer = _ => Task.FromResult<JsonNode?>(AcpSteering.Result(AcpSteering.Injected));
        public Func<ScriptedAgent, PromptRequest, string, Task> Prompt = (_, _, _) => Task.CompletedTask;
        public ScriptedAdapter Adapter() => new(name, async (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init(resume: false, load: true, steering: SupportsSteer);
                case AcpMethods.Agent.SessionList: return AcpJson.ToNode(new ListSessionsResponse { Sessions = [] });
                case AcpMethods.Agent.SessionNew:
                    var args = request.Params!["mcpServers"]!.AsArray().First(x => (string?)x!["name"] == "gorynych")!["args"]!.AsArray();
                    Token = (string)args[args.Count - 1]!;
                    return AcpJson.ToNode(new NewSessionResponse { SessionId = Id });
                case AcpMethods.Agent.SessionLoad: return AcpJson.ToNode(new LoadSessionResponse());
                case AcpMethods.Agent.SessionSetMode: return new JsonObject();
                case AcpMethods.Agent.SessionPrompt:
                    var p = request.ParamsAs<PromptRequest>();
                    var text = ((TextContent)p.Prompt[0]).Text;
                    Prompts.Enqueue(text);
                    await Prompt(agent, p, text);
                    return AcpJson.ToNode(new PromptResponse { StopReason = Cancelled ? StopReason.Cancelled : StopReason.EndTurn });
                case GorynychProtocol.MethodSteering:
                    Steers.Enqueue((string)request.Params!["prompt"]![0]!["text"]!);
                    return await Steer(request);
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
    }

    static Conductor Create(string directory, params Peer[] peers) => new(new ConductorOptions
    { DataDirectory = directory, ServiceId = "mailbox-test", PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, peers.Select(p => p.Adapter()));

    static async Task New(TestClient client, params Peer[] peers)
    {
        foreach (var p in peers)
            await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = p.Id.Replace("-session", "") } });
    }

    static Task<JsonNode?> Send(TestClient client, Peer sender, string target, string text, string? id = null, bool reply = false, string? delivery = null) =>
        client.Rpc.SendRequestAsync(reply ? GorynychProtocol.MethodReplyMessage : GorynychProtocol.MethodSendMessage, new JsonObject
        {
            [reply ? "messageId" : "sessionId"] = target, ["text"] = text,
            ["delivery"] = delivery,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = sender.Token,
                [GorynychProtocol.MetaMessageRequestId] = id ?? Guid.NewGuid().ToString("N") },
        });

    [TestMethod]
    public void QueueReasonSurvivesMailboxRestart()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var mailbox = new MailboxStore(TestDirs.StoragePath(path));
        mailbox.Accept("reason-id", "sender", "target", "message", delivery: "queue", queueReason: "notSupported");
        var reopened = new MailboxStore(TestDirs.StoragePath(path));
        Assert.AreEqual("queue", (string?)reopened.Find("reason-id")?["delivery"]);
        Assert.AreEqual("notSupported", (string?)reopened.Find("reason-id")?["queueReason"]);
    }

    [TestMethod]
    public void HeldCorrelatedReplyKeepsHoldReason()
    {
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        mailbox.Accept("question", "sender", "target", "question");
        var receipt = mailbox.Accept("reply", "target", "sender", "answer", replyTo: "question", delivery: "queue", queueReason: "hold");
        Assert.AreEqual("queue", (string?)receipt["delivery"]);
        Assert.AreEqual("hold", (string?)receipt["queueReason"]);
    }

    [TestMethod]
    public void HoldNoticeDeduplicationSurvivesMailboxRestart()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var db = Path.Combine(Path.GetDirectoryName(path)!, "gorynych.db");
        var mailbox = new MailboxStore(db);
        mailbox.Accept("one", "sender", "target", "one"); mailbox.Accept("two", "sender", "target", "two");
        var hold = new SessionHold { Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = mailbox.LastSequence };
        CollectionAssert.AreEqual(new[] { "sender" }, mailbox.EnqueueHoldNotices("target", hold));
        Assert.AreEqual(0, mailbox.EnqueueHoldNotices("target", hold).Length);
        var reopened = new MailboxStore(db);
        Assert.AreEqual(0, reopened.EnqueueHoldNotices("target", hold).Length);
        Assert.AreEqual(1, reopened.Read("sender", 0, 100, pendingOnly: true).Count);
    }

    [TestMethod]
    public void ParentHoldNoticeIsDeduplicatedAndNamesParent()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var mailbox = new MailboxStore(TestDirs.StoragePath(path));
        mailbox.Accept("one", "sender", "target", "one");
        mailbox.Accept("two", "sender", "target", "two");
        var hold = new SessionHold { Owner = "parent", Since = DateTimeOffset.UtcNow, Sequence = mailbox.LastSequence };
        CollectionAssert.AreEqual(new[] { "sender" }, mailbox.EnqueueHoldNotices("target", hold));
        var reopened = new MailboxStore(TestDirs.StoragePath(path));
        Assert.AreEqual(0, reopened.EnqueueHoldNotices("target", hold).Length);
        var notice = reopened.Read("sender", 0, 100, pendingOnly: true).Single();
        StringAssert.Contains((string?)notice["text"], "parent stopped");
        StringAssert.Contains((string?)notice["text"], "parent or the user");
    }

    [TestMethod]
    public void HoldNoticePostWriteFaultDoesNotDuplicate()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json"); var mailbox = new MailboxStore(TestDirs.StoragePath(path));
        mailbox.Accept("one", "sender", "target", "one");
        var hold = new SessionHold { Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = mailbox.LastSequence };
        var targets = mailbox.HoldNoticeTargets("target", hold.Sequence); var fail = true;
        mailbox.SqliteForTests.AfterCommitForTests = () => { if (fail) { fail = false; throw new IOException("after commit"); } };
        Assert.AreEqual(1, mailbox.EnqueueHoldNotices("target", hold, targets).Length);
        Assert.AreEqual(0, mailbox.EnqueueHoldNotices("target", hold, targets).Length);
        Assert.AreEqual(1, mailbox.Read("sender", 0, 100, pendingOnly: true).Count);
    }

    [TestMethod]
    public void HoldNoticeDistinguishesClaimedAndHandedSteer()
    {
        var mailbox = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        mailbox.Accept("one", "sender", "target", "one", delivery: "steer");
        var batch = mailbox.SteerCandidates("target"); Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        Assert.AreEqual(1, mailbox.HoldNoticeTargets("target", mailbox.LastSequence).Count);
        mailbox.MarkSteerHandoff("target", "one");
        Assert.AreEqual(0, mailbox.HoldNoticeTargets("target", mailbox.LastSequence).Count);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HoldNoticeWaitsForMailboxSpaceAfterHoldIsLifted()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        service.ReplyMailbox.Accept("pending", sender.Id, target.Id, "waiting");
        service.ReplyMailbox.CapacityForTests = 1;
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
        await LinkHarness.Until(() => service.Store.Get(target.Id)?.HoldNoticeBacklog is { Count: 1 }, "notice obligation persisted").WaitAsync(Wait);
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
        await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("waiting")), "pending mail delivered").WaitAsync(Wait);
        await LinkHarness.Until(() => sender.Prompts.Any(p => p.Contains("user stopped")), "notice delivered after space freed").WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(target.Id)!.HoldNoticeBacklog);
        Assert.AreEqual(1, sender.Prompts.Count(p => p.Contains("user stopped")));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FailedNoticeSurvivesHoldLiftAndServiceRestart()
    {
        var directory = TestDirs.New(); var sender = new Peer("alpha"); var target = new Peer("beta");
        var service = Create(directory, sender, target); var client = await TestClient.ConnectAsync(service);
        try
        {
            await New(client, sender, target);
            service.Store.Update(sender.Id, "alpha", r => r.Draft = false);
            service.ReplyMailbox.Accept("pending-restart-notice", sender.Id, target.Id, "waiting");
            service.ReplyMailbox.SqliteForTests.BeforeHoldNoticeCommitForTests = () => throw new IOException("injected notice write failure");
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
            await LinkHarness.Until(() => service.Store.Get(target.Id)?.HoldNoticeBacklog is { Count: 1 }, "notice obligation persisted").WaitAsync(Wait);
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("waiting")), "pending mail delivered").WaitAsync(Wait);
            Assert.IsNull(service.Store.Get(target.Id)!.Hold);
            Assert.IsNotNull(service.Store.Get(target.Id)!.HoldNoticeBacklog);
            await client.DisposeAsync(); await service.DisposeAsync();
            service = Create(directory, sender, target); client = await TestClient.ConnectAsync(service);
            await LinkHarness.Until(() => sender.Prompts.Any(p => p.Contains("user stopped")), "notice recovered after restart").WaitAsync(Wait);
            await LinkHarness.Until(() => service.Store.Get(target.Id)?.HoldNoticeBacklog is null, "notice obligation settled").WaitAsync(Wait);
            Assert.AreEqual(1, sender.Prompts.Count(p => p.Contains("user stopped")));
        }
        finally { await client.DisposeAsync(); await service.DisposeAsync(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FailedStopWriteQueuesNoticeWhenReleaseIsSaved()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        service.ReplyMailbox.Accept("pending-failed-stop", sender.Id, target.Id, "waiting");
        var writer = service.Store.BeforeWriteForTests; var failures = 0;
        service.Store.BeforeWriteForTests = _ => { Interlocked.Increment(ref failures); throw new IOException("injected stop write failure"); };
        try
        {
            await service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
            Assert.IsTrue(Volatile.Read(ref failures) > 0);
            Assert.IsNotNull(service.Store.Get(target.Id)?.Hold);
            Assert.AreEqual(1, service.Store.Get(target.Id)?.HoldNoticeBacklog?.Count);
            Assert.IsFalse(sender.Prompts.Any(p => p.Contains("user stopped")));
        }
        finally { service.Store.BeforeWriteForTests = writer; }
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
        await LinkHarness.Until(() => sender.Prompts.Any(p => p.Contains("user stopped")), "notice after successful release").WaitAsync(Wait);
        await LinkHarness.Until(() => service.Store.Get(target.Id)?.HoldNoticeBacklog is null, "notice obligation settled").WaitAsync(Wait);
        Assert.AreEqual(1, sender.Prompts.Count(p => p.Contains("user stopped")));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HeldReceiptsAndOneNoticePerWaitingSender()
    {
        var a = new Peer("alpha"); var b = new Peer("gamma"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), a, b, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, a, b, target);
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "warmup" }] });
        service.ReplyMailbox.Accept("waiting-one", a.Id, target.Id, "one");
        service.ReplyMailbox.Accept("waiting-two", a.Id, target.Id, "two");
        service.ReplyMailbox.Accept("waiting-three", b.Id, target.Id, "three");
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
        await LinkHarness.Until(() => service.Store.Get(target.Id)?.Hold is not null, "held").WaitAsync(Wait);
        await LinkHarness.Until(() => a.Prompts.Any(p => p.Contains("user stopped")) && b.Prompts.Any(p => p.Contains("user stopped")), "notices delivered").WaitAsync(Wait);
        Assert.AreEqual(1, a.Prompts.Count(p => p.Contains("user stopped")));
        Assert.AreEqual(1, b.Prompts.Count(p => p.Contains("user stopped")));
        var firstHold = service.Store.Get(target.Id)!.Hold!;
        await service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
        var repeatedHold = service.Store.Get(target.Id)!.Hold!;
        Assert.AreEqual(firstHold.Since, repeatedHold.Since); Assert.AreEqual(firstHold.Sequence, repeatedHold.Sequence);
        await Task.Delay(200);
        Assert.AreEqual(1, a.Prompts.Count(p => p.Contains("user stopped")), "repeated stop keeps the same hold and notice");
        Assert.AreEqual(1, b.Prompts.Count(p => p.Contains("user stopped")));
        StringAssert.Contains(a.Prompts.Single(p => p.Contains("user stopped")), target.Id);
        var receipt = await Send(client, a, target.Id, "new", "held-receipt", delivery: "queue");
        Assert.AreEqual("held", (string?)receipt?["status"]); Assert.AreEqual("user", (string?)receipt?["heldBy"]);
        Assert.AreEqual("queue", (string?)receipt?["delivery"]); Assert.AreEqual("hold", (string?)receipt?["queueReason"]);
        Assert.AreEqual(target.Id, (string?)receipt?["session_id"]);
        var listed = await service.PeerListAsync(a.Id, false, CancellationToken.None);
        Assert.AreEqual("held (stopped by the user)", (string?)listed["sessions"]!.AsArray().First(x => (string?)x?["session_id"] == target.Id)?["status"]);
        Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("held-receipt")?["delivered"]);
        service.ReplyMailbox.Accept("original-reply", target.Id, a.Id, "question");
        var reply = await Send(client, a, "original-reply", "answer", "held-reply", reply: true);
        Assert.AreEqual("held", (string?)reply?["status"]); Assert.AreEqual("user", (string?)reply?["heldBy"]);
        Assert.AreEqual(target.Id, (string?)reply?["session_id"]);
        Assert.AreEqual(1, a.Prompts.Count(p => p.Contains("user stopped")), "new messages do not generate notices");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "resume") { entered.TrySetResult(); await finish.Task; } };
        var resume = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
            await LinkHarness.Until(() => a.Prompts.Count(p => p.Contains("user stopped")) == 2 && b.Prompts.Count(p => p.Contains("user stopped")) == 2,
                "one notice per sender for second hold").WaitAsync(Wait);
        }
        finally { finish.TrySetResult(); await resume.WaitAsync(Wait); }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HeldMailJoinsResumingTurnOnlyWhenHostSteers(bool steers, bool refuses)
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = steers };
        if (refuses) target.Steer = _ => throw AcpSteering.Refused("turnNotSteerable", "not now");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "resume") { entered.TrySetResult(); await release.Task.WaitAsync(Wait); } };
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
        await LinkHarness.Until(() => service.Store.Get(target.Id)?.Hold is not null, "held").WaitAsync(Wait);
        await Send(client, sender, target.Id, "held first", "held-first", delivery: "steer");
        await Send(client, sender, target.Id, "held second", "held-second", delivery: "queue");
        await Task.Delay(200);
        Assert.IsTrue(target.Prompts.IsEmpty); Assert.IsTrue(target.Steers.IsEmpty);
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            if (steers && !refuses)
            {
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("held-second")?["delivered"] == true, "held batch steered").WaitAsync(Wait);
                var text = target.Steers.Single();
                Assert.IsTrue(text.IndexOf("held first", StringComparison.Ordinal) < text.IndexOf("held second", StringComparison.Ordinal));
                var row = service.Feed(target.Id).Journal.ReadAll().OfType<JsonObject>().Single(u => (string?)u["_meta"]?[GorynychProtocol.MetaMailboxMessage] == "held-second");
                Assert.AreEqual(true, (bool?)row["_meta"]?[GorynychProtocol.MetaSteered]);
                StringAssert.Contains(row.ToJsonString(), "held first"); StringAssert.Contains(row.ToJsonString(), "held second");
            }
            else
            {
                if (steers)
                    await LinkHarness.Until(() => !target.Steers.IsEmpty, "host received the steer it will refuse").WaitAsync(Wait);
                Assert.AreEqual(1, target.Prompts.Count);
            }
        }
        finally { release.TrySetResult(); await prompt.WaitAsync(Wait); }
        if (!steers || refuses)
        {
            await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("held first")) && target.Prompts.Any(p => p.Contains("held second")), "queued fallback").WaitAsync(Wait);
            Assert.AreEqual(2, target.Prompts.Count(p => p.Contains("held first") || p.Contains("held second")), "fallback uses ordinary separate mailbox turns");
            Assert.AreEqual(steers ? 1 : 0, target.Steers.Count);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentReleaseSteersHeldMailIntoMailboxTurn()
    {
        var parent = new Peer("alpha"); var sender = new Peer("gamma"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), parent, sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, sender, target);
        service.Store.Update(target.Id, "beta", r => r.ParentSessionId = parent.Id, durable: true);
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStopSession, new JsonObject { ["sessionId"] = target.Id,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token } });
        var held = await Send(client, sender, target.Id, "waiting message", "wait-for-parent", delivery: "queue");
        Assert.AreEqual("held", (string?)held?["status"]);
        await Send(client, sender, target.Id, "second waiting message", "wait-for-parent-two", delivery: "queue");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, _) => { entered.TrySetResult(); await finish.Task.WaitAsync(Wait); };
        try
        {
            var receipt = await Send(client, parent, target.Id, "resume child", "parent-resume");
            Assert.AreEqual("accepted", (string?)receipt?["status"]);
            await entered.Task.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Steers.Any(s => s.Contains("second waiting message")), "held message steered").WaitAsync(Wait);
        }
        finally { finish.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentReleaseIsQueuedBehindEarlierHeldMessagesEvenIfSteerRequested()
    {
        var parent = new Peer("alpha"); var sender = new Peer("gamma"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), parent, sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, sender, target);
        service.Store.Update(target.Id, "beta", r => r.ParentSessionId = parent.Id, durable: true);
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStopSession, new JsonObject { ["sessionId"] = target.Id,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token } });
        foreach (var name in new[] { "A", "B", "C" }) await Send(client, sender, target.Id, name, "fifo-" + name, delivery: "queue");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new ConcurrentQueue<string>();
        target.Prompt = async (_, prompt, _) =>
        {
            var joined = string.Join("\n", prompt.Prompt.OfType<TextContent>().Select(b => b.Text));
            observed.Enqueue(joined);
            if (joined.Contains("message_id fifo-A")) { entered.TrySetResult(); await finish.Task.WaitAsync(Wait); }
        };
        try
        {
            var receipt = await Send(client, parent, target.Id, "lifting L", "fifo-L", delivery: "steer");
            Assert.AreEqual("accepted", (string?)receipt?["status"]); Assert.AreEqual("queue", (string?)receipt?["delivery"]);
            await entered.Task.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Steers.Any(s => s.Contains("message_id fifo-C")), "B and C steered in order").WaitAsync(Wait);
            Assert.IsFalse(target.Steers.Any(s => s.Contains("lifting L")));
            var batch = target.Steers.Single(s => s.Contains("message_id fifo-C"));
            Assert.IsTrue(batch.IndexOf("message_id fifo-B", StringComparison.Ordinal) < batch.IndexOf("message_id fifo-C", StringComparison.Ordinal));
            finish.TrySetResult();
            await LinkHarness.Until(() => observed.Any(s => s.Contains("lifting L")), "L delivered after A").WaitAsync(Wait);
        }
        finally { finish.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SelectedMailReceivesStopLineAfterParentRelease()
    {
        var parent = new Peer("alpha"); var sender = new Peer("gamma"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, sender, target);
        service.Store.Update(target.Id, "beta", r => r.ParentSessionId = parent.Id, durable: true);
        using var selected = new ManualResetEventSlim(); using var proceed = new ManualResetEventSlim();
        service.BeforeMailboxTurnGateForTests = id => { if (id == "selected-before-hold") { selected.Set(); proceed.Wait(Wait); } };
        var delivered = new TaskCompletionSource<PromptRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = (_, prompt, _) => { delivered.TrySetResult(prompt); return Task.CompletedTask; };
        try
        {
            await Send(client, sender, target.Id, "selected peer", "selected-before-hold");
            Assert.IsTrue(await Task.Run(() => selected.Wait(Wait)));
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStopSession, new JsonObject { ["sessionId"] = target.Id,
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token } });
            var result = await Send(client, parent, target.Id, "resume", "release-selected");
            Assert.AreEqual("accepted", (string?)result?["status"]);
            proceed.Set();
            var prompt = await delivered.Task.WaitAsync(Wait);
            StringAssert.StartsWith(((TextContent)prompt.Prompt[0]).Text, $"[Your previous turn was stopped by your parent session {parent.Id}]");
            StringAssert.Contains(((TextContent)prompt.Prompt[1]).Text, "selected peer");
        }
        finally { proceed.Set(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task PromptSubmittedBeforeCancelWinsGateLiftsNewHold()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var feed = service.Feed(target.Id);
        await feed.ForwardGate.WaitAsync();
        var cancel = service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await LinkHarness.Until(() => feed.PromptsInProgress().Length > 0, "prompt arrived before hold").WaitAsync(Wait);
            Assert.IsNull(service.Store.Get(target.Id)?.Hold);
        }
        finally { feed.ForwardGate.Release(); }
        await cancel.WaitAsync(Wait); await prompt.WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(target.Id)?.Hold);
        Assert.IsTrue(target.Prompts.Any(p => p == "resume"));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DelayedReleaseSteerDoesNotJoinLaterTurn()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLater = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queueRelease = new ManualResetEventSlim();
        service.BeforeMailboxTurnGateForTests = id => { if (id == "held-late") queueRelease.Wait(TimeSpan.FromSeconds(15)); };
        service.BeforeSteerDispatchForTests = async () => { worker.TrySetResult(); await release.Task; };
        target.Prompt = async (_, _, text) => { if (text == "later") { later.TrySetResult(); await finishLater.Task; } };
        await service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
        await Send(client, sender, target.Id, "held mail", "held-late", delivery: "queue");
        var resume = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await worker.Task.WaitAsync(Wait); await resume.WaitAsync(Wait);
            var laterPrompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "later" }] });
            await later.Task.WaitAsync(Wait);
            release.TrySetResult();
            await Task.Delay(250);
            Assert.IsTrue(target.Steers.IsEmpty, "release mail must not join a subsequent turn");
            finishLater.TrySetResult(); await laterPrompt.WaitAsync(Wait);
            queueRelease.Set();
            await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("held mail")), "mail delivered via queue").WaitAsync(Wait);
        }
        finally { release.TrySetResult(); finishLater.TrySetResult(); queueRelease.Set(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReleaseSteerWaitingAfterRegistrationCannotJoinNextTurn()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var resumeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLater = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeforeSteerForwardForTests = async () => { steerRegistered.TrySetResult(); await allowSteer.Task; };
        target.Prompt = async (_, _, text) =>
        {
            if (text == "resume") { resumeEntered.TrySetResult(); await finishResume.Task; }
            if (text == "later") { laterEntered.TrySetResult(); await finishLater.Task; }
        };
        await service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
        await Send(client, sender, target.Id, "held mail", "registered-late", delivery: "queue");
        var resume = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await resumeEntered.Task.WaitAsync(Wait); await steerRegistered.Task.WaitAsync(Wait);
            finishResume.TrySetResult();
            await LinkHarness.Until(() => service.Feed(target.Id).TurnGate.CurrentCount == 1, "resume released turn gate while steer is in flight").WaitAsync(Wait);
            Assert.IsFalse(resume.IsCompleted, "resume end mark still waits for the registered steer");
            var later = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "later" }] });
            await laterEntered.Task.WaitAsync(Wait);
            Assert.IsTrue(service.Feed(target.Id).HandedPromptIds().Length >= 2, "the previous prompt is still listed as handed");
            allowSteer.TrySetResult();
            await resume.WaitAsync(Wait);
            Assert.IsTrue(target.Steers.IsEmpty, "the held mail cannot join the later native turn");
            finishLater.TrySetResult(); await later.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("held mail")), "ordinary queued fallback").WaitAsync(Wait);
        }
        finally { finishResume.TrySetResult(); allowSteer.TrySetResult(); finishLater.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CancelAfterSteerClaimPreventsHandoff()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await finish.Task.WaitAsync(Wait); } };
        service.AfterSteerClaimForTests = async () => { claimed.TrySetResult(); await proceed.Task.WaitAsync(Wait); };
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await Send(client, sender, target.Id, "correction", "held-race", delivery: "steer");
            await claimed.Task.WaitAsync(Wait);
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
            await LinkHarness.Until(() => service.Store.Get(target.Id)?.Hold is not null, "cancel set hold").WaitAsync(Wait);
            proceed.TrySetResult();
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("held-race")?["started"] != true, "claim released").WaitAsync(Wait);
            Assert.IsTrue(target.Steers.IsEmpty);
            Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("held-race")?["delivered"]);
        }
        finally { proceed.TrySetResult(); finish.TrySetResult(); await prompt.WaitAsync(Wait); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ClientStopHoldsQueuedMailUntilPrompt()
    {
        var directory = TestDirs.New();
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(directory, sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (agent, _, text) =>
        {
            if (!text.Contains("first mail")) return;
            agent.Rpc.NotificationHandler = (method, _) =>
            {
                if (method == AcpMethods.Agent.SessionCancel) { target.Cancelled = true; stopped.TrySetResult(); }
                return Task.CompletedTask;
            };
            running.TrySetResult(); await stopped.Task.WaitAsync(Wait);
        };
        await Send(client, sender, target.Id, "first mail", "hold-first", delivery: "queue");
        await running.Task.WaitAsync(Wait);
        await Send(client, sender, target.Id, "second mail", "hold-second", delivery: "queue");
        await Send(client, sender, target.Id, "third mail", "hold-third", delivery: "queue");
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
        await stopped.Task.WaitAsync(Wait);
        // SessionStore exposes the hold in memory before writing SQLite.
        // Cancellation holds ForwardGate through that write. Wait for the
        // handler to finish before checking persistence on a second connection.
        var forwarding = service.Feed(target.Id).ForwardGate;
        Assert.IsTrue(await forwarding.WaitAsync(Wait), "The cancellation handler did not finish.");
        forwarding.Release();
        Assert.IsNotNull(service.Store.Get(target.Id)?.Hold);
        await Task.Delay(300); // Observe that neither queued letter starts.
        Assert.AreEqual(1, target.Prompts.Count);
        var saved = new SessionStore(TestDirs.StoragePath(Path.Combine(directory, "sessions.json"))).Get(target.Id)?.Hold;
        Assert.IsNotNull(saved, "The user hold was not committed to SQLite.");
        Assert.AreEqual("user", saved.Owner);
        Assert.IsTrue(saved.Sequence >= 3);
        target.Cancelled = false;
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
        await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("second mail")) && target.Prompts.Any(p => p.Contains("third mail")), "held mail drains").WaitAsync(Wait);
        Assert.IsNull(service.Store.Get(target.Id)!.Hold);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FailedHoldReleaseWriteStillAwaitsRunningUserTurn()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        await service.CancelSessionAsync(target.Id, new JsonObject { ["sessionId"] = target.Id });
        await Send(client, sender, target.Id, "waiting mail", "release-write-mail", delivery: "queue");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "resume") { entered.TrySetResult(); await release.Task.WaitAsync(Wait); } };
        var writer = service.Store.BeforeWriteForTests; var failed = 0;
        service.Store.BeforeWriteForTests = rows =>
        {
            if (rows.Any(row => row.SessionId == target.Id && row.Hold?.Owner != "user") && Interlocked.Exchange(ref failed, 1) == 0)
                throw new IOException("injected release write failure");
            writer?.Invoke(rows);
        };
        var prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            await LinkHarness.Until(() => Volatile.Read(ref failed) == 1, "release write failed").WaitAsync(Wait);
            Assert.IsNull(service.Store.Get(target.Id)?.Hold);
            await Task.Delay(250);
            Assert.IsFalse(prompt.IsCompleted, "the client prompt still waits for the native turn");
            Assert.AreEqual(0, service.Feed(target.Id).TurnGate.CurrentCount);
            Assert.IsFalse(target.Prompts.Any(p => p.Contains("waiting mail")), "mail stays queued during the user turn");
        }
        finally { service.Store.BeforeWriteForTests = writer; release.TrySetResult(); }
        await prompt.WaitAsync(Wait);
        await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("waiting mail")), "mail delivered after user turn").WaitAsync(Wait);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task UserHoldSurvivesServiceRestart()
    {
        var directory = TestDirs.New(); var target = new Peer("beta");
        await using (var first = Create(directory, target))
        {
            await using var client = await TestClient.ConnectAsync(first); await New(client, target);
            first.Store.Update(target.Id, "beta", r => r.Draft = false);
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = target.Id });
            await LinkHarness.Until(() => first.Store.Get(target.Id)?.Hold is not null, "hold saved").WaitAsync(Wait);
            first.ReplyMailbox.Accept("restart-held", "outside:test", target.Id, "after restart", delivery: "queue");
        }
        await using var second = Create(directory, target);
        await using var replayClient = await TestClient.ConnectAsync(second);
        Assert.AreEqual("user", second.Store.Get(target.Id)?.Hold?.Owner);
        second.QueueMailbox(target.Id);
        await Task.Delay(300);
        Assert.IsTrue(target.Prompts.IsEmpty);
        Assert.AreNotEqual(true, (bool?)second.ReplyMailbox.Find("restart-held")?["started"]);
        await replayClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            AcpJson.ToNode(new LoadSessionRequest { SessionId = target.Id, Cwd = Path.GetTempPath(), McpServers = [] }));
        await replayClient.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(Wait);
        await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("after restart")), "held mail drains after restart").WaitAsync(Wait);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_HostLostAfterAuthorityDoesNotDeadlockModeOrDelivery()
    {
        var ids = 0;
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authority = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthority = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("a", async (_, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init(resume: false, load: true, steering: true);
                case AcpMethods.Agent.SessionNew: return AcpJson.ToNode(new NewSessionResponse { SessionId = "host-session-" + Interlocked.Increment(ref ids) });
                case AcpMethods.Agent.SessionLoad: return AcpJson.ToNode(new LoadSessionResponse());
                case AcpMethods.Agent.SessionSetMode: return new JsonObject();
                case AcpMethods.Agent.SessionPrompt:
                    var text = (string?)request.Params?["prompt"]?[0]?["text"];
                    if (text == "busy") { busy.TrySetResult(); await releaseTurn.Task.WaitAsync(ct); }
                    if (text?.Contains("route-change-mail", StringComparison.Ordinal) == true) delivered.TrySetResult();
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                case GorynychProtocol.MethodSteering: return AcpSteering.Result(AcpSteering.Injected);
                default: return new JsonObject();
            }
        });
        var hosts = new InProcessHosts(_ => adapter);
        hosts.SessionHosts.Add("a");
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> NewSession() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "a" } })).SessionId;
        var target = await NewSession(); var other = await NewSession();
        var host = service.Agents["a"];
        var targetRoute = host.RouteOf(target)!;
        var otherRoute = host.RouteOf(other)!;
        Assert.AreNotSame(targetRoute.Rpc, otherRoute.Rpc);
        var targetHost = hosts.Of("a").Single(h => h.Slot == targetRoute.Slot);
        service.AfterSteerClaimForTests = async () => { authority.TrySetResult(); await releaseAuthority.Task.WaitAsync(Wait); };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await service.AcceptMailboxAsync("outside:route-test", target, "route-change-mail", "route-change-id", false,
                CancellationToken.None, requestedDelivery: "steer");
            await authority.Task.WaitAsync(Wait);
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find("route-change-id")?["started"]);
            hosts.WireOf(targetHost).Break();
            await targetHost.Agent.DisposeAsync().AsTask().WaitAsync(Wait);
            await LinkHarness.Until(() => host.RouteOf(target) is null && host.RouteOf(other)?.Rpc == otherRoute.Rpc,
                "target host lost while another host remains").WaitAsync(Wait);
            Assert.IsTrue(host.Steers);
            releaseAuthority.TrySetResult();
            var mode = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetMode,
                new JsonObject { ["sessionId"] = target, ["modeId"] = "ask" });
            await mode.WaitAsync(Wait);
            await delivered.Task.WaitAsync(Wait);
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("route-change-id")?["delivered"] == true,
                "queued mail completed").WaitAsync(Wait);
            Assert.IsNull(service.ReplyMailbox.Find("route-change-id")?["error"]);
        }
        finally
        {
            releaseAuthority.TrySetResult(); releaseTurn.TrySetResult();
            try { await running.WaitAsync(Wait); } catch (Exception) { }
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SteeredMail_ModeChangeBeforeAuthorityRespectsDirectParent(bool directParent)
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        if (directParent) service.Store.Update(target.Id, "beta", r => r.ParentSessionId = sender.Id, durable: true);
        service.Feed(target.Id).CaptureState(new JsonObject { ["modes"] = new JsonObject { ["currentModeId"] = "ask",
            ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "ask", ["name"] = "Ask" },
                new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } }) } });
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await releaseTurn.Task; } };
        service.BeforeSteerAuthorityForTests = async () => { before.TrySetResult(); await releaseCheck.Task; };
        client.Approve = _ => { asked.TrySetResult(); return approval.Task; };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await Send(client, sender, target.Id, "correction", "mode-race", delivery: "steer");
            await before.Task.WaitAsync(Wait);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetMode,
                new JsonObject { ["sessionId"] = target.Id, ["modeId"] = "full" }).WaitAsync(Wait);
            releaseCheck.TrySetResult();
            if (!directParent)
            {
                await asked.Task.WaitAsync(Wait);
                Assert.IsTrue(target.Steers.IsEmpty, "steer waits for consent after the mode changed");
                approval.TrySetResult(new SelectedPermissionOutcome { OptionId = "ask" });
            }
            await LinkHarness.Until(() => !target.Steers.IsEmpty, "steer delivered").WaitAsync(Wait);
            Assert.AreEqual(!directParent, asked.Task.IsCompleted);
            Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find("mode-race")!["approvedFullAccess"]);
        }
        finally { releaseCheck.TrySetResult(); approval.TrySetResult(new RequestPermissionOutcomeCancelled()); releaseTurn.TrySetResult(); await running.WaitAsync(Wait); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_HoldsModeGateUntilInsertionAnswer()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedAuthority = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerSteer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { turnStarted.TrySetResult(); await endTurn.Task; } };
        target.Steer = _ => { steerEntered.TrySetResult(); return answerSteer.Task; };
        service.AfterSteerAuthorityForTests = async () => { checkedAuthority.TrySetResult(); await allowSteer.Task; };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await turnStarted.Task.WaitAsync(Wait);
            await Send(client, sender, target.Id, "correction", "held-mode", delivery: "steer");
            await checkedAuthority.Task.WaitAsync(Wait);
            var mode = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetMode,
                new JsonObject { ["sessionId"] = target.Id, ["modeId"] = "full" });
            allowSteer.TrySetResult(); await steerEntered.Task.WaitAsync(Wait);
            await Task.Delay(150);
            Assert.IsFalse(mode.IsCompleted, "mode cannot change before the adapter answers the insertion");
            answerSteer.TrySetResult(AcpSteering.Result(AcpSteering.Injected));
            await mode.WaitAsync(Wait);
        }
        finally { allowSteer.TrySetResult(); answerSteer.TrySetResult(AcpSteering.PromptRequiredResult()); endTurn.TrySetResult(); await running.WaitAsync(Wait); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredContinuationDoesNotReopenCompletedAssignmentFromStalePumpHead()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = false; });
        service.Store.CommitSpawnAssignment(child.Id, "stale-assignment");
        var generation = (string)service.Store.FindSpawnAssignment("stale-assignment", parent.Id)!["generation"]!;
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await release.Task; } };
        service.BeforeMailboxTurnGateForTests = id => { if (id == "stale-head") waiting.TrySetResult(); };
        service.BeforeSteerDispatchForTests = () => waiting.Task.WaitAsync(Wait);
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await Send(client, parent, child.Id, "continuation", "stale-head");
            await waiting.Task.WaitAsync(Wait);
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("stale-head")?["delivered"] == true, "continuation steered").WaitAsync(Wait);
            service.Store.TransitionSpawnAssignment(child.Id, "stale-assignment", parent.Id, 1, "finish", "completed", "done", generation: generation);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => !service.MailboxRunningForTests(child.Id), "stale pump exited").WaitAsync(Wait);
            var assignment = service.Store.FindSpawnAssignment("stale-assignment", child.Id)!;
            Assert.AreEqual("completed", (string?)assignment["status"]);
            Assert.AreEqual(generation, (string?)assignment["generation"]);
            Assert.AreEqual(0, child.Prompts.Count(p => p.Contains("continuation")));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteerDoesNotTakeEarlierForcedQueueReopening()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = false; });
        service.Store.CommitSpawnAssignment(child.Id, "reopen-task");
        var generation = (string)service.Store.FindSpawnAssignment("reopen-task", parent.Id)!["generation"]!;
        service.Store.TransitionSpawnAssignment(child.Id, "reopen-task", parent.Id, 1, "finish", "completed", "done", generation: generation);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            var first = await Send(client, parent, child.Id, "reopen work", "forced-reopen", delivery: "steer");
            Assert.AreEqual("queue", (string?)first?["delivery"]);
            Assert.AreEqual("reopensAssignment", (string?)first?["queueReason"]);
            var repeated = await Send(client, parent, child.Id, "reopen work", "forced-reopen", delivery: "steer");
            Assert.AreEqual("reopensAssignment", (string?)repeated?["queueReason"]);
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find("forced-reopen")?["forcedQueue"]);
            var second = await Send(client, parent, child.Id, "later correction", "after-reopen", delivery: "steer");
            Assert.AreEqual("steer", (string?)second?["delivery"]);
            await Task.Delay(200);
            Assert.IsTrue(child.Steers.IsEmpty);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => child.Prompts.Any(p => p.Contains("reopen work")) &&
                child.Prompts.Any(p => p.Contains("later correction")), "ordered queued turns").WaitAsync(Wait);
            var turns = child.Prompts.ToArray();
            Assert.IsTrue(Array.FindIndex(turns, p => p.Contains("reopen work")) < Array.FindIndex(turns, p => p.Contains("later correction")));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task UnreadBatchBlocksLaterSteerFromSameSender()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            service.ReplyMailbox.Accept("unread", sender.Id, target.Id, "earlier", delivery: "steer");
            var batch = service.ReplyMailbox.SteerCandidates(target.Id);
            Assert.IsTrue(service.ReplyMailbox.ClaimSteerBatch(batch));
            service.ReplyMailbox.MarkSteerBatchDelivered(batch, target.Id, new("old-turn", "host", "1"));
            service.ReplyMailbox.SettleSteerReadCheck(target.Id, "unread", false);
            await Send(client, sender, target.Id, "later", "later-steer", delivery: "steer");
            await Task.Delay(200);
            Assert.IsTrue(target.Steers.IsEmpty);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(p => p.Contains("earlier")) && target.Prompts.Any(p => p.Contains("later")), "ordered queued turns").WaitAsync(Wait);
            var turns = target.Prompts.ToArray();
            Assert.IsTrue(Array.FindIndex(turns, p => p.Contains("earlier")) < Array.FindIndex(turns, p => p.Contains("later")));
            Assert.IsTrue(target.Steers.IsEmpty);
        }
        finally { release.TrySetResult(); }
    }

    const string UnreadFirstText = "first correction";
    const string UnreadSecondText = "second correction";
    const string UnreadFirstId = "unread-first";
    const string UnreadSecondId = "unread-second";

    static void SeedUnreadReplay(Conductor service, Peer sender, Peer target)
    {
        service.Feed(target.Id).CaptureState(new JsonObject { ["modes"] = new JsonObject { ["currentModeId"] = "ask",
            ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "ask", ["name"] = "Ask" },
                new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } }) } });
        service.ReplyMailbox.Accept(UnreadFirstId, sender.Id, target.Id, UnreadFirstText, delivery: "queue");
        service.ReplyMailbox.Accept(UnreadSecondId, sender.Id, target.Id, UnreadSecondText, delivery: "steer");
        var batch = service.ReplyMailbox.SteerCandidates(target.Id);
        Assert.IsTrue(service.ReplyMailbox.ClaimSteerBatch(batch));
        service.ReplyMailbox.MarkSteerBatchDelivered(batch, target.Id, new("old-turn", "host", "1"));
        service.ReplyMailbox.SettleSteerReadCheck(target.Id, UnreadSecondId, false);
    }

    static Task<JsonNode?> SetUnreadReplayModeAsync(TestClient client, Peer target) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetMode,
            new JsonObject { ["sessionId"] = target.Id, ["modeId"] = "full" }).WaitAsync(Wait);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task UnreadReplayRequiresConsentForEveryMessage(bool allowSecond)
    {
        var sender = new Peer("alpha");
        var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, sender, target);
        SeedUnreadReplay(service, sender, target);

        var secondAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDecision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = (_, _, _) => { replay.TrySetResult(); return Task.CompletedTask; };
        client.Approve = request =>
        {
            Assert.AreEqual(sender.Id, request.SessionId);
            var text = (string?)request.ToolCall.RawInput?["text"];
            if (text == UnreadFirstText)
                return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "ask" });
            Assert.AreEqual(UnreadSecondText, text);
            secondAsked.TrySetResult();
            return secondDecision.Task;
        };
        try
        {
            await SetUnreadReplayModeAsync(client, target);
            service.QueueMailbox(target.Id);
            var firstEvent = await Task.WhenAny(secondAsked.Task, replay.Task).WaitAsync(Wait);
            Assert.AreSame(secondAsked.Task, firstEvent, "replay must wait for the second approval");
            Assert.IsTrue(target.Prompts.IsEmpty);
            Assert.IsFalse((bool?)service.ReplyMailbox.Find(UnreadFirstId)?["started"] == true);
            Assert.IsFalse((bool?)service.ReplyMailbox.Find(UnreadSecondId)?["started"] == true);
            secondDecision.TrySetResult(new SelectedPermissionOutcome { OptionId = allowSecond ? "ask" : "decline" });

            await LinkHarness.Until(() => !service.MailboxRunningForTests(target.Id), "replay settled").WaitAsync(Wait);
            var prompt = target.Prompts.Single();
            StringAssert.StartsWith(prompt, "[Unread message inserted in the previous turn]");
            StringAssert.Contains(prompt, UnreadFirstText);
            if (allowSecond)
            {
                StringAssert.Contains(prompt, UnreadSecondText);
                Assert.IsTrue(prompt.IndexOf(UnreadFirstText, StringComparison.Ordinal) < prompt.IndexOf(UnreadSecondText, StringComparison.Ordinal));
                Assert.IsNull(service.ReplyMailbox.Find(UnreadSecondId)?["error"]);
            }
            else
            {
                Assert.IsFalse(prompt.Contains(UnreadSecondText, StringComparison.Ordinal));
                StringAssert.Contains((string?)service.ReplyMailbox.Find(UnreadSecondId)?["error"], "The user declined");
                Assert.IsFalse((bool?)service.ReplyMailbox.Find(UnreadSecondId)?["started"] == true);
            }
            Assert.IsNull(service.ReplyMailbox.Find(UnreadFirstId)?["error"]);
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find(UnreadFirstId)?["delivered"]);
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find(UnreadSecondId)?["delivered"]);
            lock (client.Approvals)
                CollectionAssert.AreEqual(new[] { UnreadFirstText, UnreadSecondText }, client.Approvals
                    .Where(a => a.ToolCall.ToolCallId.StartsWith("gorynych-confirm-", StringComparison.Ordinal))
                    .Select(a => (string?)a.ToolCall.RawInput?["text"]).ToArray());
        }
        finally { secondDecision.TrySetResult(new RequestPermissionOutcomeCancelled()); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task UnreadReplayDeclineDuringRestartSurvivesRestart()
    {
        var dir = TestDirs.New();
        var sender = new Peer("alpha");
        var target = new Peer("beta") { SupportsSteer = true };
        var secondAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var service = Create(dir, sender, target))
        await using (var client = await TestClient.ConnectAsync(service))
        {
            await New(client, sender, target);
            service.Store.Update(sender.Id, "alpha", r => r.Draft = false, durable: true);
            service.Store.Update(target.Id, "beta", r => r.Draft = false, durable: true);
            SeedUnreadReplay(service, sender, target);
            await SetUnreadReplayModeAsync(client, target);
            client.Approve = request =>
            {
                if ((string?)request.ToolCall.RawInput?["text"] == UnreadFirstText)
                    return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "ask" });
                Assert.AreEqual(UnreadSecondText, (string?)request.ToolCall.RawInput?["text"]);
                secondAsked.TrySetResult();
                return decision.Task;
            };
            try
            {
                service.QueueMailbox(target.Id);
                await secondAsked.Task.WaitAsync(Wait);
                var restart = await HostTests.RestartAsync(service);
                Assert.AreEqual(true, (bool?)restart["restarted"]);
                Assert.IsTrue(service.Draining);
                decision.SetResult(new SelectedPermissionOutcome { OptionId = "decline" });
                await LinkHarness.Until(() => !service.MailboxRunningForTests(target.Id), "draining replay settled").WaitAsync(Wait);
                Assert.IsTrue(target.Prompts.IsEmpty);
            }
            finally { decision.TrySetResult(new RequestPermissionOutcomeCancelled()); }
        }

        await using var next = Create(dir, sender, target);
        StringAssert.Contains((string?)next.ReplyMailbox.Find(UnreadSecondId)?["error"], "The user declined");
        Assert.AreEqual(true, (bool?)next.ReplyMailbox.Find(UnreadSecondId)?["delivered"]);
        await LinkHarness.Until(() => (bool?)next.ReplyMailbox.Find(UnreadFirstId)?["delivered"] == true, "remaining row replayed").WaitAsync(Wait);
        Assert.IsNull(next.ReplyMailbox.Find(UnreadFirstId)?["error"]);
        var prompt = target.Prompts.Single();
        StringAssert.Contains(prompt, UnreadFirstText);
        Assert.IsFalse(prompt.Contains(UnreadSecondText, StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task UnreadReplayRetriesDeclineWriteWithoutFailingApprovedHead()
    {
        var sender = new Peer("alpha");
        var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, sender, target);
        SeedUnreadReplay(service, sender, target);
        await SetUnreadReplayModeAsync(client, target);
        var failures = 0;
        var sqlite = service.ReplyMailbox.SqliteForTests;
        client.Approve = request =>
        {
            if ((string?)request.ToolCall.RawInput?["text"] == UnreadFirstText)
                return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "ask" });
            Assert.AreEqual(UnreadSecondText, (string?)request.ToolCall.RawInput?["text"]);
            if (Volatile.Read(ref failures) == 0)
                sqlite.BeforeCommitForTests = () =>
                {
                    sqlite.BeforeCommitForTests = null;
                    Interlocked.Increment(ref failures);
                    throw new IOException("injected decline commit failure");
                };
            return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
        };
        service.QueueMailbox(target.Id);
        await LinkHarness.Until(() => !service.MailboxRunningForTests(target.Id), "replay after decline write retry settled").WaitAsync(Wait);

        Assert.AreEqual(1, Volatile.Read(ref failures));
        Assert.IsNull(service.ReplyMailbox.Find(UnreadFirstId)?["error"]);
        Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find(UnreadFirstId)?["delivered"]);
        StringAssert.Contains((string?)service.ReplyMailbox.Find(UnreadSecondId)?["error"], "The user declined");
        Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find(UnreadSecondId)?["delivered"]);
        var prompt = target.Prompts.Single();
        StringAssert.Contains(prompt, UnreadFirstText);
        Assert.IsFalse(prompt.Contains(UnreadSecondText, StringComparison.Ordinal));
        lock (client.Approvals)
            Assert.AreEqual(2, client.Approvals.Count(a => a.ToolCall.ToolCallId.StartsWith("gorynych-confirm-", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task RestartedSteerBatchIsFailedOnceWithOneNotice()
    {
        var dir = TestDirs.New(); var sender = new Peer("alpha"); var target = new Peer("beta");
        var service = Create(dir, sender, target);
        var client = await TestClient.ConnectAsync(service);
        await New(client, sender, target);
        service.Store.Update(sender.Id, "alpha", r => r.Draft = false, durable: true);
        service.Store.Update(target.Id, "beta", r => r.Draft = false, durable: true);
        service.ReplyMailbox.Accept("batch-one", sender.Id, target.Id, "first", delivery: "queue");
        service.ReplyMailbox.Accept("batch-two", sender.Id, target.Id, "second", delivery: "steer");
        var batch = service.ReplyMailbox.SteerCandidates(target.Id);
        Assert.IsTrue(service.ReplyMailbox.ClaimSteerBatch(batch));
        Assert.AreEqual("batch-two", (string?)service.ReplyMailbox.Find("batch-one")?["steerBatch"]);
        await client.DisposeAsync(); await service.DisposeAsync();
        await using var next = Create(dir, sender, target);
        await LinkHarness.Until(() => (bool?)next.ReplyMailbox.Find("batch-one")?["delivered"] == true &&
            (bool?)next.ReplyMailbox.Find("batch-two")?["delivered"] == true, "uncertain batch settled").WaitAsync(Wait);
        var rows = next.ReplyMailbox.Read(sender.Id, 0, 100);
        var notices = rows.Where(row => (string?)row["sender"] == "service" && ((string?)row["text"])?.Contains("processing is uncertain") == true).ToArray();
        Assert.AreEqual(1, notices.Length);
        Assert.IsTrue(target.Prompts.IsEmpty, "uncertain batch is never replayed");
    }

    [TestMethod]
    [DataRow("injected", false)]
    [DataRow("injected", true)]
    [DataRow("promptRequired", false)]
    [DataRow("refused", false)]
    [DataRow("uncertain", false)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_RunningTurn_HandlesOutcomeWithoutDuplicate(string outcome, bool childDefault)
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        target.Steer = _ => outcome switch
        {
            "refused" => throw AcpSteering.Refused("turnNotSteerable", "not now"),
            "uncertain" => throw new JsonRpcException(JsonRpcException.InternalError, "lost response"),
            _ => Task.FromResult<JsonNode?>(AcpSteering.Result(outcome)),
        };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { started.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await started.Task.WaitAsync(Wait);
            if (childDefault) service.Store.Update(sender.Id, "alpha", r => r.ParentSessionId = target.Id);
            var receipt = await Send(client, sender, target.Id, "correction", "steer-id", delivery: childDefault ? null : "steer");
            Assert.AreEqual("steer", (string?)receipt?["delivery"]);
            await LinkHarness.Until(() => !target.Steers.IsEmpty, "steer reached adapter").WaitAsync(Wait);
            if (outcome is "injected" or "uncertain")
            {
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("steer-id")?["delivered"] == true, "steer settled").WaitAsync(Wait);
                Assert.IsFalse(running.IsCompleted);
            }
            else
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("steer-id")?["started"] != true, "steer returned to queue").WaitAsync(Wait);
            release.TrySetResult(); await running.WaitAsync(Wait);
            if (outcome is "promptRequired" or "refused")
                await LinkHarness.Until(() => target.Prompts.Any(t => t.Contains("correction")), "queued fallback").WaitAsync(Wait);
            await service.BackgroundTurnsIdleAsync();
            Assert.AreEqual(outcome is "promptRequired" or "refused" ? 1 : 0, target.Prompts.Count(t => t.Contains("correction")));
            var rows = service.Feed(target.Id).Journal.ReadAll().OfType<JsonObject>().Where(u => (string?)u["_meta"]?[GorynychProtocol.MetaMailboxMessage] == "steer-id").ToList();
            if (outcome == "injected") { Assert.AreEqual(1, rows.Count); Assert.AreEqual(true, (bool?)rows[0]["_meta"]?[GorynychProtocol.MetaSteered]); }
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_BatchesEarlierSameSenderWithoutTakingOtherSender()
    {
        var sender = new Peer("alpha"); var other = new Peer("gamma"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, other, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, other, target);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { started.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await started.Task.WaitAsync(Wait);
            await Send(client, sender, target.Id, "first", "batch-first", delivery: "queue");
            await Send(client, other, target.Id, "foreign", "batch-other", delivery: "queue");
            await Send(client, sender, target.Id, "second", "batch-second", delivery: "steer");
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("batch-second")?["delivered"] == true, "batch delivered").WaitAsync(Wait);
            var inserted = target.Steers.Single();
            Assert.IsTrue(inserted.IndexOf("first", StringComparison.Ordinal) < inserted.IndexOf("second", StringComparison.Ordinal));
            Assert.IsFalse(inserted.Contains("foreign", StringComparison.Ordinal));
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find("batch-first")?["delivered"]);
            Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("batch-other")?["delivered"]);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(t => t.Contains("foreign")), "foreign queued message").WaitAsync(Wait);
            Assert.IsFalse(target.Prompts.Any(t => t.Contains("first") || t.Contains("second")));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_IdleStartsOrdinaryTurnAndDefaultsFollowRelationship()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta") { SupportsSteer = true }; var peer = new Peer("gamma");
        // The adapter is idle until this prompt arrives; it cannot inject into that turn yet.
        child.Steer = _ => Task.FromResult<JsonNode?>(AcpSteering.PromptRequiredResult());
        var childPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = (_, _, text) =>
        {
            if (text.Contains("child work", StringComparison.Ordinal)) childPrompt.TrySetResult();
            return Task.CompletedTask;
        };
        await using var service = Create(TestDirs.New(), parent, child, peer);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child, peer);
        service.Store.Update(child.Id, "beta", r => r.ParentSessionId = parent.Id);
        var childReceipt = await Send(client, parent, child.Id, "child work", "child-default");
        var peerReceipt = await Send(client, parent, peer.Id, "peer work", "peer-default");
        Assert.AreEqual("steer", (string?)childReceipt?["delivery"]);
        Assert.AreEqual("queue", (string?)peerReceipt?["delivery"]);
        try { await childPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            var item = service.ReplyMailbox.Find("child-default");
            Assert.Fail($"Idle child prompt did not arrive; mailbox={item?.ToJsonString() ?? "missing"}; " +
                $"turnGate={service.Feed(child.Id).TurnGate.CurrentCount}; steeringAttempts={child.Steers.Count}");
        }
        var reply = await Send(client, child, "child-default", "reply", "reply-default", reply: true);
        Assert.AreEqual("steer", (string?)reply?["delivery"]);
        var queued = await Send(client, child, parent.Id, "separate", "child-explicit", delivery: "queue");
        Assert.AreEqual("queue", (string?)queued?["delivery"]);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task IdleSteerRacingPumpFallsBackToOrdinaryTurn()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        target.Steer = _ => Task.FromResult<JsonNode?>(AcpSteering.PromptRequiredResult());
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var pumpAtClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePump = new ManualResetEventSlim();
        var entered = 0;
        service.BeforeSteerDispatchForTests = () => pumpAtClaim.Task.WaitAsync(Wait);
        service.BeforeMailboxMarkStarted = () =>
        {
            if (Interlocked.Exchange(ref entered, 1) != 0) return;
            pumpAtClaim.TrySetResult();
            if (!releasePump.Wait(Wait)) throw new TimeoutException("pump barrier");
        };
        service.AfterSteerClaimForTests = () => { steerClaimed.TrySetResult(); return Task.CompletedTask; };
        try
        {
            await Send(client, sender, target.Id, "idle-race", "idle-race-id", delivery: "steer");
            await steerClaimed.Task.WaitAsync(Wait);
            releasePump.Set();
            await LinkHarness.Until(() => target.Prompts.Any(text => text.Contains("idle-race")), "idle prompt after steer race", ms: 30000).WaitAsync(TimeSpan.FromSeconds(35));
            Assert.AreEqual(1, target.Steers.Count);
            Assert.AreEqual(1, target.Prompts.Count(text => text.Contains("idle-race")));
        }
        finally { releasePump.Set(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_UnsupportedAdapterLeavesMessageQueued()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta");
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { started.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await started.Task.WaitAsync(Wait);
            var receipt = await Send(client, sender, target.Id, "later", "unsupported-steer", delivery: "steer");
            Assert.AreEqual("queue", (string?)receipt?["delivery"]); Assert.AreEqual("notSupported", (string?)receipt?["queueReason"]);
            var retry = await Send(client, sender, target.Id, "later", "unsupported-steer", delivery: "steer");
            Assert.AreEqual("notSupported", (string?)retry?["queueReason"]);
            await Task.Delay(150);
            Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("unsupported-steer")?["started"]);
            Assert.IsTrue(target.Steers.IsEmpty);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(t => t.Contains("later")), "unsupported steer queued").WaitAsync(Wait);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_DoesNotTakeEarlierAutomaticPeerResult()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Prompt = async (_, _, text) => { if (text == "busy") { entered.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            var source = service.ReplyMailbox.Accept("result-source", target.Id, sender.Id, "question");
            var route = new PeerTurnIdentity("result-source", (long)source["sequence"]!, target.Id, sender.Id, "peer-prompt");
            Assert.IsTrue(service.ReplyMailbox.TryMarkStarted("result-source", sender.Id, route.Sequence, route));
            service.ReplyMailbox.MarkDelivered("result-source", sender.Id);
            var result = service.ReplyMailbox.SettlePeerTurn(route, "ended", "automatic result", producerEvidenceComplete: true);
            Assert.AreEqual("automatic_reply_accepted", (string?)result["state"]);
            await Send(client, sender, target.Id, "later correction", "after-result", delivery: "steer");
            await Task.Delay(150);
            Assert.IsTrue(target.Steers.IsEmpty, "an automatic result remains queued and cannot be batched into a steer");
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => target.Prompts.Any(t => t.Contains("automatic result")) &&
                target.Prompts.Any(t => t.Contains("later correction")), "queued result and correction").WaitAsync(Wait);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task SteeredMail_FullAccessConsentPrecedesInsertion()
    {
        var sender = new Peer("alpha"); var target = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), sender, target);
        await using var client = await TestClient.ConnectAsync(service); await New(client, sender, target);
        service.Feed(target.Id).CaptureState(new JsonObject { ["modes"] = new JsonObject { ["currentModeId"] = "full",
            ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } }) } });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permission = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Approve = _ => { asked.TrySetResult(); return permission.Task; };
        target.Prompt = async (_, _, text) => { if (text == "busy") { started.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = target.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await started.Task.WaitAsync(Wait);
            var sending = Send(client, sender, target.Id, "approved correction", "approved-steer", delivery: "steer");
            await asked.Task.WaitAsync(Wait);
            Assert.IsTrue(target.Steers.IsEmpty);
            permission.TrySetResult(new SelectedPermissionOutcome { OptionId = "ask" });
            await sending.WaitAsync(Wait);
            await LinkHarness.Until(() => !target.Steers.IsEmpty, "approved steer").WaitAsync(Wait);
        }
        finally { permission.TrySetResult(new RequestPermissionOutcomeCancelled()); release.TrySetResult(); await running.WaitAsync(Wait); }
    }

    [TestMethod]
    public async Task ReopeningOpenDelegationDoesNotWakeParentOrDeliverPendingMessage()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.ReplyMailbox.Accept("assignment", parent.Id, child.Id, "assigned", delegation: true);
        service.ReplyMailbox.Accept("pending", child.Id, parent.Id, "pending message");
        var generation = (string)service.ReplyMailbox.FindAssignment("assignment", child.Id)!["generation"]!;
        var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateAssignment, new JsonObject {
            ["source"] = "delegation", ["assignmentId"] = "assignment", ["generation"] = generation,
            ["expectedRevision"] = 1, ["operationId"] = "open-again", ["outcome"] = "open",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = child.Token } }).WaitAsync(Wait);
        Assert.AreEqual("open", (string?)result!["status"]);
        await service.BackgroundTurnsIdleAsync();
        await Task.Delay(300);
        Assert.IsTrue(parent.Prompts.IsEmpty, "the parent was not woken");
        Assert.AreNotEqual(true, (bool?)service.ReplyMailbox.Find("pending")!["delivered"]);
        // The pending row is deliverable: a real pump must wake the parent.
        service.QueueMailbox(parent.Id);
        await LinkHarness.Until(() => parent.Prompts.Any(p => p.Contains("pending message", StringComparison.Ordinal)), "pending message delivered").WaitAsync(Wait);
    }

    [TestMethod]
    public async Task ParentCancellationWithdrawsEarlierQueuedMessageButNotLaterMessage()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = false; });
        service.Store.CommitSpawnAssignment(child.Id, "spawn-task");
        var generation = (string)service.Store.FindSpawnAssignment("spawn-task", parent.Id)!["generation"]!;
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await Send(client, parent, child.Id, "old work", "old-child").WaitAsync(Wait);
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateAssignment, new JsonObject {
                ["source"] = "spawn", ["assignmentId"] = "spawn-task", ["generation"] = generation,
                ["expectedRevision"] = 1, ["operationId"] = "cancel", ["outcome"] = "cancelled", ["summary"] = "stop",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token } }).WaitAsync(Wait);
            await Send(client, parent, child.Id, "new work", "new-child").WaitAsync(Wait);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => child.Prompts.Any(p => p.Contains("new work", StringComparison.Ordinal)), "new message delivered").WaitAsync(Wait);
            await LinkHarness.Until(() => parent.Prompts.Any(p => p.Contains("old-child", StringComparison.Ordinal) && p.Contains("Cancelled", StringComparison.Ordinal)), "cancellation notice delivered").WaitAsync(Wait);
            Assert.IsFalse(child.Prompts.Any(p => p.Contains("old work", StringComparison.Ordinal)));
            StringAssert.Contains((string?)service.ReplyMailbox.Find("old-child")!["error"], "Cancelled");
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find("old-child")!["cancelled"]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task CompletionRacingReportAdmissionRebindsTheQueuedTurn()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = true; });
        service.Store.CommitSpawnAssignment(child.Id, "spawn-task");
        var generation = (string)service.Store.FindSpawnAssignment("spawn-task", parent.Id)!["generation"]!;
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        service.BeforeMailboxMarkStarted = () => { entered.Set(); if (!release.Wait(Wait)) throw new IOException("claim barrier timed out"); };
        try
        {
            await Send(client, parent, child.Id, "queued work", "raced-child").WaitAsync(Wait);
            Assert.IsTrue(await Task.Run(() => entered.Wait(Wait)));
            service.Store.TransitionSpawnAssignment(child.Id, "spawn-task", parent.Id, 1, "complete", "completed", "done", generation: generation);
            service.BeforeMailboxMarkStarted = null; release.Set();
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("raced-child")?["delivered"] == true, "raced continuation delivered").WaitAsync(Wait);
            var current = service.Store.FindSpawnAssignment("spawn-task", child.Id)!;
            Assert.AreEqual("open", (string?)current["status"]); Assert.AreNotEqual(generation, (string?)current["generation"]);
            var report = service.ReportStorage.List(child.Id).Items.Single(r => r.Identity.MessageId == "raced-child");
            Assert.AreEqual((string?)current["generation"], report.Identity.AssignmentGeneration);
            Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("queued work", StringComparison.Ordinal)));
        }
        finally { service.BeforeMailboxMarkStarted = null; release.Set(); }
    }

    [TestMethod]
    public async Task QueuedChildMessageIsDeliveredAfterAssignmentCompletes()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service); await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = true; });
        service.Store.CommitSpawnAssignment(child.Id, "spawn-task");
        var generation = (string)service.Store.FindSpawnAssignment("spawn-task", parent.Id)!["generation"]!;
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = async (_, _, text) => { if (text == "busy") { busy.TrySetResult(); await release.Task; } };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            await Send(client, parent, child.Id, "queued after busy", "queued-child").WaitAsync(Wait);
            service.Store.TransitionSpawnAssignment(child.Id, "spawn-task", parent.Id, 1, "complete", "completed", "done", generation: generation);
            release.TrySetResult(); await running.WaitAsync(Wait);
            await LinkHarness.Until(() => child.Prompts.Any(p => p.Contains("queued after busy", StringComparison.Ordinal)), "queued child message delivered").WaitAsync(Wait);
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("queued-child")?["delivered"] == true, "mailbox receipt delivered").WaitAsync(Wait);
            var current = service.Store.FindSpawnAssignment("spawn-task", child.Id)!;
            Assert.AreEqual("open", (string?)current["status"]);
            Assert.AreNotEqual(generation, (string?)current["generation"]);
            await LinkHarness.Until(() => service.ReportStorage.List(child.Id).Items.Any(r => r.Identity.MessageId == "queued-child" && r.Status != "reserved"), "continuation report captured").WaitAsync(Wait);
            var report = service.ReportStorage.List(child.Id).Items.Single(r => r.Identity.MessageId == "queued-child");
            Assert.AreEqual((string?)current["generation"], report.Identity.AssignmentGeneration);
            var blocked = service.Store.TransitionSpawnAssignment(child.Id, "spawn-task", child.Id, 1, "blocked", "blocked", "waiting", generation: (string)current["generation"]!);
            Assert.AreEqual("blocked", (string?)blocked["status"]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task DelegationWaitsForBusyTurnWithoutCancellingIt()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => r.ParentSessionId = parent.Id);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? promptAssignment = null;
        child.Prompt = async (_, prompt, text) =>
        {
            if (text == "busy") { busy.TrySetResult(); await release.Task; }
            else if (text.Contains("assignment_id task-1", StringComparison.Ordinal))
            {
                promptAssignment = (string?)prompt.Meta?[GorynychProtocol.MetaAssignmentId];
                delivered.TrySetResult();
            }
        };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            var receipt = await LegacyDelegationFixture.AcceptAsync(service, new JsonObject
            {
                ["sessionId"] = child.Id, ["text"] = "Implement the change",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token,
                    [GorynychProtocol.MetaMessageRequestId] = "task-1" },
            });
            Assert.AreEqual("task-1", (string?)receipt!["assignmentId"]);
            Assert.IsFalse(running.IsCompleted);
            Assert.AreEqual(1, child.Prompts.Count);
            release.TrySetResult();
            Assert.AreEqual(StopReason.EndTurn, (await running.WaitAsync(Wait)).StopReason);
            await delivered.Task.WaitAsync(Wait);
            Assert.AreEqual("task-1", promptAssignment, "adapter receives assignment metadata");
            await using var replayClient = await TestClient.ConnectAsync(service);
            await replayClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                { ["sessionId"] = child.Id, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
            var journal = replayClient.Snapshot().Single(u =>
                (string?)u["_meta"]?[GorynychProtocol.MetaMailboxMessage] == "task-1" &&
                (string?)u["sessionUpdate"] == "user_message_chunk");
            Assert.AreEqual("task-1", (string?)journal["_meta"]?[GorynychProtocol.MetaAssignmentId]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CancelBeforeDelegationClaimSuppressesJournalAndKeepsNextMessageDeliverable()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = false; });
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        service.BeforeMailboxMarkStarted = () => { entered.Set(); if (!release.Wait(Wait)) throw new IOException("claim barrier timed out"); };
        try
        {
            var receipt = await LegacyDelegationFixture.AcceptAsync(service, new JsonObject
            { ["sessionId"] = child.Id, ["text"] = "cancelled task", ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerToken] = parent.Token, [GorynychProtocol.MetaMessageRequestId] = "cancel-task" } }).WaitAsync(Wait);
            Assert.AreEqual("cancel-task", (string?)receipt!["assignmentId"]);
            Assert.IsTrue(await Task.Run(() => entered.Wait(Wait)), "worker reached the pre-claim barrier");
            var cancelled = service.ReplyMailbox.TransitionAssignment("cancel-task", parent.Id, 1, "cancel-op", "cancelled", "stop", generation: (string)service.ReplyMailbox.FindAssignment("cancel-task", parent.Id)!["generation"]!);
            Assert.AreEqual("suppressed", (string?)cancelled["delivery"]);
            await Send(client, parent, child.Id, "next ordinary", "next").WaitAsync(Wait);
            service.BeforeMailboxMarkStarted = null;
        }
        finally { release.Set(); }
        await LinkHarness.Until(() => child.Prompts.Any(p => p.Contains("next ordinary", StringComparison.Ordinal)), "next message delivered").WaitAsync(Wait);
        Assert.IsFalse(child.Prompts.Any(p => p.Contains("cancelled task", StringComparison.Ordinal)));
        var entries = service.Feed(child.Id).Journal.ReadAll();
        Assert.IsFalse(entries.Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaMailboxMessage] == "cancel-task"), "suppressed delegation is not journaled as a turn");
        Assert.AreEqual("cancelled", (string?)service.ReplyMailbox.FindAssignment("cancel-task", child.Id)!["status"]);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CancelAfterDelegationClaimDoesNotCancelNativeTurnOrLoseDelivery()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = false; });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellations = 0;
        child.Prompt = async (agent, _, text) =>
        {
            agent.Rpc.NotificationHandler = (method, _) => { if (method == AcpMethods.Agent.SessionCancel) Interlocked.Increment(ref cancellations); return Task.CompletedTask; };
            if (text.Contains("claimed-task", StringComparison.Ordinal)) { entered.TrySetResult(); await release.Task; }
        };
        try
        {
            await LegacyDelegationFixture.AcceptAsync(service, new JsonObject
            { ["sessionId"] = child.Id, ["text"] = "work after claim", ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerToken] = parent.Token, [GorynychProtocol.MetaMessageRequestId] = "claimed-task" } }).WaitAsync(Wait);
            await entered.Task.WaitAsync(Wait);
            Assert.AreEqual("started", (string?)service.ReplyMailbox.FindAssignment("claimed-task", parent.Id)!["delivery"]);
            service.ReplyMailbox.TransitionAssignment("claimed-task", parent.Id, 1, "cancel-op", "cancelled", "stop", generation: (string)service.ReplyMailbox.FindAssignment("claimed-task", parent.Id)!["generation"]!);
            Assert.AreEqual("started", (string?)service.ReplyMailbox.FindAssignment("claimed-task", parent.Id)!["delivery"]);
        }
        finally { release.TrySetResult(); }
        await LinkHarness.Until(() => (string?)service.ReplyMailbox.FindAssignment("claimed-task", child.Id)?["delivery"] == "delivered", "native turn completes normally").WaitAsync(Wait);
        Assert.AreEqual("cancelled", (string?)service.ReplyMailbox.FindAssignment("claimed-task", child.Id)!["status"]);
        Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("claimed-task", StringComparison.Ordinal)));
        Assert.AreEqual(0, Volatile.Read(ref cancellations), "assignment cancellation does not send session/cancel");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReusedDelegationIdDispatchesDistinctPromptAndReport()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = true; });
        service.ReplyMailbox.CapacityForTests = 1; service.ReplyMailbox.AssignmentCapacityForTests = 1;
        Task<JsonNode?> Delegate(string text) => LegacyDelegationFixture.AcceptAsync(service, new JsonObject
        { ["sessionId"] = child.Id, ["text"] = text, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token,
            [GorynychProtocol.MetaMessageRequestId] = "same" } });
        await Delegate("first incarnation").WaitAsync(Wait);
        await LinkHarness.Until(() => (string?)service.ReplyMailbox.FindAssignment("same", parent.Id)?["delivery"] == "delivered" &&
            service.ReportStorage.List(child.Id).Items.Any(r => r.Identity.MessageId == "same" && r.ProducerAck), "first delegation and report").WaitAsync(Wait);
        var old = service.ReplyMailbox.FindAssignment("same", parent.Id)!; var oldGeneration = (string)old["generation"]!;
        var oldReport = service.ReportStorage.List(child.Id).Items.Single(r => r.Identity.MessageId == "same");
        Assert.AreEqual(oldGeneration, oldReport.Identity.AssignmentGeneration);
        service.ReplyMailbox.TransitionAssignment("same", parent.Id, 1, "cancel-old", "cancelled", "done", generation: oldGeneration);
        // An already started coordinator notice pins its exact assignment until the
        // handoff settles; cancellation only removes a notice that has not started.
        await LinkHarness.Until(() =>
        {
            var row = service.ReplyMailbox.FindAssignment("same", parent.Id);
            return (row?["coordinatorNotice"] is not JsonObject notice || (bool?)notice["delivered"] == true) &&
                (row?["coordinatorPreviousNotice"] is not JsonObject previous || (bool?)previous["delivered"] == true);
        }, "previous notice settled before eviction").WaitAsync(Wait);
        service.ReplyMailbox.Accept("filler", parent.Id, child.Id, "filler", delegation: true);
        service.ReplyMailbox.TransitionAssignment("filler", parent.Id, 1, "cancel-filler", "cancelled", "stop", generation: (string)service.ReplyMailbox.FindAssignment("filler", parent.Id)!["generation"]!);
        await Delegate("second incarnation").WaitAsync(Wait);
        var generation = (string)service.ReplyMailbox.FindAssignment("same", child.Id)!["generation"]!;
        Assert.AreNotEqual(oldGeneration, generation);
        await Delegate("second incarnation").WaitAsync(Wait);
        await LinkHarness.Until(() => service.ReportStorage.List(child.Id).Items.Count(r => r.Identity.MessageId == "same" && r.ProducerAck) == 2,
            "both distinct reports published").WaitAsync(Wait);
        var reports = service.ReportStorage.List(child.Id).Items.Where(r => r.Identity.MessageId == "same").ToArray();
        Assert.AreEqual(2, reports.Select(r => r.Identity.PromptId).Distinct().Count());
        Assert.AreEqual(2, reports.Select(r => r.Identity.TurnKey).Distinct().Count());
        Assert.IsTrue(reports.Any(r => r.Identity.AssignmentGeneration == generation));
        Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("first incarnation", StringComparison.Ordinal)));
        Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("second incarnation", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task OrdinaryCompositeIdsCannotCollideWithDelegationPromptOrReportKeys()
    {
        var parent = new Peer("alpha"); var child = new Peer("beta");
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.Update(child.Id, "beta", r => { r.ParentSessionId = parent.Id; r.ReportToParent = true; });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Prompt = async (_, _, text) => { if (text == "busy") { entered.TrySetResult(); await release.Task; } };
        var busy = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            var receipt = await LegacyDelegationFixture.AcceptAsync(service, new JsonObject
            { ["sessionId"] = child.Id, ["text"] = "delegated body", ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerToken] = parent.Token, [GorynychProtocol.MetaMessageRequestId] = "same" } }).WaitAsync(Wait);
            Assert.AreEqual("same", (string?)receipt!["assignmentId"]);
            var generation = (string)service.ReplyMailbox.FindAssignment("same", parent.Id)!["generation"]!;
            var oldPromptCollision = "same-" + generation;
            var oldTurnCollision = "same:" + generation;
            await Send(client, parent, child.Id, "ordinary prompt collision", oldPromptCollision).WaitAsync(Wait);
            await Send(client, parent, child.Id, "ordinary report collision", oldTurnCollision).WaitAsync(Wait);
            release.TrySetResult(); await busy.WaitAsync(Wait);
            await LinkHarness.Until(() => service.ReportStorage.List(child.Id).Items.Count(r => r.ProducerAck &&
                r.Identity.MessageId is { } id && (id == "same" || id == oldPromptCollision || id == oldTurnCollision)) == 3,
                "all three independent reports published").WaitAsync(Wait);
            var reports = service.ReportStorage.List(child.Id).Items.Where(r => r.Identity.MessageId is { } id &&
                (id == "same" || id == oldPromptCollision || id == oldTurnCollision)).ToArray();
            Assert.AreEqual(3, reports.Select(r => r.Identity.PromptId).Distinct().Count());
            Assert.AreEqual(3, reports.Select(r => r.Identity.TurnKey).Distinct().Count());
            Assert.AreEqual(ReportCause.Delegation, reports.Single(r => r.Identity.MessageId == "same").Identity.Cause);
            Assert.AreEqual(generation, reports.Single(r => r.Identity.MessageId == "same").Identity.AssignmentGeneration);
            Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("delegated body", StringComparison.Ordinal)));
            Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("ordinary prompt collision", StringComparison.Ordinal)));
            Assert.AreEqual(1, child.Prompts.Count(p => p.Contains("ordinary report collision", StringComparison.Ordinal)));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task BusyRecipient_DoesNotBlockSend_AndReplyWakesOriginalSender()
    {
        var a = new Peer("alpha"); var b = new Peer("beta");
        await using var service = Create(TestDirs.New(), a, b);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string original = "original";
        b.Prompt = async (_, _, text) =>
        {
            if (text == "busy") { busy.SetResult(); await release.Task; }
            else await Send(client, b, original, "review complete", "answer", reply: true);
        };
        a.Prompt = (_, _, text) =>
        {
            if (text.Contains("reply_to original", StringComparison.Ordinal)) replied.TrySetResult();
            return Task.CompletedTask;
        };
        var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = b.Id, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await busy.Task.WaitAsync(Wait);
            var receipt = await Send(client, a, b.Id, "please review", original).WaitAsync(Wait);
            Assert.AreEqual("accepted", (string?)receipt!["status"]);
            Assert.IsFalse(running.IsCompleted);
            Assert.AreEqual(1, b.Prompts.Count);
            release.SetResult();
            await running.WaitAsync(Wait);
            await replied.Task.WaitAsync(Wait);
            var delivered = b.Prompts.Last();
            StringAssert.Contains(delivered, "message_id original");
            StringAssert.Contains(delivered, "reply_message");
            Assert.IsFalse(delivered.Contains("Do not call ask_agent", StringComparison.Ordinal));
            await Send(client, a, b.Id, "please review", original).WaitAsync(Wait);
            Assert.AreEqual(2, b.Prompts.Count, "retry does not enqueue the same request twice");
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ReviewerCanMessageAnotherReviewer_AndForeignReplyIsRejected()
    {
        var a = new Peer("alpha"); var b = new Peer("beta"); var c = new Peer("gamma");
        await using var service = Create(TestDirs.New(), a, b, c);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b, c);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Prompt = async (_, _, _) => { await Send(client, b, c.Id, "discuss finding", "reviewer-message"); };
        c.Prompt = (_, _, _) => { received.TrySetResult(); return Task.CompletedTask; };
        await Send(client, a, b.Id, "review", "review-request");
        await received.Task.WaitAsync(Wait);
        var forged = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send(client, c, "review-request", "forged", reply: true));
        Assert.AreEqual(JsonRpcException.InvalidParams, forged.Code);
    }

    [TestMethod]
    public async Task PendingMessage_IsRecoveredAfterRestart_AndAnInterruptedHandoffIsNotReplayed()
    {
        var directory = TestDirs.New();
        var a = new Peer("alpha"); var b = new Peer("beta");
        await using (var first = Create(directory, a, b))
        await using (var client = await TestClient.ConnectAsync(first))
        {
            await New(client, a, b);
            foreach (var p in new[] { a, b })
                await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                    new PromptRequest { SessionId = p.Id, Prompt = [new TextContent { Text = "create native history" }] });
        }
        var stored = new MailboxStore(TestDirs.StoragePath(Path.Combine(directory, "mailbox.json")));
        stored.Accept("pending", a.Id, b.Id, "recover me");
        stored.Accept("pending-delegation", a.Id, b.Id, "recover assignment", delegation: true);
        stored.Accept("uncertain", a.Id, b.Id, "do not duplicate me");
        stored.MarkStarted("uncertain", b.Id);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delegated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Prompt = (_, _, text) => { if (text.Contains("recover me", StringComparison.Ordinal)) delivered.TrySetResult();
            if (text.Contains("assignment_id pending-delegation", StringComparison.Ordinal)) delegated.TrySetResult(); return Task.CompletedTask; };
        a.Prompt = (_, _, text) => { if (text.Contains("processing is uncertain", StringComparison.Ordinal)) failure.TrySetResult(); return Task.CompletedTask; };
        await using var next = Create(directory, a, b);
        await delivered.Task.WaitAsync(Wait);
        await delegated.Task.WaitAsync(Wait);
        await failure.Task.WaitAsync(Wait);
        Assert.IsFalse(b.Prompts.Any(p => p.Contains("do not duplicate me", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ArrivalsAtTurnEnd_AreNotStranded()
    {
        const int messageCount = 50;
        var a = new Peer("alpha"); var b = new Peer("beta");
        await using var service = Create(TestDirs.New(), a, b);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b);
        var count = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Prompt = (_, _, _) => { if (Interlocked.Increment(ref count) == messageCount) done.TrySetResult(); return Task.CompletedTask; };
        for (var i = 0; i < messageCount; i++) await Send(client, a, b.Id, "message " + i, "turn-race-" + i);
        try { await done.Task.WaitAsync(Wait); }
        catch (TimeoutException)
        {
            var rows = service.ReplyMailbox.Read(b.Id, after: 0, limit: 100);
            var undelivered = rows.Where(row => (bool?)row["delivered"] != true).ToArray();
            var queued = undelivered.Where(row => (bool?)row["started"] != true).Select(row => (string?)row["id"]);
            var started = undelivered.Where(row => (bool?)row["started"] == true).Select(row => (string?)row["id"]);
            var failed = rows.Where(row => row["error"] is not null).Select(row => $"{row["id"]}: {row["error"]}");
            var delivered = rows.Count(row => (bool?)row["delivered"] == true && row["error"] is null);
            var feed = service.Feed(b.Id);
            Assert.Fail($"Timed out draining {b.Id}: {delivered}/{messageCount} delivered, {Volatile.Read(ref count)} prompts observed, " +
                $"{rows.Count} mailbox rows found. Worker running: {service.MailboxRunningForTests(b.Id)}, " +
                $"turn gate held: {feed.TurnGate.CurrentCount == 0}, forward gate held: {feed.ForwardGate.CurrentCount == 0}.\n" +
                $"Queued: [{string.Join(", ", queued)}]\nStarted and undelivered: [{string.Join(", ", started)}]\n" +
                $"Failed: [{string.Join(", ", failed)}]");
        }
        Assert.AreEqual(messageCount, count);
        Assert.AreEqual(messageCount, b.Prompts.Distinct().Count());
    }

    [TestMethod]
    public async Task ArrivalWhileMailboxWorkerExits_IsDelivered()
    {
        var a = new Peer("alpha"); var b = new Peer("beta");
        await using var service = Create(TestDirs.New(), a, b);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b);
        var queueEmpty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeforeMailboxWorkerExitForTests = async () =>
        {
            if (queueEmpty.TrySetResult()) await releaseWorker.Task;
        };
        try
        {
            await Send(client, a, b.Id, "first message", "turn-race-first");
            await queueEmpty.Task.WaitAsync(Wait);

            // The first worker has seen an empty queue, but still owns the worker slot.
            // Accepting the next message cannot schedule another worker until it leaves.
            await Send(client, a, b.Id, "second message", "turn-race-second");
            Assert.IsTrue(service.MailboxRunningForTests(b.Id));
        }
        finally { releaseWorker.TrySetResult(); }

        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("turn-race-second")?["delivered"] == true &&
            !service.MailboxRunningForTests(b.Id), "both mailbox turns to finish");
        Assert.IsNull(service.ReplyMailbox.Find("turn-race-first")?["error"]);
        Assert.IsNull(service.ReplyMailbox.Find("turn-race-second")?["error"]);
        var prompts = b.Prompts.ToArray();
        Assert.AreEqual(2, prompts.Length);
        StringAssert.Contains(prompts[0], "first message");
        StringAssert.Contains(prompts[1], "second message");
    }

    [TestMethod]
    public async Task HandoffAlone_DoesNotClearTheDurableUncertaintyClaim()
    {
        var directory = TestDirs.New();
        var a = new Peer("alpha"); var b = new Peer("beta");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Prompt = async (_, _, _) => { entered.TrySetResult(); await release.Task; };
        await using var service = Create(directory, a, b);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b);
        try
        {
            await Send(client, a, b.Id, "held native processing", "handoff");
            await entered.Task.WaitAsync(Wait);
            var saved = new MailboxStore(TestDirs.StoragePath(Path.Combine(directory, "mailbox.json"))).Find("handoff")!;
            Assert.AreEqual(true, (bool?)saved["started"]);
            Assert.AreEqual(false, (bool?)saved["delivered"], "transport write must not erase restart uncertainty before adapter response");
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task RetainedReplyReceipt_CanBeRetriedAfterItsOriginalIsEvicted()
    {
        var directory = TestDirs.New();
        var b = new Peer("beta");
        await using (var first = Create(directory, b))
        await using (var client = await TestClient.ConnectAsync(first))
        {
            await New(client, b);
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = b.Id, Prompt = [new TextContent { Text = "create native history" }] });
        }
        var stored = new MailboxStore(TestDirs.StoragePath(Path.Combine(directory, "mailbox.json")), 2);
        const string outside = "outside:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        stored.Accept("original", outside, b.Id, "review");
        stored.MarkDelivered("original", b.Id);
        stored.Accept("retained-reply", b.Id, outside, "answer", "original");
        stored.Accept("filler", b.Id, outside, "next");
        Assert.IsNull(stored.Find("original"));
        await using var next = Create(directory, b);
        await using var back = await TestClient.ConnectAsync(next);
        var receipt = await Send(back, b, "original", "answer", "retained-reply", reply: true);
        Assert.AreEqual("accepted", (string?)receipt!["status"]);
    }

    [TestMethod]
    public async Task FailedMailboxTurn_ReportsItsOutcomeToTheChildsParent()
    {
        var a = new Peer("alpha"); var b = new Peer("beta");
        await using var service = Create(TestDirs.New(), a, b);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, a, b);
        service.Store.Update(b.Id, "beta", r => { r.ParentSessionId = a.Id; r.ReportToParent = true; });
        var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Prompt = (_, _, text) =>
        {
            if (text.StartsWith("[Report", StringComparison.Ordinal) && text.Contains("responder failed", StringComparison.Ordinal)) report.TrySetResult();
            return Task.CompletedTask;
        };
        b.Prompt = (_, _, _) => throw new JsonRpcException(JsonRpcException.InternalError, "responder failed");
        await Send(client, a, b.Id, "review", "failed-child-turn");
        await report.Task.WaitAsync(Wait);
    }

    [TestMethod]
    public async Task SendAndReply_KeepTheFullAccessApprovalBoundary()
    {
        var a = new LifecycleAgent("dsh", canDelete: false) { ReportsModes = true };
        var b = new LifecycleAgent("kimi", canDelete: true) { ReportsModes = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "permissions",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [a.Adapter, b.Adapter]);
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> Make(string agent) => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } })).SessionId;
        Task Mode(string id, string mode) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = id, ["configId"] = "mode", ["value"] = mode });
        Task<JsonNode?> Message(string token, string target, string id, bool reply) => client.Rpc.SendRequestAsync(
            reply ? GorynychProtocol.MethodReplyMessage : GorynychProtocol.MethodSendMessage, new JsonObject
            { [reply ? "messageId" : "sessionId"] = target, ["text"] = "read-only review", ["_meta"] = new JsonObject
            { [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = id } });
        var aid = await Make("dsh"); var bid = await Make("kimi");
        await Mode(aid, "full"); await Mode(bid, "ask");
        await Message(a.Tokens[aid], bid, "permission-original", false);
        await LinkHarness.Until(() => { lock (b.Prompts) return b.Prompts.Count >= 1; }, "original message delivered");
        Assert.AreEqual(0, client.Approvals.Count);
        client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Message(b.Tokens[bid], "permission-original", "denied-reply", true));
        Assert.AreEqual(1, client.Approvals.Count, "a reply into full access needs the same approval as a new message");
        await Mode(aid, "ask"); await Mode(bid, "full");
        client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "ask" });
        await Message(a.Tokens[aid], bid, "allowed-send", false);
        await LinkHarness.Until(() => { lock (b.Prompts) return b.Prompts.Count >= 2; }, "approved message delivered");
        Assert.AreEqual(2, client.Approvals.Count, "consent is preserved across the delivery queue");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DirectParentSendAndReplySkipOnlyMailboxApproval(bool fullAtSpawn)
    {
        var parents = new LifecycleAgent("dsh", canDelete: false) { ReportsModes = true };
        var children = new LifecycleAgent("kimi", canDelete: true) { ReportsModes = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "permissions",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parents.Adapter, children.Adapter]);
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> Make() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "dsh" } })).SessionId;
        Task Mode(string id, string mode) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = id, ["configId"] = "mode", ["value"] = mode });
        Task<JsonNode?> Message(string token, string target, string id, bool reply = false) => client.Rpc.SendRequestAsync(
            reply ? GorynychProtocol.MethodReplyMessage : GorynychProtocol.MethodSendMessage, new JsonObject
            { [reply ? "messageId" : "sessionId"] = target, ["text"] = "next item", ["delivery"] = "queue", ["_meta"] = new JsonObject
            { [GorynychProtocol.MetaPeerToken] = token, [GorynychProtocol.MetaMessageRequestId] = id } }).WaitAsync(Wait);
        int ApprovalCount(string prefix)
        {
            lock (client.Approvals)
                return client.Approvals.Count(a => a.ToolCall.ToolCallId.StartsWith(prefix, StringComparison.Ordinal));
        }
        var grandparent = await Make(); var parent = await Make(); var peer = await Make();
        service.Store.Update(parent, "dsh", r => r.ParentSessionId = grandparent, durable: true);
        client.Approve = request =>
        {
            if (request.ToolCall.ToolCallId.StartsWith("gorynych-spawn-", StringComparison.Ordinal))
            {
                Assert.IsNull(service.Store.Get("kimi-1")!.ParentSessionId, "prepared child has no committed parent link");
                return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "start" });
            }
            return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
        };
        var spawned = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn,
            new JsonObject { ["agent"] = "kimi", ["prompt"] = "initial item", ["report"] = false,
                ["mode"] = fullAtSpawn ? "full" : "ask",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parents.Tokens[parent] } }).WaitAsync(Wait);
        var child = (string)spawned!["sessionId"]!;
        Assert.AreEqual(parent, service.Store.Get(child)!.ParentSessionId);
        await service.BackgroundTurnsIdleAsync().WaitAsync(Wait);
        if (!fullAtSpawn) await Mode(child, "full");

        await Message(parents.Tokens[parent], child, "parent-send");
        await Message(children.Tokens[child], parent, "original-from-child");
        await Message(parents.Tokens[parent], "original-from-child", "parent-reply", reply: true);
        await LinkHarness.Until(() => new[] { "parent-send", "parent-reply" }
            .All(id => (bool?)service.ReplyMailbox.Find(id)?["delivered"] == true), "parent send and reply delivered").WaitAsync(Wait);
        foreach (var id in new[] { "parent-send", "parent-reply" })
            Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find(id)!["approvedFullAccess"]);
        Assert.AreEqual(1, ApprovalCount("gorynych-spawn-"));
        Assert.AreEqual(0, ApprovalCount("gorynych-confirm-"));

        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Message(parents.Tokens[peer], child, "peer-refused"));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Message(parents.Tokens[grandparent], child, "grandparent-refused"));
        await client.Rpc.RequestAsync<LoadSessionRequest, LoadSessionResponse>(AcpMethods.Agent.SessionLoad,
            new LoadSessionRequest { SessionId = child, Cwd = Path.GetTempPath(), McpServers = [] }).WaitAsync(Wait);
        await Mode(child, "ask"); await Mode(parent, "full");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Message(children.Tokens[child], parent, "reverse-refused"));
        Assert.AreEqual(3, ApprovalCount("gorynych-confirm-"));
    }

    [TestMethod]
    [DataRow("queue", false)]
    [DataRow("queue", true)]
    [DataRow("steer", false)]
    [DataRow("steer", true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ParentDeletedBeforeHandoff_CannotReachFullAccessChild(string delivery, bool reply)
    {
        const string messageId = "deletion-race";
        var parent = new Peer("alpha");
        var child = new Peer("beta") { SupportsSteer = true };
        await using var service = Create(TestDirs.New(), parent, child);
        await using var client = await TestClient.ConnectAsync(service);
        await New(client, parent, child);
        service.Store.CommitSpawnAssignment(child.Id, "spawn-test", parentSessionId: parent.Id);
        service.Feed(child.Id).CaptureState(new JsonObject { ["modes"] = new JsonObject { ["currentModeId"] = "full",
            ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } }) } });
        if (reply)
        {
            await Send(client, child, parent.Id, "initial item", "original-from-child", delivery: "queue");
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("original-from-child")?["delivered"] == true,
                "original message delivered").WaitAsync(Wait);
        }

        var reachedHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? running = null;
        if (delivery == "steer")
        {
            var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            child.Prompt = async (_, _, text) =>
            {
                if (text != "current item") return;
                turnStarted.TrySetResult();
                await releaseTurn.Task.WaitAsync(Wait);
            };
            service.BeforeSteerForwardForTests = async () =>
            {
                reachedHandoff.TrySetResult();
                await releaseHandoff.Task.WaitAsync(Wait);
            };
            running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = child.Id, Prompt = [new TextContent { Text = "current item" }] });
            await turnStarted.Task.WaitAsync(Wait);
        }
        else
        {
            service.BeforeMailboxMarkStarted = () =>
            {
                reachedHandoff.TrySetResult();
                releaseHandoff.Task.WaitAsync(Wait).GetAwaiter().GetResult();
            };
        }
        try
        {
            var receipt = await Send(client, parent, reply ? "original-from-child" : child.Id,
                "next item", messageId, reply, delivery).WaitAsync(Wait);
            Assert.AreEqual("accepted", (string?)receipt?["status"]);
            Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find(messageId)!["approvedFullAccess"]);
            await reachedHandoff.Task.WaitAsync(Wait);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete,
                new JsonObject { ["sessionId"] = parent.Id }).WaitAsync(Wait);
            Assert.IsFalse(service.Store.Get(parent.Id) is { Deleted: false });
            releaseHandoff.TrySetResult();
            if (running is not null)
            {
                await LinkHarness.Until(() => service.ReplyMailbox.Find(messageId) is { } item &&
                    ((bool?)item["started"] != true || (bool?)item["delivered"] == true),
                    "steer claim settled").WaitAsync(Wait);
                releaseTurn.TrySetResult();
                await running.WaitAsync(Wait);
            }

            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find(messageId)?["delivered"] == true,
                "mail settled").WaitAsync(Wait);
            Assert.IsFalse(child.Prompts.Any(text => text.Contains("next item", StringComparison.Ordinal)));
            Assert.IsTrue(child.Steers.IsEmpty);
            StringAssert.Contains((string?)service.ReplyMailbox.Find(messageId)?["error"], $"Unknown session {parent.Id}");
        }
        finally
        {
            releaseHandoff.TrySetResult();
            releaseTurn.TrySetResult();
            if (running is not null) await running.WaitAsync(Wait);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedMailRechecksModeBeforeDelivery(bool directParent)
    {
        var parent = new LifecycleAgent("dsh", canDelete: false) { ReportsModes = true };
        var child = new LifecycleAgent("kimi", canDelete: true) { ReportsModes = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "delegation-mode",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [parent.Adapter, child.Adapter]);
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> Make(string agent) => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } })).SessionId;
        Task Mode(string id, string mode) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = id, ["configId"] = "mode", ["value"] = mode });
        var parentId = await Make("dsh"); var childId = await Make("kimi");
        if (directParent) service.Store.CommitSpawnAssignment(childId, "queued-parent", parentSessionId: parentId);
        await Mode(parentId, "ask"); await Mode(childId, "ask");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.DuringPrompt = async (_, _) => { entered.TrySetResult(); await release.Task; };
        var busy = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = childId, Prompt = [new TextContent { Text = "busy" }] });
        try
        {
            await entered.Task.WaitAsync(Wait);
            var request = new JsonObject
            {
                ["sessionId"] = childId, ["text"] = "next item", ["delivery"] = "queue",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Tokens[parentId],
                    [GorynychProtocol.MetaMessageRequestId] = "mode-delegation" },
            };
            var result = directParent ? await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, request) :
                await LegacyDelegationFixture.AcceptAsync(service, request);
            Assert.AreEqual("accepted", (string?)result!["status"]);
            Assert.AreEqual(0, client.Approvals.Count);
            await Mode(childId, "full");
            client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
            release.TrySetResult();
            await busy.WaitAsync(Wait);
            if (directParent)
            {
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("mode-delegation")?["delivered"] == true,
                    "parent mail delivered").WaitAsync(Wait);
                Assert.AreEqual(0, client.Approvals.Count);
                Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find("mode-delegation")!["approvedFullAccess"]);
            }
            else
            {
                await LinkHarness.Until(() => client.Approvals.Count == 1, "delivery-time approval");
                await LinkHarness.Until(() => { lock (parent.Prompts) return parent.Prompts.Any(p => p.Text.Contains("mode-delegation", StringComparison.Ordinal)); }, "delivery failure notice");
                lock (child.Prompts) Assert.IsFalse(child.Prompts.Any(p => p.Text.Contains("mode-delegation", StringComparison.Ordinal)));
            }
        }
        finally { release.TrySetResult(); }
    }
}
