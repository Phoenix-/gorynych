using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Kimi;
using Gorynych.Adapters.Claude;
using Gorynych.Adapters.Omp;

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
    }) { PromptCapabilities = new PromptCapabilities { Image = images, Audio = images, EmbeddedContext = images } };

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
        Assert.AreEqual(0, adapter.Starts);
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
            new JsonObject { ["type"] = "text", ["text"] = "before" },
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
            Assert.AreEqual(0, conductor.Feed("s1").Journal.ReadAll().Count,
                "a capability refusal must not journal the prompt or its end marker");
        }
    }
    [TestMethod]
    [DataRow("image", false)]
    [DataRow("audio", false)]
    [DataRow("image", true)]
    [DataRow("audio", true)]
    public async Task OversizedMediaIsRefusedBeforeForwardOrJournal(string kind, bool steer)
    {
        var adapter = Adapter(true);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var before = conductor.Feed("s1").Journal.ReadAll().Select(x => x.ToJsonString()).ToArray();
        var request = new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "not journaled" },
            new JsonObject { ["type"] = kind, ["mimeType"] = kind == "image" ? "image/png" : "audio/wav",
                ["data"] = new string('A', 27_962_028) }) };
        var method = steer ? GorynychProtocol.MethodSteering : AcpMethods.Agent.SessionPrompt;
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(method, request));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        StringAssert.Contains(error.Message, "20 MiB");
        Assert.AreEqual(0, adapter.Methods.Count(m => m == method));
        CollectionAssert.AreEqual(before, conductor.Feed("s1").Journal.ReadAll().Select(x => x.ToJsonString()).ToArray());
    }

    [TestMethod]
    [DataRow("image/svg+xml", false)]
    [DataRow("text/plain", false)]
    [DataRow("", false)]
    [DataRow("image/svg+xml", true)]
    public async Task UnsupportedImageMimeIsRefusedWithoutJournalChanges(string mime, bool steer)
    {
        var adapter = Adapter(true);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var before = conductor.Feed("s1").Journal.ReadAll().Select(x => x.ToJsonString()).ToArray();
        var request = new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "not journaled" },
            new JsonObject { ["type"] = "image", ["mimeType"] = mime, ["data"] = "AA==" }) };
        var method = steer ? GorynychProtocol.MethodSteering : AcpMethods.Agent.SessionPrompt;
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(method, request));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        CollectionAssert.AreEqual(before, conductor.Feed("s1").Journal.ReadAll().Select(x => x.ToJsonString()).ToArray());
        Assert.AreEqual(0, adapter.Methods.Count(m => m == method));
    }

    [TestMethod]
    [DataRow("image/png")]
    [DataRow("image/jpeg")]
    [DataRow("image/gif")]
    [DataRow("IMAGE/WEBP")]
    public async Task SupportedImageMimeIsAccepted(string mime)
    {
        var adapter = Adapter(true);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var result = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "image", ["mimeType"] = mime, ["data"] = "AA==" }) });
        Assert.AreEqual("end_turn", (string?)result?["stopReason"]);
    }

    [TestMethod]
    public async Task MissingExecutableDoesNotBlockInitialize()
    {
        var adapter = new KimiAdapter(new KimiAdapterOptions { Executable = Path.Combine(TestDirs.New(), "missing.exe") });
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "kimi");
        Assert.AreEqual(true, client.Initialized!.AgentCapabilities!.PromptCapabilities!.Image);
    }

    [TestMethod]
    [DataRow("audio")]
    [DataRow("resource")]
    public async Task UnsupportedAdditionalContentIsNotForwarded(string kind)
    {
        var adapter = Adapter(false);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        JsonObject block = kind == "audio"
            ? new JsonObject { ["type"] = "audio", ["data"] = "AA==", ["mimeType"] = "audio/wav" }
            : new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = "file:///x", ["text"] = "x" } };
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt,
            new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(block) }));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        StringAssert.Contains(error.Message, kind);
        Assert.AreEqual(0, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionPrompt));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ImageSteerUsesActualHostCapability(bool images)
    {
        var adapter = new ScriptedAdapter("fake", (_, request, _) => Task.FromResult<JsonNode?>(request.Method switch
        {
            AcpMethods.Agent.Initialize => new JsonObject { ["protocolVersion"] = 1,
                ["agentCapabilities"] = new JsonObject { ["promptCapabilities"] = new JsonObject { ["image"] = images } },
                ["_meta"] = new JsonObject { ["steering"] = new JsonObject { ["supported"] = true } } },
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "s1" },
            GorynychProtocol.MethodSteering => new JsonObject { ["outcome"] = "injected" },
            _ => new JsonObject(),
        }));
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var steer = new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(
            new JsonObject { ["type"] = "image", ["data"] = "AA==", ["mimeType"] = "image/png" }) };
        if (images)
            Assert.AreEqual("injected", (string?)(await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, steer))?["outcome"]);
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, steer));
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        }
        Assert.AreEqual(images ? 1 : 0, adapter.Methods.Count(m => m == GorynychProtocol.MethodSteering));
    }

    [TestMethod]
    public async Task OldHostCapabilitiesAreReadFromItsOwnLink()
    {
        var adapter = Adapter(true);
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        var host = conductor.Agents["fake"];
        var oldLink = new DuplexLink(); var newLink = new DuplexLink();
        await using var oldRpc = new JsonRpcConnection(oldLink.ClientEnd.Input, oldLink.ClientEnd.Output, "old");
        await using var newRpc = new JsonRpcConnection(newLink.ClientEnd.Input, newLink.ClientEnd.Output, "new");
        var oldInfo = new InitializeResponse { AgentCapabilities = new AgentCapabilities { PromptCapabilities = new PromptCapabilities { Image = false } } };
        var newInfo = new InitializeResponse { AgentCapabilities = new AgentCapabilities { PromptCapabilities = new PromptCapabilities { Image = true } } };
        var field = typeof(AgentHost).GetField("links", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var links = (List<HostLink>)field.GetValue(host)!;
        links.Add(new HostLink(oldRpc, oldInfo) { Current = false });
        links.Add(new HostLink(newRpc, newInfo) { Current = true });
        Assert.AreEqual(false, host.PromptCapabilitiesFor(oldRpc)!.Image);
        Assert.AreEqual(true, host.PromptCapabilitiesFor(newRpc)!.Image);
        links.Clear();
    }

    [TestMethod]
    public async Task DeclaredCapabilityDoesNotOverrideActualRefusal()
    {
        var adapter = new ScriptedAdapter("fake", (_, request, _) => Task.FromResult<JsonNode?>(request.Method switch
        {
            AcpMethods.Agent.Initialize => new JsonObject { ["protocolVersion"] = 1,
                ["agentCapabilities"] = new JsonObject { ["promptCapabilities"] = new JsonObject { ["image"] = false } } },
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "s1" },
            _ => new JsonObject(),
        })) { PromptCapabilities = new PromptCapabilities { Image = true } };
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "fake");
        Assert.AreEqual(true, client.Initialized!.AgentCapabilities!.PromptCapabilities!.Image);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt,
            new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(new JsonObject
                { ["type"] = "image", ["data"] = "AA==", ["mimeType"] = "image/png" }) }));
        Assert.AreEqual(JsonRpcException.InvalidParams, e.Code);
        Assert.AreEqual(0, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionPrompt));
    }

    [TestMethod]
    public void BuiltInDeclarationsMatchCheckedAdapters()
    {
        var dir = TestDirs.New();
        var headless = new ClaudeAdapter(new ClaudeAdapterOptions { DataDirectory = dir, Transport = ClaudeTransport.Headless });
        var tui = new ClaudeAdapter(new ClaudeAdapterOptions { DataDirectory = dir, Transport = ClaudeTransport.Tui });
        Assert.AreEqual(true, headless.PromptCapabilities.Image);
        Assert.AreEqual(false, tui.PromptCapabilities.Image);
        var omp = new OmpAdapter(new OmpAdapterOptions { DataDirectory = dir });
        Assert.AreEqual(true, omp.PromptCapabilities.Image);
        Assert.AreEqual(true, omp.PromptCapabilities.EmbeddedContext);
        Assert.AreEqual(false, omp.PromptCapabilities.Audio);
    }

}
