using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SharedNativeGuardTests
{
    static ScriptedAdapter Adapter(string name, Func<ScriptedAgent, PromptRequest, CancellationToken, Task>? onPrompt = null)
        => new(name, async (agent, req, ct) =>
    {
        switch (req.Method)
        {
            case AcpMethods.Agent.Initialize: return ScriptedAgent.Init(load: true, close: true);
            case AcpMethods.Agent.SessionList: return AcpJson.ToNode(new ListSessionsResponse { Sessions = [new SessionInfo { SessionId = "shared", Cwd = Path.GetTempPath() }] });
            case AcpMethods.Agent.SessionLoad:
            case AcpMethods.Agent.SessionResume:
            case AcpMethods.Agent.SessionClose: return new JsonObject();
            case AcpMethods.Agent.SessionPrompt:
                if (onPrompt is not null) await onPrompt(agent, req.ParamsAs<PromptRequest>(), ct);
                else await agent.Update("shared", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = name } });
                return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
            default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
        }
    });

    static LoadSessionRequest Load() => new() { SessionId = "shared", Cwd = Path.GetTempPath() };

    [TestMethod]
    public async Task SwitchesIdleOwnerAndKeepsListingReadOnly()
    {
        var a = Adapter("claude"); var b = Adapter("claude-acp");
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        await using (var first = await TestClient.ConnectAsync(conductor, agent: "claude"))
        {
            await first.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
            await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
            await first.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = "shared", Prompt = [new TextContent { Text = "before" }] });
            await using var second = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
            var list = await second.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
            Assert.AreEqual("claude", (string?)list.Sessions.Single().Meta![GorynychProtocol.MetaAgent]);
            var explicitLoad = Load();
            explicitLoad.Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" };
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(explicitLoad)));
            StringAssert.Contains(error.Message, "claude");
            StringAssert.Contains(error.Message, "close");
        }
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
        Assert.IsTrue(a.Methods.Contains(AcpMethods.Agent.SessionClose));
        Assert.IsTrue(b.Methods.Contains(AcpMethods.Agent.SessionLoad));
        var after = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        Assert.AreEqual("claude-acp", (string?)after.Sessions.Single().Meta![GorynychProtocol.MetaAgent]);
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = "shared", Prompt = [new TextContent { Text = "go" }] });
        StringAssert.Contains(client.Text(), "claude-acp");
    }
    [TestMethod]
    public async Task ScopedListShowsSessionsOwnedByAnotherFamilyMember()
    {
        // The native list of codex-acp leaves out what the other member made (a spawned child on
        // codex); the scoped list must still show it, even while codex runs, and nothing outside the family.
        ScriptedAdapter Listing(string name, params string[] ids) => new(name, (agent, req, ct) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(load: true, close: true),
            AcpMethods.Agent.SessionList => AcpJson.ToNode(new ListSessionsResponse { Sessions = [.. ids.Select(id => new SessionInfo { SessionId = id, Cwd = Path.GetTempPath() })] }),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Listing("codex", "child"), Listing("codex-acp", "own"), Listing("claude", "other"));
        foreach (var agent in new[] { "codex", "claude" })
        {
            await using var owner = await TestClient.ConnectAsync(conductor, agent: agent);
            await owner.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        }
        await using var zed = await TestClient.ConnectAsync(conductor, agent: "codex-acp");
        var list = await zed.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        CollectionAssert.AreEquivalent(new[] { "child", "own" }, list.Sessions.Select(s => s.SessionId).ToArray());
        Assert.AreEqual("codex", (string?)list.Sessions.Single(s => s.SessionId == "child").Meta![GorynychProtocol.MetaAgent]);
    }

    [TestMethod]
    public async Task ConcurrentOpensLeaveOnlyOneDriver()
    {
        var a = Adapter("claude"); var b = Adapter("claude-acp");
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        await using var first = await TestClient.ConnectAsync(conductor, agent: "claude");
        await using var second = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await first.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        Task<JsonNode?> Open(TestClient client) => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
        await Task.WhenAll(Open(first), Open(second));
        Assert.AreEqual(1, a.Methods.Count(m => m == AcpMethods.Agent.SessionLoad) + b.Methods.Count(m => m == AcpMethods.Agent.SessionLoad));
    }

    [TestMethod]
    [DataRow(AcpMethods.Agent.SessionLoad)]
    [DataRow(AcpMethods.Agent.SessionResume)]
    public async Task FamilyClientAttachesToRunningDriverAndKeepsItAfterTurn(string method)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Adapter("codex", async (agent, prompt, ct) =>
        {
            if (((TextContent)prompt.Prompt[0]).Text == "first")
            {
                await agent.Update("shared", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "before attach;" } });
                running.SetResult();
                await release.Task.WaitAsync(ct);
                await agent.Update("shared", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "after attach;" } });
            }
            else
            {
                var response = await agent.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(
                    AcpMethods.Client.SessionRequestPermission, new RequestPermissionRequest
                    {
                        SessionId = "shared",
                        ToolCall = new ToolCallUpdate { ToolCallId = "approval", Title = "Run a command" },
                        Options = [new PermissionOption { OptionId = "allow", Name = "Allow", Kind = PermissionOptionKind.AllowOnce }],
                    }, ct);
                Assert.AreEqual("allow", ((SelectedPermissionOutcome)response.Outcome).OptionId);
                await agent.Update("shared", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "follow-up;" } });
            }
        });
        var b = Adapter("codex-acp");
        var wait = TimeSpan.FromSeconds(10);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        conductor.Store.Update("shared", "codex", r => r.Cwd = Path.GetTempPath());
        await using var viewer = await TestClient.ConnectAsync(conductor, agent: "codex-acp");
        await using (var original = await TestClient.ConnectAsync(conductor, agent: "codex"))
        {
            var turn = SendPrompt(original, "first");
            try
            {
                await running.Task.WaitAsync(wait);
                await LinkHarness.Until(() => original.Text().Contains("before attach;", StringComparison.Ordinal), "the first update");
                conductor.Feed("shared").CaptureState(new JsonObject
                {
                    ["modes"] = new JsonObject { ["currentModeId"] = "codex-mode" },
                    ["configOptions"] = new JsonArray(new JsonObject { ["id"] = "codex-option" }),
                });
                var parameters = AcpJson.ToNode(Load())!.AsObject();
                if (method == AcpMethods.Agent.SessionResume)
                    parameters["_meta"] = new JsonObject { [GorynychProtocol.MetaReplayFrom] = new JsonObject { ["type"] = "start" } };
                var response = await viewer.Rpc.SendRequestAsync(method, parameters).WaitAsync(wait);
                Assert.AreEqual("codex-mode", (string?)response?["modes"]?["currentModeId"]);
                Assert.AreEqual("codex-option", (string?)response?["configOptions"]?[0]?["id"]);
                StringAssert.Contains(viewer.Text(), "before attach;");
                await viewer.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "shared" });
                using var deadline = new CancellationTokenSource(wait);
                while (true)
                {
                    lock (a.Methods)
                        if (a.Methods.Contains(AcpMethods.Agent.SessionCancel)) break;
                    await Task.Delay(10, deadline.Token);
                }
            }
            finally { release.TrySetResult(); }
            await turn.WaitAsync(wait);
        }
        await SendPrompt(viewer, "second").WaitAsync(wait);
        Assert.AreEqual("before attach;after attach;follow-up;", viewer.Text());
        Assert.AreEqual(1, viewer.Approvals.Count);
        Assert.AreEqual("codex", conductor.Store.Get("shared")!.Agent);
        Assert.IsFalse(a.Methods.Contains(AcpMethods.Agent.SessionClose));
        Assert.IsFalse(b.Methods.Contains(AcpMethods.Agent.SessionLoad));

        static Task<PromptResponse> SendPrompt(TestClient client, string text) =>
            client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = "shared", Prompt = [new TextContent { Text = text }] });
    }

    [TestMethod]
    public async Task MachineMessageUsesOwnerAfterWaitingForUse()
    {
        var a = Adapter("claude"); var b = Adapter("claude-acp");
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        conductor.Store.Update("shared", "claude", r => r.Cwd = Path.GetTempPath());
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conductor.BeforeMachineMessageUseForTests = async () => { reached.SetResult(); await release.Task; };
        var request = new JsonRpcRequest(JsonValue.Create(1)!, "_gorynych/peer/send", new JsonObject {
            ["sessionId"] = "shared", ["text"] = "hello", ["from"] = new JsonObject { ["sessionId"] = "sender", ["agent"] = "claude", ["machine"] = "peer" },
            ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = Guid.NewGuid().ToString("N") }
        });
        var pending = conductor.ReceiveMachineMessageAsync("peer", request, CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("claude-acp", conductor.Store.Get("shared")!.Agent);
        Assert.IsFalse(a.Methods.Contains(AcpMethods.Agent.SessionLoad));
    }

    [TestMethod]
    public async Task SwitchDropsOldConfigAndPropagatesOpenFailure()
    {
        var a = Adapter("claude");
        var b = new ScriptedAdapter("claude-acp", (_, req, _) => req.Method switch {
            AcpMethods.Agent.Initialize => Task.FromResult(ScriptedAgent.Init(load: true, close: true)),
            AcpMethods.Agent.SessionLoad => throw new JsonRpcException(JsonRpcException.InvalidRequest, "new driver failed"),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        conductor.Store.Update("shared", "claude", r => r.Cwd = Path.GetTempPath());
        await using (var first = await TestClient.ConnectAsync(conductor, agent: "claude"))
        {
            await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
            await first.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = "shared", Prompt = [new TextContent { Text = "before" }] });
        }
        conductor.Feed("shared").CaptureState(new JsonObject { ["configOptions"] = new JsonArray(new JsonObject { ["id"] = "old-only", ["type"] = "select", ["currentValue"] = "x" }) });
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
        StringAssert.Contains(error.Message, "new driver failed");
        Assert.IsNull(conductor.Feed("shared").State()["configOptions"]);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
    }

    sealed class ReconnectingHost : Gorynych.Service.Hosts.IHostLauncher
    {
        public bool Alive { get; set; }
        public bool IsAlive(string adapter, string slot) => Alive && adapter == "claude";
        public void Launch(string adapter, string slot) => throw new InvalidOperationException();
    }

    [TestMethod]
    public async Task DeadHostIsSettledButReconnectingHostRefuses()
    {
        var launcher = new ReconnectingHost { Alive = true };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", Hosts = launcher }, [Adapter("claude"), Adapter("claude-acp")]);
        var record = conductor.Store.Update("shared", "claude", r => { r.Cwd = Path.GetTempPath(); r.HostOf = "old-host"; r.HostSlot = ""; })!;
        var feed = conductor.Feed("shared");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => conductor.SwitchDriverAsync(record, feed, "claude-acp", CancellationToken.None));
        Assert.AreEqual("claude", conductor.Store.Get("shared")!.Agent);
        var existing = await conductor.SwitchDriverAsync(record, feed, "claude-acp", CancellationToken.None, preferCurrentOwnerIfBlocked: true);
        Assert.AreEqual("claude", existing.Agent);
        launcher.Alive = false;
        var switched = await conductor.SwitchDriverAsync(record, feed, "claude-acp", CancellationToken.None);
        Assert.AreEqual("claude-acp", switched.Agent);
        Assert.IsNull(switched.HostOf);
    }

    [TestMethod]
    public async Task ExplicitAgentSwitchesFromUnscopedClientWithoutRestoringOldOptions()
    {
        var a = Adapter("claude");
        var b = new ScriptedAdapter("claude-acp", (_, req, _) => req.Method switch {
            AcpMethods.Agent.Initialize => Task.FromResult(ScriptedAgent.Init(load: true, close: true)),
            AcpMethods.Agent.SessionLoad => Task.FromResult<JsonNode?>(new JsonObject { ["configOptions"] = new JsonArray() }),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        });
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        conductor.Store.Update("shared", "claude", r => r.Cwd = Path.GetTempPath());
        conductor.Feed("shared").CaptureState(new JsonObject { ["configOptions"] = new JsonArray(new JsonObject { ["id"] = "old-only", ["type"] = "select", ["currentValue"] = "x" }) });
        await using var client = await TestClient.ConnectAsync(conductor);
        var request = Load();
        request.Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "claude-acp" };
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(request));
        Assert.AreEqual("claude-acp", conductor.Store.Get("shared")!.Agent);
        Assert.IsFalse(b.Methods.Contains(AcpMethods.Agent.SessionSetConfigOption));
    }

    [TestMethod]
    public async Task FailedFirstOpenAfterSwitchStillFailsAfterRestart()
    {
        var dir = TestDirs.New();
        ScriptedAdapter Failing() => new("claude-acp", (_, req, _) => req.Method switch {
            AcpMethods.Agent.Initialize => Task.FromResult(ScriptedAgent.Init(load: true, close: true)),
            AcpMethods.Agent.SessionLoad => throw new JsonRpcException(JsonRpcException.InvalidRequest, "new driver failed"),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
        await using (var first = TestDirs.Conductor(dir, Adapter("claude"), Failing()))
        {
            first.Store.Update("shared", "claude", r => r.Cwd = Path.GetTempPath());
            await using (var original = await TestClient.ConnectAsync(first, agent: "claude"))
            {
                await original.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
                await original.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = "shared", Prompt = [new TextContent { Text = "before" }] });
            }
            first.Feed("shared").CaptureState(new JsonObject { ["configOptions"] = new JsonArray(Select("model", "model", "saved", "saved")) });
            await using var target = await TestClient.ConnectAsync(first, agent: "claude-acp");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => target.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
            Assert.IsTrue(first.Store.Get("shared")!.SwitchedOpenPending);

            // The old scope follows the pending owner, and receives its actual open error.
            await using var oldScope = await TestClient.ConnectAsync(first, agent: "claude");
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => oldScope.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
            StringAssert.Contains(error.Message, "new driver failed");
            Assert.AreEqual("claude-acp", first.Store.Get("shared")!.Agent);
        }
        await using (var second = TestDirs.Conductor(dir, Adapter("claude"), Failing()))
        {
            Assert.IsTrue(second.Store.Get("shared")!.SwitchedOpenPending);
            CollectionAssert.AreEqual(new[] { "saved" }, second.Store.Get("shared")!.SwitchedModelChoices!["model"]);
            await using var target = await TestClient.ConnectAsync(second, agent: "claude-acp");
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => target.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
            StringAssert.Contains(error.Message, "new driver failed");
        }
        await using (var third = TestDirs.Conductor(dir, Adapter("claude"), Adapter("claude-acp")))
        {
            await using var target = await TestClient.ConnectAsync(third, agent: "claude-acp");
            await target.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
            Assert.IsFalse(third.Store.Get("shared")!.SwitchedOpenPending);
        }
        await using var fourth = TestDirs.Conductor(dir, Adapter("claude"), Failing());
        Assert.IsFalse(fourth.Store.Get("shared")!.SwitchedOpenPending);
        await using var client = await TestClient.ConnectAsync(fourth, agent: "claude-acp");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())); // normal journal fallback is available again
    }

    [TestMethod]
    [DataRow("codex", "codex-acp")]
    [DataRow("codex-acp", "codex")]
    public async Task SwitchCarriesModelChoicesByCategoryAndValue(string oldName, string newName)
    {
        var old = new ScriptedAdapter(oldName, (_, req, _) => Task.FromResult(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(load: true, resume: false, close: true),
            AcpMethods.Agent.SessionLoad => new JsonObject
            {
                ["configOptions"] = new JsonArray(
                    Select("old-effort", "thought_level", "high", "high"),
                    Select("old-model", "model", "gpt-6.1-terra", "gpt-6.1-terra"),
                    Select("old-context", "model_config", "large", "large"),
                    Select("old-unsupported", "model_config", "unavailable", "unavailable"),
                    Select("old-mode", "mode", "full-access", "full-access"))
            },
            AcpMethods.Agent.SessionClose => new JsonObject(),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));

        var settings = new List<(string Id, string Value)>();
        var loadedModel = "gpt-6.2-sol";
        var loadedEffort = "medium";
        var next = new ScriptedAdapter(newName, (_, req, _) =>
        {
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize:
                    return Task.FromResult(ScriptedAgent.Init(load: true, resume: false, close: true));
                case AcpMethods.Agent.SessionLoad:
                    break;
                case AcpMethods.Agent.SessionSetConfigOption:
                    var config = ((string)req.Params!["configId"]!, (string)req.Params["value"]!);
                    settings.Add(config);
                    switch (config.Item1)
                    {
                        case "new-model": loadedModel = config.Item2; break;
                        case "new-effort": loadedEffort = config.Item2; break;
                        case "new-context":
                            if (newName == "codex") return Task.FromResult<JsonNode?>(JsonValue.Create("unexpected response"));
                            throw new JsonRpcException(JsonRpcException.InvalidParams, "Context change refused");
                        default: Assert.Fail($"Unexpected option {config.Item1}"); break;
                    }
                    break;
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["configOptions"] = new JsonArray(
                    Select("new-model", "model", loadedModel, "gpt-6.2-sol", "gpt-6.1-terra"),
                    Select("new-effort", "thought_level", loadedEffort, loadedModel == "gpt-6.1-terra" ? "high" : "medium"),
                    Select("new-context", "model_config", "small", "small", "large"),
                    Select("new-mode", "mode", "ask", "ask", "full-access", "unavailable"))
            });
        });

        var defaults = SessionDefaults.Parse(new JsonObject
        {
            ["agents"] = new JsonObject
            {
                [newName] = new JsonObject { ["configOptions"] = new JsonObject { ["new-model"] = "gpt-6.2-sol", ["new-effort"] = "medium" } },
            },
        }.ToJsonString());
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", SessionDefaults = defaults, OfferedAgents = [oldName, newName],
        }, [old, next]);
        conductor.Store.Update("shared", oldName, r => r.Cwd = Path.GetTempPath());
        await using (var original = await TestClient.ConnectAsync(conductor, agent: oldName))
            await original.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));

        await using var target = await TestClient.ConnectAsync(conductor, agent: newName);
        var response = await target.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load()));
        var current = response!["configOptions"]!.AsArray().ToDictionary(o => (string)o!["id"]!, o => (string)o!["currentValue"]!);
        CollectionAssert.AreEqual(new[] { ("new-model", "gpt-6.1-terra"), ("new-effort", "high"), ("new-context", "large") }, settings);
        Assert.AreEqual("gpt-6.1-terra", current["new-model"]);
        Assert.AreEqual("high", current["new-effort"]);
        Assert.AreEqual("small", current["new-context"]);
        Assert.AreEqual("ask", current["new-mode"]);
        Assert.IsNull(conductor.Store.Get("shared")!.SwitchedModelChoices);
    }

    static JsonObject Select(string id, string category, string value, params string[] available) => new()
    {
        ["id"] = id, ["name"] = id, ["type"] = "select", ["category"] = category, ["currentValue"] = value,
        ["options"] = new JsonArray(available.Select(v => (JsonNode)new JsonObject { ["value"] = v, ["name"] = v }).ToArray()),
    };
}
