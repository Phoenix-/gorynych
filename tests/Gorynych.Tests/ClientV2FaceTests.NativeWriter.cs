using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    async Task WithNativeRouteAsync(Func<AgentHost, NativeIngress, Func<string, Task>, CancellationToken, Task> test, string? captureDirectory = null)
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
        var ingress = new NativeIngress(4, 512 * 1024);
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress, NativeCapture = captureDirectory != null };
        var data = captureDirectory ?? TestDirs.New();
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
            await test(host, ingress, Emit, ct);
        }
        finally { await service.DisposeAsync(); hosts.BreakAll(); }
    }

    [TestMethod]
    public Task NativeReadFencesReopenedRouteEvenOnTheSameLink() =>
        WithNativeRouteAsync(async (host, ingress, emit, ct) =>
        {
            var link = host.RouteOf(Session)!;
            var scope = new NativeScope(host.Name, Session);
            var db = new SqliteNativeIngressStore(Path.Combine(TestDirs.New(), "ingress.db"));
            void Reopen()
            {
                host.MarkClosed(Session, link.Rpc);
                host.MarkLive(Session, link.Rpc);
                Assert.AreSame(link, host.RouteOf(Session));
            }

            await emit("""{"sessionUpdate":"plan_removed"}""");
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
        });

    [TestMethod]
    public Task NativeReadWorkerRollsBackWholeBatchAtCapacityAndResumes() =>
        WithNativeRouteAsync(async (host, ingress, emit, ct) =>
        {
            var scope = new NativeScope(host.Name, Session);
            var path = Path.Combine(TestDirs.New(), "ingress.db");
            _ = new SqliteNativeIngressStore(path);
            long bytes;
            using (var sql = StorageDatabase.OpenReadOnly(path))
                bytes = (long)StorageDatabase.Scalar(sql, "PRAGMA page_size")! *
                    (long)StorageDatabase.Scalar(sql, "PRAGMA page_count")!;
            var db = new SqliteNativeIngressStore(path, bytes + 32768);
            await emit("""{"sessionUpdate":"plan_removed"}""");
            await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 1, "first patch").WaitAsync(ct);
            var first = ingress.Read(Session).Next;
            await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Session, db, null, ct);
            Assert.IsNotNull(writer);
            var run = writer.RunAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), ct);
            await LinkHarness.Until(() => db.ReadCheckpoint(scope) == first, "first commit").WaitAsync(ct);
            ingress.Append(new(Session, null, new JsonObject
            {
                ["sessionUpdate"] = "future", ["text"] = new string('x', 128 * 1024)
            }));
            Assert.AreEqual(AgentHost.NativeWriter.Stop.Capacity, await run.WaitAsync(ct));
            var reopened = new SqliteNativeIngressStore(path);
            var prior = reopened.ReadRoute(scope)!.Value;
            Assert.IsNull(prior.Connection);
            Assert.AreEqual(first, reopened.ReadCheckpoint(scope));
            using (var sql = StorageDatabase.OpenReadOnly(path))
                Assert.AreEqual(1L, StorageDatabase.Scalar(sql, "SELECT count(*) FROM native_patches"));

            await using var retry = await AgentHost.NativeWriter.OpenAsync(host, Session, reopened, prior.Token, ct);
            Assert.IsNotNull(retry);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var resumed = retry.RunAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), stop.Token);
            var end = ingress.Read(Session).Next;
            await LinkHarness.Until(() => reopened.ReadCheckpoint(scope) == end, "retry commit").WaitAsync(ct);
            stop.Cancel();
            Assert.AreEqual(AgentHost.NativeWriter.Stop.Cancelled, await resumed.WaitAsync(ct));
            Assert.IsNull(reopened.ReadRoute(scope)!.Value.Connection);
            using var check = StorageDatabase.OpenReadOnly(path);
            Assert.AreEqual(2L, StorageDatabase.Scalar(check, "SELECT count(*) FROM native_patches"));
        });

    [TestMethod]
    public Task NativeReadWorkerStopsOnDetachAndGap() =>
        WithNativeRouteAsync(async (host, ingress, _, ct) =>
        {
            var scope = new NativeScope(host.Name, Session);
            var db = new SqliteNativeIngressStore(Path.Combine(TestDirs.New(), "ingress.db"));
            var link = host.RouteOf(Session)!;
            await using var first = await AgentHost.NativeWriter.OpenAsync(host, Session, db, null, ct);
            Assert.IsNotNull(first);
            var run = first.RunAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), ct);
            var start = ingress.Read(Session).Next;
            await LinkHarness.Until(() => db.ReadCheckpoint(scope) == start, "initial checkpoint").WaitAsync(ct);
            host.MarkClosed(Session, link.Rpc);
            Assert.AreEqual(AgentHost.NativeWriter.Stop.Detached, await run.WaitAsync(ct));
            host.MarkLive(Session, link.Rpc);
            for (var i = 0; i < 6; i++)
                ingress.Append(new(Session, null, new JsonObject { ["sessionUpdate"] = "future" }));
            var token = db.ReadRoute(scope)!.Value.Token;
            await using var second = await AgentHost.NativeWriter.OpenAsync(host, Session, db, token, ct);
            Assert.IsNotNull(second);
            Assert.AreEqual(AgentHost.NativeWriter.Stop.Gap,
                await second.RunAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), ct).WaitAsync(ct));
            Assert.AreEqual(start, db.ReadCheckpoint(scope));
            Assert.IsNull(db.ReadRoute(scope)!.Value.Connection);
        });

    [TestMethod]
    public async Task NativeReadOptInDiscoversHostAndRevokesOnShutdown()
    {
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "native-capture.db");
        var scope = new NativeScope("claude-acp", Session);
        await WithNativeRouteAsync(async (_, ingress, emit, ct) =>
        {
            await emit("""{"sessionUpdate":"plan_removed"}""");
            await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 1, "first patch").WaitAsync(ct);
            var expected = ingress.Read(Session).Next;
            // File creation precedes schema initialization. Observe the conductor's
            // commit without opening another writer that might initialize it.
            await LinkHarness.Until(() =>
            {
                if (!File.Exists(path)) return false;
                using var db = StorageDatabase.OpenReadOnly(path);
                if (StorageDatabase.Scalar(db, "SELECT 1 FROM sqlite_master WHERE name='native_checkpoints'") is null)
                    return false;
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT position FROM native_checkpoints JOIN native_routes USING(adapter,root,connection)
                    WHERE adapter=$a AND root=$r AND connection=$c
                    """;
                cmd.Parameters.AddWithValue("$a", scope.Adapter);
                cmd.Parameters.AddWithValue("$r", scope.Root);
                cmd.Parameters.AddWithValue("$c", expected.Connection.ToString("D"));
                return cmd.ExecuteScalar() is long position && position == expected.Position;
            }, "automatic capture").WaitAsync(ct);
        }, dir);
        Assert.IsNull(new SqliteNativeIngressStore(path).ReadRoute(scope)!.Value.Connection);
        using var check = StorageDatabase.OpenReadOnly(path);
        Assert.AreEqual(1L, StorageDatabase.Scalar(check, "SELECT count(*) FROM native_patches"));
    }
}
