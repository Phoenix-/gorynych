using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task NativeCapacityRestartNeedsBothSpaceAndFreshCaptureAttempt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        const string name = "claude-acp";
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var ingress = new NativeIngress(16, 1024 * 1024);
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var data = TestDirs.New();
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var scope = new NativeScope(name, Session);
        _ = new SqliteNativeIngressStore(path);
        long bytes;
        using (var sql = StorageDatabase.OpenReadOnly(path))
            bytes = (long)StorageDatabase.Scalar(sql, "PRAGMA page_size")! *
                (long)StorageDatabase.Scalar(sql, "PRAGMA page_count")!;
        SqliteNativeIngressStore Open() => new(path, bytes + 512 * 1024, 128 * 1024);
        var db = Open();
        var busy = new NativeEnduranceTests.Producer(db, "busy", 0);
        busy.Turn(0, new JsonObject { ["text"] = new string('b', 288 * 1024) });
        Assert.IsTrue(busy.Flush(db));
        var service = HostTests.Next(data, hosts, null, adapter);
        try
        {
            await using var client = await TestClient.ConnectAsync(service, "test");
            await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                    Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
            Assert.IsNotNull(service.Store.Update(Session, name, r => r.Draft = false, durable: true));
            ingress.Append(new(Session, null, new JsonObject { ["sessionUpdate"] = "usage_update" }));
            var first = ingress.Read(Session).Next;
            for (int pass = 0; pass < 3; pass++)
            {
                if (pass > 0)
                {
                    await HostTests.RestartAsync(service);
                    await HostTests.GoneAsync(service, null, hosts);
                    service = HostTests.Next(data, hosts, null, adapter);
                    await LinkHarness.Until(() => service.Agent(name).IsLive(Session), "reattach").WaitAsync(ct);
                    db = Open();
                }
                var host = service.Agent(name);
                var attempt = host.TakeCapture();
                Assert.IsNotNull(attempt);
                await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Session, db,
                    db.ReadRoute(scope)?.Token, ct, captureAttempt: attempt.Value.Attempt);
                Assert.IsNotNull(writer);
                if (pass == 0)
                {
                    Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
                    ingress.Append(new(Session, null, new JsonObject
                    {
                        ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t",
                        ["rawOutput"] = new string('x', 160 * 1024)
                    }));
                }
                if (pass < 2)
                {
                    var stop = await writer.RunAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), ct)
                        .WaitAsync(ct);
                    Assert.AreEqual(AgentHost.NativeWriter.Stop.Capacity, stop);
                    Assert.AreEqual(first, db.ReadCheckpoint(scope));
                    Assert.IsNull(db.ReadRoute(scope)!.Value.Connection);
                    busy.Verify(db);
                    if (pass == 1)
                    {
                        // Only the competing producer can supply its replacement.
                        var replacement = new NativeEnduranceTests.Producer(db, "busy", 1);
                        replacement.Verify(db);
                    }
                    Assert.IsNull(host.TakeCapture());
                }
                else
                {
                    Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
                    Assert.AreEqual(NativeCommitResult.Unchanged, await writer.ReceiveAsync(ct));
                    var view = Open().ReadView(scope)!;
                    Assert.AreEqual(ingress.Read(Session).Next, view.Checkpoint);
                    Assert.AreEqual(2, view.Tail.Count);
                    Assert.AreEqual("t", (string?)view.Tail[1].Update["toolCallId"]);
                }
            }
        }
        finally { await service.DisposeAsync(); hosts.BreakAll(); }
    }
}
