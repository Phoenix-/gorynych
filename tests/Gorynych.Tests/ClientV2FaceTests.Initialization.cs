using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Claude;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Dsh;
using Gorynych.Adapters.Kimi;
using Gorynych.Adapters.Omp;
using Gorynych.Adapters.Upstream;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task ServiceGroupsOptInUsesV2CapabilitiesPerConnection()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "t", AcpV2 = true }, [agent.Adapter]);
        await using (var opted = await ConnectAsync(service, 2, serviceGroups: true))
        {
            Assert.AreEqual(true, (bool?)opted.Init!["capabilities"]!["_meta"]![GorynychProtocol.CapServiceGroups]);
            await opted.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["groupId"] = "g", ["name"] = "Group" });
            Assert.AreEqual(1, (await opted.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject()))!["groups"]!.AsArray().Count);
        }
        await using (var legacy = await ConnectAsync(service, 2))
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject()));
        await using (var again = await ConnectAsync(service, 2, serviceGroups: true))
            Assert.AreEqual(1, (await again.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject()))!["groups"]!.AsArray().Count);
    }
    [TestMethod]
    public async Task InitializeV2KeepsCapabilitiesOfEachAgentScope()
    {
        var data = TestDirs.New();
        var audioAdapter = new ScriptedAdapter("audio-test", (_, _, _) => Task.FromResult(ScriptedAgent.Init()))
        {
            PromptCapabilities = new PromptCapabilities { Audio = true },
        };
        IAgentAdapter[] agents =
        [
            new ClaudeAdapter(new ClaudeAdapterOptions { DataDirectory = data }),
            new CodexAdapter(new CodexAdapterOptions()),
            new KimiAdapter(new KimiAdapterOptions()),
            new DshAdapter(new DshAdapterOptions { DataDirectory = data }),
            new OmpAdapter(new OmpAdapterOptions { DataDirectory = data }),
            new UpstreamV2Adapter(new UpstreamAdapter("claude-acp", null, data)),
            new UpstreamAdapter("codex-acp", null, data),
            audioAdapter,
        ];
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "test-service", AcpV2 = true,
        }, agents);

        foreach (var scope in agents.Select(agent => agent.Name).Prepend(null))
        {
            await using var v1 = await ConnectAsync(service, 1, agent: scope);
            await using var v2 = await ConnectAsync(service, 2, agent: scope);
            var baseline = v1.Init!["agentCapabilities"]!;
            var capabilities = v2.Init!["capabilities"]!;
            Assert.IsInstanceOfType<JsonObject>(capabilities["session"]);
            var session = capabilities["session"]!;
            var name = scope ?? "unscoped";
            Assert.IsTrue(JsonNode.DeepEquals(v1.Init["agentInfo"], v2.Init["info"]), name);
            Assert.AreEqual(true, (bool?)baseline["loadSession"], name);
            foreach (var method in new[] { "list", "resume", "close" })
                Assert.IsInstanceOfType<JsonObject>(baseline["sessionCapabilities"]?[method], name);
            foreach (var capability in new[] { "image", "audio", "embeddedContext" })
                Assert.AreEqual((bool?)baseline["promptCapabilities"]?[capability] == true,
                    session["prompt"]?[capability] is JsonObject { Count: 0 }, $"{name} {capability}");
            foreach (var capability in new[] { "delete", "additionalDirectories", "systemPrompt" })
                Assert.AreEqual(baseline["sessionCapabilities"]?[capability] is JsonObject,
                    session[capability] is JsonObject, $"{name} {capability}");

            Assert.IsInstanceOfType<JsonObject>(session["mcp"]?["stdio"], name);
            Assert.AreEqual((bool?)baseline["mcpCapabilities"]?["http"] == true, session["mcp"]?["http"] is JsonObject, name);
            Assert.IsNull(session["mcp"]?["sse"], name);
            Assert.IsNull(capabilities["auth"], name);
            Assert.AreEqual(v1.Init["authMethods"]?.AsArray().Count ?? 0, v2.Init["authMethods"]?.AsArray().Count ?? 0, name);

            var expectedExtensions = baseline["_meta"]!.DeepClone().AsObject();
            expectedExtensions.Remove(GorynychProtocol.CapLink);
            expectedExtensions[GorynychProtocol.MetaSteeringEcho] = true;
            Assert.IsTrue(JsonNode.DeepEquals(expectedExtensions, capabilities["_meta"]), name);
            Assert.IsTrue(JsonNode.DeepEquals(v1.Init["_meta"], v2.Init["_meta"]), name);
        }
        Assert.AreEqual(0, audioAdapter.Starts);
        Assert.IsTrue(service.Agents.Values.All(host => host.Info is null));
    }

    [TestMethod]
    public async Task V2ImagePromptReachesAdapterAndReplaysWithItsMessageId()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var received = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("image-test", (_, request, _) =>
        {
            if (request.Method == AcpMethods.Agent.SessionPrompt)
                received.TrySetResult(request.Params?["prompt"]);
            return Task.FromResult<JsonNode?>(request.Method switch
            {
                AcpMethods.Agent.Initialize => new JsonObject
                {
                    ["protocolVersion"] = 1, ["agentCapabilities"] = new JsonObject
                    {
                        ["promptCapabilities"] = new JsonObject { ["image"] = true },
                    },
                },
                AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
                AcpMethods.Agent.SessionPrompt => new JsonObject { ["stopReason"] = "end_turn" },
                _ => new JsonObject(),
            });
        }) { PromptCapabilities = new PromptCapabilities { Image = true } };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true,
        }, [adapter]);
        await using var client = await ConnectAsync(service, 2, ct, agent: adapter.Name);
        Assert.IsInstanceOfType<JsonObject>(client.Init?["capabilities"]?["session"]?["prompt"]?["image"]);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var request = Prompt("Look at this pixel");
        var image = new JsonObject
        {
            ["type"] = "image", ["mimeType"] = "image/png",
            ["data"] = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0AAAAABJRU5ErkJggg==",
        };
        request["prompt"]!.AsArray().Add(image);
        var ack = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, request, ct);
        var messageId = (string?)ack?["messageId"];
        Assert.IsFalse(string.IsNullOrEmpty(messageId));
        Assert.IsTrue(JsonNode.DeepEquals(request["prompt"], await received.Task.WaitAsync(ct)));
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "v2 image turn ended");

        await using var replay = await ConnectAsync(service, 2, ct, agent: adapter.Name);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct);
        foreach (var wire in new[] { client, replay })
        {
            var chunk = wire.Rows.Single(row => (string?)row["sessionUpdate"] == "user_message_chunk" &&
                (string?)row["content"]?["type"] == "image");
            Assert.AreEqual(messageId, (string?)chunk["messageId"]);
            Assert.IsTrue(JsonNode.DeepEquals(image, chunk["content"]));
        }

        Assert.IsInstanceOfType<JsonObject>(replay.Init?["capabilities"]?["session"]?["delete"]);
        var deleted = await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete,
            new JsonObject { ["sessionId"] = Session }, ct);
        Assert.IsInstanceOfType<JsonObject>(deleted);
        Assert.IsTrue(service.Store.Get(Session) is null or { Deleted: true });
    }
}
