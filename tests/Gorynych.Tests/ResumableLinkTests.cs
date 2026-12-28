using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Link;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// The resumable link (<see cref="ResumableLink"/>) between a plain ACP client and the service, as
/// the stdio bridge runs it for Zed: the connection drops, or the service restarts, and the client
/// sees no break.
/// </summary>
[TestClass]
public sealed class ResumableLinkTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    static Conductor Service(string data, IAgentAdapter agent) => TestDirs.Conductor(data, agent);

    [TestMethod]
    public async Task V1MailHeaderAloneDoesNotCheckpointItsContent()
    {
        using var limit = new CancellationTokenSource(Wait);
        await using var service = Service(TestDirs.New(), new TurnAgent("turns"));
        await using var client = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize,
            JsonNode.Parse("""{"protocolVersion":1,"clientCapabilities":{"subagents":{}}}"""), limit.Token);
        var session = await client.NewSessionAsync();
        Task Publish(string text) => service.Feed(session).PublishAsync(new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "mail",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = "peer" },
        }, except: null, remember: () => { });
        string[] Blocks()
        {
            lock (client.Updates)
                return client.Updates.Where(row => (string?)row["sessionUpdate"] == "session_message_chunk")
                    .Select(row => (string)row["content"]!["text"]!).ToArray();
        }
        await Publish("first");
        await LinkHarness.Until(() => Blocks().Length == 1, "the first mail block");
        client.Current.HoldBackFromLink(line => line.Contains("session_message_chunk", StringComparison.Ordinal));
        await Publish("second");
        await LinkHarness.Until(() => client.Kinds().Count(k => k == "session_message") == 2, "the second header");
        CollectionAssert.AreEqual(new[] { "first" }, Blocks());
        client.Break();
        await LinkHarness.Until(() => client.Log().Contains("connected again"), "the bridge resumed after the header");
        await LinkHarness.Until(() => Blocks().Length >= 2, "the missing mail block");
        CollectionAssert.AreEqual(new[] { "first", "second" }, Blocks());
    }

    static void NoBreakSeen(LinkHarness zed)
    {
        StringAssert.DoesNotMatch(zed.Log(), new System.Text.RegularExpressions.Regex("zed: .*unknown id"), "Zed got no answer it did not ask for (a second initialize)");
        lock (zed.Notices) CollectionAssert.DoesNotContain(zed.Notices, GorynychProtocol.MethodRestarting, "the link keeps its own notices");
        lock (zed.Updates)
            Assert.IsFalse(zed.Updates.Any(u => u["_meta"]?[GorynychProtocol.MetaPromptId] is not null), "nor the marks of its prompts, nor their text");
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    public async Task V2BridgeKeepsOnlyTheSameQuestionAnswerAcrossReconnect(bool separateField, bool changedOptions, bool command)
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new TurnAgent("turns")
        {
            During = async (upstream, sessionId, token) =>
            {
                var question = new RequestPermissionRequest
                {
                    SessionId = sessionId, ToolCall = new ToolCallUpdate { ToolCallId = "same-tool", Title = "Approval" },
                    Options =
                    [
                        new PermissionOption { OptionId = "allow", Name = "Allow", Kind = PermissionOptionKind.AllowOnce },
                        new PermissionOption { OptionId = "skip", Name = "Skip", Kind = PermissionOptionKind.RejectOnce },
                    ],
                };
                async Task Ask(string expected)
                {
                    var reply = await upstream.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(
                        AcpMethods.Client.SessionRequestPermission, question, token);
                    Assert.AreEqual(expected, ((SelectedPermissionOutcome)reply.Outcome).OptionId);
                }
                if (command)
                {
                    question.ToolCall.Kind = ToolKind.Execute;
                    question.ToolCall.RawInput = new JsonObject { ["command"] = "echo approval", ["cwd"] = Path.GetTempPath() };
                }
                if (separateField) question.Meta = new JsonObject { [GorynychProtocol.MetaQuestionId] = "form:field-one" };
                await Ask("allow");
                answered.TrySetResult();
                await repeat.Task.WaitAsync(token);
                if (separateField) question.Meta![GorynychProtocol.MetaQuestionId] = "form:field-two";
                if (changedOptions) question.Options[0].Name = "Allow with changed parameters";
                await Ask(separateField || changedOptions ? "skip" : "allow");
            },
        };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        var session = await client.NewSessionAsync();
        var approvalCount = 0;
        client.Approve = (_, _) => Task.FromResult(Interlocked.Increment(ref approvalCount) == 1 ? "allow" : "skip");
        var ack = await client.PromptAsync(session, "tool");
        Assert.IsNotNull(ack?["messageId"]);
        await answered.Task.WaitAsync(ct);
        client.Break();
        await LinkHarness.Until(() => client.Log().Contains("connected again"), "the bridge resumed the active session");
        repeat.TrySetResult();
        await LinkHarness.Until(() =>
        {
            lock (client.Updates) return client.Updates.Any(row => (string?)row["stopReason"] == "end_turn");
        }, "the approval was answered after reconnect");
        lock (client.Approvals) Assert.HasCount(separateField || changedOptions ? 2 : 1, client.Approvals);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task V2BridgeResumesAndLooksUpOnlyKeyedPromptsWhoseAckWasLost(bool keyed)
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service);
        var init = await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        Assert.AreEqual(2, (int?)init?["protocolVersion"]);
        var session = await client.NewSessionAsync();
        client.Current.PauseLink();
        var input = new JsonObject
        {
            ["sessionId"] = session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "send once" }),
        };
        if (keyed) input["idempotencyKey"] = "bridge-test";
        var reply = client.Zed.SendRequestAsync(AcpMethods.Agent.SessionPrompt, input, ct);
        await LinkHarness.Until(() => agent.Prompts.Count == 1, "the submitted prompt reached the agent");
        client.Break();

        string? inserted = null;
        if (keyed)
        {
            inserted = (string?)(await reply)?["messageId"];
            Assert.IsNotNull(inserted);
        }
        else
        {
            var lost = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply);
            StringAssert.Contains(lost.Message, "may or may not have been carried out");
        }
        await LinkHarness.Until(() => client.Log().Contains("connected again"), "the bridge resumed the session");
        Assert.HasCount(1, agent.Prompts);
        Assert.AreEqual(2, client.Connects);
        lock (client.Updates)
        {
            var replayed = client.Updates.Single(row => (string?)row["sessionUpdate"] == "user_message");
            if (keyed) Assert.AreEqual(inserted, (string?)replayed["messageId"]);
            Assert.IsFalse(client.Updates.Any(row => (string?)row["sessionUpdate"] == "replay_complete"));
        }
        agent.Release();
        await LinkHarness.Until(() =>
        {
            lock (client.Updates) return client.Updates.Any(row => (string?)row["stopReason"] == "end_turn");
        }, "live updates continue after the bridge resume");
    }

    [TestMethod]
    public async Task V2BridgeInvalidatesTheSessionListAfterReconnectEvenWithNoOpenSession()
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service);
        await using var other = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 list watcher","version":"1"}}"""), ct);
        await other.InitializeAsync();
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Zed.NotificationHandler = (method, parameters) =>
        {
            if (method == GorynychProtocol.MethodSessionsChanged && (string?)parameters?["change"] == "refresh")
                refresh.TrySetResult();
            return Task.CompletedTask;
        };

        async Task<JsonArray> SessionsAsync() => (await client.Zed.SendRequestAsync(
            AcpMethods.Agent.SessionList, new JsonObject(), ct))!["sessions"]!.AsArray();

        Assert.IsEmpty(await SessionsAsync());
        var reconnect = client.ConnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Break();
        var created = await other.NewSessionAsync();
        await other.PromptAsync(created, "make the session visible").WaitAsync(ct);
        agent.ListedSessions.Enqueue(new SessionInfo { SessionId = created, Cwd = Path.GetTempPath() });
        Assert.IsFalse(refresh.Task.IsCompleted);
        reconnect.SetResult();
        await refresh.Task.WaitAsync(ct);
        Assert.IsTrue((await SessionsAsync()).Any(row => (string?)row?["sessionId"] == created));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    public async Task V2BridgeRecoversLostSteerOnlyWithItsEcho(bool liveEcho, bool trimBeforeResume, bool writeFault)
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Hold = true, Steers = true };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true, JournalMaxEntries = 16,
        }, [agent]);
        await using var client = new LinkHarness(service);
        var initialized = await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        Assert.AreEqual(true, (bool?)initialized?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSteeringEcho]);

        var session = await client.NewSessionAsync();
        await client.PromptAsync(session, "one");
        await LinkHarness.Until(() => client.Text() == "started:one ", "the turn is running");
        if (liveEcho)
            client.Current.HoldBackFromLink(line => line.StartsWith('{') &&
                (string?)JsonNode.Parse(line)?["result"]?["outcome"] == AcpSteering.Injected);
        else
            client.Current.PauseLink();

        const string key = "correlate-v2-steer";
        var journal = service.Feed(session).Journal;
        var reconnect = client.ConnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (writeFault)
            client.Current.AfterWriteToService(async line =>
            {
                if ((string?)JsonNode.Parse(line)?["method"] != GorynychProtocol.MethodSteering) return;
                await LinkHarness.Until(() => journal.SteeredMessageIds().Count == 1, "the ambiguous write reached the agent");
                throw new IOException("the write failed after reaching the service");
            });
        var steering = client.SteerAsync(session, "deliver once", key);
        await LinkHarness.Until(() => journal.SteeredMessageIds().Count == 1, "the accepted steer was journaled");

        var requestId = V2SteerIdsSent(client).Single();
        Assert.AreNotEqual(key, requestId);
        string[] EchoIds()
        {
            lock (client.Updates)
                return client.Updates.Where(row => (string?)row["_meta"]?[GorynychProtocol.MetaPromptId] == requestId)
                    .Select(row => (string)row["messageId"]!).ToArray();
        }

        if (liveEcho) await LinkHarness.Until(() => EchoIds().Length == 1, "a live steer echo despite the lost result");
        if (trimBeforeResume)
        {
            for (var i = 0; i < 40; i++)
                journal.Append(new JsonObject
                {
                    ["sessionUpdate"] = "agent_thought_chunk", ["messageId"] = "filler-" + i,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "filler" },
                });
            Assert.IsEmpty(journal.SteeredMessageIds());
        }
        Assert.IsFalse(steering.IsCompleted, "the RPC response has not arrived");
        if (!writeFault) client.Break();
        if (!liveEcho) reconnect.SetResult();
        if (liveEcho || !trimBeforeResume)
        {
            Assert.AreEqual(AcpSteering.Injected, (string?)(await steering.WaitAsync(ct))?["outcome"]);
            Assert.HasCount(1, EchoIds().Distinct());
        }
        else
        {
            var uncertain = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steering.WaitAsync(ct));
            StringAssert.Contains(uncertain.Message, "may or may not have been carried out");
            Assert.IsEmpty(EchoIds());
        }
        Assert.AreEqual(1, agent.SteersCount);
        if (liveEcho)
        {
            Assert.AreEqual(1, client.Connects, "the live echo settles the request even before the service returns");
            reconnect.SetResult();
        }
        agent.Release();
    }

    static string[] V2SteerIdsSent(LinkHarness client) => client.Sent().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonNode.Parse(line))
        .Where(message => (string?)message?["method"] == GorynychProtocol.MethodSteering)
        .Select(message => (string)message!["params"]!["_meta"]![GorynychProtocol.MetaPromptId]!)
        .ToArray();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task V2BridgeCorrelatesSteersWhenAClientReusesItsPromptId(bool acceptedBeforeLoss)
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Hold = true, Steers = true };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true,
        }, [agent]);
        await using var client = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        var session = await client.NewSessionAsync();
        await client.PromptAsync(session, "one");
        await LinkHarness.Until(() => client.Text() == "started:one ", "the turn is running");

        const string reusedId = "client-correlation";
        var first = await client.SteerAsync(session, "first steer", reusedId).WaitAsync(ct);
        Assert.AreEqual(AcpSteering.Injected, (string?)first?["outcome"]);
        var firstId = V2SteerIdsSent(client).Single();

        if (acceptedBeforeLoss) client.Current.PauseLink();
        else client.Current.PauseService();
        var second = client.SteerAsync(session, "second steer", reusedId);
        var journal = service.Feed(session).Journal;
        await LinkHarness.Until(() => V2SteerIdsSent(client).Length == 2, "the second steer was sent");
        if (acceptedBeforeLoss)
            await LinkHarness.Until(() => journal.SteeredMessageIds().Count == 2, "the second steer was journaled");

        client.Break();
        if (acceptedBeforeLoss)
            Assert.AreEqual(AcpSteering.Injected, (string?)(await second.WaitAsync(ct))?["outcome"]);
        else
        {
            var uncertain = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.WaitAsync(ct));
            StringAssert.Contains(uncertain.Message, "may or may not have been carried out");
        }

        Assert.AreNotEqual(firstId, V2SteerIdsSent(client)[1]);
        Assert.AreEqual(acceptedBeforeLoss ? 2 : 1, agent.SteersCount);
        agent.Release();
    }

    [TestMethod]
    public async Task V2BridgeStopsRetryingWhenTheKeyedWindowExpiresDuringReconnect()
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Hold = true };
        var clock = new ManualTime();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service, new ResumableLinkOptions
        {
            Time = clock, RetryDelays = [TimeSpan.FromMilliseconds(10)],
            Log = message => { if (message.Contains("lost the connection", StringComparison.Ordinal)) lost.TrySetResult(); },
        });
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        var session = await client.NewSessionAsync();
        client.Current.PauseLink();
        var reply = client.Zed.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = session, ["idempotencyKey"] = "expire",
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "once" }),
        }, ct);
        await LinkHarness.Until(() => agent.Prompts.Count == 1, "the submitted prompt reached the agent");
        client.ConnectGate = new TaskCompletionSource();
        client.Break();
        await lost.Task.WaitAsync(ct);
        clock.Advance(TimeSpan.FromMinutes(3));
        client.ConnectGate.SetResult();
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply);
        StringAssert.Contains(error.Message, "may or may not have been carried out");
        Assert.HasCount(1, agent.Prompts);
        agent.Release();
    }

    [TestMethod]
    public async Task V2BridgeDoesNotReplayAConfigChangeOverANewerChoice()
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var mode = "ask";
        JsonObject State() => new()
        {
            ["sessionId"] = "configured-session",
            ["configOptions"] = new JsonArray(new JsonObject
            {
                ["type"] = "select", ["id"] = "mode", ["name"] = "Mode", ["category"] = "mode",
                ["currentValue"] = mode,
                ["options"] = new JsonArray(new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
                    new JsonObject { ["value"] = "auto", ["name"] = "Auto" },
                    new JsonObject { ["value"] = "review", ["name"] = "Review" }),
            }),
        };
        var agent = new ScriptedAdapter("turns", (_, request, _) =>
        {
            JsonNode? result;
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: result = ScriptedAgent.Init(); break;
                case AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionResume: result = State(); break;
                case AcpMethods.Agent.SessionPrompt: result = new JsonObject { ["stopReason"] = "end_turn" }; break;
                case AcpMethods.Agent.SessionSetConfigOption:
                    mode = (string)request.Params!["value"]!;
                    changes.Enqueue(mode);
                    result = State();
                    break;
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
            return Task.FromResult(result);
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        var session = await client.NewSessionAsync();
        await client.PromptAsync(session, "retain the session");
        await using var other = await TestClient.ConnectAsync(service);
        await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session }, ct);
        JsonObject Set(string value, string type) => new()
        {
            ["sessionId"] = session, ["configId"] = "mode", ["type"] = type, ["value"] = value,
        };

        client.Current.PauseLink();
        var lost = client.Zed.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, Set("auto", "id"), ct);
        await LinkHarness.Until(() => changes.Contains("auto"), "the first setting reached the adapter");
        await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, Set("review", "value_id"), ct);
        client.Break();
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lost);
        StringAssert.Contains(error.Message, "may or may not have been carried out");
        await LinkHarness.Until(() => client.Log().Contains("connected again"), "the bridge resynchronized settings");
        CollectionAssert.AreEqual(new[] { "auto", "review" }, changes.ToArray());
        lock (client.Updates)
            Assert.IsTrue(client.Updates.Any(row => (string?)row["configOptions"]?[0]?["currentValue"] == "review"));
    }

    [TestMethod]
    public async Task V2BridgeDoesNotReplayACloseWhoseResponseWasLost()
    {
        using var limit = new CancellationTokenSource(Wait);
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Closes = true };
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true }, [agent]);
        await using var client = new LinkHarness(service);
        await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        var session = await client.NewSessionAsync();
        await client.PromptAsync(session, "before close");
        await LinkHarness.Until(() =>
        {
            lock (client.Updates) return client.Updates.Any(row => (string?)row["stopReason"] == "end_turn");
        }, "the session is retained");
        client.Current.PauseLink();
        var close = client.Zed.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = session }, ct);
        await LinkHarness.Until(() => !service.Agents["turns"].IsLive(session), "the first close took effect");
        var cancels = agent.Cancels;

        await using var other = await TestClient.ConnectAsync(service);
        await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session }, ct);
        agent.Hold = true;
        var newer = HostTests.Prompt(other, session, "new work");
        await LinkHarness.Until(() => agent.Prompts.Contains("new work"), "another client has started work");
        client.Break();
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => close);
        StringAssert.Contains(error.Message, "may or may not have been carried out");
        await LinkHarness.Until(() => client.Log().Contains("connected again"), "the bridge reconnected without the closed session");
        agent.Release();
        Assert.AreEqual("end_turn", (string?)(await newer.WaitAsync(ct))?["stopReason"]);
        Assert.AreEqual(cancels, agent.Cancels);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    [DataRow(true, DisplayName = "the turn ends while the connection is down")]
    [DataRow(false, DisplayName = "the turn ends after the link resumed")]
    public async Task APromptInFlight_StaysOpenAcrossADrop_AndIsAnsweredWhenItsTurnEnds(bool endsWhileDown)
    {
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text() == "started:one ", "the turn");

        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");
        if (endsWhileDown)
        {
            agent.Release();
            await LinkHarness.Until(() => !service.Feed(sid).TurnRunning, "the turn's end, with no client");
        }
        zed.ConnectGate.SetResult();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        if (!endsWhileDown)
        {
            Assert.IsFalse(prompt.IsCompleted, "held open while its turn runs");
            agent.Release();
        }

        Assert.AreEqual("end_turn", (string?)(await prompt.WaitAsync(Wait))!["stopReason"], "answered as its turn ended");
        Assert.AreEqual("started:one done:one ", zed.Text(), "every update once, none lost");
        NoBreakSeen(zed);
        Assert.AreEqual(2, zed.Connects);

        // The connection is whole again.
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        Assert.AreEqual("started:one done:one started:two done:two ", zed.Text());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnAcceptedSteerWhoseAnswerWasLost_IsResolvedFromReplay_AndNotResent(bool answeredBeforeReconnect)
    {
        var agent = new TurnAgent("turns") { Hold = true, Steers = true };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text() == "started:one ", "the turn");

        if (!answeredBeforeReconnect) zed.Current.PauseLink(); // lose the reply, or disconnect just after receiving it
        var steering = zed.SteerAsync(sid, "link steer", "link-steer-1");
        await LinkHarness.Until(() => service.Feed(sid).Journal.SteeredMessageIds().Count > 0, "the service journaling the acceptance");
        if (answeredBeforeReconnect) await steering.WaitAsync(Wait);
        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see the drop");
        zed.ConnectGate.SetResult();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");

        var result = await steering.WaitAsync(Wait);
        Assert.AreEqual(AcpSteering.Injected, (string?)result?["outcome"], "found in the correlated replay");
        lock (zed.Updates)
            Assert.IsFalse(zed.Updates.Any(u => (bool?)u["_meta"]?[GorynychProtocol.MetaSteered] == true), "its own steered message is not re-shown");
        Assert.AreEqual(1, agent.SteersCount, "the lost answer is not a reason to send the steer again");
        Assert.AreEqual(1, service.Feed(sid).Journal.SteeredMessageIds().Count, "the message is journaled once");
        agent.Release();
        Assert.AreEqual("end_turn", (string?)(await prompt.WaitAsync(Wait))!["stopReason"]);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ASteerMissingFromABoundedReplay_IsUncertain_AndNotResent()
    {
        var agent = new TurnAgent("turns") { Hold = true, Steers = true };
        var data = TestDirs.New();
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "test-service", JournalMaxEntries = 16,
        }, [agent]);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text() == "started:one ", "the turn");

        zed.Current.PauseLink();
        var steering = zed.SteerAsync(sid, "will be dropped", "dropped-steer");
        await LinkHarness.Until(() => service.Feed(sid).Journal.SteeredMessageIds().Count > 0, "the service journaling the acceptance");
        // More updates than the journal keeps: compaction drops the accepted steer from the replay.
        for (var i = 0; i < 40; i++)
            service.Feed(sid).Journal.Append(new JsonObject
            {
                ["sessionUpdate"] = "agent_thought_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "filler " + i },
                ["messageId"] = "filler-" + i,
            });
        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see the drop");
        zed.ConnectGate.SetResult();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");

        var unknown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steering.WaitAsync(Wait));
        StringAssert.Contains(unknown.Message, "not sent again", unknown.Message);
        Assert.AreEqual(1, agent.SteersCount, "absence from a bounded replay is no permission to resend");
        agent.Release();
        await prompt.WaitAsync(Wait);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    [DataRow(true, DisplayName = "answered while the connection is down")]
    [DataRow(false, DisplayName = "answered after the link resumed")]
    public async Task AQuestionInFlight_IsShownOnce_AndItsAnswerReachesTheAgent(bool answeredWhileDown)
    {
        var chosen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new TurnAgent("turns")
        {
            During = async (a, sid, ct) =>
            {
                var r = await a.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(AcpMethods.Client.SessionRequestPermission, new RequestPermissionRequest
                {
                    SessionId = sid,
                    ToolCall = new ToolCallUpdate { ToolCallId = "t1", Title = "Write a file" },
                    Options =
                    [
                        new PermissionOption { OptionId = "allow", Name = "Allow", Kind = PermissionOptionKind.AllowOnce },
                        new PermissionOption { OptionId = "reject", Name = "Reject", Kind = PermissionOptionKind.RejectOnce },
                    ],
                }, ct);
                chosen.TrySetResult(r.Outcome is SelectedPermissionOutcome s ? s.OptionId : "none");
            },
        };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        zed.Approve = async (r, ct) =>
        {
            await answer.Task;
            return "reject";
        };
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => { lock (zed.Approvals) return zed.Approvals.Count == 1; }, "the question");

        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");
        if (answeredWhileDown)
        {
            answer.SetResult();
            await Task.Delay(200); // the answer reaches the link, which keeps it
        }
        zed.ConnectGate.SetResult();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        if (!answeredWhileDown)
        {
            await Task.Delay(200); // the service asks again, and the link joins it to the one Zed has
            answer.SetResult();
        }

        Assert.AreEqual("reject", await chosen.Task.WaitAsync(Wait), "the agent got Zed's answer");
        Assert.AreEqual("end_turn", (string?)(await prompt.WaitAsync(Wait))!["stopReason"]);
        lock (zed.Approvals) Assert.AreEqual(1, zed.Approvals.Count, "asked once, though the service asked twice");
        lock (zed.Notices) CollectionAssert.DoesNotContain(zed.Notices, AcpMethods.Protocol.CancelRequest, "nothing withdrawn");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptThatFailsWhileTheConnectionIsDown_EndsWithTheAgentsError()
    {
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new TurnAgent("turns")
        {
            During = async (_, _, _) =>
            {
                await fail.Task;
                throw new JsonRpcException(-32042, "the agent fell over");
            },
        };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text() == "started:one ", "the turn");

        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");
        fail.SetResult();
        await LinkHarness.Until(() => !service.Feed(sid).TurnRunning, "the failed turn's end");
        zed.ConnectGate.SetResult();

        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => prompt.WaitAsync(Wait));
        Assert.AreEqual(-32042, e.Code);
        Assert.AreEqual("the agent fell over", e.Message, "as the agent said it, from the mark its end left");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AfterARestart_TheLinkResumesTheSession_AndTheNextPromptRunsThere()
    {
        var data = TestDirs.New();
        var first = new TurnAgent("turns");
        var service = Service(data, first);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "one").WaitAsync(Wait))!["stopReason"]);

        // The service exits; for a while there is no pipe; then the next one starts on the same data.
        zed.Service = null;
        await service.DisposeAsync();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");
        var list = zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject());
        await Task.Delay(300);
        Assert.IsFalse(list.IsCompleted, "a request waits for the next service");
        var second = new TurnAgent("turns");
        await using var next = Service(data, second);
        zed.Service = next;

        await list.WaitAsync(Wait);
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        Assert.AreEqual("started:one done:one started:two done:two ", zed.Text(), "nothing again, nothing lost");
        CollectionAssert.AreEqual(new[] { "two" }, second.Prompts.ToArray());
        Assert.IsTrue(next.Feed(sid).Journal.ReadAll().Count(e => (string?)e["sessionUpdate"] == "user_message_chunk") == 2, "one journal, both turns");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARestartThatWaits_LetsTheRunningTurnEnd_AndANewPromptWaitsForTheNextService()
    {
        var data = TestDirs.New();
        var first = new TurnAgent("turns") { Hold = true };
        var service = Service(data, first);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var other = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");

        await using var admin = await TestClient.ConnectAsync(service, "admin");
        var restart = admin.Rpc.SendRequestAsync(GorynychProtocol.MethodRestart, new JsonObject { ["wait"] = true, ["timeoutSeconds"] = 30 });
        await LinkHarness.Until(() => zed.Log().Contains("restarting"), "the link to hear of it");
        var held = zed.PromptAsync(other, "two");
        await Task.Delay(300);
        Assert.IsFalse(held.IsCompleted);
        Assert.IsFalse(first.Prompts.Contains("two"), "a new prompt does not reach the service that restarts");
        Assert.IsFalse(zed.Heard().Contains("\"gorynych/restarting\":true"), "the link held it: the service had nothing to refuse");

        first.Release();
        Assert.AreEqual("end_turn", (string?)(await running.WaitAsync(Wait))!["stopReason"], "the running turn ended in the old service");
        Assert.AreEqual(0, (int)(await restart.WaitAsync(Wait))!["cancelledTurns"]!);
        await LinkHarness.Until(() => service.ShutdownRequested.IsCancellationRequested, "the exit");
        zed.Service = null;
        await service.DisposeAsync();
        zed.Break();

        var second = new TurnAgent("turns");
        await using var next = Service(data, second);
        zed.Service = next;
        Assert.AreEqual("end_turn", (string?)(await held.WaitAsync(Wait))!["stopReason"], "the held prompt ran in the next service");
        CollectionAssert.AreEqual(new[] { "two" }, second.Prompts.ToArray());
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AForcedRestart_EndsThePromptCancelled_AndTheSessionGoesOnInTheNextService()
    {
        var data = TestDirs.New();
        var first = new TurnAgent("turns") { Hold = true };
        var service = Service(data, first);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");

        await using (var admin = await TestClient.ConnectAsync(service, "admin"))
            Assert.AreEqual(1, (int)(await admin.Rpc.SendRequestAsync(GorynychProtocol.MethodRestart,
                new JsonObject { ["wait"] = false, ["force"] = true }).WaitAsync(Wait))!["cancelledTurns"]!);
        Assert.AreEqual("cancelled", (string?)(await running.WaitAsync(Wait))!["stopReason"]);
        zed.Service = null;
        await service.DisposeAsync();
        zed.Break();
        await using var next = Service(data, new TurnAgent("turns"));
        zed.Service = next;

        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        StringAssert.EndsWith(zed.Text(), "started:two done:two ");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ACalledOffRestart_SendsWhatTheLinkHeld_ToTheSameService_AndOnlyHeldSessionsWaited()
    {
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var busy = await zed.NewSessionAsync().WaitAsync(Wait);
        var other = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(busy, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");

        await using var admin = await TestClient.ConnectAsync(service, "admin");
        var restart = admin.Rpc.SendRequestAsync(GorynychProtocol.MethodRestart, new JsonObject { ["wait"] = true, ["timeoutSeconds"] = 1.5 });
        await LinkHarness.Until(() => zed.Log().Contains("restarting"), "the link to hear of it");
        var held = zed.PromptAsync(other, "two");
        var behind = zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionSetMode, new JsonObject { ["sessionId"] = other, ["modeId"] = "plan" });
        // The rest the draining service still serves: a new thread opens, the list comes.
        Assert.IsNotNull(await zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject()).WaitAsync(TimeSpan.FromSeconds(1)));
        await zed.NewSessionAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.IsFalse(held.IsCompleted);
        Assert.IsFalse(behind.IsCompleted, "what follows a held prompt in its session waits behind it");

        Assert.IsFalse((bool)(await restart.WaitAsync(Wait))!["restarted"]!, "the turn outlasted the wait");
        await LinkHarness.Until(() => zed.Log().Contains("called its restart off"), "the link to hear of it");
        // It reached the agent now (which has no modes, and says so).
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => behind.WaitAsync(Wait));
        agent.Release();

        Assert.AreEqual("end_turn", (string?)(await running.WaitAsync(Wait))!["stopReason"]);
        Assert.AreEqual("end_turn", (string?)(await held.WaitAsync(Wait))!["stopReason"], "the held prompt ran in the service that stayed");
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, agent.Prompts.ToArray());
        Assert.AreEqual(1, zed.Connects, "it never went");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptARestartRefused_GoesAgainToTheSameService_WhenTheRestartIsCalledOff()
    {
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var busy = await zed.NewSessionAsync().WaitAsync(Wait);
        var other = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(busy, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");
        zed.Current.PauseLink(); // it hears nothing of the restart in time

        await using var admin = await TestClient.ConnectAsync(service, "admin");
        var restart = admin.Rpc.SendRequestAsync(GorynychProtocol.MethodRestart, new JsonObject { ["wait"] = true, ["timeoutSeconds"] = 0.5 });
        await LinkHarness.Until(() => service.Draining, "the drain");
        var refused = zed.PromptAsync(other, "two");
        await LinkHarness.Until(() => zed.Heard().Contains("\"gorynych/restarting\":true"), "the refusal");
        Assert.IsFalse((bool)(await restart.WaitAsync(Wait))!["restarted"]!);
        zed.Current.Go(); // the notice, the refusal and the call-off reach it now, in whatever order

        agent.Release();
        Assert.AreEqual("end_turn", (string?)(await refused.WaitAsync(Wait))!["stopReason"], "sent again to the service that stayed, without waiting for another");
        Assert.AreEqual("end_turn", (string?)(await running.WaitAsync(Wait))!["stopReason"]);
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, agent.Prompts.ToArray());
        Assert.AreEqual(1, zed.Connects);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ARefusalThatComesAfterTheCallOff_GoesAgainOnlyForARestart(bool restart)
    {
        // A service that sends, on cue, the order the real one may but cannot be made to: the
        // call-off of a restart before the refusal of a prompt that restart made.
        var pair = new DuplexLink();
        var (si, so) = pair.AgentEnd;
        var prompts = 0;
        JsonRpcConnection? fake = null;
        fake = new JsonRpcConnection(si, so, "fake-service")
        {
            RequestHandler = async (req, ct) =>
            {
                switch (req.Method)
                {
                    case AcpMethods.Agent.Initialize:
                        return new JsonObject
                        {
                            ["protocolVersion"] = 1,
                            ["agentCapabilities"] = new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.CapLink] = 1 } },
                        };
                    case AcpMethods.Agent.SessionNew:
                        return new JsonObject { ["sessionId"] = "s1" };
                    case AcpMethods.Agent.SessionPrompt when Interlocked.Increment(ref prompts) == 1:
                        await fake!.SendNotificationAsync(GorynychProtocol.MethodRestarting, new JsonObject { ["restart"] = 7 });
                        await fake.SendNotificationAsync(GorynychProtocol.MethodRestartAborted, new JsonObject { ["restart"] = 7 });
                        await Task.Delay(300); // the link has released what it held by now: nothing
                        // Older services could also pass through an adapter error
                        // with these fields. A different code is never a refusal.
                        throw new JsonRpcException(restart ? JsonRpcException.InternalError : JsonRpcException.InvalidParams, "restarting",
                            new JsonObject { [GorynychProtocol.MetaRestarting] = true, [GorynychProtocol.MetaRestart] = 7 });
                    case AcpMethods.Agent.SessionPrompt:
                        return new JsonObject { ["stopReason"] = "end_turn" };
                    default:
                        throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                }
            },
        };
        fake.Start();
        var zedPair = new DuplexLink();
        await using var zed = new JsonRpcConnection(zedPair.ClientEnd.Input, zedPair.ClientEnd.Output, "zed");
        zed.Start();
        var link = new ResumableLink(zedPair.AgentEnd.Input, zedPair.AgentEnd.Output, _ => throw new IOException("no other service"));
        var running = link.RunAsync(pair.ClientEnd);
        await zed.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1 }).WaitAsync(Wait);
        await zed.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);

        var result = zed.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = "s1", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "one" }),
        }).WaitAsync(Wait);

        if (restart)
        {
            Assert.AreEqual("end_turn", (string?)(await result)!["stopReason"]);
            Assert.AreEqual(2, Volatile.Read(ref prompts), "sent again to the service that called the restart off, at once");
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => result);
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            Assert.AreEqual(1, Volatile.Read(ref prompts));
        }
        await zed.DisposeAsync();
        Assert.AreEqual(0, await running.WaitAsync(Wait), "the client went: the link ends");
        await fake.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptInFlightWhenTheServiceDies_EndsCancelled_ForTheNextServiceHasNoTurnForIt()
    {
        var data = TestDirs.New();
        var service = Service(data, new TurnAgent("turns") { Hold = true });
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");

        // Gone without a restart: its agents with it. Its prompt's end is journaled before the next one starts.
        zed.Service = null;
        zed.Break();
        await LinkHarness.Until(() => service.Feed(sid).Clients().Length == 0, "the old service to see its client go");
        await service.DisposeAsync();
        await LinkHarness.Until(() => !service.Feed(sid).TurnRunning, "the old service's prompt to end");
        Assert.AreEqual("cancelled", (string?)service.Feed(sid).Journal.ReadAll()
            .LastOrDefault(e => e["_meta"]?[GorynychProtocol.MetaPromptId] is not null && (string?)e["sessionUpdate"] == "session_info_update")
            ?["_meta"]?[GorynychProtocol.MetaStopReason], "cut off with its agent: cancelled, not an error");
        await using var next = Service(data, new TurnAgent("turns"));
        zed.Service = next;

        Assert.AreEqual("cancelled", (string?)(await running.WaitAsync(Wait))!["stopReason"], "cut off with its agent, whether the old service left a mark of it or not");
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptsOwnText_IsNotShownToItsClient_WhenAResumeReplaysIt()
    {
        var agent = new TurnAgent("turns");
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        await zed.PromptAsync(sid, "one").WaitAsync(Wait);
        // The next turn says nothing before the drop: the client's last position is before its prompt's text.
        agent.Quiet = true;
        agent.Hold = true;
        var prompt = zed.PromptAsync(sid, "two");
        await LinkHarness.Until(() => agent.Prompts.Contains("two"), "the turn");

        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        agent.Release();

        Assert.AreEqual("end_turn", (string?)(await prompt.WaitAsync(Wait))!["stopReason"]);
        StringAssert.Contains(zed.Heard(), "\"text\":\"two\"", "the resume did send the prompt's text from the journal");
        Assert.IsFalse(zed.Kinds().Contains("user_message_chunk"), "Zed has the prompt already; it never gets it back");
        Assert.AreEqual("started:one done:one done:two ", zed.Text());
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARequestOnItsWayThatMayRunTwice_GoesAgain_AndOneThatMayNot_EndsWithAnError()
    {
        var agent = new TurnAgent("turns");
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        agent.SlowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject());
        var created = zed.NewSessionAsync();
        await LinkHarness.Until(() => Volatile.Read(ref agent.Lists) >= 1 && Volatile.Read(ref agent.News) == 1, "both in the agent");

        zed.Break();
        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => created.WaitAsync(Wait));
        StringAssert.Contains(e.Message, "may or may not have been carried out");
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        agent.SlowGate.SetResult();

        Assert.IsNotNull((await list.WaitAsync(Wait))!["sessions"], "listed by the service it reached again");
        Assert.IsTrue(Volatile.Read(ref agent.Lists) >= 2, "asked again");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ADraftOutlivesARestart_AndItsAgentIsToldItIsOne()
    {
        var data = TestDirs.New();
        var service = Service(data, new TurnAgent("turns"));
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        zed.Service = null;
        zed.Break();
        await service.DisposeAsync();
        var agent = new TurnAgent("turns");
        await using var next = Service(data, agent);
        zed.Service = next;

        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        var resumed = agent.Resumes.Single();
        Assert.AreEqual(sid, (string?)resumed["sessionId"]);
        Assert.IsTrue((bool?)resumed["_meta"]?[GorynychProtocol.MetaDraft] == true, "an agent that wrote nothing of it can open it afresh");
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "one").WaitAsync(Wait))!["stopReason"]);
        Assert.IsFalse(agent.Resumes.Skip(1).Any(r => r["_meta"]?[GorynychProtocol.MetaDraft] is not null), "no longer a draft");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptTheServiceNeverGot_EndsCancelled_AndTheSessionGoesOn()
    {
        var agent = new TurnAgent("turns");
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        zed.Current.PauseService();
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Sent().Contains("\"text\":\"one\""), "the prompt on its way");

        zed.Break(); // the service never read it

        Assert.AreEqual("cancelled", (string?)(await prompt.WaitAsync(Wait))!["stopReason"], "not in progress there, and no mark of it: it runs nowhere");
        Assert.AreEqual(0, agent.Prompts.Count);
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptTheRestartingServiceRefused_GoesToTheNextOne()
    {
        var data = TestDirs.New();
        var first = new TurnAgent("turns");
        var service = Service(data, first);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        await zed.PromptAsync(sid, "one").WaitAsync(Wait);
        zed.Current.PauseLink(); // it does not hear of the restart in time

        await using (var admin = await TestClient.ConnectAsync(service, "admin"))
        {
            var restart = admin.Rpc.SendRequestAsync(GorynychProtocol.MethodRestart, new JsonObject { ["wait"] = true, ["timeoutSeconds"] = 30 });
            await LinkHarness.Until(() => service.Draining, "the drain");
            var prompt = zed.PromptAsync(sid, "two");
            await LinkHarness.Until(() => zed.Heard().Contains("\"gorynych/restarting\":true"), "the refusal");
            zed.Current.Go();
            // The wire tap sees the refusal before the link reads it. A later
            // response on this connection proves the link processed the refusal.
            await zed.Zed.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject()).WaitAsync(Wait);
            await restart.WaitAsync(Wait);
            await LinkHarness.Until(() => service.ShutdownRequested.IsCancellationRequested, "the exit");
            zed.Service = null;
            await service.DisposeAsync();
            zed.Break();
            var second = new TurnAgent("turns");
            await using var next = Service(data, second);
            zed.Service = next;

            Assert.AreEqual("end_turn", (string?)(await prompt.WaitAsync(Wait))!["stopReason"], "not carried out there, so sent to the next one");
            CollectionAssert.AreEqual(new[] { "two" }, second.Prompts.ToArray());
            CollectionAssert.AreEqual(new[] { "one" }, first.Prompts.ToArray());
        }
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APlainResume_TakesItsPositionFromTheAnswer_SoAReconnectReplaysNothing()
    {
        await using var service = Service(TestDirs.New(), new TurnAgent("turns"));
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        await zed.PromptAsync(sid, "one").WaitAsync(Wait);
        await zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sid }).WaitAsync(Wait);
        // Opened again with no history, as Zed does for a thread it shows already.
        await zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        {
            ["sessionId"] = sid, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }).WaitAsync(Wait);
        int before;
        lock (zed.Updates) before = zed.Updates.Count;

        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("connected again; 1 session resumed"), "the reconnect");
        await Task.Delay(200);

        lock (zed.Updates) Assert.AreEqual(before, zed.Updates.Count, "the journal it never asked for is not sent now");
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ALoadTheClientAsksFor_ShowsItsOwnPrompts_AsAnyHistory()
    {
        await using var service = Service(TestDirs.New(), new TurnAgent("turns"));
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        await zed.PromptAsync(sid, "one").WaitAsync(Wait);
        await zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sid }).WaitAsync(Wait);
        lock (zed.Updates) zed.Updates.Clear();

        // Zed drops a thread and loads it again later, through the same bridge.
        await zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
        {
            ["sessionId"] = sid, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }).WaitAsync(Wait);

        var user = zed.Kinds().Count(k => k == "user_message_chunk");
        Assert.AreEqual(1, user, "the history shows what the person wrote, though this bridge sent it");
        Assert.AreEqual("started:one done:one ", zed.Text());
        lock (zed.Updates) Assert.IsFalse(zed.Updates.Any(u => (string?)u["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended"), "the marks stay with the link");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ACancelSentWhileTheConnectionIsDown_StopsTheTurnThatRunsOn()
    {
        var agent = new TurnAgent("turns") { Hold = true };
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var prompt = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text() == "started:one ", "the turn");

        zed.ConnectGate = new TaskCompletionSource();
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");
        await zed.Zed.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sid });
        await Task.Delay(200);
        zed.ConnectGate.SetResult();

        Assert.AreEqual("cancelled", (string?)(await prompt.WaitAsync(Wait))!["stopReason"], "the cancel reached the turn in the service, which ran on");
        Assert.AreEqual("started:one ", zed.Text(), "it never got to its end");
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ADraftIsKeptForAClientOnTheLink_WhoseConnectionDropped_AndItsFirstPromptRuns()
    {
        var agent = new TurnAgent("turns");
        await using var service = Service(TestDirs.New(), agent);
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait); // Zed opens one for every new thread

        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("connected again"), "the reconnect");
        await Task.Delay(300); // a plain client's draft is discarded by now

        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "one").WaitAsync(Wait))!["stopReason"]);
        NoBreakSeen(zed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheLinkGivesUp_WhenNoServiceComesBack_AndWhatWaitedEndsWithAnError()
    {
        var service = Service(TestDirs.New(), new TurnAgent("turns") { Hold = true });
        await using var zed = new LinkHarness(service, new ResumableLinkOptions
        {
            RetryDelays = [TimeSpan.FromMilliseconds(100)],
            GiveUpAfter = TimeSpan.FromSeconds(1),
        });
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        var running = zed.PromptAsync(sid, "one");
        await LinkHarness.Until(() => zed.Text().Contains("started:one"), "the turn");
        zed.Service = null;
        zed.Break();
        await service.DisposeAsync();
        var list = zed.Zed.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject());

        Assert.AreEqual(1, await zed.Running.WaitAsync(Wait), "it ends, saying it failed");
        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => running.WaitAsync(Wait));
        StringAssert.Contains(e.Message, "lost");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => list.WaitAsync(Wait));
    }

    [TestMethod]
    public async Task ReconnectStartupErrorEndsTheLinkWithUsageExitCode()
    {
        await using var service = Service(TestDirs.New(), new TurnAgent("turns"));
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        zed.ReconnectError = new ResumableLink.StartupException("settings.json (hosts): invalid value", 2);
        zed.Break();

        Assert.AreEqual(2, await zed.Running.WaitAsync(TimeSpan.FromSeconds(5)));
        StringAssert.Contains(zed.Log(), "settings.json (hosts): invalid value");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ALinkToAServiceThatDoesNotResume_EndsWithTheConnection_AsAPipeWould()
    {
        var pair = new DuplexLink();
        var (si, so) = pair.AgentEnd;
        var old = new JsonRpcConnection(si, so, "old-service")
        {
            RequestHandler = (req, ct) => Task.FromResult(AcpJson.ToNode(new InitializeResponse { ProtocolVersion = 1, AgentCapabilities = new AgentCapabilities() })),
        };
        old.Start();
        var (ci, co) = pair.ClientEnd;
        var zedPair = new DuplexLink();
        var zed = new JsonRpcConnection(zedPair.ClientEnd.Input, zedPair.ClientEnd.Output, "zed");
        zed.Start();
        var connects = 0;
        var link = new ResumableLink(zedPair.AgentEnd.Input, zedPair.AgentEnd.Output, _ => { connects++; throw new IOException("no"); });
        var running = link.RunAsync((ci, co));
        await zed.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1 }).WaitAsync(Wait);

        await old.DisposeAsync();

        Assert.AreEqual(0, await running.WaitAsync(Wait));
        Assert.AreEqual(0, connects, "no attempt to connect again");
        await zed.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ACancelOfAPromptThatWaitsToGoOut_EndsItThere()
    {
        var data = TestDirs.New();
        var service = Service(data, new TurnAgent("turns"));
        await using var zed = new LinkHarness(service);
        await zed.InitializeAsync().WaitAsync(Wait);
        var sid = await zed.NewSessionAsync().WaitAsync(Wait);
        zed.Service = null;
        zed.Break();
        await LinkHarness.Until(() => zed.Log().Contains("lost the connection"), "the link to see it");

        var waiting = zed.PromptAsync(sid, "one");
        await zed.Zed.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sid });

        Assert.AreEqual("cancelled", (string?)(await waiting.WaitAsync(Wait))!["stopReason"], "it never went out");
        var agent = new TurnAgent("turns");
        await service.DisposeAsync();
        await using var next = Service(data, agent);
        zed.Service = next;
        Assert.AreEqual("end_turn", (string?)(await zed.PromptAsync(sid, "two").WaitAsync(Wait))!["stopReason"]);
        CollectionAssert.AreEqual(new[] { "two" }, agent.Prompts.ToArray(), "the cancelled one never ran");
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Restart_StopsTheService_AndTheBridgeStartsTheNextOne_AsOneConnection()
    {
        var pipe = "gorynych-restart-" + Guid.NewGuid().ToString("N")[..8];
        if (Outside.ServiceLaunch.IsRemoteLogon()) Assert.Inconclusive("from an ssh login or session 0 the bridge starts no service without the logon task");
        var started = new List<int>();
        try
        {
            await using var zed = new PlainClient("acp", "--agent", "kimi", "--pipe", pipe, "--data", TestDirs.New());
            var init = await zed.InitializeAsync();
            Assert.AreEqual(GorynychProtocol.LinkVersion, (int?)init!["agentCapabilities"]!["_meta"]![GorynychProtocol.CapLink]);
            var before = (int)(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject()).WaitAsync(Wait))!["processId"]!;
            started.Add(before);

            var (code, stderr) = await RunAsync("restart", "--pipe", pipe, "--no-wait");

            Assert.AreEqual(0, code, stderr);
            StringAssert.Contains(stderr, "the next bridge or the logon task starts the new one");
            var after = (int)(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject()).WaitAsync(Wait))!["processId"]!;
            started.Add(after);
            Assert.AreNotEqual(before, after, "the bridge started the next service and went on");
            var sessions = await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject()).WaitAsync(Wait);
            Assert.IsNotNull(sessions!["sessions"]);
        }
        finally
        {
            // Whatever failed, no service of this test outlives it (it would hold the build's files).
            await RunAsync("shutdown", "--pipe", pipe);
            foreach (var id in started)
                try
                {
                    using var left = Process.GetProcessById(id);
                    left.Kill();
                }
                catch (ArgumentException) { } // gone
        }
    }

    static async Task<(int Code, string Stderr)> RunAsync(params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(BridgeTests.ServiceExe(), args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        })!;
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(Wait * 3);
        return (process.ExitCode, await stderr);
    }

    [TestMethod]
    public void TheRestartCommand_TakesATimeoutInMinutes_AndNoWait()
    {
        var line = CommandLine.Parse(["restart", "--pipe", "p", "--timeout", "2.5", "--no-wait", "--force"]);
        Assert.AreEqual("restart", line.Command);
        Assert.AreEqual(TimeSpan.FromMinutes(2.5), CommandLine.MinutesOf(line.Value("--timeout")));
        Assert.IsTrue(line.Flag("--no-wait"));
        Assert.IsTrue(line.Flag("--force"));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["restart", "--timeout", "-1"]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["restart", "--console"]));
        StringAssert.Contains(CommandLine.Usage, "restart");
    }
}
