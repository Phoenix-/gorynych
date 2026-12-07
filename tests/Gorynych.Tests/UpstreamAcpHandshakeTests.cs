using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamAcpHandshakeTests
{
    static InitializeRequest V1Request() => new()
    {
        ProtocolVersion = AcpMethods.ProtocolVersion,
        ClientInfo = new Implementation { Name = "gorynych", Version = "test" },
        ClientCapabilities = new ClientCapabilities
        {
            Fs = new FileSystemCapabilities(),
            Meta = new JsonObject { ["jetbrains"] = new JsonObject { ["example"] = true } },
        },
        Meta = new JsonObject { ["example/test"] = true },
    };

    static V2.ClientCapabilities V2Capabilities() => new()
    {
        Elicitation = new V2.ElicitationCapabilities(),
    };

    static (JsonRpcConnection Client, JsonRpcConnection Agent) Link()
    {
        var link = new DuplexLink();
        var (clientIn, clientOut) = link.ClientEnd;
        var (agentIn, agentOut) = link.AgentEnd;
        return (new JsonRpcConnection(clientIn, clientOut, "conductor"),
            new JsonRpcConnection(agentIn, agentOut, "fake-claude-acp"));
    }

    [TestMethod]
    [DataRow(2, false)]
    [DataRow(1, false)]
    [DataRow(1, true)]
    public async Task FakeClaudeHostSelectsV2OrFallsBackToV1(int selected, bool rejectV2)
    {
        var v1 = V1Request();
        var legacy = AcpJson.ToNode(v1)!;
        var (clientRpc, agentRpc) = Link();
        await using var client = clientRpc;
        await using var agent = agentRpc;
        var versions = new List<int>();
        agent.RequestHandler = (req, _) =>
        {
            Assert.AreEqual("initialize", req.Method);
            var protocolVersion = (int)req.Params!["protocolVersion"]!;
            versions.Add(protocolVersion);
            if (protocolVersion == 2)
            {
                Assert.IsTrue(JsonNode.DeepEquals(legacy["clientInfo"], req.Params["info"]), "The v2 offer must carry the same identity");
                Assert.IsNotNull(req.Params["capabilities"]?["elicitation"]);
                foreach (var (key, value) in legacy.AsObject())
                    if (key != "protocolVersion") Assert.IsTrue(JsonNode.DeepEquals(value, req.Params[key]), key);
                if (rejectV2) throw new JsonRpcException(-32022, "Unsupported protocol version");
            }
            else
                Assert.IsTrue(JsonNode.DeepEquals(legacy, req.Params), "Retry must send the original v1 request");

            return Task.FromResult(JsonNode.Parse(selected == 2
                ? """{"protocolVersion":2,"info":{"name":"fake-claude-acp","version":"fake"},"capabilities":{"session":{"prompt":{"image":{}}}}}"""
                : """{"protocolVersion":1,"agentInfo":{"name":"fake-claude-acp","version":"fake"},"agentCapabilities":{"loadSession":true}}"""));
        };
        agent.Start();
        client.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var answer = await UpstreamAcpHandshake.InitializeAsync(client, v1, V2Capabilities(), timeout.Token);

        if (selected == 2)
        {
            Assert.IsInstanceOfType<UpstreamAcpHandshake.Version2>(answer);
            var response = ((UpstreamAcpHandshake.Version2)answer).Response;
            Assert.AreEqual("fake-claude-acp", response.Info.Name);
            Assert.IsNotNull(response.Capabilities?.Session?.Prompt?.Image);
        }
        else
        {
            Assert.IsInstanceOfType<UpstreamAcpHandshake.Version1>(answer);
            var response = ((UpstreamAcpHandshake.Version1)answer).Response;
            Assert.AreEqual("fake-claude-acp", response.AgentInfo?.Name);
            Assert.IsTrue(response.AgentCapabilities?.LoadSession == true);
        }
        CollectionAssert.AreEqual(rejectV2 ? new[] { 2, 1 } : new[] { 2 }, versions);
    }

    [TestMethod]
    [DataRow(-32602, 1)]
    [DataRow(-32022, 2)]
    public async Task FakeClaudeHostInitializeErrorsPropagate(int code, int attempts)
    {
        var (clientRpc, agentRpc) = Link();
        await using var client = clientRpc;
        await using var agent = agentRpc;
        var count = 0;
        agent.RequestHandler = (_, _) =>
        {
            count++;
            throw new JsonRpcException(code, "fake initialize failed");
        };
        agent.Start();
        client.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            UpstreamAcpHandshake.InitializeAsync(client, V1Request(), V2Capabilities(), timeout.Token));

        Assert.AreEqual(code, error.Code);
        Assert.AreEqual(attempts, count);
    }

    [TestMethod]
    [DataRow("""{"protocolVersion":3,"info":{"name":"fake-claude-acp","version":"fake"}}""", false)]
    [DataRow("""{"protocolVersion":2,"info":{"name":"fake-claude-acp","version":"fake"}}""", true)]
    [DataRow("""{"protocolVersion":2}""", false)]
    [DataRow("""{"protocolVersion":"2"}""", false)]
    [DataRow("""{}""", false)]
    public async Task FakeClaudeHostRejectsInvalidNegotiatedResponse(string reply, bool rejectV2)
    {
        var (clientRpc, agentRpc) = Link();
        await using var client = clientRpc;
        await using var agent = agentRpc;
        agent.RequestHandler = (req, _) =>
        {
            if (rejectV2 && (int)req.Params!["protocolVersion"]! == 2)
                throw new JsonRpcException(-32022, "Unsupported protocol version");
            return Task.FromResult(JsonNode.Parse(reply));
        };
        agent.Start();
        client.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            UpstreamAcpHandshake.InitializeAsync(client, V1Request(), V2Capabilities(), timeout.Token));

        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
    }
}
