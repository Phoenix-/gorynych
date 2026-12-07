using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SharedNativeGuardTests
{
    static ScriptedAdapter Adapter(string name) => new(name, async (agent, req, ct) =>
    {
        switch (req.Method)
        {
            case AcpMethods.Agent.Initialize: return ScriptedAgent.Init(load: true, close: true);
            case AcpMethods.Agent.SessionList: return AcpJson.ToNode(new ListSessionsResponse { Sessions = [new SessionInfo { SessionId = "shared", Cwd = Path.GetTempPath() }] });
            case AcpMethods.Agent.SessionLoad:
            case AcpMethods.Agent.SessionResume:
            case AcpMethods.Agent.SessionClose: return new JsonObject();
            case AcpMethods.Agent.SessionPrompt:
                await agent.Update("shared", new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = name } });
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
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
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
    public async Task ConcurrentOpensLeaveOnlyOneDriver()
    {
        var a = Adapter("claude"); var b = Adapter("claude-acp");
        await using var conductor = TestDirs.Conductor(TestDirs.New(), a, b);
        await using var first = await TestClient.ConnectAsync(conductor, agent: "claude");
        await using var second = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        await first.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        async Task<bool> Open(TestClient client)
        {
            try { await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())); return true; }
            catch (JsonRpcException) { return false; }
        }
        var results = await Task.WhenAll(Open(first), Open(second));
        Assert.AreEqual(1, results.Count(x => x));
        Assert.AreEqual(1, a.Methods.Count(m => m == AcpMethods.Agent.SessionLoad) + b.Methods.Count(m => m == AcpMethods.Agent.SessionLoad));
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
            await using var target = await TestClient.ConnectAsync(first, agent: "claude-acp");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => target.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(Load())));
            Assert.IsTrue(first.Store.Get("shared")!.SwitchedOpenPending);
        }
        await using (var second = TestDirs.Conductor(dir, Adapter("claude"), Failing()))
        {
            Assert.IsTrue(second.Store.Get("shared")!.SwitchedOpenPending);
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
}
