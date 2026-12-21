using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class OfferedAgentsTests
{
    [TestMethod]
    public async Task DefaultOrderAndFamilyMapping()
    {
        string[] names = ["claude", "kimi", "codex", "claude-acp", "codex-acp", "omp", "dsh"];
        var adapters = names.Select(n => new LifecycleAgent(n, canDelete: false).Adapter).ToArray();
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "defaults" }, adapters);
        CollectionAssert.AreEqual(new[] { "claude-acp", "codex-acp", "kimi", "dsh", "omp" }, conductor.OfferedAgents.ToArray());
        Assert.AreEqual("claude-acp", conductor.DefaultAgent);
        Assert.AreEqual("codex-acp", conductor.OfferedAgent("codex"));
        Assert.AreEqual("claude-acp", conductor.OfferedAgent("claude"));
        await using var client = await TestClient.ConnectAsync(conductor, agent: "codex");
        CollectionAssert.AreEqual(conductor.OfferedAgents.ToArray(), client.Initialized!.Meta![GorynychProtocol.MetaAgents]!.AsArray().Select(a => (string)a!["name"]!).ToArray());
        var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] });
        Assert.AreEqual("codex-acp", conductor.Store.Get(created.SessionId)!.Agent);
    }

    [TestMethod]
    [DataRow("codex", "codex-acp")]
    [DataRow("claude", "claude-acp")]
    public async Task NativeSessionListsAndOpensThroughOfferedFamily(string native, string acp)
    {
        var old = new LifecycleAgent(native, canDelete: false, existing: ["old"]) { LoadsWithoutIds = true };
        var offered = new LifecycleAgent(acp, canDelete: false, existing: ["old"]) { LoadsWithoutIds = true };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "family" }, [old.Adapter, offered.Adapter]);
        conductor.Store.Update("old", native, r => r.Cwd = Path.GetTempPath());
        await using var client = await TestClient.ConnectAsync(conductor, agent: native);
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        Assert.IsTrue(list.Sessions.Any(s => s.SessionId == "old"));
        Assert.AreEqual(0, old.Adapter.Starts);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(new LoadSessionRequest { SessionId = "old", Cwd = Path.GetTempPath() }));
        Assert.AreEqual(acp, conductor.Store.Get("old")!.Agent);
    }
    [TestMethod]
    public void OptionsValidateAndForward()
    {
        foreach (var value in new[] { ",", "codex,", "unknown", "codex,,kimi" })
            Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["--agents", value]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["--agents", "codex-acp", "--default-agent", "codex"]));
        var line = CommandLine.Parse(["acp", "--agent", "codex", "--agents", "codex-acp,kimi", "--default-agent", "kimi"]);
        CollectionAssert.Contains(ServiceSettings.FromCommandLine(line).PersistentServiceArguments(), "--agents");
        Assert.AreEqual("codex-acp,kimi", line.Value("--agents"));
        Assert.AreEqual("codex-acp", CommandLine.Parse(["peers", "--agents", "codex-acp"]).Value("--agents"));
    }

    [TestMethod]
    public void DescriptionListsOfferedAgents()
    {
        var spawn = PeersServer.Tools(true, ["codex-acp", "claude-acp"]).Single(t => (string?)t["name"] == "spawn_session");
        Assert.AreEqual("the agent to run: codex-acp, claude-acp", (string?)spawn["inputSchema"]!["properties"]!["agent"]!["description"]);
        var all = PeersServer.Tools(true).Single(t => (string?)t["name"] == "spawn_session");
        StringAssert.Contains((string?)all["inputSchema"]!["properties"]!["agent"]!["description"], "codex-acp");
    }

    [TestMethod]
    public async Task DefaultAndSpawnUseOfferedAgents()
    {
        var codex = new LifecycleAgent("codex", canDelete: false);
        var offered = new LifecycleAgent("codex-acp", canDelete: false);
        var kimi = new LifecycleAgent("kimi", canDelete: false);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "offered", OfferedAgents = ["codex-acp"], PeerServerCommand = ["svc", "peers"] }, [codex.Adapter, offered.Adapter, kimi.Adapter]);
        Assert.AreEqual("codex-acp", conductor.DefaultAgent);
        await using var client = await TestClient.ConnectAsync(conductor, "zed");
        var parent = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] });
        var token = offered.Tokens[parent.SessionId];
        async Task<JsonNode?> Spawn(string name) => await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject { ["agent"] = name, ["prompt"] = "work", ["report"] = false, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token } });
        var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Spawn("kimi"));
        Assert.AreEqual(-32602, failed.Code);
        StringAssert.Contains(failed.Message, "No agent \"kimi\". Pass one of: codex-acp.");
        var child = await Spawn("codex");
        Assert.AreEqual("codex-acp", (string?)child!["agent"]);
        Assert.AreEqual("codex-acp", conductor.Store.Get((string)child["sessionId"]!)!.Agent);
    }

    [TestMethod]
    public async Task UnofferedSessionsRemainAccessibleWithoutEagerStart()
    {
        var old = new LifecycleAgent("codex", canDelete: false, existing: ["old"]) { LoadsWithoutIds = true };
        var offered = new LifecycleAgent("kimi", canDelete: false);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "old", OfferedAgents = ["kimi"] }, [old.Adapter, offered.Adapter]);
        conductor.Store.Update("old", "codex", r => r.Cwd = Path.GetTempPath());
        Assert.AreEqual(0, old.Adapter.Starts);
        await using var client = await TestClient.ConnectAsync(conductor);
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        Assert.IsTrue(list.Sessions.Any(s => s.SessionId == "old"));
        Assert.AreEqual(0, old.Adapter.Starts, "unscoped listing must not start an unoffered adapter");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(new LoadSessionRequest { SessionId = "old", Cwd = Path.GetTempPath() }));
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = "old", Prompt = [new TextContent { Text = "hello" }] });
        Assert.AreEqual(1, old.Adapter.Starts);
        Assert.IsTrue(old.Prompts.Any(p => p.SessionId == "old" && p.Text == "hello"));
        var refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => TestClient.ConnectAsync(conductor, agent: "codex"));
        StringAssert.Contains(refusal.Message, "kimi");
    }

    [TestMethod]
    public async Task PeersRefreshOfferedListFromService()
    {
        var pipe = "gorynych-offered-" + Guid.NewGuid().ToString("N");
        var a = new LifecycleAgent("codex", canDelete: false);
        var b = new LifecycleAgent("codex-acp", canDelete: false);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "refresh", OfferedAgents = ["codex-acp"] }, [a.Adapter, b.Adapter]);
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(conductor, pipe, stop.Token);
        try
        {
            var (actual, _) = await PeersServer.OfferedAgentsAsync(pipe, "old-token", ["codex"], CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "codex-acp" }, actual!.ToArray());
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    public async Task MessageWakesUnofferedOwner()
    {
        var old = new LifecycleAgent("codex", canDelete: false, existing: ["old"]);
        var offered = new LifecycleAgent("kimi", canDelete: false);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "message", OfferedAgents = ["kimi"], PeerServerCommand = ["svc", "peers"] }, [old.Adapter, offered.Adapter]);
        conductor.Store.Update("old", "codex", r => { r.Cwd = Path.GetTempPath(); r.Title = "Old session"; });
        await using var client = await TestClient.ConnectAsync(conductor);
        var sender = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] });
        Assert.AreEqual(0, old.Adapter.Starts);
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject { ["sessionId"] = "old", ["text"] = "continue work", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = offered.Tokens[sender.SessionId], [GorynychProtocol.MetaMessageRequestId] = "message-1" } });
        bool Delivered() { lock (old.Prompts) return old.Prompts.Any(p => p.Text.Contains("continue work")); }
        for (var i = 0; i < 250 && !Delivered(); i++) await Task.Delay(20);
        Assert.IsTrue(Delivered());
        Assert.AreEqual(1, old.Adapter.Starts);
    }

    [TestMethod]
    public async Task UnofferedSessionHostDoesNotStartGeneralHostForList()
    {
        var old = new LifecycleAgent("codex", canDelete: false, existing: ["old"]) { LoadsWithoutIds = true };
        var offered = new LifecycleAgent("kimi", canDelete: false);
        var hosts = new InProcessHosts(name => name == "codex" ? old.Adapter : offered.Adapter);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "slots", OfferedAgents = ["kimi"], Hosts = hosts, HostToken = InProcessHosts.Token, SessionHosts = new HashSet<string> { "codex" } }, [old.Adapter, offered.Adapter]);
        hosts.Service = conductor;
        conductor.Store.Update("old", "codex", r => r.Cwd = Path.GetTempPath());
        await using var scoped = await TestClient.ConnectAsync(conductor);
        await scoped.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, AcpJson.ToNode(new LoadSessionRequest { SessionId = "old", Cwd = Path.GetTempPath() }));
        Assert.IsNull(conductor.Agents["codex"].Running);
        await using var client = await TestClient.ConnectAsync(conductor);
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        Assert.IsTrue(list.Sessions.Any(s => s.SessionId == "old"));
        Assert.AreEqual(1, hosts.Of("codex").Length);
        Assert.IsNull(conductor.Agents["codex"].Running);
    }

    [TestMethod]
    public async Task ConcurrentStartDoesNotPruneSkippedOverlay()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new LifecycleAgent("codex", canDelete: false);
        var offered = new LifecycleAgent("kimi", canDelete: false) { BeforeList = () => { entered.TrySetResult(); return release.Task; } };
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "race", OfferedAgents = ["kimi"] }, [old.Adapter, offered.Adapter]);
        conductor.Store.Update("old", "codex", r => r.Cwd = Path.GetTempPath());
        await using var client = await TestClient.ConnectAsync(conductor);
        var listing = client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await conductor.Agents["codex"].GetAsync(CancellationToken.None);
            Assert.IsTrue(conductor.Agents["codex"].IsRunning);
            release.TrySetResult();
            var result = await listing;
            Assert.IsTrue(result.Sessions.Any(s => s.SessionId == "old"));
        }
        finally { release.TrySetResult(); }
    }
}
