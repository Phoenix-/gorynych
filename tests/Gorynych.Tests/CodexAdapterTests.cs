using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Codex;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// The Codex adapter's translation, row by row of its mapping (docs/adapters.md, "Codex"), through
/// the service against a fake app-server (<see cref="FakeAppServer"/>), and what the service does
/// with the adapter's flags: native titles, its own idle time, drafts that were never durable.
/// </summary>
[TestClass]
public sealed class CodexAdapterTests
{
    static readonly string Cwd = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    const string NotForThisAgent = "codex";

    static Conductor Conductor(FakeAppServer fake, ManualTime? time = null, IAgentAdapter[]? more = null, CodexAdapterOptions? codex = null) => new(new ConductorOptions
    {
        DataDirectory = TestDirs.New(),
        ServiceId = "t",
        PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        Time = (TimeProvider?)time ?? TimeProvider.System,
    }, [new CodexAdapter(codex ?? Options(fake)), .. more ?? []]);

    static CodexAdapterOptions Options(FakeAppServer fake, List<string>? log = null, Func<IEnumerable<string>, IReadOnlyDictionary<string, string>>? holders = null,
        TimeSpan? unloadWait = null, TimeSpan? turnEndWait = null, bool autoTitle = false, TimeSpan? backgroundPollInterval = null,
        Func<CancellationToken, Task>? beforeBackgroundPublish = null) => new()
    {
        Launch = fake.StartAsync,
        AutoTitle = autoTitle,
        ClientVersion = "test",
        TurnEndWait = turnEndWait ?? TimeSpan.FromMilliseconds(200),
        UnloadWait = unloadWait ?? new CodexAdapterOptions().UnloadWait,
        BackgroundPollInterval = backgroundPollInterval ?? TimeSpan.FromSeconds(5),
        BeforeBackgroundPublish = beforeBackgroundPublish,
        Log = log is null ? null : m => { lock (log) log.Add(m); },
        // No other Codex app holds a fake thread; the user's own Codex folder is never read.
        FindHolders = holders ?? (_ => new Dictionary<string, string>()),
        LocksDirectory = Path.Combine(Path.GetTempPath(), "gorynych-no-codex-locks"), // never there: nothing watched
    };

    /// <summary>The adapter alone, without the service: an ACP connection straight to it.</summary>
    static async Task<(AgentInstance Agent, JsonRpcConnection Acp)> DirectAsync(FakeAppServer fake, List<string>? log = null, TimeSpan? turnEndWait = null, CodexAdapterOptions? options = null)
    {
        var agent = await new CodexAdapter(options ?? Options(fake, log, turnEndWait: turnEndWait)).StartAsync(CancellationToken.None);
        var acp = new JsonRpcConnection(agent.Input, agent.Output, "direct-client") { NotificationHandler = (_, _) => Task.CompletedTask };
        acp.Start();
        return (agent, acp);
    }

