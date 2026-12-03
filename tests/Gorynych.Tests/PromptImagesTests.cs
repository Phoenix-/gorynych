using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class PromptImagesTests
{
    static ScriptedAdapter Adapter(bool images) => new("fake", (_, request, _) =>
    {
        JsonNode? result = request.Method switch
        {
            AcpMethods.Agent.Initialize => new JsonObject { ["protocolVersion"] = 1,
                ["agentCapabilities"] = new JsonObject { ["promptCapabilities"] = new JsonObject
                { ["image"] = images, ["audio"] = images, ["embeddedContext"] = images } } },
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "s1" },
            AcpMethods.Agent.SessionPrompt => new JsonObject { ["stopReason"] = "end_turn" },
            _ => new JsonObject(),
        };
        return Task.FromResult<JsonNode?>(result);
    });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScopedCapabilitiesComeFromAdapter(bool images)
    {
        var adapter = Adapter(images);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        var caps = client.Initialized!.AgentCapabilities!.PromptCapabilities!;
        Assert.AreEqual(images, caps.Image);
        Assert.AreEqual(images, caps.Audio);
        Assert.AreEqual(images, caps.EmbeddedContext);
        Assert.AreEqual(1, adapter.Starts);
    }

    [TestMethod]
    public async Task UnscopedCapabilitiesAreConservativeWithoutStartingAdapter()
    {
        var adapter = Adapter(true);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor);
        Assert.IsFalse(client.Initialized!.AgentCapabilities!.PromptCapabilities!.Image);
        Assert.AreEqual(0, adapter.Starts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ImagePromptRequiresSelectedHostsCapability(bool images)
    {
        var adapter = Adapter(images);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var prompt = new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "image", ["data"] = "AA==", ["mimeType"] = "image/png" }) };
        if (images)
        {
            var result = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, prompt);
            Assert.AreEqual("end_turn", (string?)result?["stopReason"]);
            Assert.AreEqual(1, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionPrompt));
        }
        else
        {
            var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, prompt));
            Assert.AreEqual(JsonRpcException.InvalidParams, e.Code);
            StringAssert.Contains(e.Message, "image");
            Assert.AreEqual(0, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionPrompt));
        }
    }
}
