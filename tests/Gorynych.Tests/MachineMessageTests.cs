using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MachineMessageTests
{
    static ScriptedAdapter Adapter(ConcurrentQueue<string> prompts) => new("fake", (agent, request, ct) =>
    {
        if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(ScriptedAgent.Init());
        if (request.Method == AcpMethods.Agent.SessionResume) return Task.FromResult<JsonNode?>(new JsonObject());
        if (request.Method == AcpMethods.Agent.SessionPrompt)
        {
            prompts.Enqueue((string?)request.Params?["prompt"]?[0]?["text"] ?? "");
            return Task.FromResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        }
        throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
    });

    static JsonObject Wire(string key, string text, string target = "work-id") => new()
    {
        ["sessionId"] = target, ["text"] = text,
        ["from"] = new JsonObject { ["sessionId"] = "home-id", ["agent"] = "fake", ["title"] = "Home", ["machine"] = "home" },
        ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = key },
    };

    static void Add(Conductor service, string id, string title) =>
        service.Store.Update(id, "fake", row => { row.Title = title; row.Cwd = Path.GetTempPath(); });

    static async Task Wait(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (!condition()) await Task.Delay(40, timeout.Token);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task RefusedHoldNoticeDoesNotBlockLaterValidNotice()
    {
        var workDir = TestDirs.New(); var homeDir = TestDirs.New();
        var pipe = "gorynych-peer-notice-" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        PeerConfiguration.Write(PeerConfiguration.PathIn(homeDir), [new PeerEntry("work", executable, ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var workPrompts = new ConcurrentQueue<string>(); var homePrompts = new ConcurrentQueue<string>();
        await using var work = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
        Add(work, "work-id", "Work");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        await using var home = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [Adapter(homePrompts)]);
        Add(home, "home-id", "Home");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null && home.PeerListAsync(null, false, CancellationToken.None)
                .GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!.AsArray().Count > 0);
            var denied = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.MachineConnection("work")!.SendRequestAsync(
                GorynychProtocol.MethodStopSession, new JsonObject { ["sessionId"] = "work-id" }));
            StringAssert.Contains(denied.Message, "only stop your own immediate child");
            var sent = await home.SendMachineMessageAsync("home-id", "work-id", "original", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("forced", (string?)sent?["queueReason"]);
            var original = (string)sent!["messageId"]!;
            var source = work.ReplyMailbox.Find(original)!;
            var sender = (string)source["sender"]!;
            JsonArray Target(string id) => new(new JsonObject { ["sender"] = sender, ["original"] = id, ["machineOrigin"] = source["machineOrigin"]!.DeepClone() });
            var now = DateTimeOffset.UtcNow;
            work.ReplyMailbox.EnqueueHoldNotices("work-id", new SessionHold { Owner = "user", Since = now, Sequence = 1 }, Target(Guid.NewGuid().ToString("N")));
            work.ReplyMailbox.EnqueueHoldNotices("work-id", new SessionHold { Owner = "user", Since = now.AddTicks(1), Sequence = 2 }, Target(original));
            work.QueueMailbox(sender);
            await Wait(() => homePrompts.Any(p => p.Contains("user stopped")));
            await Wait(() => work.ReplyMailbox.Read(sender, 0, 10)
                .Any(item => (string?)item["holdOriginal"] == original && (bool?)item["delivered"] == true));
            var notices = work.ReplyMailbox.Read(sender, 0, 10).Where(e => e["holdMachine"] is not null).ToArray();
            Assert.AreEqual(2, notices.Length);
            Assert.IsNotNull(notices[0]["error"]);
            Assert.IsNull(notices[1]["error"]);
            Assert.AreEqual(true, (bool?)notices[1]["delivered"]);
            home.Store.Update("home-id", "fake", r => r.Archived = true, durable: true);
            work.ReplyMailbox.EnqueueHoldNotices("work-id", new SessionHold { Owner = "user", Since = now.AddTicks(2), Sequence = 3 }, Target(original));
            work.QueueMailbox(sender);
            await Wait(() => work.ReplyMailbox.Read(sender, 0, 10).Count(e => e["holdMachine"] is not null && e["error"] is not null) == 2);
            var archived = work.ReplyMailbox.Read(sender, 0, 10).Last(e => e["holdMachine"] is not null);
            StringAssert.Contains((string)archived["error"]!, "is archived; the hold notice was not delivered");
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task HeldRemoteReceiptsAndWaitingSenderNotice()
    {
        var workDir = TestDirs.New(); var homeDir = TestDirs.New();
        var pipe = "gorynych-peer-hold-" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        PeerConfiguration.Write(PeerConfiguration.PathIn(homeDir), [new PeerEntry("work", executable, ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var workPrompts = new ConcurrentQueue<string>(); var homePrompts = new ConcurrentQueue<string>();
        await using var work = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
        Add(work, "work-id", "Work");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        await using var home = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [Adapter(homePrompts)]);
        Add(home, "home-id", "Home");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null && home.PeerListAsync(null, false, CancellationToken.None)
                .GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!.AsArray().Count > 0);
            var gate = work.Feed("work-id").TurnGate; await gate.WaitAsync();
            string original;
            try
            {
                var sent = await home.SendMachineMessageAsync("home-id", "work-id", "waiting", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
                original = (string)sent!["messageId"]!;
                await work.CancelSessionAsync("work-id", new JsonObject { ["sessionId"] = "work-id" });
                var held = await home.SendMachineMessageAsync("home-id", "work-id", "later", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
                Assert.AreEqual("held", (string?)held?["status"]); Assert.AreEqual("user", (string?)held?["heldBy"]);
                Assert.AreEqual("hold", (string?)held?["queueReason"]);
                Assert.AreEqual("work-id", (string?)held?["session_id"]);
                await Wait(() => home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!
                    .AsArray().Any(s => (string?)s?["session_id"] == "work-id" && (string?)s?["status"] == "held (stopped by the user)"));
            }
            finally { gate.Release(); }
            await Wait(() => homePrompts.Any(p => p.Contains("user stopped")));
            Assert.AreEqual(1, homePrompts.Count(p => p.Contains("user stopped")));
            StringAssert.Contains(homePrompts.Single(p => p.Contains("user stopped")), "work-id");
            Assert.IsFalse(workPrompts.Any(p => p.Contains("waiting") || p.Contains("later")));
            await home.CancelSessionAsync("home-id", new JsonObject { ["sessionId"] = "home-id" });
            var reply = await work.SendMachineReplyAsync("work-id", original, "reply to held home", Guid.NewGuid().ToString("N"), CancellationToken.None);
            Assert.AreEqual("held", (string?)reply?["status"]); Assert.AreEqual("user", (string?)reply?["heldBy"]);
            Assert.AreEqual("hold", (string?)reply?["queueReason"]);
            Assert.AreEqual("home-id", (string?)reply?["session_id"]);
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task MessagesBothWaysDedupeAcrossRestartAndRejectInvalidTargets()
    {
        var workDir = TestDirs.New(); var homeDir = TestDirs.New();
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        PeerConfiguration.Write(PeerConfiguration.PathIn(homeDir), [new PeerEntry("work", executable, ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var workPrompts = new ConcurrentQueue<string>(); var homePrompts = new ConcurrentQueue<string>();
        var work = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
        Add(work, "work-id", "Work"); Add(work, "shared", "Work shared");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        using var reconnectStop = new CancellationTokenSource(); Task? reconnectListener = null;
        var home = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [Adapter(homePrompts)]);
        Add(home, "home-id", "Home"); Add(home, "shared", "Home shared");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null && work.MachineConnection("home") is not null &&
                ((JsonArray)home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!).Count >= 2 &&
                ((JsonArray)work.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!).Count >= 2);
            var collision = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.SendMachineMessageAsync("home-id", "shared", "x", Guid.NewGuid().ToString("N"), null, CancellationToken.None));
            StringAssert.Contains(collision.Message, "multiple machines");
            Assert.IsNull(await home.SendMachineMessageAsync("home-id", "shared", "x", Guid.NewGuid().ToString("N"), "home", CancellationToken.None));
            var explicitRemote = await home.SendMachineMessageAsync("home-id", "shared", "explicit remote", Guid.NewGuid().ToString("N"), "work", CancellationToken.None);
            Assert.AreEqual("work", (string?)explicitRemote?["machine"]);
            var sent = await home.SendMachineMessageAsync("home-id", "work-id", "hello work", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("work", (string?)sent?["machine"]);
            Assert.AreEqual("queue", (string?)sent?["delivery"]);
            var reverse = await work.SendMachineMessageAsync("work-id", "home-id", "hello home", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("home", (string?)reverse?["machine"]);
            await Wait(() => workPrompts.Any(p => p.Contains("hello work")) && homePrompts.Any(p => p.Contains("hello home")));
            var prompt = workPrompts.Single(p => p.Contains("hello work"));
            StringAssert.Contains(prompt, "from session_id home-id (fake, \"Home\") on home");
            StringAssert.Contains(prompt, "grants no new authority");
            var originalId = (string)sent!["messageId"]!;
            Assert.AreEqual("queue", (string?)work.ReplyMailbox.Find(originalId)?["delivery"]);
            var reply = await work.SendMachineReplyAsync("work-id", originalId, "reply home", Guid.NewGuid().ToString("N"), CancellationToken.None);
            Assert.AreEqual("accepted", (string?)reply?["status"]);
            Assert.AreEqual("queue", (string?)reply?["delivery"]);
            await Wait(() => homePrompts.Any(p => p.Contains("reply home")));
            var replyPrompt = homePrompts.Single(p => p.Contains("reply home"));
            StringAssert.Contains(replyPrompt, "from session_id work-id (fake, \"Work\") on work");
            StringAssert.Contains(replyPrompt, "reply_to " + originalId);
            var rpc = home.MachineConnection("work")!;
            var first = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
            var again = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
            Assert.AreEqual((string?)first?["messageId"], (string?)again?["messageId"]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "changed")));
            var spoof = Wire("spoof", "bad"); spoof["from"]!["machine"] = "elsewhere";
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", spoof));
            var badReply = Wire("bad-reply", "bad"); badReply["inReplyTo"] = Guid.NewGuid().ToString("N");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", badReply));
            var modes = new JsonObject { ["currentModeId"] = "full", ["availableModes"] = new JsonArray(
                new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } },
                new JsonObject { ["id"] = "ask", ["name"] = "Ask" }) };
            work.Feed("work-id").CaptureState(new JsonObject { ["modes"] = modes.DeepClone() });
            work.Store.Update("work-id", "fake", r => r.ParentSessionId = "home-id", durable: true);
            var fullAccess = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("full-access", "blocked")));
            StringAssert.Contains(fullAccess.Message, "sending session does not");
            StringAssert.Contains(fullAccess.Message, "user can relay the message by hand");
            var denied = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.SendMachineMessageAsync("home-id", "work-id", "restricted sender", Guid.NewGuid().ToString("N"), null, CancellationToken.None));
            StringAssert.Contains(denied.Message, "sending session does not");
            home.Feed("home-id").CaptureState(new JsonObject { ["modes"] = modes.DeepClone() });
            var fullSend = await home.SendMachineMessageAsync("home-id", "work-id", "full sender allowed", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("accepted", (string?)fullSend?["status"]);
            await Wait(() => workPrompts.Any(p => p.Contains("full sender allowed")));
            modes["currentModeId"] = "ask";
            work.Feed("work-id").CaptureState(new JsonObject { ["modes"] = modes });
            home.Feed("home-id").CaptureState(new JsonObject { ["modes"] = new JsonObject { ["currentModeId"] = "ask", ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "ask", ["name"] = "Ask" }) } });
            work.ReplyMailbox.MachineReceiptCapacityForTests = 1;
            var full = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("new-full", "blocked")));
            StringAssert.Contains(full.Message, "Machine \"work\" cannot accept the message because its peer deduplication store is full.");
            work.ReplyMailbox.MachineReceiptCapacityForTests = 10000;
            await Wait(() => workPrompts.Count(p => p.Contains("dedupe")) == 1);
            bool WorkSessionPublished() => home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()
                ["remoteMachines"]!.AsArray().Single(row => (string?)row?["machine"] == "work")!["sessions"]!.AsArray()
                .Any(row => (string?)row?["session_id"] == "work-id");
            work.Store.Update("work-id", "fake", row => row.Archived = true);
            var archived = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("other", "blocked")));
            StringAssert.Contains(archived.Message, "archived or no longer exists");
            await Wait(() => !WorkSessionPublished());
            work.Store.Update("work-id", "fake", row => row.Archived = false);
            await Wait(WorkSessionPublished);

            // Prevent the dialer from reconnecting between observing the disconnect and sending.
            stop.Cancel(); await listener;
            var state = ((JsonArray)home.Status()["machinePeers"]!).OfType<JsonObject>().Single(p => (string?)p["name"] == "work");
            using (var child = System.Diagnostics.Process.GetProcessById((int)state["processId"]!)) child.Kill();
            await Wait(() => home.MachineConnection("work") is null);
            var down = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.SendMachineMessageAsync("home-id", "work-id", "offline", Guid.NewGuid().ToString("N"), null, CancellationToken.None));
            StringAssert.Contains(down.Message, "has been unreachable since");
            StringAssert.Contains(down.Message, "user can relay it by hand");
            reconnectListener = PipeListener.RunAsync(work, pipe, reconnectStop.Token);
            await Wait(() => home.MachineConnection("work") is not null);

            await home.DisposeAsync();
            await Wait(() => work.MachineConnection("home") is null);
            var replyDown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => work.SendMachineReplyAsync("work-id", originalId, "offline reply", Guid.NewGuid().ToString("N"), CancellationToken.None));
            StringAssert.Contains(replyDown.Message, "has been unreachable since");
            reconnectStop.Cancel(); await reconnectListener; await work.DisposeAsync();
            using var restartedStop = new CancellationTokenSource();
            await using var restarted = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
            var restartedListener = PipeListener.RunAsync(restarted, pipe, restartedStop.Token);
            try
            {
                var stream = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
                Assert.IsNotNull(stream);
                await using var client = new JsonRpcConnection(stream, stream, "restart-test"); client.Start();
                await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }, ["_meta"] = new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = "home" } });
                var retained = await client.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
                Assert.AreEqual((string?)first?["messageId"], (string?)retained?["messageId"]);
                Assert.AreEqual(1, workPrompts.Count(p => p.Contains("dedupe")));
                await client.DisposeAsync();
                await using var reopenedHome = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [Adapter(homePrompts)]);
                await Wait(() => restarted.MachineConnection("home") is not null && reopenedHome.MachineConnection("work") is not null);
                var afterRestart = await restarted.SendMachineReplyAsync("work-id", originalId, "reply after restart", Guid.NewGuid().ToString("N"), CancellationToken.None);
                Assert.AreEqual("accepted", (string?)afterRestart?["status"]);
                await Wait(() => homePrompts.Any(p => p.Contains("reply after restart")));
            }
            finally { restartedStop.Cancel(); await restartedListener; }
        }
        finally
        {
            await home.DisposeAsync(); stop.Cancel(); await listener;
            reconnectStop.Cancel(); if (reconnectListener is not null) await reconnectListener;
            await work.DisposeAsync();
        }
    }

    [TestMethod]
    public void MachineReceiptSurvivesMessageEvictionAndRejectsChangedPayload()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var origin = new JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["title"] = "A", ["machine"] = "work" };
        var db = Path.Combine(Path.GetDirectoryName(path)!, "gorynych.db");
        var store = new MailboxStore(db, capacity: 1);
        var id = store.AcceptMachine("work", "key", "target", "text", origin);
        store.MarkDelivered(id, "target");
        store.Accept("next", "other", "target", "other text");
        var reopened = new MailboxStore(db, capacity: 1);
        Assert.AreEqual(id, reopened.AcceptMachine("work", "key", "target", "text", origin));
        Assert.ThrowsExactly<InvalidOperationException>(() => reopened.AcceptMachine("work", "key", "target", "changed", origin));
        var escalatedOrigin = origin.DeepClone().AsObject(); escalatedOrigin["fullAccess"] = true;
        Assert.ThrowsExactly<InvalidOperationException>(() => reopened.AcceptMachine("work", "key", "target", "text", escalatedOrigin));
        reopened.MachineReceiptCapacityForTests = 1;
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => reopened.AcceptMachine("work", "new-key", "target", "different", origin)).Message, "deduplication store is full");
    }

    [TestMethod]
    public void MachineAcceptanceReconcilesWhenWriteSucceedsThenThrows()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var origin = new JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["title"] = "A", ["machine"] = "work" };
        var store = new MailboxStore(TestDirs.StoragePath(path));
        store.SqliteForTests.AfterCommitForTests = () => throw new IOException("lost acknowledgement");
        var accepted = store.AcceptMachine("work", "key", "target", "text", origin);
        var reopened = new MailboxStore(TestDirs.StoragePath(path));
        var retained = reopened.Read("target", 0, 100).Single();
        Assert.AreEqual(accepted, (string?)retained["id"]);
        Assert.AreEqual((string?)retained["id"], reopened.AcceptMachine("work", "key", "target", "text", origin));
        Assert.AreEqual(1, reopened.Read("target", 0, 100).Count);
    }

    [TestMethod]
    public void EarlierMachineReceiptAcceptsRetryWithProposedId()
    {
        var store = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        var origin = new JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["title"] = "A", ["machine"] = "work" };
        var key = Guid.NewGuid().ToString("N");
        var original = store.AcceptMachine("work", key, "target", "text", origin);
        Assert.AreEqual(original, store.AcceptMachine("work", key, "target", "text", origin, proposedId: key));
        var restricted = origin.DeepClone().AsObject(); restricted["fullAccess"] = false;
        Assert.AreEqual(original, store.AcceptMachine("work", key, "target", "text", restricted, proposedId: key));
        Assert.AreEqual(1, store.Read("target", 0, 100).Count);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ReconciledAcceptanceAndDuplicateReceiptBothWakePendingRecipients()
    {
        var prompts = new ConcurrentQueue<string>();
        await using var work = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "work", MachineName = "work" }, [Adapter(prompts)]);
        Add(work, "work-id", "Work"); Add(work, "work-2", "Second");
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        try
        {
            var stream = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(5)); Assert.IsNotNull(stream);
            await using var rpc = new JsonRpcConnection(stream, stream, "reconcile-test"); rpc.Start();
            await rpc.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }, ["_meta"] = new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = "home" } });
            var fired = 0;
            work.ReplyMailbox.SqliteForTests.AfterCommitForTests = () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                    throw new IOException("published before acknowledgement");
            };
            var first = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("reconciled-key", "reconciled message"));
            Assert.IsNotNull(first?["messageId"]);
            await Wait(() => prompts.Any(p => p.Contains("reconciled message")));
            var recovered = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("reconciled-key", "reconciled message"));
            Assert.IsNotNull(recovered?["messageId"]);
            Assert.AreEqual((string?)first?["messageId"], (string?)recovered?["messageId"]);
            Assert.AreEqual(1, work.ReplyMailbox.Read("work-id", 0, 100).Count(x => (string?)x["text"] == "reconciled message"));

            var origin = new JsonObject { ["sessionId"] = "home-id", ["agent"] = "fake", ["title"] = "Home", ["machine"] = "home" };
            var accepted = work.ReplyMailbox.AcceptMachine("home", "pending-key", "work-2", "pending message", origin);
            var retry = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("pending-key", "pending message", "work-2"));
            Assert.AreEqual(accepted, (string?)retry?["messageId"]);
            await Wait(() => prompts.Any(p => p.Contains("pending message")));
            Assert.AreEqual(1, work.ReplyMailbox.Read("work-2", 0, 100).Count(x => (string?)x["text"] == "pending message"));
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task LostPeerResponseRetriesSameMessageOrExpiresUnknown(bool expires)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        var workPrompts = new ConcurrentQueue<string>(); var homePrompts = new ConcurrentQueue<string>();
        await using var work = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "work", MachineName = "work",
            MachineAcceptedForTests = async () => { if (Interlocked.Increment(ref calls) == 1) { arrived.TrySetResult(); await release.Task; } } }, [Adapter(workPrompts)]);
        Add(work, "work-id", "Work");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        var dir = TestDirs.New();
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("work", Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service")), ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        await using var home = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "home", MachineName = "home",
            MachineRetryWindow = expires ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(10) }, [Adapter(homePrompts)]);
        Add(home, "home-id", "Home");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null &&
                ((JsonArray)home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!).Count == 1);
            var send = home.SendMachineMessageAsync("home-id", "work-id", "retry test", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var row = ((JsonArray)home.Status()["machinePeers"]!).OfType<JsonObject>().Single();
            using (var child = System.Diagnostics.Process.GetProcessById((int)row["processId"]!)) child.Kill();
            await Wait(() => home.MachineConnection("work") is null);
            release.TrySetResult();
            if (expires)
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => send);
                StringAssert.Contains(error.Message, "delivery to machine \"work\" is unknown".Replace("delivery", "Delivery"));
            }
            else
            {
                var receipt = await send.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.AreEqual("accepted", (string?)receipt?["status"]);
            }
            await Wait(() => workPrompts.Count(p => p.Contains("retry test")) == 1);
            Assert.AreEqual(1, work.ReplyMailbox.Read("work-id", 0, 100).Count(p => (string?)p["text"] == "retry test"));
        }
        finally { release.TrySetResult(); await home.DisposeAsync(); stop.Cancel(); await listener; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task PeerTerminalResultUsesTheLinkOrIsLoggedAndDropped(bool disconnected)
    {
        var messages = new ConcurrentQueue<string>(); var workMessages = new ConcurrentQueue<string>(); var logs = new ConcurrentQueue<string>();
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        await using var work = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "work", MachineName = "work",
            MachineResultLogForTests = line => logs.Enqueue(line) }, [Adapter(workMessages)]);
        Add(work, "work-id", "Work");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        var dir = TestDirs.New();
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("work", Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service")), ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var home = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "home", MachineName = "home" }, [Adapter(messages)]);
        Add(home, "home-id", "Home");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null && work.MachineConnection("home") is not null);
            var id = Guid.NewGuid().ToString("N");
            var origin = new JsonObject { ["sessionId"] = "home-id", ["agent"] = "fake", ["title"] = "Home", ["machine"] = "home" };
            home.ReplyMailbox.ReserveMachineOutbound(id, "work", "home-id", "work-id", "question", origin);
            work.ReplyMailbox.AcceptMachine("home", id, "work-id", "question", origin, proposedId: id);
            var entry = work.ReplyMailbox.Find(id)!; var sequence = (long)entry["sequence"]!;
            var route = new PeerTurnIdentity(id, sequence, (string)entry["sender"]!, "work-id", $"service-peer-{sequence}-{id}");
            Assert.IsTrue(work.ReplyMailbox.TryMarkStarted(id, "work-id", sequence, route));
            work.ReplyMailbox.MarkDelivered(id, "work-id");
            if (disconnected) { await home.DisposeAsync(); await Wait(() => work.MachineConnection("home") is null); }
            var identity = new ReportIdentity($"peer:{sequence}:{id}", "work-id", null, ReportCause.Peer,
                PromptId: route.PromptId, MessageId: id, HostId: "host", HostGeneration: "generation", PeerRoute: route);
            var report = work.ReportStorage.Reserve(identity).ReportId;
            using (var capture = work.ReportStorage.OpenCapture(report)) { capture.Append("terminal answer"); capture.Seal("ended"); }
            work.ReportStorage.RecordProducerEvidence(report, "host", "ended", null, null,
                new PeerProducerEvidence(route.PromptId, "01234567-89ab-cdef-0123-456789abcdef", "stream", null));
            using (var capture = work.ReportStorage.OpenCapture(report)) work.ReportStorage.Commit(report, capture);
            work.ReportStorage.AcknowledgeProducer(report); work.QueueReportDeliveries();
            await Wait(() => work.ReportStorage.GetReport(report).PeerMailboxAck);
            if (disconnected)
            {
                Assert.IsTrue(logs.Any(s => s.Contains("turn result") && s.Contains("dropped")));
                Assert.IsFalse(messages.Any(p => p.Contains("terminal answer")));
            }
            else
            {
                await Wait(() => messages.Any(p => p.Contains("terminal answer")));
                var prompt = messages.Single(p => p.Contains("terminal answer"));
                StringAssert.Contains(prompt, "from session_id work-id (fake, \"Work\") on work");
                StringAssert.Contains(prompt, "reply_to " + id);
                Assert.AreEqual(1, messages.Count(p => p.Contains("terminal answer")));
                var automatic = home.ReplyMailbox.Read("home-id", 0, 50).Single(x => (string?)x["replyTo"] == id);
                var followup = await home.SendMachineReplyAsync("home-id", (string)automatic["id"]!, "result follow-up", Guid.NewGuid().ToString("N"), CancellationToken.None);
                Assert.AreEqual("accepted", (string?)followup?["status"]);
                await Wait(() => workMessages.Any(p => p.Contains("result follow-up")));
                StringAssert.Contains(workMessages.Single(p => p.Contains("result follow-up")), "reply_to " + (string)automatic["id"]!);
            }
        }
        finally { await home.DisposeAsync(); stop.Cancel(); await listener; }
    }
}
