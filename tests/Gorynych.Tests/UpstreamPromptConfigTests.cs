using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamPromptConfigTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    static JsonObject Parse(string text) => JsonNode.Parse(text)!.AsObject();

    [TestMethod]
    public async Task LegacyModelChangeKeepsKnownPermissionMode()
    {
        var adapter = new ScriptedAdapter("claude-acp", (agent, request, ct) => Task.FromResult<JsonNode?>(request.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => Parse("""{"sessionId":"fake","configOptions":[{"id":"mode","name":"Mode","type":"select","category":"mode","currentValue":"manual","options":[{"value":"manual","name":"Manual"}]}]}"""),
            "session/set_model" => new JsonObject(),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method),
        }));
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync("session/set_model", new JsonObject { ["sessionId"] = "fake", ["modelId"] = "haiku" }).WaitAsync(Wait);
        Assert.IsFalse(conductor.Feed("fake").ReminderModeUncertain);
    }

    [TestMethod]
    [DataRow("closed")]
    [DataRow("late-reattach")]
    [DataRow("already-live")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReopenAndNewerManualModeAreSerialized(string routeCase)
    {
        var nativeMode = "bypassPermissions";
        var changes = new ConcurrentQueue<string>();
        JsonObject State(string mode) => Parse("""{"configOptions":[{"id":"mode","name":"Mode","type":"select","category":"mode","currentValue":"VALUE","options":[{"value":"manual","name":"Manual"},{"value":"bypassPermissions","name":"Full"}]}]}""".Replace("VALUE", mode));
        var adapter = new ScriptedAdapter("claude-acp", (agent, request, ct) =>
        {
            JsonNode? answer = request.Method switch
            {
                AcpMethods.Agent.Initialize => ScriptedAgent.Init(resume: true, load: true, close: true),
                AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "fake", ["configOptions"] = State(nativeMode)["configOptions"]!.DeepClone() },
                AcpMethods.Agent.SessionPrompt => Parse("""{"stopReason":"end_turn"}"""),
                AcpMethods.Agent.SessionClose => new JsonObject(),
                AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad => Reopen(),
                AcpMethods.Agent.SessionSetConfigOption => SetMode(),
                _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method),
            };
            return Task.FromResult<JsonNode?>(answer);
            JsonObject Reopen() { nativeMode = "manual"; return State(nativeMode); }
            JsonObject SetMode() { nativeMode = (string)request.Params!["value"]!; changes.Enqueue(nativeMode); return State(nativeMode); }
        });
        await using var conductor = TestDirs.UnloadingAtOnce(TestDirs.New(), adapter);
        await using var first = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await using var second = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        var cwd = Path.GetTempPath();
        await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }) }).WaitAsync(Wait);
        var host = conductor.Agents["claude-acp"];
        var rpc = host.RouteOf("fake")!.Rpc;
        if (routeCase == "already-live") conductor.Feed("fake").RequireReattachedOpen(rpc);
        else
        {
            await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = "fake" }).WaitAsync(Wait);
            await LinkHarness.Until(() => !host.IsLive("fake"), "session unloaded before reopen");
        }
        var responseArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settingArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingAtGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        conductor.BeforeUpstreamConfigRestoreForTests = async () => { responseArrived.TrySetResult(); await release.Task; };
        conductor.BeforeUpstreamSettingForTests = () => { settingArrived.TrySetResult(); return Task.CompletedTask; };
        conductor.UpstreamSettingGateWaitForTests = completed => waitingAtGate.TrySetResult(completed);
        try
        {
            var resume = first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = "fake", ["cwd"] = cwd, ["mcpServers"] = new JsonArray() });
            await responseArrived.Task.WaitAsync(Wait);
            if (routeCase == "late-reattach") host.MarkLive("fake", rpc);
            var setting = second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                new JsonObject { ["sessionId"] = "fake", ["configId"] = "mode", ["value"] = "manual" });
            await settingArrived.Task.WaitAsync(Wait);
            if (routeCase == "late-reattach")
                Assert.IsFalse(await waitingAtGate.Task.WaitAsync(Wait), "the setting has entered the held mode gate");
            Assert.IsFalse(setting.IsCompleted, "the newer client change waits until the reopen settles");
            Assert.AreEqual(0, changes.Count, "no restore or client change has reached the agent yet");
            release.TrySetResult();
            await resume.WaitAsync(Wait);
            await setting.WaitAsync(Wait);
            CollectionAssert.AreEqual(routeCase == "closed" ? new[] { "bypassPermissions", "manual" } : new[] { "manual" }, changes.ToArray());
            Assert.AreEqual("manual", nativeMode);
            Assert.AreEqual("manual", (string?)conductor.Feed("fake").State()["configOptions"]![0]!["currentValue"]);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public void ClaudePresetMergesExistingOptionsWithoutReplacingDefaultPrompt()
    {
        var meta = Parse("""{"claudeCode":{"options":{"allowedTools":["existing"],"systemPrompt":{"type":"preset","preset":"claude_code","append":"existing instructions","excludeDynamicSections":true}}},"other":1}""");
        var actual = UpstreamAcp.AddPeerTools("claude-acp", meta, "peer instructions")!;
        var options = actual["claudeCode"]!["options"]!;
        Assert.AreEqual("preset", (string?)options["systemPrompt"]!["type"]);
        Assert.AreEqual("claude_code", (string?)options["systemPrompt"]!["preset"]);
        Assert.AreEqual("existing instructions\n\npeer instructions", (string?)options["systemPrompt"]!["append"]);
        Assert.AreEqual(true, (bool?)options["systemPrompt"]!["excludeDynamicSections"]);
        Assert.AreEqual(1, (int)actual["other"]!);
        Assert.AreEqual("existing instructions", (string?)meta["claudeCode"]!["options"]!["systemPrompt"]!["append"]);
        Assert.ThrowsExactly<JsonRpcException>(() => UpstreamAcp.AddPeerTools("claude-acp", Parse("""{"claudeCode":{"options":{"systemPrompt":"replacement"}}}"""), "peer instructions"));
        var legacy = UpstreamAcp.AddPeerTools("claude-acp", Parse("""{"systemPrompt":{"append":"legacy"}}"""), "peer instructions")!;
        Assert.AreEqual("legacy\n\npeer instructions", (string?)legacy["claudeCode"]!["options"]!["systemPrompt"]!["append"]);
        var air = UpstreamAcp.AddPeerTools("claude-acp", Parse("""{"jetbrains":{"air":{"customInstructions":"air"}}}"""), "peer instructions")!;
        Assert.AreEqual("air\n\npeer instructions", (string?)air["claudeCode"]!["options"]!["systemPrompt"]!["append"]);
        Assert.ThrowsExactly<JsonRpcException>(() => UpstreamAcp.AddPeerTools("claude-acp", Parse("""{"systemPrompt":"replacement"}"""), "peer instructions"));
    }

    [TestMethod]
    [DataRow("claude-acp", false, true)]
    [DataRow("claude-acp", true, true)]
    [DataRow("codex-acp", false, true)]
    [DataRow("codex-acp", true, true)]
    [DataRow("claude-acp", false, false)]
    [DataRow("codex-acp", false, false)]
    public async Task Reopen_AppendsPeerInstructionsAndRestoresDifferentOptions(string name, bool load, bool peers)
    {
        var mode = name == "claude-acp" ? "bypassPermissions" : "agent-full-access";
        var values = new Dictionary<string, string> { ["model"] = "default", ["effort"] = "default", ["mode"] = "manual" };
        var calls = new List<string>();
        JsonObject? newRequest = null, reopenRequest = null;
        JsonObject State()
        {
            JsonObject Select(string id, string category, params string[] choices) => new()
            {
                ["id"] = id, ["name"] = id, ["category"] = category, ["type"] = "select", ["currentValue"] = values[id],
                ["options"] = new JsonArray(choices.Select(v => (JsonNode)new JsonObject { ["value"] = v, ["name"] = v }).ToArray()),
            };
            return new JsonObject { ["configOptions"] = new JsonArray(Select("model", "model", "default", "haiku"),
                Select("effort", "thought_level", "default", "low"), Select("mode", "mode", "manual", mode)) };
        }
        var adapter = new ScriptedAdapter(name, (agent, request, ct) =>
        {
            JsonNode? result;
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    result = ScriptedAgent.Init(resume: true, load: true, close: true);
                    result!["agentCapabilities"]!["sessionCapabilities"]!["systemPrompt"] = name == "claude-acp"
                        ? Parse("""{"mode":{"override":{}}}""") : new JsonObject();
                    break;
                case AcpMethods.Agent.SessionNew:
                    newRequest = request.Params!.DeepClone().AsObject(); result = State(); result["sessionId"] = "fake"; break;
                case AcpMethods.Agent.SessionClose: result = new JsonObject(); break;
                case AcpMethods.Agent.SessionLoad:
                case AcpMethods.Agent.SessionResume:
                    reopenRequest = request.Params!.DeepClone().AsObject();
                    values["model"] = "default"; values["effort"] = "default"; if (load) values["mode"] = "manual";
                    result = State(); break;
                case AcpMethods.Agent.SessionSetConfigOption:
                    var id = (string)request.Params!["configId"]!; var value = (string)request.Params["value"]!;
                    calls.Add(id + "=" + value); values[id] = value; result = State(); break;
                case AcpMethods.Agent.SessionPrompt: result = Parse("""{"stopReason":"end_turn"}"""); break;
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
            return Task.FromResult<JsonNode?>(result);
        });
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", UnloadAfter = TimeSpan.Zero,
            CleanupQuietPeriod = TimeSpan.Zero, PeerServerCommand = peers ? ["fake-peer-server"] : null,
        }, [adapter]);
        await using var client = await TestClient.ConnectAsync(conductor, agent: name);
        var cwd = Path.GetTempPath();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        {
            ["cwd"] = cwd, ["mcpServers"] = new JsonArray(), ["_meta"] = new JsonObject { ["preserve"] = true },
        }).WaitAsync(Wait);
        foreach (var (id, value) in new[] { ("model", "haiku"), ("effort", "low"), ("mode", mode) })
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                new JsonObject { ["sessionId"] = "fake", ["configId"] = id, ["value"] = value }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
        }).WaitAsync(Wait);
        calls.Clear();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = "fake" }).WaitAsync(Wait);
        var reopened = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = "fake", ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        Assert.IsNotNull(reopenRequest);
        CollectionAssert.AreEqual(load ? new[] { "model=haiku", "effort=low", "mode=" + mode } : new[] { "model=haiku", "effort=low" }, calls);
        Assert.AreEqual("haiku", (string?)reopened!["configOptions"]![0]!["currentValue"]);
        Assert.AreEqual("low", (string?)reopened["configOptions"]![1]!["currentValue"]);
        Assert.AreEqual(mode, (string?)reopened["configOptions"]![2]!["currentValue"]);
        Assert.AreEqual(true, (bool?)reopened["configOptions"]![2]!["options"]![1]!["_meta"]!["gorynych/fullAccess"]);
        Assert.AreEqual(true, (bool?)newRequest!["_meta"]!["preserve"]);
        foreach (var request in new[] { newRequest!, reopenRequest! })
        {
            if (name == "claude-acp")
            {
                Assert.IsNull(request["systemPrompt"], "Claude's ACP prompt is override only");
                var options = request["_meta"]!["claudeCode"]!["options"]!;
                Assert.IsTrue(options["allowedTools"]!.AsArray().Any(x => (string?)x == "mcp__gorynych__send_message"));
                var prompt = options["systemPrompt"];
                if (!peers) Assert.IsNull(prompt);
                else
                {
                    Assert.AreEqual("preset", (string?)prompt!["type"]);
                    Assert.AreEqual("claude_code", (string?)prompt["preset"]);
                    Assert.AreEqual(PeersServer.SystemPrompt, (string?)prompt["append"]);
                }
            }
            else if (!peers) Assert.IsNull(request["systemPrompt"]);
            else
            {
                Assert.AreEqual("append", (string?)request["systemPrompt"]!["mode"]);
                Assert.AreEqual(PeersServer.SystemPrompt, (string?)request["systemPrompt"]!["content"]![0]!["text"]);
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CodexPromptChange_RequiresIdlePersistedSessionWithoutUnsafeRetry(bool load)
    {
        var opens = 0;
        var adapter = new ScriptedAdapter("codex-acp", (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    var init = ScriptedAgent.Init(resume: true, load: true, close: true)!;
                    init["agentCapabilities"]!["sessionCapabilities"]!["systemPrompt"] = new JsonObject();
                    return Task.FromResult<JsonNode?>(init);
                case AcpMethods.Agent.SessionNew: return Task.FromResult<JsonNode?>(Parse("""{"sessionId":"fake"}"""));
                case AcpMethods.Agent.SessionPrompt: return Task.FromResult<JsonNode?>(Parse("""{"stopReason":"end_turn"}"""));
                case AcpMethods.Agent.SessionClose: return Task.FromResult<JsonNode?>(new JsonObject());
                case AcpMethods.Agent.SessionResume:
                case AcpMethods.Agent.SessionLoad:
                    opens++;
                    Assert.AreEqual("append", (string?)request.Params!["systemPrompt"]!["mode"]);
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "Changing systemPrompt requires an idle, persisted session; finish the turn or create a new session");
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", UnloadAfter = TimeSpan.Zero,
            CleanupQuietPeriod = TimeSpan.Zero, PeerServerCommand = ["fake-peer-server"],
        }, [adapter]);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "codex-acp");
        var cwd = Path.GetTempPath();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
        }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = "fake" }).WaitAsync(Wait);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = "fake", ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait));
        StringAssert.Contains(error.Message, "requires an idle, persisted session");
        Assert.AreEqual(1, opens, "never retry without peer instructions");
    }

    [TestMethod]
    public async Task FailedConfigRestore_ClosesSessionAndKeepsPreviousSelection()
    {
        var restoring = false;
        var closes = 0;
        JsonObject State(string model) => Parse("""{"configOptions":[{"id":"model","name":"Model","type":"select","category":"model","currentValue":"VALUE","options":[{"value":"default","name":"Default"},{"value":"haiku","name":"Haiku"}]}]}""".Replace("VALUE", model));
        var adapter = new ScriptedAdapter("claude-acp", (agent, request, ct) =>
        {
            JsonNode? answer = request.Method switch
            {
                AcpMethods.Agent.Initialize => ScriptedAgent.Init(resume: true, load: true, close: true),
                AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "fake", ["configOptions"] = State("default")["configOptions"]!.DeepClone() },
                AcpMethods.Agent.SessionPrompt => Parse("""{"stopReason":"end_turn"}"""),
                AcpMethods.Agent.SessionClose => Close(),
                AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad => Reopen(),
                AcpMethods.Agent.SessionSetConfigOption => restoring ? throw new JsonRpcException(JsonRpcException.InvalidRequest, "model unavailable") : State("haiku"),
                _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method),
            };
            return Task.FromResult<JsonNode?>(answer);
            JsonNode Close() { closes++; return new JsonObject(); }
            JsonNode Reopen() { restoring = true; return State("default"); }
        });
        await using var conductor = TestDirs.UnloadingAtOnce(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        var cwd = Path.GetTempPath();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = "fake", ["configId"] = "model", ["value"] = "haiku" }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }) }).WaitAsync(Wait);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = "fake" }).WaitAsync(Wait);
        var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = "fake", ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }).WaitAsync(Wait));
        StringAssert.Contains(failure.Message, "model unavailable");
        Assert.AreEqual(2, closes, "close the initial session and the failed reopen");
        Assert.AreEqual("haiku", (string?)conductor.Feed("fake").State()["configOptions"]![0]!["currentValue"]);
    }
}
