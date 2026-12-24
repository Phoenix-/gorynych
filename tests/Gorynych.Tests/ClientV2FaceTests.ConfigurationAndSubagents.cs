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
            current["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray { Count: 2 } known &&
            (string?)known[0]?["terminalId"] == "unprojected" && (string?)known[1]?["toolCallId"] == "visible",
            "filtering an unannounced child keeps the terminal and tool as partial evidence");
        Assert.IsTrue(feed.HasBackgroundWork);
        feed.ReportBackground(empty);
        Assert.AreEqual(position, feed.Journal.LastPosition);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SpawnedChildIsAnIndependentV2Session(bool nativeApproval)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new TurnAgent("parent");
        const string nativeChild = "native-of-managed";
        var child = new TurnAgent("codex")
        {
            Steers = true,
            During = async (upstream, id, token) =>
            {
                if (!childStarted.TrySetResult()) return;
                if (nativeApproval)
                    await upstream.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = id,
                        ["update"] = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = nativeChild, ["title"] = "Native worker" },
                    });
                await AskV2TestPermissionAsync(upstream, nativeApproval ? nativeChild : id, "child-tool", "Child approval", token);
            },
        };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "managed-sessions", PeerServerCommand = ["gorynych-test"], AcpV2 = true,
        }, [parent, child]);
        await using var parentClient = await ConnectAsync(service, 2, ct, _ => Select("start"));
        var opened = await parentClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = parent.Name } }, ct);
        var parentId = (string)opened!["sessionId"]!;
        await parentClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("parent task", parentId), ct);
        await LinkHarness.Until(() => parentClient.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "parent draft is promoted");
        var spawned = await parentClient.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject
        {
            ["agent"] = child.Name, ["prompt"] = "child task", ["title"] = "Worker", ["report"] = false,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(parentId)!.PeerToken },
        }, ct);
        var childId = (string)spawned!["sessionId"]!;
        await childStarted.Task.WaitAsync(ct);

        child.ListedSessions.Enqueue(new SessionInfo { SessionId = childId, Cwd = Path.GetTempPath() });
        var list = await parentClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionList, new JsonObject(), ct);
        var listed = list!["sessions"]!.AsArray().Single(row => (string?)row?["sessionId"] == childId);
        Assert.AreEqual("Worker", (string?)listed?["title"]);
        Assert.AreEqual(parentId, (string?)listed?["_meta"]?[GorynychProtocol.MetaParentSessionId]);

        await using var childClient = await ConnectAsync(service, 2, ct);
        childClient.Rpc.RequestHandler = async (request, token) =>
        {
            ask.TrySetResult(request.Params!.AsObject());
            await allowChild.Task.WaitAsync(token);
            return Select("allow");
        };
        await childClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        { ["sessionId"] = childId, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct);
        var permission = await ask.Task.WaitAsync(ct);
        Assert.AreEqual(nativeApproval ? nativeChild : childId, (string?)permission["sessionId"]);

        var history = childClient.RoutedRows.ToArray();
        var task = Array.FindIndex(history, row => row.SessionId == childId &&
            (string?)row.Update["sessionUpdate"] == "session_message_chunk" &&
            ((string?)row.Update["content"]?["text"])?.StartsWith("[Task from parent ", StringComparison.Ordinal) == true &&
            ((string?)row.Update["content"]?["text"])!.Contains("]\nchild task\n\n", StringComparison.Ordinal));
        var done = Array.FindIndex(history, row => row.SessionId == childId && (string?)row.Update["sessionUpdate"] == "replay_complete");
        Assert.IsTrue(task >= 0 && done > task);
        Assert.IsTrue(history.Any(row => row.SessionId == childId && (string?)row.Update["sessionUpdate"] == "session_message" &&
            (string?)row.Update["senderSessionId"] == parentId && (string?)row.Update["recipientSessionId"] == childId &&
            (string?)row.Update["messageId"] == (string?)history[task].Update["messageId"]));
        if (nativeApproval)
        {
            Assert.IsTrue(history.Any(row => row.SessionId == childId &&
                (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == nativeChild));
            var prohibited = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => childClient.Rpc.SendRequestAsync(
                AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = nativeChild }, ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, prohibited.Code);
        }

        Assert.IsInstanceOfType<JsonObject>(await parentClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose,
            new JsonObject { ["sessionId"] = parentId }, ct));
        Assert.AreEqual(0, child.Cancels, "closing the parent leaves the child's turn alone");
        var steer = await childClient.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, Prompt("steered child", childId), ct);
        Assert.AreEqual("injected", (string?)steer?["outcome"]);
        Assert.AreEqual(1, child.SteersCount);
        allowChild.SetResult();
        await LinkHarness.Until(() => childClient.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "child finishes on its own stream");

        await using var replayAgain = await ConnectAsync(service, 2, ct);
        await replayAgain.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        { ["sessionId"] = childId, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct);
        var messageId = (string)history[task].Update["messageId"]!;
        var content = new System.Text.StringBuilder();
        foreach (var replayRows in new[] { history.Select(r => r.Update), replayAgain.Rows.AsEnumerable() })
        {
            var messageRows = replayRows.Where(row => (string?)row["messageId"] == messageId).ToArray();
            Assert.IsFalse(messageRows.Any(row => (string?)row["sessionUpdate"] is "user_message" or "user_message_chunk"));
            Assert.AreEqual("session_message", (string?)messageRows[0]["sessionUpdate"]);
            Assert.HasCount(0, messageRows[0]["content"]!.AsArray());
            foreach (var row in messageRows)
            {
                if ((string?)row["sessionUpdate"] == "session_message" && row["content"] is JsonArray replacement)
                {
                    content.Clear();
                    foreach (var block in replacement) content.Append((string?)block?["text"]);
                }
                else if ((string?)row["sessionUpdate"] == "session_message_chunk") content.Append((string?)row["content"]?["text"]);
            }
            Assert.AreEqual((string?)history[task].Update["content"]?["text"], content.ToString());
        }

        child.Hold = true;
        await childClient.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("continue child", childId), ct);
        await LinkHarness.Until(() => childClient.Rows.Any(row => row["content"] is JsonObject block &&
            (string?)block["text"] == "started:continue child "),
            "direct prompt reaches child");
        await childClient.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = childId });
        await LinkHarness.Until(() => childClient.Rows.Any(row => (string?)row["stopReason"] == "cancelled"), "direct cancel ends the child turn");

        await using var parentReplay = await ConnectAsync(service, 2, ct);
        await parentReplay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        { ["sessionId"] = parentId, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct);
        foreach (var wire in new[] { parentClient, parentReplay })
            Assert.IsFalse(wire.RoutedRows.Any(row => row.SessionId == childId ||
                (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == childId));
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
