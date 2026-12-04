using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Claude;
using Gorynych.Adapters.Codex;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClaudeHeadlessTests
{
    [TestMethod]
    [DataRow("claude")]
    [DataRow("codex")]
    public async Task OversizedImageIsRefusedWithoutJournalChanges(string agentName)
    {
        var dir = TestDirs.New();
        var fakeCodex = new FakeAppServer();
        IAgentAdapter adapter = agentName == "claude"
            ? new ClaudeAdapter(Options(dir, fetchCatalog: false))
            : new CodexAdapter(new CodexAdapterOptions { Launch = fakeCodex.StartAsync,
                FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(dir, "locks") });
        await using var conductor = TestDirs.Conductor(dir, adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: agentName);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = dir, ["mcpServers"] = new JsonArray() });
        var id = (string)created!["sessionId"]!;
        var before = conductor.Feed(id).Journal.ReadAll().Select(x => x.ToJsonString()).ToArray();
        // 20 MiB + 1 byte encoded as base64, preceded by text to detect partial journaling.
        var prompt = new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "must not be journaled" },
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = new string('A', 27_962_028) }) };
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, prompt));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        StringAssert.Contains(error.Message, "20 MiB");
        CollectionAssert.AreEqual(before, conductor.Feed(id).Journal.ReadAll().Select(x => x.ToJsonString()).ToArray());
        if (agentName == "codex") Assert.AreEqual(0, fakeCodex.All("turn/start").Length);
    }
}
