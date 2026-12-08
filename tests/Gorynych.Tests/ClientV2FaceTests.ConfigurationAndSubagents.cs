using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task ConfigActionsTranslateLegacyModesAndTypedValuesForMixedClients()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var mode = "ask";
        var enabled = false;
        JsonObject Configuration()
        {
            var state = JsonNode.Parse(
                """
                {"modes":{"currentModeId":"ask","availableModes":[{"id":"ask","name":"Ask"},{"id":"auto","name":"Auto"}]},
                 "configOptions":[
                   {"type":"boolean","id":"verbose","name":"Verbose","currentValue":false},
                   {"type":"select","id":"effort","name":"Effort","currentValue":"high","options":[{"group":"levels","name":"Levels",
                    "options":[{"value":"high","name":"High"}]}]}]}
                """)!.AsObject();
            state["modes"]!["currentModeId"] = mode;
            state["configOptions"]![0]!["currentValue"] = enabled;
            return state;
        }
        var agent = new ScriptedAdapter("turns", (_, req, _) =>
        {
            var parameters = req.Params;
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: return Task.FromResult(ScriptedAgent.Init());
                case AcpMethods.Agent.SessionNew:
                    var state = Configuration();
                    state["sessionId"] = Session;
                    return Task.FromResult<JsonNode?>(state);
                case AcpMethods.Agent.SessionSetMode:
                    mode = (string)parameters!["modeId"]!;
                    Assert.IsNull(parameters["configId"]);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case AcpMethods.Agent.SessionSetConfigOption:
                    if ((string?)parameters!["configId"] == "verbose")
                    {
                        Assert.AreEqual("boolean", (string?)parameters["type"]);
                        enabled = (bool)parameters["value"]!;
                    }
                    else
                    {
                        Assert.AreEqual("effort", (string?)parameters["configId"]);
                        Assert.AreEqual("value_id", (string?)parameters["type"]);
                        Assert.AreEqual("high", (string?)parameters["value"]);
                    }
                    var result = Configuration();
                    result.Remove("modes");
                    return Task.FromResult<JsonNode?>(result);
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "config", AcpV2 = true,
        }, [agent]);
        await using var v2 = await ConnectAsync(service, 2, ct);
        var created = await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        Assert.IsNull(created?["modes"]);
        JsonNode? Option(JsonNode? response, string id) =>
            response?["configOptions"]?.AsArray().Single(row => (string?)row?["configId"] == id);
        Assert.AreEqual("ask", (string?)Option(created, "mode")?["currentValue"]);
        Assert.AreEqual("levels", (string?)Option(created, "effort")?["options"]?[0]?["groupId"]);

        await using var v1 = await TestClient.ConnectAsync(service);
        await v1.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Task<JsonNode?> Set(string id, string type, JsonNode value) =>
            v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject
            { ["sessionId"] = Session, ["configId"] = id, ["type"] = type, ["value"] = value }, ct);
        Assert.AreEqual("auto", (string?)Option(await Set("mode", "id", JsonValue.Create("auto")!), "mode")?["currentValue"]);
        Assert.AreEqual(true, (bool?)Option(await Set("verbose", "boolean", JsonValue.Create(true)!), "verbose")?["currentValue"]);
        await Set("effort", "id", JsonValue.Create("high")!);
        var invalid = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Set("verbose", "id", JsonValue.Create("on")!));
        Assert.AreEqual(JsonRpcException.InvalidParams, invalid.Code);

        await LinkHarness.Until(() => v1.Kinds().Contains("current_mode_update") && v1.Kinds().Contains("config_option_update"),
            "v1 watcher sees its native change notifications");
        Assert.IsFalse(v2.Rows.Any(row => (string?)row["sessionUpdate"] == "current_mode_update"));
        Assert.IsTrue(v2.Rows.Any(row => (string?)row["sessionUpdate"] == "config_option_update" &&
            (bool?)Option(row, "verbose")?["currentValue"] == true));

        await using var reopened = await ConnectAsync(service, 2, ct);
        var resumed = await reopened.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.AreEqual("auto", (string?)Option(resumed, "mode")?["currentValue"]);
    }

    [TestMethod]
    public async Task CommandApprovalAndBackgroundChangeTheV2Snapshot()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var approval = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("turns", async (host, req, token) =>
        {
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init();
                case AcpMethods.Agent.SessionNew: return new JsonObject { ["sessionId"] = Session };
                case AcpMethods.Agent.SessionPrompt:
                    await AskV2TestPermissionAsync(host, Session, "run", "Print greeting", token, shell: true);
                    await release.Task.WaitAsync(token);
                    return new JsonObject { ["stopReason"] = "end_turn" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "approval", AcpV2 = true,
        }, [agent]);
        await using var v2 = await ConnectAsync(service, 2, ct);
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        v2.Rpc.RequestHandler = async (request, token) =>
        {
            approval.SetResult(request.Params!.AsObject());
            await answering.Task.WaitAsync(token);
            return JsonNode.Parse("""{"outcome":{"outcome":"selected","optionId":"allow"}}""");
        };
        await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("prompt"), ct);
        var question = await approval.Task.WaitAsync(ct);
        Assert.AreEqual("Print greeting", (string?)question["title"]);
        Assert.AreEqual("command", (string?)question["subject"]?["type"]);
        Assert.AreEqual("echo hello", (string?)question["subject"]?["command"]);
        Assert.AreEqual(Path.GetTempPath(), (string?)question["subject"]?["cwd"]);
        Assert.AreEqual("requires_action", (string?)v2.Rows.Last(row => row["state"] is not null)["state"]);

        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(JsonNode.Parse("""[{"type":"tool_call","toolCallId":"background"}]"""), out var work));
        var feed = service.Feed(Session);
        feed.ReportBackground(work);
        await LinkHarness.Until(() => v2.Rows.Any(row => (string?)row["state"] == "requires_action" &&
            (string?)row["background"]?[0]?["toolCallId"] == "background"), "background changes while waiting for permission");
        await using var reconnected = await ConnectAsync(service, 2, ct);
        await reconnected.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session }, ct);
        Assert.AreEqual("background", (string?)reconnected.Rows.Single(row => (string?)row["sessionUpdate"] == "state_update")["background"]?[0]?["toolCallId"]);

        answering.SetResult();
        await LinkHarness.Until(() => v2.Rows.Any(row => (string?)row["state"] == "running" &&
            (string?)row["background"]?[0]?["toolCallId"] == "background"), "answer resumes the foreground");
        release.SetResult();
        await LinkHarness.Until(() => v2.Rows.Any(row => (string?)row["stopReason"] == "end_turn" && row["background"] is JsonArray { Count: 1 }),
            "ending the foreground keeps the background");
        var position = feed.Journal.LastPosition;
        feed.ReportBackground(null);
        await LinkHarness.Until(() => v2.Rows.Last(row => row["state"] is not null)["background"] is null, "loss of evidence makes background unknown");
        Assert.IsTrue(feed.HasBackgroundWork);
        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(new JsonArray(), out var empty));
        feed.ReportBackground(empty);
        await LinkHarness.Until(() => v2.Rows.Last(row => row["state"] is not null)["background"] is JsonArray { Count: 0 },
            "a confirmed empty snapshot clears it");
        Assert.IsFalse(feed.HasBackgroundWork);

        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(JsonNode.Parse(
            """[{"type":"subagent","sessionId":"unannounced"},{"type":"terminal","terminalId":"unprojected"},{"type":"tool_call","toolCallId":"visible"}]"""), out var partial));
        feed.ReportBackground(partial);
        await LinkHarness.Until(() => v2.Rows.Last(row => row["state"] is not null) is { } current &&
            current["background"] is null &&
            current["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray { Count: 1 } known &&
            (string?)known[0]?["toolCallId"] == "visible",
            "filtering an unannounced child and a folded terminal leaves a partial observation");
        Assert.IsTrue(feed.HasBackgroundWork);
        feed.ReportBackground(empty);
        Assert.AreEqual(position, feed.Journal.LastPosition);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SpawnedChildHasItsOwnStreamAndReplayAndIsRestrictedOnlyOnV2(bool nativeApproval)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        var data = TestDirs.New();
        var allowChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new TurnAgent("parent");
        const string nativeChild = "native-of-managed";
        var child = new TurnAgent("codex")
        {
            During = async (upstream, id, token) =>
            {
                if (nativeApproval)
                    await upstream.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = id,
                        ["update"] = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = nativeChild, ["title"] = "Native worker" },
                    });
                await AskV2TestPermissionAsync(upstream, nativeApproval ? nativeChild : id, "child-tool", "Child approval", token);
            },
        };
        Conductor Start() => new(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "subagents", PeerServerCommand = ["gorynych-test"], AcpV2 = true,
        }, [parent, child]);
        string parentId, childId;
        await using (var service = Start())
        {
            await using var v2 = await ConnectAsync(service, 2, ct);
            v2.Rpc.RequestHandler = async (request, token) =>
            {
                if ((string?)request.Params?["title"] != "Child approval")
                    return JsonNode.Parse("""{"outcome":{"outcome":"selected","optionId":"start"}}""");
                ask.TrySetResult(request.Params!.AsObject());
                await allowChild.Task.WaitAsync(token);
                return JsonNode.Parse("""{"outcome":{"outcome":"selected","optionId":"allow"}}""");
            };
            var opened = await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
            { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "parent" } }, ct);
            parentId = (string)opened!["sessionId"]!;
            var first = Prompt("parent task");
            first["sessionId"] = parentId;
            await v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, first, ct);
            await LinkHarness.Until(() => v2.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "parent draft is promoted");
            var token = service.Store.Get(parentId)!.PeerToken;
            var spawned = await v2.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject
            {
                ["agent"] = "codex", ["prompt"] = "child task", ["title"] = "Worker", ["report"] = false,
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token },
            }, ct);
            childId = (string)spawned!["sessionId"]!;
            var permission = await ask.Task.WaitAsync(ct);
            Assert.AreEqual(nativeApproval ? nativeChild : childId, (string?)permission["sessionId"]);
            var live = v2.RoutedRows.ToArray();
            var association = Array.FindIndex(live, row => row.SessionId == parentId &&
                (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == childId);
            Assert.IsGreaterThanOrEqualTo(0, association);
            Assert.AreEqual("Worker", (string?)live[association].Update["title"]);
            Assert.IsTrue(Array.FindIndex(live, row => row.SessionId == childId) > association);
            if (nativeApproval)
                Assert.IsTrue(live.Skip(association + 1).Any(row => row.SessionId == childId &&
                    (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == nativeChild));
            else
                Assert.IsTrue(live.Any(row => row.SessionId == childId && (string?)row.Update["state"] == "requires_action"));

            var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose,
                new JsonObject { ["sessionId"] = parentId }, ct));
            StringAssert.Contains(refused.Message, "active work in a spawned child");
            var prohibited = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => v2.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
                new JsonObject { ["sessionId"] = childId }, ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, prohibited.Code);

            allowChild.SetResult();
            await LinkHarness.Until(() => v2.RoutedRows.Any(row => row.SessionId == childId &&
                (string?)row.Update["stopReason"] == "end_turn"), "child finishes on its own stream");
            await using var v1 = await TestClient.ConnectAsync(service);
            await v1.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = childId }, ct);
            Assert.IsFalse(v1.Kinds().Contains("subagent_update"));
        }

        await using var next = Start();
        await using var replay = await ConnectAsync(next, 2, ct);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        { ["sessionId"] = parentId, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct);
        var history = replay.RoutedRows.ToArray();
        var announced = Array.FindIndex(history, row => row.SessionId == parentId && (string?)row.Update["sessionId"] == childId);
        var task = Array.FindIndex(history, row => row.SessionId == childId && (string?)row.Update["sessionUpdate"] == "session_message");
        var done = Array.FindIndex(history, row => row.SessionId == childId && (string?)row.Update["sessionUpdate"] == "replay_complete");
        Assert.IsTrue(announced >= 0 && task > announced && done > task);
        Assert.AreEqual(parentId, (string?)history[task].Update["senderSessionId"]);
        Assert.AreEqual(childId, (string?)history[task].Update["recipientSessionId"]);
        Assert.IsFalse(history.Take(done).Any(row => row.SessionId == childId && row.Update["state"] is not null));
        var list = await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject(), ct);
        Assert.IsFalse(list?["sessions"]?.AsArray().Any(row => (string?)row?["sessionId"] == childId));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ManagedChildSnapshotDistinguishesUnloadedFromUnobservedForeground(bool loaded, bool cachedFeed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "managed-state", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var parent = (string)created!["sessionId"]!;
        const string child = "saved-child";
        service.Store.Update(child, agent.Name, record =>
        {
            record.ParentSessionId = parent;
            record.Cwd = Path.GetTempPath();
            record.Draft = false;
        });
        if (cachedFeed) _ = service.Feed(child);
        if (loaded)
        {
            var host = service.Agents[agent.Name];
            host.MarkLive(child, host.RouteOf(parent)!.Rpc);
        }

        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = parent }, ct);
        var announced = client.RoutedRows.Single(row => row.SessionId == parent &&
            (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == child);
        var state = client.RoutedRows.Single(row => row.SessionId == child &&
            (string?)row.Update["sessionUpdate"] == "state_update").Update;
        var expected = loaded ? "unknown" : "idle";
        Assert.AreEqual(expected, (string?)announced.Update["state"]?["state"]);
        Assert.AreEqual(expected, (string?)state["state"]);
        Assert.IsNull(announced.Update["state"]?["background"]);
        Assert.IsNull(state["background"]);
    }

    [TestMethod]
    [DataRow("live")]
    [DataRow("append")]
    [DataRow("replace")]
    [DataRow("steer")]
    public async Task ManagedChildUpdatesDuringParentReplayFollowTheReplayMarker(string updatePath)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "managed-replay", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var parent = (string)created!["sessionId"]!;
        const string child = "replaying-child";
        service.Store.Update(child, "turns", record =>
        {
            record.ParentSessionId = parent;
            record.Cwd = Path.GetTempPath();
            record.Draft = false;
        });
        var feed = service.Feed(child);
        var parentFeed = service.Feed(parent);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        parentFeed.AfterManagedReplayReadForTests = () =>
        {
            read.TrySetResult();
            return resume.Task.WaitAsync(ct);
        };
        var replay = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        {
            ["sessionId"] = parent, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        await read.Task.WaitAsync(ct);
        var kind = updatePath == "steer" ? "user_message_chunk" : "agent_message_chunk";
        var row = new JsonObject
        {
            ["sessionUpdate"] = kind, ["messageId"] = "late",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = updatePath },
        };
        Task update = updatePath switch
        {
            "steer" => feed.PublishSteeredAsync([row], "late", null, null, () => { },
                new JournalUpdateFormat.InsertionDetails(JournalUpdateFormat.InsertionEvidence.Response, null)),
            "append" => feed.AppendHistoryAsync([row]),
            "replace" => feed.ReplaceHistoryAsync([row], DateTimeOffset.UtcNow, null, false),
            _ => feed.PublishAsync(row, null, () => { }),
        };
        try
        {
            await LinkHarness.Until(() => feed.Journal.LastPosition > 0, "the child write finished while the parent was replaying");
            Assert.IsFalse(update.IsCompleted, "delivery waits for the root publication gate");
        }
        finally { resume.TrySetResult(); }
        await replay.WaitAsync(ct);
        await update.WaitAsync(ct);
        await LinkHarness.Until(() => client.RoutedRows.Any(row => row.SessionId == child &&
            (string?)row.Update["messageId"] == "late"), "the child update was delivered");
        var childRows = client.RoutedRows.Where(row => row.SessionId == child).Select(row => row.Update).ToArray();
        Assert.AreEqual("replay_complete", (string?)childRows[0]["sessionUpdate"]);
        Assert.HasCount(1, childRows.Where(row => (string?)row["sessionUpdate"] == kind &&
            (string?)row["content"]?["text"] == updatePath));
    }

    [TestMethod]
    public async Task UpstreamForegroundOverridesAnOutstandingSyntheticApproval()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "approval-state", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var session = (string)created!["sessionId"]!;
        var feed = service.Feed(session);
        var route = service.Agents["turns"].RouteOf(session)!.Rpc;

        Assert.IsNull(await feed.BeginV2ApprovalAsync("idle-work", null));
        await feed.PublishV2StateAsync("running");
        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(
            JsonNode.Parse("""[{"type":"tool_call","toolCallId":"background"}]"""), out var background));
        feed.ReportBackground(background);
        Assert.IsNull(await feed.BeginV2ApprovalAsync("background", null));
        var pending = await feed.BeginV2ApprovalAsync("foreground", null);
        Assert.IsNotNull(pending);
        await LinkHarness.Until(() => (string?)client.Rows.LastOrDefault()?["state"] == "requires_action",
            "the legacy foreground may synthesize a permission wait");
        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(
            JsonNode.Parse("""[{"type":"tool_call","toolCallId":"foreground"}]"""), out var afterBackground));
        feed.ReportBackground(afterBackground);
        await LinkHarness.Until(() => (string?)client.Rows.LastOrDefault()?["state"] == "running" &&
            (string?)client.Rows.LastOrDefault()?["background"]?[0]?["toolCallId"] == "foreground",
            "the first approval no longer blocks the foreground");
        var second = await feed.BeginV2ApprovalAsync("second-foreground", null);
        Assert.IsNotNull(second);
        await LinkHarness.Until(() => (string?)client.Rows.LastOrDefault()?["state"] == "requires_action",
            "the next foreground approval blocks even while the first is pending in the background");

        await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = "running" }, route);
        await LinkHarness.Until(() => (string?)client.Rows.LastOrDefault()?["state"] == "running",
            "native running supersedes synthetic blocking");
        await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = "idle" }, route);
        await LinkHarness.Until(() => (string?)client.Rows.LastOrDefault()?["state"] == "idle",
            "native idle without a stop reason also supersedes blocking");
        await feed.EndV2ApprovalAsync(pending);
        await feed.EndV2ApprovalAsync(second);
        Assert.IsNull(await feed.BeginV2ApprovalAsync("after-idle", null));
        feed.ReleaseBackground();
    }

    [TestMethod]
    public async Task APreviousLiveRouteDoesNotOwnTheReplacementForeground()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Closes = true };
        var hosts = new InProcessHosts(_ => agent);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "approval-route", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token, SessionHosts = new HashSet<string>(StringComparer.Ordinal) { "turns" },
        }, [agent]);
        hosts.Service = service;

        await using var client = await ConnectAsync(service, 2, ct);
        var cwd = Path.GetTempPath();
        JsonObject NewParams() => new() { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, NewParams(), ct);
        var session = (string)created!["sessionId"]!;
        var host = service.Agents["turns"];
        var old = host.RouteOf(session)!.Rpc;
        var sibling = await old.SendRequestAsync(AcpMethods.Agent.SessionNew, NewParams(), ct);
        var other = (string)sibling!["sessionId"]!;
        host.MarkLive(other, old);
        var feed = service.Feed(session);
        await feed.ObserveUpstreamForegroundAsync(new JsonObject { ["state"] = "running" }, old);
        Assert.IsNull(await feed.BeginV2ApprovalAsync("on-old", null), "the current host supplies its own state");

        await old.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = session }, ct);
        host.MarkClosed(session);
        var next = await host.OpenTargetAsync(session, ct);
        Assert.AreNotSame(old, next);
        var resume = NewParams();
        resume["sessionId"] = session;
        await next.SendRequestAsync(AcpMethods.Agent.SessionResume, resume, ct);
        host.MarkLive(session, next);
        host.DoneOpening(next);
        Assert.IsFalse(old.IsClosed);
        Assert.AreSame(old, host.RouteOf(other)!.Rpc);
        Assert.AreSame(next, host.RouteOf(session)!.Rpc);

        await feed.PublishV2StateAsync("running");
        var approval = await feed.BeginV2ApprovalAsync("on-replacement", null);
        Assert.IsNotNull(approval, "the current fallback host has no foreground stream");
        await LinkHarness.Until(() => client.RoutedRows.Any(row => row.SessionId == session &&
            (string?)row.Update["state"] == "requires_action"), "the fallback approval reaches the existing v2 watcher");
        await feed.EndV2ApprovalAsync(approval);
    }

    [TestMethod]
    [DataRow("\"shell text\"")]
    [DataRow("[\"shell\",\"arguments\"]")]
    public void NonObjectRawInputStillMakesAValidV2Permission(string raw)
    {
        var request = new JsonObject
        {
            ["toolCall"] = new JsonObject { ["toolCallId"] = "shell", ["kind"] = "execute", ["rawInput"] = JsonNode.Parse(raw) },
        };
        V2ClientProjection.Permission(request);
        Assert.AreEqual("tool_call", (string?)request["subject"]?["type"]);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(raw), request["subject"]?["toolCall"]?["rawInput"]));
    }

    static async Task AskV2TestPermissionAsync(ScriptedAgent upstream, string id, string toolId, string title,
        CancellationToken ct, bool shell = false)
    {
        var tool = new JsonObject { ["toolCallId"] = toolId, ["title"] = title };
        if (shell)
        {
            tool["kind"] = "execute";
            tool["rawInput"] = new JsonObject { ["command"] = "echo hello", ["cwd"] = Path.GetTempPath() };
        }
        var reply = await upstream.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, new JsonObject
        {
            ["sessionId"] = id, ["toolCall"] = tool,
            ["options"] = JsonNode.Parse("""[{"optionId":"allow","name":"Allow","kind":"allow_once"}]"""),
        }, ct);
        Assert.AreEqual("allow", (string?)reply?["outcome"]?["optionId"]);
    }
}
