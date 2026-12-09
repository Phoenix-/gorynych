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
    public void OptionsValidateAndForward()
    {
        foreach (var value in new[] { ",", "codex,", "unknown", "codex,,kimi" })
            Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["--agents", value]));
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["--agents", "codex-acp", "--default-agent", "codex"]));
        var line = CommandLine.Parse(["acp", "--agent", "codex", "--agents", "codex-acp,kimi", "--default-agent", "kimi"]);
        CollectionAssert.Contains(line.PersistentServiceArguments(), "--agents");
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
}
