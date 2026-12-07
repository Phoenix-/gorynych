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
}
