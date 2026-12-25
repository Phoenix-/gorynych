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
    public async Task NativeReadFencesReopenedRouteEvenOnTheSameLink()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string name = "claude-acp";
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var ingress = new NativeIngress(4, 4096);
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var data = TestDirs.New();
        var service = HostTests.Next(data, hosts, null, adapter);
        Task Emit(string json) => agent.Current!.Rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        try
        {
            await using var client = await TestClient.ConnectAsync(service, "test");
            var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                    Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
            Assert.AreEqual(Session, created.SessionId);
            var host = service.Agent(name);
            var link = host.RouteOf(Session)!;
            var scope = new NativeScope(name, Session);
            var db = new SqliteNativeIngressStore(Path.Combine(TestDirs.New(), "ingress.db"));
            void Reopen()
            {
                host.MarkClosed(Session, link.Rpc);
                host.MarkLive(Session, link.Rpc);
                Assert.AreSame(link, host.RouteOf(Session));
            }

            await Emit("""{"sessionUpdate":"plan_removed"}""");
            await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 1, "native patch").WaitAsync(ct);
            var expected = ingress.Read(Session).Next;

            // Losing the attachment after SQLite commit prevents publication.
            Assert.IsNull(await AgentHost.NativeWriter.OpenAsync(host, Session, db, null, ct, () =>
            {
                Assert.AreEqual(expected.Connection, db.ReadRoute(scope)?.Connection);
                Reopen();
                return Task.CompletedTask;
            }));
            var inactive = db.ReadRoute(scope);
            Assert.IsNotNull(inactive);
            Assert.IsNull(inactive.Value.Connection);
            Assert.IsNull(db.ReadCheckpoint(scope));
            Assert.IsNull(await AgentHost.NativeWriter.OpenAsync(host, Session, db, null, ct));
            await using var old = await AgentHost.NativeWriter.OpenAsync(host, Session, db, inactive.Value.Token, ct);
            Assert.IsNotNull(old);
            var prior = db.ReadRoute(scope)!.Value;
            Assert.IsNull(await AgentHost.NativeWriter.OpenAsync(host, Session, db, prior.Token, ct));
            Assert.IsNull(db.ReadCheckpoint(scope));

            // Hold a real response past the final local check. Only SQLite
            // can reject this stale batch with an otherwise valid checkpoint.
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = old.ReceiveAsync(ct, () =>
            {
                ready.SetResult();
                return release.Task.WaitAsync(ct);
            });
            await ready.Task.WaitAsync(ct);
            Reopen();
            await old.Completion.WaitAsync(ct);
            var revoked = db.ReadRoute(scope)!.Value;
            Assert.IsNull(revoked.Connection);
            await using var current = await AgentHost.NativeWriter.OpenAsync(host, Session, db, revoked.Token, ct);
            Assert.IsNotNull(current);
            Assert.AreNotEqual(prior.Token, db.ReadRoute(scope)?.Token);
            release.SetResult();
            Assert.AreEqual(NativeCommitResult.Conflict, await delayed);
            Assert.IsNull(db.ReadCheckpoint(scope));
            Assert.IsNull(await old.ReceiveAsync(ct));
            await old.DisposeAsync();
            Assert.AreEqual(NativeCommitResult.Committed, await current.ReceiveAsync(ct));
            Assert.AreEqual(expected, db.ReadCheckpoint(scope));
            Assert.AreEqual(NativeCommitResult.Unchanged, await current.ReceiveAsync(ct));
            await current.DisposeAsync();
            Assert.IsNull(db.ReadRoute(scope)!.Value.Connection);
        }
        finally { await service.DisposeAsync(); hosts.BreakAll(); }
    }
}
