using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Omp;
using Gorynych.Service;
namespace Gorynych.Tests;
[TestClass]
[DoNotParallelize]
public sealed class OmpPeerEndToEndTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedOmpSettlesPeerTurn(bool explicitReply)
    {
        var store = new FakeOmpStore();
        var source = Guid.NewGuid().ToString("N");
        Conductor service = null!;
        var adapter = new OmpAdapter(new OmpAdapterOptions
        {
            DataDirectory = TestDirs.New(), PeerTerminalVersionForTests = "19.7.0",
            Lease = (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()),
            Launch = async (_, _) =>
            {
                var fake = new FakeOmp(store);
                fake.ScriptPrompt = async session =>
                {
                    async Task Send(JsonObject update) => await fake.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = session, ["update"] = update });
                    if (explicitReply)
                    {
                        await using var peer = await TestClient.ConnectAsync(service);
                        var route = new PeersServer.ServiceRoute(_ => Task.FromResult(peer.Rpc), "fixture");
                        var reply = await PeersServer.CallAsync(route, service.Store.Get(session)!.PeerToken, "reply_message",
                            new JsonObject { ["message_id"] = source, ["text"] = "explicit answer" }, CancellationToken.None, peerTurnReplies: true);
                        var cmd = new JsonObject { ["tool"] = "mcp__gorynych_reply_message", ["mode"] = "execute", ["exitCode"] = 0,
                            ["args"] = new JsonObject { ["message_id"] = source, ["text"] = "explicit answer" },
                            ["inner"] = new JsonObject { ["serverName"] = "gorynych", ["mcpToolName"] = "reply_message", ["rawContent"] = reply["content"]!.DeepClone() } };
                        await Send(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call-1", ["status"] = "completed",
                            ["rawOutput"] = new JsonObject { ["details"] = new JsonObject { ["toolCommands"] = new JsonArray(cmd) } } });
                    }
                    await Send(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = Guid.NewGuid().ToString("D"),
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "automatic answer" } });
                    return new JsonObject { ["stopReason"] = "end_turn" };
                };
                return await fake.LaunchAsync();
            },
        });
        var hosts = new InProcessHosts(_ => adapter) { PeerTerminalForTests = true, Generations = true };
        service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "omp-peer-e2e", Hosts = hosts,
            HostToken = InProcessHosts.Token, PeerTurnReplies = true, PeerServerCommand = ["fixture", "peers", "--peer-turn-replies"] }, [adapter]);
        hosts.Service = service;
        await using var owned = service;
        await using var client = await TestClient.ConnectAsync(service, agent: "omp");
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>("session/new",
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] })).SessionId;
        var sender = await New(); var recipient = await New();
        service.Store.Update(sender, "omp", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        service.Store.Update(recipient, "omp", r => { r.Draft = false; r.ReportToParent = false; }, durable: true);
        var submitted = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject { ["sessionId"] = recipient, ["text"] = "work",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(sender)!.PeerToken, [GorynychProtocol.MetaMessageRequestId] = source } });
        Assert.AreEqual("accepted", (string?)submitted?["status"]);
        var expected = explicitReply ? "explicit_reply_accepted" : "automatic_reply_accepted";
        await LinkHarness.Until(() => (string?)service.ReplyMailbox.Find(source)?["peerTurn"]?["state"] == expected, "peer turn settled").WaitAsync(TimeSpan.FromSeconds(30));
        var replies = service.ReplyMailbox.Read(sender, 0, 100, false).Where(row => (string?)row["replyTo"] == source).ToArray();
        Assert.AreEqual(1, replies.Length);
    }
}