    static async Task<string> NewDirectAsync(JsonRpcConnection acp) =>
        (string)(await acp.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() }))!["sessionId"]!;

    static Task<JsonNode?> PromptDirectAsync(JsonRpcConnection acp, string sessionId, string text) =>
        acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = sessionId, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        });

    static Task<JsonNode?> SteerDirectAsync(JsonRpcConnection acp, string sessionId, string text, string messageId, bool promptRequired = true) =>
        acp.SendRequestAsync(GorynychProtocol.MethodSteering, new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["_meta"] = new JsonObject
            {
                ["gorynych/messageId"] = messageId,
                ["steering"] = promptRequired ? new JsonObject { ["idleBehavior"] = "promptRequired" } : null,
            },
        });

    static bool Logged(List<string> log, string text)
    {
        lock (log) return log.Any(l => l.Contains(text, StringComparison.Ordinal));
    }

    static Task<TestClient> ZedAsync(Conductor conductor, string name = "zed") => TestClient.ConnectAsync(conductor, name, agent: NotForThisAgent);

    static async Task<string> NewAsync(TestClient client) =>
        (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Cwd, McpServers = [] })).SessionId;

    static Task<PromptResponse> PromptAsync(TestClient client, string sessionId, string text) =>
        client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] });

    static JsonObject[] Of(TestClient client, string kind) => client.Snapshot().Where(u => (string?)u["sessionUpdate"] == kind).ToArray();

    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"timed out waiting for {what}");
    }

    // ---------------------------------------------------------------- initialize, new, prompt

    [TestMethod]
    public async Task UnsupportedBackgroundListingIsDisabledForThisAppServer()
    {
        var fake = new FakeAppServer();
        var log = new List<string>();
        await using var conductor = Conductor(fake, codex: Options(fake, log, backgroundPollInterval: TimeSpan.FromMilliseconds(50)));
        await using var client = await ZedAsync(conductor);
        await NewAsync(client);
        await Until(() => Logged(log, "background terminal listing is not supported"), "unsupported listing recognized");
        await NewAsync(client);
        await Task.Delay(TimeSpan.FromMilliseconds(350));
        Assert.AreEqual(1, fake.All("thread/backgroundTerminals/list").Length);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task BackgroundPolling_RefreshesAllPages_AndFailuresDoNotReleaseWork()
    {
        var phase = 0;
        var fake = new FakeAppServer
        {
            BackgroundListing = request =>
            {
                var current = Volatile.Read(ref phase);
                if (current == 1) throw new JsonRpcException(JsonRpcException.InternalError, "temporary failure");
                if (current == 2) return new JsonObject { ["data"] = new JsonArray() };
                var second = (string?)request["cursor"] == "next";
                return new JsonObject
                {
                    ["data"] = new JsonArray(new JsonObject { ["itemId"] = second ? "two" : "one", ["processId"] = second ? "p2" : "p1", ["command"] = "sleep", ["cwd"] = Cwd }),
                    ["nextCursor"] = second ? null : "next",
                };
            },
        };
        await using var conductor = Conductor(fake, codex: Options(fake, backgroundPollInterval: TimeSpan.FromMilliseconds(50)));
        await using var client = await ZedAsync(conductor);
        var id = await NewAsync(client);
        async Task WaitFor(Func<bool> condition, string label)
        {
            var end = DateTime.UtcNow.AddSeconds(15);
            while (!condition() && DateTime.UtcNow < end) await Task.Delay(25);
            Assert.IsTrue(condition(), label);
        }
        var feed = conductor.Feed(id);
        await WaitFor(() => feed.Activity.Snapshot()["backgroundKnown"] is JsonArray { Count: 2 }, "both native pages");
        Assert.AreEqual("idle", (string?)feed.Activity.Snapshot()["state"]);
        Assert.IsNull(feed.Activity.Snapshot()["background"]);
        Assert.AreEqual(1, feed.Users);
        await PromptAsync(client, id, "persist for listing");
        var listed = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        var session = listed.Sessions.Single(s => s.SessionId == id);
        Assert.IsNull(session.Meta![GorynychProtocol.MetaSessionState]!["background"]);
        Assert.AreEqual(2, session.Meta[GorynychProtocol.MetaSessionState]!["backgroundKnown"]!.AsArray().Count);
        Volatile.Write(ref phase, 1);
        await WaitFor(() => feed.Activity.Snapshot()["backgroundKnown"] is null, "failed refresh becomes unknown");
        Assert.AreEqual(1, feed.Users, "failed refresh retains the resource pin");
        Volatile.Write(ref phase, 2);
        await WaitFor(() => feed.Activity.Snapshot()["backgroundKnown"] is JsonArray { Count: 0 }, "terminal disappearance");
        Assert.IsNull(feed.Activity.Snapshot()["background"], "empty partial coverage is not known-empty aggregate");
        Assert.AreEqual(0, feed.Users);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task BackgroundPolling_CloseCancelsHeldRefresh_AndLateOldResultCannotOverwriteReopen()
    {
        var stale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = 0;
        var fake = new FakeAppServer
        {
            BackgroundListing = _ => new JsonObject { ["data"] = Volatile.Read(ref phase) == 0
                ? new JsonArray(new JsonObject { ["itemId"] = "old", ["processId"] = "p", ["command"] = "sleep", ["cwd"] = Cwd })
                : new JsonArray() },
        };
        var (agent, acp) = await DirectAsync(fake, options: Options(fake, backgroundPollInterval: TimeSpan.FromMilliseconds(50)));
        await using var _ = agent;
        await using var __ = acp;
        var observed = new System.Collections.Concurrent.ConcurrentQueue<JsonArray>();
        acp.NotificationHandler = (_, p) =>
        {
            if (p?["update"]?["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray tasks)
                observed.Enqueue(tasks.DeepClone().AsArray());
            return Task.CompletedTask;
        };
        var id = await NewDirectAsync(acp);
        try
        {
            await PromptDirectAsync(acp, id, "hello"); // make the native thread resumable
            await Until(() => observed.Any(items => items.Count == 1), "initial terminal snapshot");
            fake.HoldBackgroundResponse = stale;
            await fake.BackgroundResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id }).WaitAsync(Wait);
            fake.HoldBackgroundResponse = null;
            Volatile.Write(ref phase, 1);
            await acp.SendRequestAsync(AcpMethods.Agent.SessionResume,
                new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
            await Until(() => observed.Any(items => items.Count == 0), "new generation empty snapshot");
            var beforeLateResponse = observed.Count;
            stale.TrySetResult();
            await fake.BackgroundResponseReleased.Task.WaitAsync(Wait);
            await Task.Delay(500);
            Assert.IsFalse(observed.Skip(beforeLateResponse).Any(items => items.Count > 0), "the old held result must not overwrite the reopened thread");
        }
        finally { stale.TrySetResult(); }
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task BackgroundPolling_CloseAfterRefreshBeforePublish_DoesNotPublishCancelledSnapshot()
    {
        var heldResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer
        {
            HoldBackgroundResponse = heldResponse,
            BackgroundListing = _ => new JsonObject { ["data"] = new JsonArray(new JsonObject
            { ["itemId"] = "old", ["processId"] = "p", ["command"] = "sleep", ["cwd"] = Cwd }) },
        };
        async Task Gate(CancellationToken stopped)
        {
            using var registration = stopped.Register(() => cancelled.TrySetResult());
            beforePublish.TrySetResult();
            await releasePublish.Task;
        }
        var (agent, acp) = await DirectAsync(fake, options: Options(fake, beforeBackgroundPublish: Gate));
        await using var _ = agent;
        await using var __ = acp;
        var observed = new System.Collections.Concurrent.ConcurrentQueue<JsonArray>();
        acp.NotificationHandler = (_, p) =>
        {
            if (p?["update"]?["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray tasks)
                observed.Enqueue(tasks.DeepClone().AsArray());
            return Task.CompletedTask;
        };
        try
        {
            var id = await NewDirectAsync(acp);
            await fake.BackgroundResponseHeld.Task.WaitAsync(Wait);
            heldResponse.TrySetResult();
            await beforePublish.Task.WaitAsync(Wait);
            var close = acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
            await cancelled.Task.WaitAsync(Wait);
            releasePublish.TrySetResult();
            await close.WaitAsync(Wait);
            Assert.IsFalse(observed.Any(items => items.Count > 0), "a completed refresh must not publish after close cancels it");
        }
        finally { heldResponse.TrySetResult(); releasePublish.TrySetResult(); }
    }

    [TestMethod]
    public async Task Initialize_SaysWhatTheServiceNeeds_AndIdentifiesGorynych()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        var host = conductor.Agents["codex"];
        await host.GetAsync(CancellationToken.None);

        Assert.IsTrue(host.CanList && host.CanResume && host.CanLoad && host.CanClose && host.CanDelete && host.TakesSystemPrompt);
        Assert.IsTrue(host.CanSetTitle && host.DraftsNotDurable);
        Assert.AreEqual(TimeSpan.FromMinutes(2), host.UnloadAfter);
        var init = fake.Last("initialize");
        Assert.AreEqual(("gorynych", "Gorynych"), ((string?)init["clientInfo"]!["name"], (string?)init["clientInfo"]!["title"]));
        CollectionAssert.Contains(init["capabilities"]!["optOutNotificationMethods"]!.AsArray().Select(n => (string?)n).ToList(), "hook/started");
        CollectionAssert.IsSubsetOf(new[] { "initialize", "model/list", "config/read" }, fake.Methods());
    }

    [TestMethod]
    public async Task New_StartsAThreadWithTheGorynychServer_ThePeerInstructions_AndTheOutsideServerTurnedOff()
    {
        var fake = new FakeAppServer { UserServers = ["gorynych-outside", "other-tool"] };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);

        var created = await zed.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Cwd, McpServers = [], Meta = new JsonObject { ["gorynych/agent"] = "codex" } });

        var start = fake.Last("thread/start");
        Assert.AreEqual(Cwd, (string?)start["cwd"]);
        var servers = start["config"]!["mcp_servers"]!.AsObject();
        Assert.AreEqual("svc.exe", (string?)servers["gorynych"]!["command"]);
        CollectionAssert.AreEqual(new[] { "peers", "--pipe", "p", "--token" }, servers["gorynych"]!["args"]!.AsArray().Take(4).Select(a => (string?)a).ToArray());
        Assert.AreEqual("approve", (string?)servers["gorynych"]!["default_tools_approval_mode"], "Codex runs the gorynych tools without asking");
        Assert.AreEqual(false, (bool?)servers["gorynych-outside"]!["enabled"], "the user's outside server is off in Gorynych's threads");
        Assert.IsNull(servers["other-tool"], "the user's other servers are left as they are");
        Assert.AreEqual(PeersServer.SystemPrompt, (string?)start["developerInstructions"]);
        CollectionAssert.AreEqual(new[] { "mode", "model", "reasoning_effort" }, created.ConfigOptions!.Select(o => o.Id).ToArray());
        Assert.AreEqual("auto", ((SessionConfigSelect)created.ConfigOptions![0]).CurrentValue, "on-request with workspace-write is Codex's Auto");
    }

    [TestMethod]
    public async Task New_LeavesTheOutsideServerAlone_WhenTheUserHasNone()
    {
        var fake = new FakeAppServer { UserServers = ["other-tool"] };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        await NewAsync(zed);
        Assert.IsNull(fake.Last("thread/start")["config"]!["mcp_servers"]!["gorynych-outside"], "overriding a server the config does not have fails the thread");
    }

    [TestMethod]
    public async Task Usage_ReadsAccountLimitsWithoutStartingATurn_AndPublishesTheCommand()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        await Until(() => Of(zed, "available_commands_update").Length == 1, "the usage command");

        var command = Of(zed, "available_commands_update").Single()["availableCommands"]!.AsArray().Single();
        Assert.AreEqual("usage", (string?)command!["name"]);
        Assert.IsNull(command["input"]);

        var done = await PromptAsync(zed, id, "  /usage\n");

        Assert.AreEqual(StopReason.EndTurn, done.StopReason);
        Assert.IsNull(done.Meta);
        CollectionAssert.DoesNotContain(fake.Methods(), "turn/start");
        Assert.AreEqual(1, fake.Methods().Count(m => m == "account/rateLimits/read"));
        var text = string.Concat(Of(zed, "agent_message_chunk").Select(c => (string?)c["content"]!["text"]));
        StringAssert.Contains(text, "**Codex 5h limit:** 73% left");
        StringAssert.Contains(text, "**Codex Weekly limit:** 36% left");
        StringAssert.Contains(text, "**Codex Credits:** 12");
        StringAssert.Contains(text, "**Codex Individual spend limit:** 40% left (60 of 100 credits used;");
        StringAssert.Contains(text, "**Fast 15m limit:** 90% left");
        StringAssert.Contains(text, "**Limit reset credits:** 2 available");
        Assert.IsFalse(text.Contains("Fallback", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task UsageOnlyDraft_IsDiscardedOnClose_ButARealTurnAfterUsageIsDurable()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        await PromptAsync(zed, id, "/usage");

        Assert.IsFalse(conductor.Feed(id).Journal.HasTurns, "a local command is not native history");
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        var listed = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        Assert.IsFalse(listed.Sessions.Any(s => s.SessionId == id), "a usage-only draft has no rollout to resume");

        var durable = await NewAsync(zed);
        await PromptAsync(zed, durable, "/usage");
        await PromptAsync(zed, durable, "hello");
        Assert.IsTrue(conductor.Feed(durable).Journal.HasTurns);
        Assert.IsTrue(fake.Threads[durable].Durable);
        listed = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        Assert.IsTrue(listed.Sessions.Any(s => s.SessionId == durable));
    }

    [TestMethod]
    public async Task Usage_CloseDuringRead_CancelsIt_AndDiscardsTheDraftAfterThePromptEnds()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldAccountRateLimits = hold };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        try
        {
            var turn = PromptAsync(zed, id, "/usage");
            await Until(() => fake.Methods().Contains("account/rateLimits/read"), "the usage read");

            await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });

            Assert.AreEqual(StopReason.Cancelled, (await turn.WaitAsync(Wait)).StopReason);
            await Until(() => !fake.Threads.ContainsKey(id), "the draft discarded after the prompt");
            var listed = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
            Assert.IsFalse(listed.Sessions.Any(s => s.SessionId == id));
        }
        finally
        {
            hold.SetResult();
        }
    }

    [TestMethod]
    public async Task Usage_WhenTheLinkDrops_KeepsTheDraftAndAnswerForAReconnectWithinGrace()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldAccountRateLimits = hold };
        await using var conductor = Conductor(fake);
        await using var zed = new LinkHarness(conductor, agent: "codex");
        await zed.InitializeAsync().WaitAsync(Wait);
        var id = await zed.NewSessionAsync().WaitAsync(Wait);
        try
        {
            var turn = zed.PromptAsync(id, "/usage");
            await Until(() => fake.Methods().Contains("account/rateLimits/read"), "the usage read");
            zed.ConnectGate = new TaskCompletionSource();
            zed.Break();
            await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the dropped link");

            hold.SetResult();
            await Task.Delay(300);
            Assert.IsNotNull(conductor.Store.Get(id), "the grace period still protects the draft after its prompt ends");

            zed.ConnectGate.SetResult();
            await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
            Assert.AreEqual("end_turn", (string?)(await turn.WaitAsync(Wait))!["stopReason"]);
        }
        finally
        {
            hold.TrySetResult();
            zed.ConnectGate?.TrySetResult();
        }
    }

    [TestMethod]
    public async Task Usage_CloseGeneration_AttachAndLastDetachAreAtomic()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var first = await ZedAsync(conductor, "first");
        await using var second = await ZedAsync(conductor, "second");
        var id = await NewAsync(first);
        var other = await NewAsync(second);
        var feed = conductor.Feed(id);
        var firstClient = feed.Clients().Single();
        var secondClient = conductor.Feed(other).Clients().Single();

        feed.Attach(secondClient);
        Assert.AreEqual(0, feed.DetachForClose(firstClient), "another attached client prevents a close generation");

        feed.Detach(secondClient, notify: false);
        var closeVersion = feed.DetachForClose(firstClient);
        Assert.IsTrue(closeVersion > 0);
        feed.Attach(secondClient);
        Assert.IsFalse(feed.IsDiscardAfterClose(closeVersion), "a later attach invalidates the close generation");
    }

    [TestMethod]
    public async Task Usage_CloseRetry_CannotDeleteADraftReattachedWithinGrace()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldAccountRateLimits = hold };
        await using var conductor = Conductor(fake);
        await using var first = new LinkHarness(conductor, agent: "codex");
        await using var again = new LinkHarness(conductor, agent: "codex");
        await first.InitializeAsync().WaitAsync(Wait);
        var id = await first.NewSessionAsync().WaitAsync(Wait);
        var gate = conductor.Feed(id).ForwardGate;
        var gateHeld = false;
        try
        {
            var turn = first.PromptAsync(id, "/usage");
            await Until(() => fake.Methods().Contains("account/rateLimits/read"), "the usage read");
            await gate.WaitAsync();
            gateHeld = true;
            var closing = first.Zed.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
            await LinkHarness.Until(() => conductor.Feed(id).DiscardAfterCloseVersion != 0, "the first close reached the conductor");

            await again.InitializeAsync().WaitAsync(Wait);
            await again.Zed.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
            {
                ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray(),
            }).WaitAsync(Wait);
            again.ConnectGate = new TaskCompletionSource();
            again.Break();
            await LinkHarness.Until(() => again.Log().Contains("lost the connection"), "the second dropped link");

            gate.Release();
            gateHeld = false;
            hold.SetResult();
            await closing.WaitAsync(Wait);
            await Task.Delay(300);
            Assert.IsNotNull(conductor.Store.Get(id), "the old close cannot discard the new link's draft inside its grace period");

            again.ConnectGate.SetResult();
            await LinkHarness.Until(() => again.Log().Contains("connected again"), "the second reconnect");
            Assert.IsNotNull(conductor.Store.Get(id));
        }
        finally
        {
            if (gateHeld) gate.Release();
            hold.TrySetResult();
            again.ConnectGate?.TrySetResult();
        }
    }

    [TestMethod]
    public async Task Usage_DirectCloseDuringRead_DoesNotWaitForTheTurnEndTimeout()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldAccountRateLimits = hold };
        var (agent, acp) = await DirectAsync(fake, turnEndWait: TimeSpan.FromSeconds(5));
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        try
        {
            var turn = PromptDirectAsync(acp, id, "/usage");
            await Until(() => fake.Methods().Contains("account/rateLimits/read"), "the usage read");

            var closed = acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });

            await closed.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))!["stopReason"]);
        }
        finally
        {
            hold.SetResult();
        }
    }

    [TestMethod]
    public async Task Usage_Cancel_StopsTheRead_AndDoesNotCancelTheNextPrompt()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldAccountRateLimits = hold };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        try
        {
            var turn = PromptAsync(zed, id, "/usage");
            await Until(() => fake.Methods().Contains("account/rateLimits/read"), "the usage read");
            await zed.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });

            Assert.AreEqual(StopReason.Cancelled, (await turn.WaitAsync(Wait)).StopReason);
            Assert.AreEqual(0, Of(zed, "agent_message_chunk").Length);
        }
        finally
        {
            hold.SetResult();
        }

        Assert.AreEqual(StopReason.EndTurn, (await PromptAsync(zed, id, "/usage")).StopReason);
        Assert.AreEqual(1, Of(zed, "agent_message_chunk").Length);
    }

    [TestMethod]
    public async Task ImagesInPromptAndSteeringUseDataUrlsInBlockOrder()
    {
        var fake = new FakeAppServer();
        var adapter = new CodexAdapter(Options(fake));
        Assert.IsTrue(adapter.PromptCapabilities.Image);
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var init = await acp.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, new InitializeRequest { ProtocolVersion = 1 });
        Assert.IsTrue(init.AgentCapabilities?.PromptCapabilities?.Image);
        var id = await NewDirectAsync(acp);
        JsonArray Blocks() => new(new JsonObject { ["type"] = "text", ["text"] = "wait" },
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAGElEQVR4nGP4z8BAEiJN9aiGUQ0MQ0kDAJD5/wGaM2eTAAAAAElFTkSuQmCC", ["uri"] = "file:///not-used" },
            new JsonObject { ["type"] = "text", ["text"] = "after" });
        var turn = acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = Blocks() });
        await Until(() => fake.LastTurnId is not null, "turn started");
        void Check(JsonArray inputs)
        {
            Assert.AreEqual("wait", (string?)inputs[0]?["text"]);
            Assert.AreEqual("image", (string?)inputs[1]?["type"]);
            Assert.AreEqual("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAGElEQVR4nGP4z8BAEiJN9aiGUQ0MQ0kDAJD5/wGaM2eTAAAAAElFTkSuQmCC", (string?)inputs[1]?["url"]);
            Assert.AreEqual("after", (string?)inputs[2]?["text"]);
        }
        Check(fake.Last("turn/start")["input"]!.AsArray());
        var result = await acp.SendRequestAsync(GorynychProtocol.MethodSteering, new JsonObject { ["sessionId"] = id, ["prompt"] = Blocks() });
        Assert.AreEqual(AcpSteering.Injected, (string?)result?["outcome"]);
        Check(fake.Last("turn/steer")["input"]!.AsArray());
        await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
        await turn.WaitAsync(Wait);
    }

    [TestMethod]
    public async Task InvalidImageIsRefusedBeforeTurnStart()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt,
            new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray(new JsonObject {
                ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "not base64" }) }));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual(0, fake.All("turn/start").Length);
    }

    [TestMethod]
    public async Task ImageWithoutDataIsRefusedEvenWhenItHasAUri()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        foreach (var image in new[] {
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["uri"] = "https://example.test/image.png" },
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "", ["uri"] = "file:///image.png" } })
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt,
                new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray(image) }));
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            StringAssert.Contains(error.Message, "data");
        }
        Assert.AreEqual(0, fake.All("turn/start").Length);
    }

    [TestMethod]
    public void ImageOverTwentyMiBIsRefused()
    {
        // 20 MiB + 1 byte, expressed directly as valid base64 without a decoded allocation.
        var data = new string('A', 27_962_028);
        var error = Assert.ThrowsExactly<JsonRpcException>(() => CodexAgent.ImageUrl(new ImageContent { MimeType = "image/png", Data = data }));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        StringAssert.Contains(error.Message, "20 MiB");
    }

    [TestMethod]
    public async Task Load_ReplaysImageDataAndMarksUnavailableImages()
    {
        var fake = new FakeAppServer();
        var thread = fake.Existing("images", Cwd);
        thread.Items.Clear();
        thread.Items.Add(("turn-image", new JsonObject { ["type"] = "userMessage", ["id"] = "message-image", ["content"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "before" },
            new JsonObject { ["type"] = "image", ["url"] = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAGElEQVR4nGP4z8BAEiJN9aiGUQ0MQ0kDAJD5/wGaM2eTAAAAAElFTkSuQmCC" },
            new JsonObject { ["type"] = "localImage", ["path"] = "missing.png" },
            new JsonObject { ["type"] = "text", ["text"] = "after" }) }));
        await using var conductor = Conductor(fake);
        await using var client = await ZedAsync(conductor);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = thread.Id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        var blocks = Of(client, "user_message_chunk").Select(x => x["content"]!).ToArray();
        Assert.AreEqual(4, blocks.Length);
        Assert.AreEqual("before", (string?)blocks[0]["text"]);
        Assert.AreEqual("image", (string?)blocks[1]["type"]);
        Assert.AreEqual("iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAGElEQVR4nGP4z8BAEiJN9aiGUQ0MQ0kDAJD5/wGaM2eTAAAAAElFTkSuQmCC", (string?)blocks[1]["data"]);
        StringAssert.Contains((string)blocks[2]["text"]!, "image data unavailable");
        Assert.AreEqual("after", (string?)blocks[3]["text"]);
    }

    [TestMethod]
    public async Task Steering_Advertised_AndTurnSteerCarriesTheTurnAndMessageIdentity()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var init = await acp.RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Agent.Initialize, new InitializeRequest { ProtocolVersion = 1 });
        Assert.IsTrue((bool?)init.Meta?[GorynychProtocol.MetaSteering]?["supported"]);
        var id = await NewDirectAsync(acp);
        var turn = PromptDirectAsync(acp, id, "wait");
        await Until(() => fake.LastTurnId is not null, "the turn name");
        var steered = await SteerDirectAsync(acp, id, "go left", "m-codex-1");
        Assert.AreEqual(AcpSteering.Injected, (string?)steered?["outcome"]);
        var sent = fake.Last("turn/steer");
        Assert.AreEqual(fake.LastTurnId, (string?)sent["expectedTurnId"]);
        Assert.AreEqual("m-codex-1", (string?)sent["clientUserMessageId"]);
        Assert.AreEqual("go left", (string?)sent["input"]?[0]?["text"]);
        await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
        Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))?["stopReason"]);
    }

    [TestMethod]
    public async Task DirectIdleSteer_WithoutTheOptIn_KeepsTheLegacyStartedNewTurn()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var updates = new List<JsonObject>();
        acp.NotificationHandler = (_, p) =>
        {
            if (p?["update"] is JsonObject u) lock (updates) updates.Add((JsonObject)u.DeepClone());
            return Task.CompletedTask;
        };
        var id = await NewDirectAsync(acp);
        var idle = await SteerDirectAsync(acp, id, "hello from idle", "idle-codex", promptRequired: false);
        Assert.AreEqual(AcpSteering.StartedNewTurn, (string?)idle?["outcome"]);
        await Until(() => { lock (updates) return updates.Any(u => (string?)u["sessionUpdate"] == "agent_message_chunk"); }, "the idle turn's answer");
        Assert.AreEqual("hello from idle", (string?)fake.Last("turn/start")["input"]?[0]?["text"]);
        Assert.AreEqual("idle-codex", (string?)fake.Last("turn/start")["clientUserMessageId"]);
    }

    [TestMethod]
    public async Task Steering_WaitsForALateTurnName_AndNeverAttachesToALaterTurn()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldTurnStart = hold };
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        var turn = PromptDirectAsync(acp, id, "wait");
        await Until(() => fake.Methods().Contains("turn/start"), "the turn start on its way");
        var steering = SteerDirectAsync(acp, id, "late name", "m-codex-late");
        await Task.Delay(200);
        Assert.IsFalse(steering.IsCompleted, "turn/start has not named the running turn yet");
        hold.TrySetResult();
        var steered = await steering.WaitAsync(Wait);
        Assert.AreEqual(AcpSteering.Injected, (string?)steered?["outcome"]);
        Assert.AreEqual(fake.LastTurnId, (string?)fake.Last("turn/steer")["expectedTurnId"]);
        await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
        Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))?["stopReason"]);
    }

    [TestMethod]
    public async Task Steering_NativeRefusals_MapToPromptRequiredOrTurnNotSteerable()
    {
        foreach (var (refusal, outcome, code) in new[]
                 {
                     ("mismatch", AcpSteering.PromptRequired, 0),
                     ("notSteerable", null, JsonRpcException.InvalidRequest),
                     ("internal", null, JsonRpcException.InternalError),
                 })
        {
            var fake = new FakeAppServer { SteerRefusal = refusal };
            var (agent, acp) = await DirectAsync(fake);
            await using var _ = agent;
            await using var __ = acp;
            var id = await NewDirectAsync(acp);
            var turn = PromptDirectAsync(acp, id, "wait");
            await Until(() => fake.LastTurnId is not null, "the turn name");
            if (outcome is not null)
            {
                var steered = await SteerDirectAsync(acp, id, "no", "m-" + refusal);
                Assert.AreEqual(outcome, (string?)steered?["outcome"], refusal);
            }
            else
            {
                var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SteerDirectAsync(acp, id, "no", "m-" + refusal));
                Assert.AreEqual(code, failed.Code, refusal);
                if (refusal == "notSteerable")
                    Assert.AreEqual("turnNotSteerable", (string?)failed.ErrorData?[GorynychProtocol.MetaSteerRefused]);
            }
            await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
            await turn.WaitAsync(Wait);
        }
    }

    [TestMethod]
    public async Task Usage_WhenTheReadFails_FailsThePromptWithoutATurnOrNativeHistory()
    {
        var fake = new FakeAppServer { FailAccountRateLimits = true };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PromptAsync(zed, id, "/usage"));

        StringAssert.Contains(error.Message, "usage unavailable");
        CollectionAssert.DoesNotContain(fake.Methods(), "turn/start");
        Assert.IsFalse(conductor.Feed(id).Journal.HasTurns);
    }

    [TestMethod]
    public async Task UsageFormatting_UsesBucketIdsAndExactDurations_AndHandlesSparseResponses()
    {
        var fake = new FakeAppServer
        {
            AccountRateLimits = new JsonObject
            {
                ["rateLimits"] = new JsonObject(),
                ["rateLimitsByLimitId"] = new JsonObject
                {
                    ["bucket-key"] = new JsonObject
                    {
                        ["primary"] = new JsonObject { ["usedPercent"] = 50, ["windowDurationMins"] = 90 },
                        ["secondary"] = new JsonObject { ["usedPercent"] = 25, ["windowDurationMins"] = 43200 },
                        ["credits"] = new JsonObject { ["hasCredits"] = true, ["unlimited"] = true },
                    },
                },
            },
        };
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "/usage");
        var text = string.Concat(Of(zed, "agent_message_chunk").Select(c => (string?)c["content"]!["text"]));
        StringAssert.Contains(text, "**bucket-key 90m limit:** 50% left");
        StringAssert.Contains(text, "**bucket-key 30d limit:** 75% left");
        StringAssert.Contains(text, "**bucket-key Credits:** unlimited");

        fake.AccountRateLimits = new JsonObject
        {
            ["rateLimits"] = new JsonObject
            {
                ["limitId"] = "single",
                ["credits"] = new JsonObject { ["hasCredits"] = true, ["unlimited"] = true },
            },
        };
        await PromptAsync(zed, id, "/usage");
        text = string.Concat(Of(zed, "agent_message_chunk").Select(c => (string?)c["content"]!["text"]));
        StringAssert.Contains(text, "**single Credits:** unlimited");

        fake.AccountRateLimits = new JsonObject { ["rateLimits"] = new JsonObject() };
        await PromptAsync(zed, id, "/usage");
        text = string.Concat(Of(zed, "agent_message_chunk").Select(c => (string?)c["content"]!["text"]));
        StringAssert.Contains(text, "No Codex usage limits are available for this account.");
    }

    [TestMethod]
    public async Task APrompt_StreamsTheAnswerUnderItsItemId_DoesNotEchoThePrompt_AndPassesTheServicesMessageId()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        var done = await PromptAsync(zed, id, "hello");

        Assert.AreEqual(StopReason.EndTurn, done.StopReason);
        var start = fake.Last("turn/start");
        Assert.AreEqual("hello", (string?)start["input"]![0]!["text"]);
        var read = await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodRead, new JsonObject { ["sessionId"] = id });
        var journaled = read!["updates"]!.AsArray().First(u => (string?)u!["sessionUpdate"] == "user_message_chunk")!;
        Assert.AreEqual((string?)journaled["messageId"], (string?)start["clientUserMessageId"], "Codex keeps the journal's ID with the message");
        Assert.AreEqual(0, Of(zed, "user_message_chunk").Length, "the client's own prompt is not echoed");
        var chunks = Of(zed, "agent_message_chunk");
        Assert.AreEqual("ok", string.Concat(chunks.Select(c => (string?)c["content"]!["text"])));
        Assert.IsTrue(chunks.All(c => ((string?)c["messageId"])!.StartsWith("msg-turn-", StringComparison.Ordinal)), "Codex's item ID");
        Assert.AreEqual(1, chunks.Select(c => (string?)c["messageId"]).Distinct().Count());
    }

    // ---------------------------------------------------------------- tool calls and approvals

    [TestMethod]
    public async Task ACommand_IsAToolCall_AndItsApprovalOffersNoOptionThatWritesCodexsConfig()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "acceptForSession" });
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "run");

        var asked = zed.Approvals.Single();
        CollectionAssert.AreEqual(new[] { "accept", "acceptForSession", "decline", "cancel" }, asked.Options.Select(o => o.OptionId).ToArray(),
            "the exec-policy amendment Codex offers is left out: it writes ~/.codex/rules");
        CollectionAssert.AreEqual(new[] { "allow_once", "allow_always", "reject_once", "reject_once" }, asked.Options.Select(o => o.Kind.Value).ToArray());
        Assert.AreEqual(("cmd /c echo hi", "execute"), (asked.ToolCall.Title, asked.ToolCall.Kind?.Value));
        Assert.AreEqual(Cwd, (string?)asked.ToolCall.RawInput!["cwd"]);
        Assert.IsNull(asked.ToolCall.Locations);
        Assert.AreEqual("acceptForSession", (string?)fake.Answers.Single().Answer!["decision"]);
        var call = Of(zed, "tool_call").Single();
        Assert.AreEqual(("cmd /c echo hi", "execute", "in_progress"), ((string?)call["title"], (string?)call["kind"], (string?)call["status"]));
        Assert.AreEqual(Cwd, (string?)call["rawInput"]!["cwd"]);
        Assert.IsFalse(call.ContainsKey("locations"));
        var end = Of(zed, "tool_call_update").Last();
        Assert.AreEqual(("completed", "```\nhi\n\n```"), ((string?)end["status"], (string?)end["content"]![0]!["content"]!["text"]));
        Assert.AreEqual(0, (int?)end["rawOutput"]!["exitCode"]);
    }

    [TestMethod]
    public async Task CommandOutput_UsesTerminalForCapableClient()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var client = await TestClient.ConnectAsync(conductor, agent: NotForThisAgent, terminalOutput: true);
        client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "accept" });
        var id = await NewAsync(client);
        await PromptAsync(client, id, "run");
        var call = Of(client, "tool_call").Single();
        var end = Of(client, "tool_call_update").Last();
        var callId = (string?)call["toolCallId"];
        Assert.AreEqual(callId, (string?)call["_meta"]?["terminal_info"]?["terminal_id"]);
        Assert.AreEqual(callId, (string?)end["content"]?[0]?["terminalId"]);
        Assert.AreEqual("hi\n", (string?)end["_meta"]?["terminal_output"]?["data"]);
        Assert.AreEqual(0, (int?)end["_meta"]?["terminal_exit"]?["exit_code"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplayingAnOldCodexJournal_HidesTheCommandWorkingDirectoryAsAFile(bool resume)
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var first = await ZedAsync(conductor);
        var id = await NewAsync(first);
        await PromptAsync(first, id, "hello");

        var journal = conductor.Feed(id).Journal;
        var before = journal.LastPosition;
        var file = Path.Combine(Cwd, "note.txt");
        var oldCommand = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "old-command",
            ["title"] = "Search notes",
            ["kind"] = "search",
            ["status"] = "completed",
            ["rawInput"] = new JsonObject { ["command"] = "rg notes", ["cwd"] = Cwd },
            ["locations"] = new JsonArray(new JsonObject { ["path"] = Cwd }),
        };
        var fileCall = (JsonObject)oldCommand.DeepClone();
        fileCall["toolCallId"] = "file-location";
        fileCall["locations"] = new JsonArray(new JsonObject { ["path"] = file, ["line"] = 3 });
        journal.AppendMany([oldCommand, fileCall]);

        await using var next = await ZedAsync(conductor);
        var request = new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd };
        if (resume)
            request["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaReplayFrom] = new JsonObject
                {
                    ["type"] = GorynychProtocol.ReplayAfterMark,
                    ["mark"] = SessionJournal.FormatPosition(before),
                },
            };
        await next.Rpc.SendRequestAsync(resume ? AcpMethods.Agent.SessionResume : AcpMethods.Agent.SessionLoad, request).WaitAsync(Wait);
        var calls = Of(next, "tool_call").Where(u => SessionJournal.PositionOf(u) > before).ToArray();
        CollectionAssert.AreEqual(new[] { before + 1, before + 2 }, calls.Select(SessionJournal.PositionOf).ToArray());
        Assert.AreEqual(("old-command", Cwd), ((string?)calls[0]["toolCallId"], (string?)calls[0]["rawInput"]!["cwd"]));
        Assert.IsFalse(calls[0].ContainsKey("locations"));
        Assert.AreEqual((file, 3), ((string?)calls[1]["locations"]![0]!["path"], (int?)calls[1]["locations"]![0]!["line"]));
        Assert.AreEqual(Cwd, (string?)journal.ReadAfter(before)[0]["locations"]![0]!["path"]);
    }

    [TestMethod]
    public async Task AFileChange_IsAnEdit_AndADeclineFailsIt()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "patch");

        var asked = zed.Approvals.Single();
        CollectionAssert.AreEqual(new[] { "accept", "acceptForSession", "decline", "cancel" }, asked.Options.Select(o => o.OptionId).ToArray());
        Assert.AreEqual(("Create note.txt", "edit"), (asked.ToolCall.Title, asked.ToolCall.Kind?.Value));
        Assert.AreEqual(Path.Combine(Cwd, "note.txt"), asked.ToolCall.Locations![0].Path);
        Assert.AreEqual("decline", (string?)fake.Answers.Single().Answer!["decision"]);
        var call = Of(zed, "tool_call").Single();
        Assert.AreEqual(Path.Combine(Cwd, "note.txt"), (string?)call["locations"]![0]!["path"]);
        StringAssert.Contains((string?)call["content"]![0]!["content"]!["text"], "```diff\nhi\n```");
        Assert.AreEqual("failed", (string?)Of(zed, "tool_call_update").Last()["status"]);
    }

    [TestMethod]
    public async Task AGorynychToolCall_AsksThePerson_ForOnceOrTheSession_NeverAlways()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "session" });
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "mcp");

        var asked = zed.Approvals.Single(); // not answered by the service: the permissions pass decides about pre-allowing
        Assert.AreEqual("reply (gorynych)", asked.ToolCall.Title);
        CollectionAssert.AreEqual(new[] { "accept", "session", "decline" }, asked.Options.Select(o => o.OptionId).ToArray(), "persist: always is never offered");
        Assert.AreEqual("Spaces.", (string?)asked.ToolCall.RawInput!["text"]);
        var answer = fake.Answers.Single().Answer!;
        Assert.AreEqual(("accept", "session"), ((string?)answer["action"], (string?)answer["_meta"]!["persist"]));
        var call = Of(zed, "tool_call").Single();
        Assert.AreEqual(("reply (gorynych)", "mk7q2-1"), ((string?)call["title"], (string?)call["rawInput"]!["message_id"]));
        Assert.AreEqual((string?)call["toolCallId"], asked.ToolCall.ToolCallId, "the approval names the tool call");
        Assert.AreEqual("delivered", (string?)Of(zed, "tool_call_update").Last()["content"]![0]!["content"]!["text"]);
    }

    [TestMethod]
    public async Task Cancel_WithAnApprovalPending_InterruptsTheTurn_AndWithdrawsTheQuestion()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var id = await NewAsync(zed);

        var turn = PromptAsync(zed, id, "slow");
        await Until(() => zed.Approvals.Count == 1, "the approval");
        await zed.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });

        Assert.AreEqual(StopReason.Cancelled, (await turn.WaitAsync(Wait)).StopReason);
        Assert.IsNotNull(fake.Last("turn/interrupt"));
        await Until(() => zed.Withdrawn == 1, "the question withdrawn from the client");
        Assert.AreEqual("failed", (string?)Of(zed, "tool_call_update").Last()["status"]);
    }

    [TestMethod]
    public async Task AQuestionOfCodexs_IsAForm()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Fill = form => new ElicitationAcceptAction { Content = new() { ["color"] = "Blue" } };
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "ask");

        var form = zed.Forms.Single();
        Assert.AreEqual("Which color?", form.Message);
        var color = (StringPropertySchema)form.RequestedSchema.Properties!["color"]!;
        CollectionAssert.AreEqual(new[] { "Red", "Blue" }, color.OneOf!.Select(o => o.Const).ToArray());
        Assert.AreEqual("Blue", (string?)fake.Answers.Single().Answer!["answers"]!["color"]!["answers"]![0]);
        Assert.AreEqual("you chose Blue", zed.Text());
    }

    // ---------------------------------------------------------------- the rest of a turn

    [TestMethod]
    public async Task ReasoningPlanUsageAndAGeneratedTitle_ReachTheClient()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "think plan usage name");

        var thoughts = Of(zed, "agent_thought_chunk");
        Assert.AreEqual("First\n\nSecond", string.Concat(thoughts.Select(t => (string?)t["content"]!["text"])), "streamed once, not again when completed");
        Assert.IsTrue(thoughts.All(t => ((string?)t["messageId"])!.StartsWith("rs-", StringComparison.Ordinal)));
        var plan = Of(zed, "plan").Single();
        CollectionAssert.AreEqual(new[] { "completed", "in_progress" }, plan["entries"]!.AsArray().Select(e => (string?)e!["status"]).ToArray());
        var usage = Of(zed, "usage_update").Single();
        Assert.AreEqual((1500, 200_000), ((int)usage["used"]!, (int)usage["size"]!));
        Assert.IsTrue(Of(zed, "session_info_update").Any(u => (string?)u["title"] == "Generated title"));
    }

    [TestMethod]
    public async Task AFailedTurn_FailsThePrompt_WithCodexsMessage()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PromptAsync(zed, id, "fail"));
        Assert.AreEqual("boom", e.Message);
    }

    [TestMethod]
    public async Task AModeChange_GoesWithTheNextTurn_AndApproveForMeIsCodexsReviewer()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        var set = await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = id, ["configId"] = "mode", ["value"] = "auto-review" });
        var mode = set!["configOptions"]!.AsArray().First(o => (string?)o!["id"] == "mode")!;
        Assert.AreEqual("auto-review", (string?)mode["currentValue"]);
        CollectionAssert.AreEqual(new[] { "read-only", "auto", "auto-review", "full-access" }, mode["options"]!.AsArray().Select(o => (string?)o!["value"]).ToArray());
        CollectionAssert.AreEqual(new[] { "full-access" }, mode["options"]!.AsArray()
            .Where(o => o!["_meta"]?[GorynychProtocol.MetaFullAccess] is JsonValue v && v.GetValue<bool>()).Select(o => (string?)o!["value"]).ToArray(),
            "the service asks before a session outside full access asks this one");
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = id, ["configId"] = "reasoning_effort", ["value"] = "low" });
        await PromptAsync(zed, id, "hello");
        await PromptAsync(zed, id, "again");

        var first = fake.All("turn/start")[0];
        Assert.AreEqual(("on-request", "workspaceWrite", "auto_review", "low"),
            ((string?)first["approvalPolicy"], (string?)first["sandboxPolicy"]!["type"], (string?)first["approvalsReviewer"], (string?)first["effort"]));
        Assert.IsNull(fake.All("turn/start")[1]["approvalPolicy"], "Codex keeps a turn's settings for the next ones");
    }

    // ---------------------------------------------------------------- sessions

    [TestMethod]
    public async Task TheList_IsCodexsThreadList_PageByPage_WithNamesAsTitles_AndArchivedLeftOut()
    {
        var fake = new FakeAppServer();
        fake.Existing("t1", Cwd, name: "Flaky test");
        fake.Existing("t2", Cwd);
        fake.Existing("t3", Cwd, name: "Old");
        fake.Existing("t4", Cwd, name: "Archived in Codex", archived: true);
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);

        var listed = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());

        CollectionAssert.AreEquivalent(new[] { "t1", "t2", "t3" }, listed.Sessions.Select(s => s.SessionId).ToArray());
        Assert.AreEqual("Flaky test", listed.Sessions.Single(s => s.SessionId == "t1").Title);
        var lists = fake.All("thread/list");
        Assert.IsTrue(lists.Length >= 2, "followed nextCursor");
        Assert.IsTrue(lists.All(l => (bool?)l["archived"] == false && (string?)l["sortKey"] == "updated_at"));
    }

    [TestMethod]
    public async Task Resume_GivesTheServerAgain_OpensAThreadOpenElsewhereReadOnly_AndExplainsAnArchivedOne()
    {
        var fake = new FakeAppServer();
        fake.Existing("t-ok", Cwd, name: "Fine");
        fake.Existing("t-open", Cwd, name: "Open in the desktop app", openElsewhere: true);
        var later = fake.Existing("t-archived", Cwd, name: "Archived in Codex later");
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        JsonObject Resume(string id) => new() { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() };
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject()); // the service learns them all
        later.Archived = true; // then the person archives one in Codex Desktop

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-ok"));
        var resumed = fake.Last("thread/resume");
        Assert.AreEqual((true, "svc.exe"), ((bool?)resumed["excludeTurns"], (string?)resumed["config"]!["mcp_servers"]!["gorynych"]!["command"]));

        // App-server refuses it (its holder could not be told): it opens for reading, as a held one does.
        var open = (await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-open")))!["_meta"]!;
        Assert.AreEqual(GorynychProtocol.InteractivityReadOnly, (string?)open[GorynychProtocol.MetaInteractivity]);
        Assert.AreEqual("This Codex thread is open in another Codex app (Codex Desktop, the CLI or VS Code). Close it there to write here.",
            (string?)open[GorynychProtocol.MetaInteractivityReason]);
        var archived = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-archived")));
        Assert.AreEqual("This Codex thread is archived in Codex. Unarchive it there (codex unarchive t-archived), then try again.", archived.Message);
    }

    [TestMethod]
    public async Task AThreadAnotherGorynychHostLetsGoOf_IsWaitedFor_ThenOpens_AndOneItKeeps_OpensReadOnly()
    {
        // After an update a session moves off an earlier host of Codex, whose app-server lets go of
        // the thread's writer lock as its close answers, which may lag a moment behind.
        var fake = new FakeAppServer();
        fake.Existing("t-moving", Cwd, name: "Moving");
        fake.Existing("t-kept", Cwd, name: "Kept");
        var looks = 0;
        await using var conductor = Conductor(fake, codex: Options(fake, holders: ids =>
        {
            var list = ids.ToArray();
            var held = new Dictionary<string, string>();
            if (list.Contains("t-moving") && Interlocked.Increment(ref looks) <= 3) held["t-moving"] = CodexThreadHolders.GorynychHost(4242);
            if (list.Contains("t-kept")) held["t-kept"] = CodexThreadHolders.GorynychHost(4343);
            return held;
        }, unloadWait: TimeSpan.FromSeconds(2)));
        await using var zed = await ZedAsync(conductor);
        JsonObject Resume(string id) => new() { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() };

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-moving")).WaitAsync(Wait);
        Assert.AreEqual("t-moving", (string?)fake.Last("thread/resume")["threadId"]);
        Assert.IsTrue(looks > 3, "it looked again until the other host let go");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var kept = (await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-kept")).WaitAsync(Wait))!["_meta"]!;
        Assert.AreEqual(GorynychProtocol.InteractivityReadOnly, (string?)kept[GorynychProtocol.MetaInteractivity]);
        Assert.AreEqual("another Gorynych host of Codex (pid 4343)", (string?)kept[GorynychProtocol.MetaOpenElsewhere]);
        Assert.IsTrue(watch.Elapsed >= TimeSpan.FromSeconds(1.5), "it waited for it about as long as a close waits for app-server");
        Assert.AreEqual(1, fake.All("thread/resume").Length, "only the one that was let go of was taken");
    }

    [TestMethod]
    public void TheImageOfAGorynychServiceOrHost_IsKnown_AlsoRenamedAsideByAnUpdate()
    {
        Assert.IsTrue(CodexThreadHolders.IsGorynychImage(@"C:\Users\u\AppData\Local\Programs\Gorynych\Gorynych.Service.exe"));
        Assert.IsTrue(CodexThreadHolders.IsGorynychImage(@"C:\Users\u\AppData\Local\Programs\Gorynych\Gorynych.Service.20261110203103.old.exe"));
        Assert.IsTrue(CodexThreadHolders.IsGorynychImage("/home/u/.local/bin/Gorynych.Service.exe"));
        Assert.IsFalse(CodexThreadHolders.IsGorynychImage(@"C:\Program Files\nodejs\node.exe"));
        Assert.IsFalse(CodexThreadHolders.IsGorynychImage(null));
        Assert.IsTrue(CodexThreadHolders.IsGorynychHost(CodexThreadHolders.GorynychHost(1)));
        Assert.IsFalse(CodexThreadHolders.IsGorynychHost("a terminal codex (pid 1)"));
    }

    [TestMethod]
    public async Task AThreadAnotherCodexAppHolds_IsMarkedInTheList_AndOpensReadOnly_WithoutAskingAppServerForIt()
    {
        var fake = new FakeAppServer();
        fake.Existing("t-desk", Cwd, name: "Open in Codex Desktop");
        fake.Existing("t-term", Cwd, name: "Open in a terminal");
        fake.Existing("t-free", Cwd, name: "Free");
        var held = new Dictionary<string, string> { ["t-desk"] = "Codex Desktop", ["t-term"] = "a terminal codex (pid 4242)" };
        var asked = new List<string[]>();
        await using var conductor = Conductor(fake, codex: Options(fake, holders: ids =>
        {
            var list = ids.ToArray();
            lock (asked) asked.Add(list);
            return held.Where(kv => list.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        }));
        await using var zed = await ZedAsync(conductor);
        JsonObject Resume(string id) => new() { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() };

        var listed = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());

        string? Mark(string id) => (string?)listed.Sessions.Single(s => s.SessionId == id).Meta?[GorynychProtocol.MetaOpenElsewhere];
        string? Interactivity(string id) => (string?)listed.Sessions.Single(s => s.SessionId == id).Meta?[GorynychProtocol.MetaInteractivity];
        Assert.AreEqual(("Codex Desktop", "a terminal codex (pid 4242)", (string?)null), (Mark("t-desk"), Mark("t-term"), Mark("t-free")));
        Assert.AreEqual(("read-only", "read-only", (string?)null), (Interactivity("t-desk"), Interactivity("t-term"), Interactivity("t-free")), "absent: full");
        Assert.AreEqual("This Codex thread is open in Codex Desktop. Close it there to write here.",
            (string?)listed.Sessions.Single(s => s.SessionId == "t-desk").Meta?[GorynychProtocol.MetaInteractivityReason]);
        lock (asked) CollectionAssert.AreEquivalent(new[] { "t-desk", "t-term", "t-free" }, asked.SelectMany(a => a).ToArray(), "once per page, each thread once");
        Assert.IsTrue(conductor.Agents["codex"].TellsOpenElsewhere);

        var desk = (await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-desk")))!["_meta"]!;
        Assert.AreEqual(("read-only", "Codex Desktop"), ((string?)desk[GorynychProtocol.MetaInteractivity], (string?)desk[GorynychProtocol.MetaOpenElsewhere]));
        var term = (await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, Resume("t-term")))!["_meta"]!;
        Assert.AreEqual(("read-only", "a terminal codex (pid 4242)"), ((string?)term[GorynychProtocol.MetaInteractivity], (string?)term[GorynychProtocol.MetaOpenElsewhere]));
        Assert.AreEqual(0, fake.All("thread/resume").Length, "app-server was not asked to take them: it would refuse, and Codex Desktop is left alone");
        StringAssert.Contains(zed.Text(), "Fixed it.", "their history was read all the same");

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, Resume("t-free"));
        Assert.AreEqual("t-free", (string?)fake.Last("thread/resume")["threadId"]);

        var answer = await (await conductor.Agents["codex"].GetAsync(CancellationToken.None)).SendRequestAsync(GorynychProtocol.MethodOpenElsewhere,
            new JsonObject { ["sessionIds"] = new JsonArray("t-desk", "t-free") });
        Assert.AreEqual("{\"t-desk\":\"Codex Desktop\"}", answer!["sessions"]!.ToJsonString(), "the held ones only");
    }

    [TestMethod]
    public async Task Load_OfAThreadMadeInCodex_ImportsItsHistory_FromItsTurns()
    {
        var fake = new FakeAppServer();
        fake.Existing("t1", Cwd, name: "Made in Codex Desktop");
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "t1", ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });

        CollectionAssert.AreEqual(new[] { "user_message_chunk", "agent_thought_chunk", "tool_call", "agent_message_chunk" },
            zed.Kinds().Where(k => k is "user_message_chunk" or "agent_thought_chunk" or "tool_call" or "agent_message_chunk").ToArray());
        Assert.AreEqual(("t1-u1", "Fix the flaky test"), ((string?)Of(zed, "user_message_chunk")[0]["messageId"], (string?)Of(zed, "user_message_chunk")[0]["content"]!["text"]));
        Assert.AreEqual("t1-msg1", (string?)Of(zed, "agent_message_chunk")[0]["messageId"]);
        Assert.AreEqual("in_progress", (string?)Of(zed, "tool_call")[0]["status"]);
        Assert.AreEqual("completed", (string?)Of(zed, "tool_call_update")[0]["status"]);
        Assert.IsTrue(zed.Snapshot().All(u => u["_meta"]?["gorynych/origin"] is null), "a first import is just that: not marked native");
        var listed = fake.Last("thread/turns/list");
        Assert.AreEqual(("desc", "full"), ((string?)listed["sortDirection"], (string?)listed["itemsView"]), "history read through the supported full turn view");
        Assert.AreEqual(0, fake.All("thread/items/list").Length, "the native server refuses this method");
        Assert.AreEqual("turn-0", conductor.Feed("t1").Journal.NativeMark, "the thread's newest turn");
    }

    [TestMethod]
    public async Task ImportedHistory_PagesInOrder_AndSurvivesClientReopen()
    {
        JsonObject Resume(string id) => new() { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() };
        var fake = new FakeAppServer { PageSize = 2 };
        var thread = fake.Existing("imported", Cwd, name: "Imported Claude session");
        thread.Items.Clear();
        var ids = Enumerable.Range(1, 5).Select(i => fake.AddTurn(thread.Id, $"Claude question {i}", $"Claude answer {i}")).ToArray();
        await using var conductor = Conductor(fake);
        string[] first;
        await using (var client = await ZedAsync(conductor))
        {
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, Resume(thread.Id));
            first = Texts(client.Snapshot());
            CollectionAssert.AreEqual(Enumerable.Range(1, 5).SelectMany(i => new[] { $"user: Claude question {i}", $"agent: Claude answer {i}" }).ToArray(), first);
        }
        await using var reopened = await ZedAsync(conductor);
        await reopened.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, Resume(thread.Id));
        CollectionAssert.AreEqual(first, Texts(reopened.Snapshot()));
        Assert.AreEqual(ids[^1], conductor.Feed(thread.Id).Journal.NativeMark);
        Assert.AreEqual(0, fake.All("thread/items/list").Length);
    }

    [TestMethod]
    public async Task DirectLoad_ReadsFullTurnPages_WithNativeItemListUnsupported()
    {
        var fake = new FakeAppServer { PageSize = 1 };
        fake.Existing("imported", Cwd);
        fake.AddTurn("imported", "Next question", "Next answer");
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var updates = new List<JsonObject>();
        acp.NotificationHandler = (method, p) =>
        {
            if (method == AcpMethods.Client.SessionUpdate) lock (updates) updates.Add((JsonObject)p!["update"]!.DeepClone());
            return Task.CompletedTask;
        };
        await acp.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "imported", ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        lock (updates) CollectionAssert.AreEqual(new[] { "user: Fix the flaky test", "agent: Fixed it.", "user: Next question", "agent: Next answer" }, Texts(updates));
        Assert.AreEqual(2, fake.All("thread/turns/list").Length);
        Assert.AreEqual(0, fake.All("thread/items/list").Length);
    }

    // ---------------------------------------------------------------- the journal caught up with the thread

    /// <summary>The adapter alone, its updates kept: a resume with gorynych/replayFrom.</summary>
    static async Task<(JsonObject? Replay, List<JsonObject> Updates)> ResumeDirectAsync(FakeAppServer fake, string id, JsonObject replayFrom)
    {
        var agent = await new CodexAdapter(Options(fake)).StartAsync(CancellationToken.None);
        var updates = new List<JsonObject>();
        var acp = new JsonRpcConnection(agent.Input, agent.Output, "direct-client")
        {
            NotificationHandler = (method, p) =>
            {
                if (method == AcpMethods.Client.SessionUpdate) lock (updates) updates.Add((JsonObject)p!["update"]!.DeepClone());
                return Task.CompletedTask;
            },
        };
        acp.Start();
        try
        {
            var resumed = await acp.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
            {
                ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray(),
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaReplayFrom] = replayFrom },
            });
            lock (updates) return (resumed?["_meta"]?[GorynychProtocol.MetaReplay] as JsonObject, updates.ToList());
        }
        finally
        {
            await acp.DisposeAsync();
            await agent.DisposeAsync();
        }
    }

    static JsonObject After(string mark) => new() { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = mark };

    /// <summary>The user's and the agent's messages, "user: …" or "agent: …", a message's chunks joined.</summary>
    static string[] Texts(IEnumerable<JsonObject> updates)
    {
        var texts = new List<(string Kind, string? Id, string Text)>();
        foreach (var u in updates.Where(u => (string?)u["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk"))
        {
            var (kind, id, text) = (((string)u["sessionUpdate"]!).Split('_')[0], (string?)u["messageId"], (string?)u["content"]?["text"] ?? "");
            if (texts.Count > 0 && texts[^1].Kind == kind && texts[^1].Id == id) texts[^1] = (kind, id, texts[^1].Text + text);
            else texts.Add((kind, id, text));
        }
        return texts.Select(t => $"{t.Kind}: {t.Text}").ToArray();
    }

    [TestMethod]
    public async Task AResumeAfterAMark_ReplaysTheNewerTurnsInOrder_ReadingBackOnlyToTheMark()
    {
        var fake = new FakeAppServer(); // two turns a page
        fake.Existing("t1", Cwd);
        var turns = Enumerable.Range(1, 5).Select(i => fake.AddTurn("t1", $"Ask {i}", $"Answer {i}")).ToList();

        var (replay, updates) = await ResumeDirectAsync(fake, "t1", After(turns[2]));

        CollectionAssert.AreEqual(new[] { "user: Ask 4", "agent: Answer 4", "user: Ask 5", "agent: Answer 5" }, Texts(updates));
        Assert.AreEqual(("mark", turns[4]), ((string?)replay?["from"], (string?)replay?["mark"]));
        var listed = fake.All("thread/turns/list").Where(l => (string?)l["itemsView"] == "notLoaded").ToArray();
        Assert.AreEqual(2, listed.Length, "newest first, until the marked turn: not the thread's six turns");
        Assert.IsTrue(listed.All(l => (string?)l["itemsView"] == "notLoaded"), "without their items");
        Assert.AreEqual(2, fake.All("thread/turns/list").Count(l => (string?)l["itemsView"] == "full"), "only pages through the mark, with full items");
        Assert.AreEqual(0, fake.All("thread/items/list").Length, "unsupported in native Codex");
        Assert.AreEqual($"{turns[3]}-u", (string?)updates[0]["messageId"], "Codex's own IDs");
    }

    [TestMethod]
    public async Task TheNewMark_IsTheNewestCompletedTurn_AndAThreadWithoutTurnsHasNone()
    {
        var fake = new FakeAppServer();
        fake.Existing("t1", Cwd);
        var done = fake.AddTurn("t1", "Ask", "Answer");
        var running = fake.AddTurn("t1", "Still going", "…");
        fake.Threads["t1"].Running.Add(running);

        var (replay, _) = await ResumeDirectAsync(fake, "t1", After("turn-0"));
        Assert.AreEqual(done, (string?)replay?["mark"], "not the turn still running");

        fake.Threads["t1"].Items.Clear();
        var (empty, updates) = await ResumeDirectAsync(fake, "t1", After(done));
        Assert.AreEqual(("start", null, 0), ((string?)empty?["from"], (string?)empty?["mark"], Texts(updates).Length), "nothing to point at: no mark");
        Assert.AreEqual("available_commands_update", (string?)updates.Single()["sessionUpdate"]);
    }

    [TestMethod]
    public async Task ATurnStillRunning_IsNotReplayed_SoTheNextCatchUpGetsItWhole()
    {
        var fake = new FakeAppServer();
        fake.Existing("t1", Cwd);
        var done = fake.AddTurn("t1", "Ask", "Answer");
        var running = fake.AddTurn("t1", "Still going", "Half an ans");
        fake.Threads["t1"].Running.Add(running); // in Codex Desktop, say

        var (replay, updates) = await ResumeDirectAsync(fake, "t1", After(done));

        Assert.AreEqual(0, Texts(updates).Length, "its messages are not whole yet: " + string.Join(" | ", Texts(updates)));
        Assert.AreEqual("available_commands_update", (string?)updates.Single()["sessionUpdate"]);
        Assert.AreEqual(("mark", done), ((string?)replay?["from"], (string?)replay?["mark"]), "the mark stays where it was");
        Assert.IsFalse(fake.All("thread/turns/list").Any(l => (string?)l["itemsView"] == "full"), "no completed turns to read");

        fake.Threads["t1"].Running.Remove(running);
        var (after, whole) = await ResumeDirectAsync(fake, "t1", After(done));
        CollectionAssert.AreEqual(new[] { "user: Still going", "agent: Half an ans" }, Texts(whole));
        Assert.AreEqual(running, (string?)after?["mark"]);
    }

    [TestMethod]
    public async Task AResumeAfterAMarkCodexNoLongerHas_ReplaysEveryTurn()
    {
        var fake = new FakeAppServer();
        fake.Existing("t1", Cwd);
        var second = fake.AddTurn("t1", "Ask", "Answer");
        fake.DropLastTurns("t1", 1); // rolled back in Codex's TUI
        var third = fake.AddTurn("t1", "Instead", "Another answer");

        var (replay, updates) = await ResumeDirectAsync(fake, "t1", After(second));

        CollectionAssert.AreEqual(new[] { "user: Fix the flaky test", "agent: Fixed it.", "user: Instead", "agent: Another answer" }, Texts(updates));
        Assert.AreEqual(("start", third), ((string?)replay?["from"], (string?)replay?["mark"]));
    }

    [TestMethod]
    public async Task APrompt_EndsWithItsTurnAsTheMark()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);

        var result = await PromptDirectAsync(acp, id, "hello");

        Assert.AreEqual(fake.LastTurnId, (string?)result?["_meta"]?[GorynychProtocol.MetaHistoryMark]);
    }

    [TestMethod]
    public async Task ATurnMadeInCodexDesktop_LandsBeforeTheNextPrompt_OnceInTheJournal()
    {
        var time = new ManualTime();
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake, time);
        string id;
        await using (var zed = await ZedAsync(conductor))
        {
            id = await NewAsync(zed);
            await PromptAsync(zed, id, "hello");
        }
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);
        time.Advance(TimeSpan.FromMinutes(2)); // Codex's idle time: the adapter lets the thread go
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);
        var desktop = fake.AddTurn(id, "Continue in Desktop", "Done in Desktop");

        await using (var zed = await ZedAsync(conductor, "zed-again"))
            await PromptAsync(zed, id, "Next");

        await using var viewer = await ZedAsync(conductor, "viewer");
        await viewer.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        CollectionAssert.AreEqual(new[] { "user: hello", "agent: ok", "user: Continue in Desktop", "agent: Done in Desktop", "user: Next", "agent: ok" },
            Texts(viewer.Snapshot()), string.Join(" | ", Texts(viewer.Snapshot())));
        Assert.AreEqual(fake.LastTurnId, conductor.Feed(id).Journal.NativeMark, "the last prompt's turn");
        Assert.AreNotEqual(desktop, fake.LastTurnId);
    }

    [TestMethod]
    public async Task Delete_DeletesTheThread_AndAThreadCodexNoLongerHasCountsAsDeleted()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        await PromptAsync(zed, id, "hello");

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id });
        Assert.IsFalse(fake.Threads.ContainsKey(id));
        Assert.AreEqual(id, (string?)fake.Last("thread/delete")["threadId"]);
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id }); // already gone: no error
    }

    // ---------------------------------------------------------------- what the service does with the adapter's flags

    [TestMethod]
    public async Task ADraftCodexNeverWrote_IsDropped_WithoutATombstone()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        var zed = await ZedAsync(conductor);
        var draft = await NewAsync(zed);

        await zed.DisposeAsync();
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);

        Assert.AreEqual(draft, (string?)fake.Last("thread/unsubscribe")["threadId"]);
        CollectionAssert.DoesNotContain(fake.Methods(), "thread/delete", "nothing durable to delete");
        Assert.IsNull(conductor.Store.Get(draft), "dropped, not hidden behind a tombstone");
    }

    [TestMethod]
    public async Task AnIdleCodexSession_IsUnloadedAfterCodexsOwnIdleTime()
    {
        var time = new ManualTime();
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake, time);
        var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        await PromptAsync(zed, id, "hello");

        await zed.DisposeAsync();
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);
        time.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);
        CollectionAssert.DoesNotContain(fake.Methods(), "thread/unsubscribe");
        time.Advance(TimeSpan.FromSeconds(1));
        await conductor.CleanupsIdleAsync().WaitAsync(Wait);
        Assert.AreEqual(id, (string?)fake.Last("thread/unsubscribe")["threadId"], "two minutes, not the service's ten");
    }

    [TestMethod]
    public async Task ASpawnedCodexSession_GetsItsNameNatively()
    {
        var fake = new FakeAppServer();
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = Conductor(fake, more: [kimi.Adapter]);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var parent = (await zed.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = Cwd, McpServers = [], Meta = new JsonObject { ["gorynych/agent"] = "kimi" },
        })).SessionId;
        await PromptAsync(zed, parent, "Coordinate the release");

        var child = (string)(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject
        {
            ["agent"] = "codex", ["prompt"] = "Write the notes", ["title"] = "Release notes",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = kimi.Tokens[parent] },
        }))!["sessionId"]!;
        await conductor.BackgroundTurnsIdleAsync().WaitAsync(Wait);

        Assert.AreEqual(("Release notes", child), ((string?)fake.Last("thread/name/set")["name"], (string?)fake.Last("thread/name/set")["threadId"]));
        Assert.AreEqual("Release notes", fake.Threads[child].Name);
        Assert.AreEqual(2, fake.Last("turn/start")["input"]!.AsArray().Count, "the task and where it came from, as two inputs");
    }

    [TestMethod]
    public async Task AHugeIdleTimeFromAnAdapter_IsCappedAtADay()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake, codex: new CodexAdapterOptions { Launch = fake.StartAsync, UnloadAfter = TimeSpan.MaxValue });
        var host = conductor.Agents["codex"];
        await host.GetAsync(CancellationToken.None);
        Assert.AreEqual(TimeSpan.FromDays(1), host.UnloadAfter);
    }

    // ---------------------------------------------------------------- settings Codex has and Gorynych has no preset for

    static JsonObject OwnSettings(JsonNode approvalPolicy, JsonObject sandbox) => new()
    {
        ["approvalPolicy"] = approvalPolicy, ["approvalsReviewer"] = "user", ["model"] = "gpt-fake", ["modelProvider"] = "openai",
        ["reasoningEffort"] = "medium", ["sandbox"] = sandbox,
    };

    [TestMethod]
    public async Task ThreadSettingsThatAskNothing_WithNoSandbox_CountAsFullAccess_WhateverTheReviewer()
    {
        var fake = new FakeAppServer();
        var settings = OwnSettings("never", new JsonObject { ["type"] = "dangerFullAccess" });
        settings["approvalsReviewer"] = "auto_review";
        fake.Existing("t-yolo", Cwd, settings: settings);
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);

        var resumed = await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = "t-yolo", ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });

        var mode = resumed!["configOptions"]!.AsArray().First(o => (string?)o!["id"] == "mode")!;
        Assert.AreEqual("custom", (string?)mode["currentValue"]);
        Assert.IsTrue(Gorynych.Service.Conductor.IsFullAccess(resumed.AsObject()), "the service asks before a session outside full access asks this one");
    }

    [TestMethod]
    public async Task AModelOrEffortChange_OnAThreadWithItsOwnSettings_SendsOnlyThat()
    {
        var fake = new FakeAppServer();
        fake.Existing("t-own", Cwd, settings: OwnSettings(
            new JsonObject { ["granular"] = new JsonObject { ["sandbox_approval"] = true, ["rules"] = false } },
            new JsonObject { ["type"] = "externalSandbox", ["networkAccess"] = "enabled" }));
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var resumed = await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = "t-own", ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        var mode = resumed!["configOptions"]!.AsArray().First(o => (string?)o!["id"] == "mode")!;
        Assert.AreEqual("custom", (string?)mode["currentValue"]);
        StringAssert.Contains(mode["options"]!.AsArray().Last()!["description"]!.ToString(), "approval granular, sandbox externalSandbox");

        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = "t-own", ["configId"] = "reasoning_effort", ["value"] = "low" });
        var nope = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = "t-own", ["configId"] = "model", ["value"] = "gpt-imaginary" }));
        Assert.AreEqual(JsonRpcException.InvalidParams, nope.Code, "a model Codex does not offer is not held for the next turn");
        Assert.AreEqual(StopReason.EndTurn, (await PromptAsync(zed, "t-own", "hello")).StopReason);
        Assert.AreEqual(StopReason.EndTurn, (await PromptAsync(zed, "t-own", "again")).StopReason);

        var first = fake.All("turn/start")[0];
        Assert.AreEqual("low", (string?)first["effort"]);
        foreach (var key in new[] { "model", "approvalPolicy", "sandboxPolicy", "approvalsReviewer" })
            Assert.IsNull(first[key], $"{key} is the thread's own and is not sent");
        Assert.IsNull(fake.All("turn/start")[1]["effort"], "sent once: Codex keeps it");
    }

    [TestMethod]
    public async Task AModeChange_KeepsTheThreadsOwnSandbox_WithItsWritableRootsAndNetwork()
    {
        var fake = new FakeAppServer();
        var roots = new JsonObject { ["type"] = "workspaceWrite", ["writableRoots"] = new JsonArray("D:\\shared"), ["networkAccess"] = true };
        fake.Existing("t-roots", Cwd, settings: OwnSettings("untrusted", roots));
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = "t-roots", ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });
        Task SetMode(string value) => zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = "t-roots", ["configId"] = "mode", ["value"] = value });

        await SetMode("auto");
        await PromptAsync(zed, "t-roots", "hello");
        await SetMode("read-only");
        await PromptAsync(zed, "t-roots", "again");
        await SetMode("auto");
        await PromptAsync(zed, "t-roots", "and again");

        var starts = fake.All("turn/start");
        Assert.AreEqual(("on-request", "user"), ((string?)starts[0]["approvalPolicy"], (string?)starts[0]["approvalsReviewer"]));
        Assert.IsTrue(JsonNode.DeepEquals(roots, starts[0]["sandboxPolicy"]), starts[0]["sandboxPolicy"]?.ToJsonString());
        Assert.AreEqual("readOnly", (string?)starts[1]["sandboxPolicy"]!["type"]);
        Assert.IsTrue(JsonNode.DeepEquals(roots, starts[2]["sandboxPolicy"]), "back to Auto, the thread's own roots come back");
        Assert.IsNull(starts[0]["model"]);
    }

    // ---------------------------------------------------------------- the end of a turn, whatever happens

    [TestMethod]
    public async Task ACancel_BeforeCodexNamesTheTurn_InterruptsItOnceNamed()
    {
        var fake = new FakeAppServer { HoldTurnStart = new TaskCompletionSource() };
        var log = new List<string>();
        await using var conductor = Conductor(fake, codex: Options(fake, log));
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        var turn = PromptAsync(zed, id, "wait");
        await Until(() => fake.Methods().Contains("turn/start"), "turn/start");
        await zed.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
        await Until(() => Logged(log, "stop asked before Codex named the turn"), "the cancel to reach the adapter");
        fake.HoldTurnStart.SetResult();

        Assert.AreEqual(StopReason.Cancelled, (await turn.WaitAsync(Wait)).StopReason);
        Assert.IsNotNull(fake.Last("turn/interrupt")["turnId"]);
    }

    [TestMethod]
    public async Task ACancel_RightBehindThePrompt_StopsIt()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);

        // The prompt runs on its own task and the cancel in the read loop, so the cancel is usually
        // handled first; either way the turn stops. The order itself is pinned by the test below.
        var turn = PromptDirectAsync(acp, id, "wait");
        await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });

        Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))!["stopReason"]);
    }

    // ---------------------------------------------------------------- generated titles

    [TestMethod]
    public async Task Review_LateHelperCreation_IsDetachedAfterDeadline()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldHelperThreadStart = release };
        var (agent, acp) = await DirectAsync(fake, options: new CodexAdapterOptions
        {
            Launch = fake.StartAsync,
            TitleTimeout = TimeSpan.FromMilliseconds(100),
            TurnEndWait = TimeSpan.FromMilliseconds(200),
            FindHolders = _ => new Dictionary<string, string>(),
            LocksDirectory = Path.Combine(Path.GetTempPath(), "gorynych-no-codex-locks"),
        });
        await using var ownedAgent = agent;
        await using var ownedClient = acp;
        var id = await NewDirectAsync(acp);
        try
        {
            await GenerateAsync(acp, id, "Fix the flaky login test");
            await Until(() => fake.All("thread/start").Length == 2, "the held helper creation");
            await Task.Delay(300);
            release.TrySetResult();
            await Until(() => fake.Methods().Contains("thread/unsubscribe"), "the late helper's cleanup");
            Assert.AreEqual(0, fake.All("turn/start").Length, "No title turn starts after the deadline.");
            Assert.IsNull(fake.Threads[id].Name);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"title\":null}")]
    [DataRow("{\"title\":42}")]
    [DataRow("{broken")]
    [DataRow("I cannot do that task")]
    public void Review_InvalidStructuredTitle_LeavesTheFallback(string output)
    {
        Assert.IsNull(CodexTitleGeneration.Normalize(output, 60));
    }

    [TestMethod]
    public async Task Review_NativeRenameDuringGeneration_IsPreserved()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldHelperTurn = release };
        var (agent, acp) = await DirectAsync(fake);
        await using var ownedAgent = agent;
        await using var ownedClient = acp;
        var id = await NewDirectAsync(acp);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        acp.NotificationHandler = (_, p) =>
        {
            if ((string?)p?["update"]?["title"] == "Native manual title") observed.TrySetResult();
            return Task.CompletedTask;
        };
        try
        {
            await GenerateAsync(acp, id, "Fix the flaky login test");
            await Until(() => fake.HelperThreadIds.Count > 0, "the held title turn");
            fake.Threads[id].Name = "Native manual title";
            await fake.Rpc!.SendNotificationAsync("thread/name/updated", new JsonObject
            {
                ["threadId"] = id, ["threadName"] = "Native manual title",
            });
            await observed.Task.WaitAsync(Wait);
            release.TrySetResult();
            await Until(() => fake.Methods().Contains("thread/unsubscribe"), "the title cleanup");
            Assert.AreEqual("Native manual title", fake.Threads[id].Name,
                "A native name received while the helper ran must supersede the generated result.");
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task Review_TitleDeadlineIncludesTurnStart()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { HoldTurnStart = release };
        var (agent, acp) = await DirectAsync(fake, options: new CodexAdapterOptions
        {
            Launch = fake.StartAsync,
            TitleTimeout = TimeSpan.FromMilliseconds(100),
            TurnEndWait = TimeSpan.FromMilliseconds(200),
            FindHolders = _ => new Dictionary<string, string>(),
            LocksDirectory = Path.Combine(Path.GetTempPath(), "gorynych-no-codex-locks"),
        });
        await using var ownedAgent = agent;
        await using var ownedClient = acp;
        var id = await NewDirectAsync(acp);
        try
        {
            await GenerateAsync(acp, id, "Fix the flaky login test");
            await Until(() => fake.Methods().Contains("turn/start"), "the held turn/start");
            await Task.Delay(500);
            Assert.IsTrue(fake.Methods().Contains("thread/unsubscribe"),
                "The title deadline must detach the helper even when turn/start never answers.");
        }
        finally { release.TrySetResult(); }
    }

    static Task<JsonNode?> GenerateAsync(JsonRpcConnection acp, string sessionId, string text, string title = "Fix the flaky login test") =>
        acp.SendRequestAsync(GorynychProtocol.MethodGenerateTitle, new JsonObject
        {
            ["sessionId"] = sessionId, ["cwd"] = Cwd, ["input"] = text, ["title"] = title,
        });

    [TestMethod]
    public async Task ThroughTheService_TheFirstPromptAsksForAGeneratedTitle_AndTheNativeNameReachesTheClient()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake, codex: Options(fake, autoTitle: true));
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "Fix the flaky login test");
        await Until(() => fake.Threads.TryGetValue(id, out var t) && t.Name == "Generated title", "the generated name");
        await Until(() => Of(zed, "session_info_update").Any(u => (string?)u["title"] == "Generated title"), "the title update");
        Assert.AreEqual(1, fake.HelperStarts);
    }

    [TestMethod]
    public async Task AGeneratedTitle_UsesAnIsolatedEphemeralThread_WithToolsAndMcpServersOff_AndSetsTheNativeName()
    {
        var fake = new FakeAppServer { UserServers = ["other-tool", "gorynych-outside"] };
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var updates = new List<(string? SessionId, JsonObject Update)>();
        acp.NotificationHandler = (method, p) =>
        {
            if (method == AcpMethods.Client.SessionUpdate && p?["update"] is JsonObject u)
                lock (updates) updates.Add(((string?)p["sessionId"], u));
            return Task.CompletedTask;
        };
        var id = await NewDirectAsync(acp);

        await GenerateAsync(acp, id, "Fix the flaky login test, it fails on CI only");
        await Until(() => fake.Threads.TryGetValue(id, out var t) && t.Name == "Generated title", "the generated name");
        await Until(() => { lock (updates) return updates.Any(u => u.SessionId == id && (string?)u.Update["title"] == "Generated title"); },
            "the generated title update");

        var start = fake.All("thread/start").Last();
        Assert.AreEqual(true, (bool?)start["ephemeral"], "an ephemeral thread, never on disk");
        Assert.AreEqual("thread_title", (string?)start["threadSource"]);
        Assert.AreEqual("never", (string?)start["approvalPolicy"]);
        Assert.AreEqual("read-only", (string?)start["sandbox"]);
        Assert.AreEqual("gpt-fake", (string?)start["model"]);
        Assert.AreEqual(false, (bool?)start["config"]!["features"]!["shell_tool"]);
        Assert.AreEqual(false, (bool?)start["config"]!["features"]!["multi_agent"]);
        Assert.AreEqual(false, (bool?)start["config"]!["agents"]!["enabled"]);
        Assert.AreEqual("disabled", (string?)start["config"]!["web_search"]);
        Assert.AreEqual(false, (bool?)start["config"]!["mcp_servers"]!["other-tool"]!["enabled"]);
        Assert.AreEqual(false, (bool?)start["config"]!["mcp_servers"]!["gorynych-outside"]!["enabled"]);
        Assert.AreEqual(CodexTitleGeneration.Instructions, (string?)start["baseInstructions"]);
        Assert.AreEqual(1, fake.HelperStarts);

        var helperId = fake.HelperThreadIds.Single();
        await Until(() => fake.All("thread/unsubscribe").Any(p => (string?)p["threadId"] == helperId), "the helper thread's cleanup");
        lock (updates)
        {
            Assert.IsFalse(updates.Any(u => u.SessionId == helperId), "the helper's stream never reaches the service");
            Assert.IsTrue(updates.Any(u => u.SessionId == id && (string?)u.Update["title"] == "Generated title"));
        }
        Assert.AreEqual("Generated title", fake.Threads[id].Name);
    }

    [TestMethod]
    public async Task AManualName_WinsOverAGeneratedTitleStrandedInFlight()
    {
        var fake = new FakeAppServer { HoldHelperTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);

        await GenerateAsync(acp, id, "Fix the flaky login test");
        await Until(() => fake.HelperThreadIds.Count == 1 && fake.LastTurnId is not null, "the helper's turn");
        await acp.SendRequestAsync(GorynychProtocol.MethodSetTitle, new JsonObject { ["sessionId"] = id, ["title"] = "Manual title" });
        Assert.AreEqual("Manual title", fake.Threads[id].Name);

        fake.HoldHelperTurn.SetResult();
        await Until(() => fake.HelperInterrupted, "the helper's interrupt");
        await Task.Delay(150);
        Assert.AreEqual("Manual title", fake.Threads[id].Name, "a stale generated title never replaces a manual one");
    }

    [TestMethod]
    public async Task AHelperThatFailsOrTimesOut_LeavesTheProvisionalTitleAndNothingElse()
    {
        var fake = new FakeAppServer { FailHelperTurn = true };
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        await GenerateAsync(acp, id, "Fix the flaky login test");
        await Until(() => fake.HelperThreadIds.Count == 1, "the helper's turn");
        await Task.Delay(250);
        Assert.IsNull(fake.Threads[id].Name, "a failed helper leaves the service's provisional title");

        var timingOut = new FakeAppServer { NeverFinishHelper = true };
        var (slowAgent, slowAcp) = await DirectAsync(timingOut, options: new CodexAdapterOptions
        {
            Launch = timingOut.StartAsync,
            ClientVersion = "test",
            TurnEndWait = TimeSpan.FromMilliseconds(200),
            TitleTimeout = TimeSpan.FromMilliseconds(150),
            FindHolders = _ => new Dictionary<string, string>(),
            LocksDirectory = Path.Combine(Path.GetTempPath(), "gorynych-no-codex-locks"),
        });
        await using var ___ = slowAgent;
        await using var ____ = slowAcp;
        var slowId = await NewDirectAsync(slowAcp);
        await GenerateAsync(slowAcp, slowId, "Fix the flaky login test");
        await Until(() => timingOut.HelperInterrupted, "the timed-out helper's interrupt");
        await Task.Delay(150);
        Assert.IsNull(timingOut.Threads[slowId].Name);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ProvisionalIdlePrivateFramesAreOptInAndRevokedInOrder(int variant)
    {
        var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { IdleBeforeTurnCompleted = true, BeforeEarlyIdle = () => named.Task.WaitAsync(Wait) };
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = System.Threading.Channels.Channel.CreateUnbounded<JsonNode>();
        var options = new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", NativeTurnNamedForTests = (_, _) => named.TrySetResult(),
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "no-native-locks"),
            EmitProvisionalIdleForTests = variant != 0, ProvisionalIdleConfirmedForTests = _ => observed.TrySetResult() };
        var (agent, acp) = await DirectAsync(fake, options: options);
        await using (agent) await using (acp)
        {
            acp.NotificationHandler = (method, args) =>
            {
                if (method == CodexAgent.PrivateIdleMethod) frames.Writer.TryWrite(args!.DeepClone());
                return Task.CompletedTask;
            };
            var id = await NewDirectAsync(acp);
            var response = await acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "guarded idle" }),
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "exact-prompt" } }).WaitAsync(Wait);
            Assert.AreEqual("end_turn", (string?)response!["stopReason"]);
            await observed.Task.WaitAsync(Wait);
            if (variant == 0) { Assert.IsFalse(frames.Reader.TryRead(out _), "private producer is disabled by default"); return; }
            var confirmation = await frames.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            Assert.AreEqual("confirmed", (string?)confirmation["_meta"]!["state"]);
            Assert.AreEqual(id, (string?)confirmation["_meta"]!["sessionId"]);
            Assert.AreEqual("exact-prompt", (string?)confirmation["_meta"]!["promptId"]);
            Assert.AreEqual(fake.LastTurnId, (string?)confirmation["_meta"]!["nativeTurnId"]);
            if (variant == 2)
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fake.Rpc!.SendRequestAsync("unknown/locallyHandled", new JsonObject { ["threadId"] = id }).WaitAsync(Wait));
            else
                await fake.Rpc!.SendNotificationAsync("thread/status/changed", new JsonObject { ["threadId"] = id,
                    ["status"] = new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() } });
            var revoked = await frames.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            Assert.AreEqual("revoked", (string?)revoked["_meta"]!["state"]);
            foreach (var key in new[] { "sessionId", "promptId", "nativeTurnId", "turnEpoch", "ingressRevision" })
                Assert.IsTrue(JsonNode.DeepEquals(confirmation["_meta"]![key], revoked["_meta"]![key]), key);
            Assert.AreEqual(1, fake.All("turn/start").Count(x => (string?)x["threadId"] == id));
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task IdleRevocationFollowsConfirmationWhenIngressArrivesDuringPhysicalWrite()
    {
        var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAppServer { IdleBeforeTurnCompleted = true, BeforeEarlyIdle = () => named.Task.WaitAsync(Wait) };
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ingress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = System.Threading.Channels.Channel.CreateUnbounded<JsonNode>();
        string? session = null;
        var options = new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", NativeTurnNamedForTests = (_, _) => named.TrySetResult(),
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "no-native-locks"),
            EmitProvisionalIdleForTests = true,
            AdapterOutputForTests = output => new HoldIdleConfirmationStream(output, blocked, release),
            NativeIngressForTests = (method, id) => { if (id == session && method == "thread/status/changed" && blocked.Task.IsCompleted) ingress.TrySetResult(); } };
        var (agent, acp) = await DirectAsync(fake, options: options);
        await using (agent) await using (acp)
        try
        {
            acp.NotificationHandler = (method, args) =>
            { if (method == CodexAgent.PrivateIdleMethod) frames.Writer.TryWrite(args!.DeepClone()); return Task.CompletedTask; };
            session = await NewDirectAsync(acp);
            var response = await acp.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = session,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "blocked confirmation" }),
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "during-write" } }).WaitAsync(Wait);
            Assert.AreEqual("end_turn", (string?)response!["stopReason"]);
            await blocked.Task.WaitAsync(Wait);
            await fake.Rpc!.SendNotificationAsync("thread/status/changed", new JsonObject { ["threadId"] = session,
                ["status"] = new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() } });
            await ingress.Task.WaitAsync(Wait); // accepted while the committed confirmation has not reached the wire
            release.TrySetResult();
            var confirmation = await frames.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            var revocation = await frames.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            Assert.AreEqual("confirmed", (string?)confirmation["_meta"]!["state"]);
            Assert.AreEqual("revoked", (string?)revocation["_meta"]!["state"]);
            foreach (var key in new[] { "sessionId", "promptId", "nativeTurnId", "turnEpoch", "ingressRevision" })
                Assert.IsTrue(JsonNode.DeepEquals(confirmation["_meta"]![key], revocation["_meta"]![key]), key);
            Assert.AreEqual("during-write", (string?)confirmation["_meta"]!["promptId"]);
            Assert.AreEqual(1, fake.All("turn/start").Count(x => (string?)x["threadId"] == session));
        }
        finally { release.TrySetResult(); }
    }

    sealed class HoldIdleConfirmationStream(Stream inner, TaskCompletionSource blocked, TaskCompletionSource release) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            var text = System.Text.Encoding.UTF8.GetString(buffer.Span);
            if (text.Contains(CodexAgent.PrivateIdleMethod, StringComparison.Ordinal) && text.Contains("confirmed", StringComparison.Ordinal))
            { blocked.TrySetResult(); await release.Task.WaitAsync(ct); }
            await inner.WriteAsync(buffer, ct);
        }
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [TestMethod]
    public void ACancelHandledBeforeItsPromptBegins_StopsThatTurn_ButNotALaterOne()
    {
        var t = new CodexThread("t", Cwd, new CodexMap.CodexSettings("gpt-fake", "low", null, null, "user"));

        // The prompt was message 5 of the ACP stream and the cancel message 6, handled first.
        Assert.AreEqual((false, (string?)null), t.Stop(6));
        var first = t.Begin(5)!;
        Assert.IsTrue(t.Named("turn-1"), "interrupted as soon as Codex names it");
        t.End(first);

        t.Begin(7);
        Assert.IsFalse(t.Named("turn-2"), "a prompt sent after the cancel is not stopped by it");
    }

    [TestMethod]
    public async Task ATurnCodexRefuses_DropsTheHeldChange_SoTheNextTurnRuns()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);
        await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = id, ["configId"] = "model", ["value"] = "gpt-hidden" });

        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PromptAsync(zed, id, "hello"));
        StringAssert.Contains(refused.Message, "were reset");
        var reset = Of(zed, "config_option_update").Last()["configOptions"]!.AsArray().First(o => (string?)o!["id"] == "model")!;
        Assert.AreEqual("gpt-fake", (string?)reset["currentValue"], "the client sees the thread's own model again");

        Assert.AreEqual(StopReason.EndTurn, (await PromptAsync(zed, id, "again")).StopReason);
        Assert.IsNull(fake.All("turn/start").Last()["model"]);
    }

    [TestMethod]
    public async Task Close_WhenUnsubscribingFails_StillEndsTheTurn()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        var turn = PromptDirectAsync(acp, id, "stuck");
        await Until(() => fake.Methods().Contains("turn/start"), "turn/start");
        fake.FailUnsubscribe = true;

        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id }));

        Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))!["stopReason"]);
    }

    [TestMethod]
    public void AppServer_IsStartedToUnloadAThreadAsSoonAsNobodySubscribes()
    {
        // Codex's default keeps an unsubscribed thread, and its writer lock, for 60 s (probed with 0.167).
        CollectionAssert.AreEqual(new[] { "app-server", "-c", "thread_unload_delay_secs=0", "-c", "tools.update_plan.enabled=true" }, CodexAdapter.AppServerArguments);
    }

    [TestMethod]
    public async Task Closing_WaitsUntilAppServerHasUnloadedTheThread()
    {
        var fake = new FakeAppServer { UnloadDelay = TimeSpan.FromMilliseconds(400) };
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        await PromptDirectAsync(acp, id, "hello");

        var started = System.Diagnostics.Stopwatch.StartNew();
        await acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });

        Assert.IsTrue(started.ElapsedMilliseconds >= 350, $"closed after {started.ElapsedMilliseconds} ms: before app-server let go of the thread");
    }

    [TestMethod]
    public async Task Closing_AThreadAppServerNeverSaysItUnloaded_FailsAfterAWhile_AndTheThreadOpensHereAgain()
    {
        var fake = new FakeAppServer { TellsUnload = false };
        var log = new List<string>();
        var agent = await new CodexAdapter(new CodexAdapterOptions
        {
            Launch = fake.StartAsync,
            ClientVersion = "test",
            TurnEndWait = TimeSpan.FromMilliseconds(200),
            UnloadWait = TimeSpan.FromMilliseconds(300),
            Log = m => { lock (log) log.Add(m); },
            FindHolders = _ => new Dictionary<string, string>(),
            LocksDirectory = Path.Combine(Path.GetTempPath(), "gorynych-no-codex-locks"),
        }).StartAsync(CancellationToken.None);
        await using var _ = agent;
        await using var acp = new JsonRpcConnection(agent.Input, agent.Output, "direct-client") { NotificationHandler = (_, _) => Task.CompletedTask };
        acp.Start();
        var id = await NewDirectAsync(acp);
        await PromptDirectAsync(acp, id, "hello");

        // The service must not take it for closed: the writer lock may still be held, so it would fail in another host.
        var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id }).WaitAsync(Wait));
        StringAssert.Contains(failed.Message, "writer lock");
        Assert.IsTrue(Logged(log, "has not unloaded it"), string.Join(" | ", log));

        // Where it was, it opens again (the service sends it back there), and takes a turn.
        await acp.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        await PromptDirectAsync(acp, id, "again").WaitAsync(Wait);
    }

    [TestMethod]
    public async Task ALateUnloadNote_ForAThreadOpenedAgain_IsIgnored()
    {
        var fake = new FakeAppServer();
        var log = new List<string>();
        var (agent, acp) = await DirectAsync(fake, log);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        await PromptDirectAsync(acp, id, "hello");
        await acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        await acp.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });

        // the note of the first unload, late
        await fake.Rpc!.SendNotificationAsync("thread/closed", new JsonObject { ["threadId"] = id });
        await Until(() => Logged(log, "Codex still has the thread loaded; ignored"), "the note checked against thread/loaded/list");

        Assert.AreEqual("end_turn", (string?)(await PromptDirectAsync(acp, id, "again").WaitAsync(Wait))!["stopReason"]);
    }

    [TestMethod]
    public async Task ALateEndOfATurnClosedBefore_IsNotTakenForTheNextTurns()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);
        await PromptDirectAsync(acp, id, "hello");
        var first = fake.LastTurnId;
        var stuck = PromptDirectAsync(acp, id, "stuck");
        await Until(() => fake.LastTurnId != first, "the stuck turn");
        var abandonedTurn = fake.LastTurnId!;
        await acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        Assert.AreEqual("cancelled", (string?)(await stuck.WaitAsync(Wait))!["stopReason"]);
        await acp.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });

        // The next turn has begun but Codex has not named it yet, when the closed turn's end comes late.
        fake.HoldTurnStart = new TaskCompletionSource();
        var next = PromptDirectAsync(acp, id, "wait");
        await Until(() => fake.All("turn/start").Length == 3, "the third turn/start");
        await fake.Rpc!.SendNotificationAsync("turn/completed", new JsonObject
        {
            ["threadId"] = id, ["turn"] = new JsonObject { ["id"] = abandonedTurn, ["items"] = new JsonArray(), ["status"] = "completed" },
        });
        fake.HoldTurnStart.SetResult();
        await Until(() => fake.LastTurnId != abandonedTurn, "the next turn");
        await acp.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });

        Assert.AreEqual("cancelled", (string?)(await next.WaitAsync(Wait))!["stopReason"], "it ran on until cancelled, not ended by the late note");
    }

    [TestMethod]
    public async Task Close_DuringATurnCodexDoesNotEnd_EndsThePromptAsCancelled()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);

        var turn = PromptDirectAsync(acp, id, "stuck");
        await Until(() => fake.Methods().Contains("turn/start"), "turn/start");
        await acp.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });

        Assert.AreEqual("cancelled", (string?)(await turn.WaitAsync(Wait))!["stopReason"]);
        await Until(() => fake.Methods().Contains("turn/interrupt") && fake.Methods().Contains("thread/unsubscribe"), "the interrupt and the unload");
        var again = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PromptDirectAsync(acp, id, "hello"));
        StringAssert.Contains(again.Message, "resume it first", "unloaded, not a turn still running");
    }

    [TestMethod]
    public async Task CodexUnloadingTheThreadMidTurn_EndsThePromptAsCancelled()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        Assert.AreEqual(StopReason.Cancelled, (await PromptAsync(zed, id, "closed").WaitAsync(Wait)).StopReason);
    }

    [TestMethod]
    public async Task TheAppServerDyingMidTurn_FailsThePrompt_AndTheAdapterExits()
    {
        var fake = new FakeAppServer();
        var (agent, acp) = await DirectAsync(fake);
        await using var _ = agent;
        await using var __ = acp;
        var id = await NewDirectAsync(acp);

        var turn = PromptDirectAsync(acp, id, "wait");
        await Until(() => fake.Methods().Contains("turn/start"), "turn/start");
        await fake.Rpc!.DisposeAsync();

        Exception? failed = null;
        try { await turn.WaitAsync(Wait); }
        catch (Exception e) when (e is not TimeoutException) { failed = e; }
        Assert.IsNotNull(failed, "the prompt fails, not hangs");
        await agent.Exited.WaitAsync(Wait);
    }

    // ---------------------------------------------------------------- approvals: what is offered, and only that

    [TestMethod]
    public async Task AnOptionThatWasNotOffered_IsADecline()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        var id = await NewAsync(zed);

        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "acceptWithExecpolicyAmendment" });
        await PromptAsync(zed, id, "run");
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "always" });
        await PromptAsync(zed, id, "mcp");

        Assert.AreEqual("decline", (string?)fake.Answers[0].Answer!["decision"]);
        Assert.AreEqual("decline", (string?)fake.Answers[1].Answer!["action"]);
        Assert.IsNull(fake.Answers[1].Answer!["_meta"], "nothing persisted");
    }

    [TestMethod]
    public async Task AWithdrawnPermissionsQuestion_GrantsNothing()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var id = await NewAsync(zed);

        var turn = PromptAsync(zed, id, "perm");
        await Until(() => zed.Approvals.Count == 1, "the question");
        Assert.AreEqual("Allow more access: Fetch the docs", zed.Approvals[0].ToolCall.Title);
        CollectionAssert.AreEqual(new[] { "turn", "session", "deny" }, zed.Approvals[0].Options.Select(o => o.OptionId).ToArray());
        await zed.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });

        Assert.AreEqual(StopReason.Cancelled, (await turn.WaitAsync(Wait)).StopReason);
        await Until(() => { lock (fake.Answers) return fake.Answers.Count == 1; }, "the withdrawn question's answer");
        Assert.IsTrue(JsonNode.DeepEquals(new JsonObject { ["permissions"] = new JsonObject(), ["scope"] = "turn" }, fake.Answers[0].Answer),
            fake.Answers[0].Answer?.ToJsonString());
        await Until(() => zed.Withdrawn == 1, "the question withdrawn from the client");
    }

    [TestMethod]
    public async Task AnApprovalThatOvertakesItsItem_StillSaysWhatChanges()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Approve = r => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "decline" });
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "patch late");

        var asked = zed.Approvals.Single();
        Assert.AreEqual("Create note.txt", asked.ToolCall.Title);
        Assert.AreEqual(Path.Combine(Cwd, "note.txt"), asked.ToolCall.Locations![0].Path);
    }

    [TestMethod]
    public async Task AnMcpServersOwnForm_IsAnAcpForm_AndItsAnswerGoesBack()
    {
        var fake = new FakeAppServer();
        await using var conductor = Conductor(fake);
        await using var zed = await ZedAsync(conductor);
        zed.Fill = form => new ElicitationAcceptAction { Content = new() { ["branch"] = "main" } };
        var id = await NewAsync(zed);

        await PromptAsync(zed, id, "form");

        Assert.AreEqual("Which branch?", zed.Forms.Single().Message);
        Assert.IsTrue(JsonNode.DeepEquals(new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["branch"] = "main" } }, fake.Answers.Single().Answer),
            fake.Answers.Single().Answer?.ToJsonString());
        Assert.AreEqual("branch main", zed.Text());
    }
}
