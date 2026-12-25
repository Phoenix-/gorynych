using System.Collections.Concurrent;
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
    public async Task NativeFeedDeliversOnlyToAttachedObserverWithoutLegacyExpansion()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "native-feed", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var id = (string)opened!["sessionId"]!;
        var feed = service.Feed(id);
        var target = feed.Clients().Single();
        await using var other = await ConnectAsync(service, 2, ct);
        await other.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = id }, ct);
        var before = feed.Journal.LastPosition;
        var terminal = JsonNode.Parse("""{"sessionUpdate":"terminal_output_chunk","terminalId":"t","data":"//4A"}""")!.AsObject();
        Assert.IsFalse(await feed.SendNativeV2Async(target, new("unknown", id, terminal), ct));
        Assert.IsFalse(await feed.SendNativeV2Async(target, new(id, "other-root", terminal), ct));
        Task<bool> Send(string json, bool history = false) => feed.SendNativeV2Async(target,
            new(id, null, JsonNode.Parse(json)!.AsObject()) { History = history }, ct);
        Assert.IsTrue(await Send("""{"sessionUpdate":"terminal_update","terminalId":"t"}""", true));
        Assert.IsTrue(await feed.SendNativeV2Async(target, new(id, null, terminal) { History = true }, ct));
        Assert.IsTrue(await Send("""{"sessionUpdate":"state_update","state":"running"}""", true));
        Assert.IsTrue(await Send("""{"sessionUpdate":"plan_removed","planId":"discard"}""", true));
        Assert.IsTrue(await Send("""{"sessionUpdate":"replay_complete"}"""));
        Assert.IsTrue(await Send("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}"""));
        Assert.IsTrue(await Send("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}],"_meta":{"provider/hint":"changed"}}"""));
        Assert.IsTrue(await Send("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"tool","content":{"type":"session","sessionId":"unseen"}}"""));
        Assert.IsTrue(await Send("""{"sessionUpdate":"compaction_summary_chunk","compactionId":"c","content":{"type":"text","text":"done"}}"""));
        await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["compactionId"] == "c"), "native tail").WaitAsync(ct);
        var rows = client.Rows.ToArray();
        Assert.IsTrue(JsonNode.DeepEquals(terminal, rows.Single(r => r["data"] is not null)));
        Assert.IsFalse(rows.Any(r => (string?)r["state"] == "running" || (string?)r["toolCallId"] == "tool"));
        var removed = Array.FindIndex(rows, r => (string?)r["sessionUpdate"] == "plan_removed");
        var boundary = Array.FindIndex(rows, r => (string?)r["sessionUpdate"] == "replay_complete");
        var live = Array.FindIndex(rows, r => (string?)r["background"]?[0]?["terminalId"] == "t");
        Assert.IsTrue(removed >= 0 && removed < boundary && boundary < live);
        Assert.IsTrue(rows.Skip(live + 1).Any(r => (string?)r["_meta"]?["provider/hint"] == "changed"));
        Assert.AreEqual(before, feed.Journal.LastPosition);
        Assert.IsFalse(other.Rows.Any(row => row["terminalId"] is not null || row["compactionId"] is not null));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeHostSamplesAgreeWithLiveAndResumedBackground(bool replay)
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
        var samples = new ConcurrentQueue<NativeHostSample>();
        var shadow = new NativeHostShadow();
        var adapter = new V2Upstream(agent, shadow: shadow);
        var hosts = new InProcessHosts(_ => adapter) { Shadow = shadow };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "runtime-test", AcpV2 = true,
            ObserveNative = samples.Enqueue,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var first = await ConnectAsync(service, 2, ct);
        await first.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var produced = new List<JsonNode>();
        Task Emit(string json)
        {
            produced.Add(JsonNode.Parse(json)!);
            return agent.Current!.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        }
        await Emit("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        await Emit("""{"sessionUpdate":"plan_removed","_meta":{"provider/hint":null,"provider/blocks":["a","b"]}}""");
        foreach (var id in new[] { "one", "two" })
        {
            await Emit($$"""{"sessionUpdate":"terminal_update","terminalId":"{{id}}"}""");
            await Emit($$"""{"sessionUpdate":"tool_call_update","toolCallId":"{{id}}","title":"Run","status":"completed","content":[{"type":"terminal","terminalId":"{{id}}"}]}""");
        }
        await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"terminal","terminalId":"one"},{"type":"terminal","terminalId":"two"}]}""");
        static bool Both(JsonObject row) => (string?)row["state"] == "idle" && row["background"] is JsonArray { Count: 2 };
        await LinkHarness.Until(() => first.Rows.Any(Both), "idle retains both terminals").WaitAsync(ct);

        await using var next = await ConnectAsync(service, 2, ct);
        var open = new JsonObject { ["sessionId"] = Session };
        if (replay) open["replayFrom"] = new JsonObject { ["type"] = "start" };
        await next.Rpc.SendRequestAsync("session/resume", open, ct);
        Assert.AreEqual(replay, next.Rows.Any(row => (string?)row["sessionUpdate"] == "replay_complete"));
        foreach (var client in new[] { first, next })
        {
            var rows = client.Rows.ToArray();
            var index = Array.FindIndex(rows, Both);
            Assert.IsTrue(index >= 0);
            foreach (var id in new[] { "one", "two" })
            {
                Assert.IsTrue(rows[index]["background"]!.AsArray().Any(item => (string?)item?["terminalId"] == id));
                Assert.IsTrue(rows.Take(index).Any(row => (string?)row["sessionUpdate"] == "terminal_update" &&
                    (string?)row["terminalId"] == id));
            }
        }
        await Emit("""{"sessionUpdate":"terminal_update","terminalId":"one","exitStatus":{"exitCode":0}}""");
        await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"two"}]}""");
        foreach (var client in new[] { first, next })
        {
            static bool Remaining(JsonObject row) => row["background"] is JsonArray { Count: 1 } work &&
                (string?)work[0]?["terminalId"] == "two";
            await LinkHarness.Until(() => client.Rows.Any(Remaining), "one terminal remains").WaitAsync(ct);
            Assert.IsTrue(client.Rows.TakeWhile(row => !Remaining(row)).Any(row =>
                (string?)row["terminalId"] == "one" && (int?)row["exitStatus"]?["exitCode"] == 0));
        }
        await Emit("""{"sessionUpdate":"terminal_update","terminalId":"two","exitStatus":{"exitCode":0}}""");
        await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        foreach (var client in new[] { first, next })
            await LinkHarness.Until(() => client.Rows.Last(row => row["state"] is not null)["background"] is JsonArray { Count: 0 },
                "the last terminal exited").WaitAsync(ct);

        // Compare semantic background transitions against the native branch.
        // Legacy projection may publish extra foreground-only snapshots.
        static string[] Transitions(IEnumerable<JsonObject> rows)
        {
            var states = new List<string>();
            foreach (var row in rows.Where(row => row["background"] is JsonArray))
            {
                var ids = string.Join(",", row["background"]!.AsArray().Select(item => (string?)item?["terminalId"]));
                if (states.LastOrDefault() != ids) states.Add(ids);
            }
            return states.ToArray();
        }
        await LinkHarness.Until(() => samples.Count >= produced.Count, "host delivered native observations").WaitAsync(ct);
        var captured = samples.ToArray();
        Assert.AreEqual(1, captured.Select(s => (s.Host, s.Attachment)).Distinct().Count());
        Assert.IsTrue(captured.All(s => s.Adapter == name && s.Observation.SessionId == Session && !s.Observation.History));
        CollectionAssert.AreEqual(Enumerable.Range(1, produced.Count).Select(i => (long)i).ToArray(), captured.Select(s => s.Sequence).ToArray());
        for (var i = 0; i < produced.Count; i++)
            Assert.IsTrue(JsonNode.DeepEquals(produced[i], captured[i].Observation.Update), $"Patch {i} changed crossing the host");
        foreach (var client in new[] { first, next })
            Assert.IsFalse(client.Rows.Any(row => row.ToJsonString().Contains(NativeHostShadow.Key, StringComparison.Ordinal)));
        Assert.IsFalse(service.Feed(Session).Journal.ReadModel().Any(row =>
            row.ToJsonString().Contains(NativeHostShadow.Key, StringComparison.Ordinal)));
        var nativeView = captured.Select(s => V2ClientProjection.Update(s.Observation, false)).OfType<JsonObject>().ToArray();
        CollectionAssert.AreEqual(new[] { "", "one,two", "two", "" }, Transitions(nativeView));
        CollectionAssert.AreEqual(Transitions(nativeView), Transitions(first.Rows));
        CollectionAssert.AreEqual(Transitions(nativeView).Skip(1).ToArray(), Transitions(next.Rows));
    }

    [TestMethod]
    public async Task NativeReadReplacementHostKeepsResumedHistorySeparateFromDurableBase()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var data = TestDirs.New();
        var path = Path.Combine(TestDirs.New(), "ingress.db");
        var scope = new NativeScope("claude-acp", Session);
        const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        const string message = """{"sessionUpdate":"agent_message","messageId":"new-id","content":[{"type":"text","text":"same"}]}""";
        var resumes = 0;
        NativeIngress.Cursor? original = null;
        Guid? priorToken = null;
        foreach (bool replacement in new[] { false, true })
        {
            var ingress = new NativeIngress(8, 8192);
            var agent = new ScriptedAdapter(scope.Adapter, async (transport, req, _) =>
            {
                Task Emit(string json) => transport.Rpc.SendNotificationAsync("session/update",
                    new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
                if (req.Method == "initialize")
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                if (!replacement && req.Method == "session/new")
                {
                    await Emit(idle);
                    return new JsonObject { ["sessionId"] = Session };
                }
                if (replacement && req.Method == "session/resume")
                {
                    Interlocked.Increment(ref resumes);
                    Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                    await Emit(message);
                    await Emit("""{"sessionUpdate":"replay_complete"}""");
                    await Emit(idle);
                    return new JsonObject();
                }
                throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            });
            var adapter = new V2Upstream(agent, ingress: ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            var store = new SqliteNativeIngressStore(path);
            try
            {
                await using var service = HostTests.Next(data, hosts, null, adapter);
                if (replacement) await service.SweepDraftsAsync();
                await using var client = await TestClient.ConnectAsync(service, "test");
                if (!replacement)
                {
                    await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                        new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                            Meta = new JsonObject { [GorynychProtocol.MetaAgent] = scope.Adapter } });
                    // This fixture injects the old turn directly into ingress, bypassing
                    // normal prompt promotion. A durable session must survive draft cleanup
                    // whether the first client disconnects before shutdown or afterwards.
                    Assert.IsNotNull(service.Store.Update(Session, scope.Adapter, r => r.Draft = false, durable: true));
                    ingress.Append(new(Session, null, JsonNode.Parse(message.Replace("new-id", "old-id"))!.AsObject()));
                    for (int i = 0; i < 10; i++) ingress.Append(new(Session, null, JsonNode.Parse(idle)!.AsObject()));
                }
                else
                {
                    await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                    {
                        ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = scope.Adapter }
                    }, ct);
                }
                var host = service.Agent(scope.Adapter);
                await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Session, store, priorToken, ct);
                Assert.IsNotNull(writer);
                if (!replacement)
                {
                    Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct, install: store.InstallBase));
                    original = store.ReadCheckpoint(scope);
                    Assert.IsNotNull(original);
                }
                else
                {
                    Assert.AreEqual(1, resumes);
                    Assert.AreNotEqual(original!.Value.Connection, ingress.ConnectionId);
                    Assert.AreEqual(NativeIngress.ResumeCoverage.RootProjection, ingress.InspectResume(Session));
                    var replay = ingress.ReadReplay(Session)!;
                    Assert.AreEqual("new-id", (string?)replay.History.Single().Update["messageId"]);
                    Assert.AreEqual(NativeCommitResult.Gap, await writer.ReceiveAsync(ct, install: (_, _, _, _, _) =>
                        throw new InvalidOperationException("cannot install resumed history")));
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var run = writer.RunAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), stop.Token);
                    await LinkHarness.Until(() => store.ReadTailEnd(scope, replay.End) == replay.End.Position + 1,
                        "replacement diagnostic tail").WaitAsync(ct);
                    stop.Cancel();
                    Assert.AreEqual(AgentHost.NativeWriter.Stop.Cancelled, await run.WaitAsync(ct));
                    var view = new SqliteNativeIngressStore(path).ReadView(scope)!;
                    Assert.AreEqual(original, view.Checkpoint);
                    Assert.IsEmpty(view.Tail);
                    Assert.AreEqual("old-id", (string?)view.Base!.Rows[0].Update["messageId"]);
                }
            }
            finally { hosts.BreakAll(); }
            priorToken = store.ReadRoute(scope)!.Value.Token;
        }
    }

    [TestMethod]
    public async Task FullResumeCannotAppendHistoryToExistingNativeCheckpoint()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string name = "claude-acp";
        const string message = """{"sessionUpdate":"agent_message","messageId":"m","content":[{"type":"text","text":"old"}]}""";
        var agent = new ScriptedAdapter(name, async (transport, req, _) =>
        {
            Task Emit(string json) => transport.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new":
                    await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                    return new JsonObject { ["sessionId"] = Session };
                case "session/resume":
                    Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                    await Emit(message);
                    await Emit("""{"sessionUpdate":"replay_complete"}""");
                    await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                    return new JsonObject();
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var ingress = new NativeIngress(32, 8192);
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = HostTests.Next(TestDirs.New(), hosts, null, adapter);
        await using var client = await TestClient.ConnectAsync(service, "test");
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
        var host = service.Agent(name);
        var path = Path.Combine(TestDirs.New(), "ingress.db");
        var store = new SqliteNativeIngressStore(path);
        await agent.Current!.Rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(message) });
        await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 2, "original message").WaitAsync(ct);
        var createdCut = ingress.Capture(Session);
        Assert.IsNotNull(createdCut);
        Assert.HasCount(2, createdCut.Rows);
        Assert.AreEqual(NativeCommitResult.Committed, await NativeHostRead.ReceiveAsync(host, Session, store, ct));
        var before = store.ReadCheckpoint(new(name, Session));
        Assert.IsNotNull(before);
        await host.RouteOf(Session)!.Rpc.SendRequestAsync("session/load", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }, ct);
        Assert.IsNull(ingress.Capture(Session));
        var replay = ingress.ReadReplay(Session);
        Assert.IsNotNull(replay);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(message), replay.History.Single().Update));
        var tail = await NativeHostRead.ReadAsync(host, Session, replay.End, ct);
        Assert.IsNotNull(tail);
        Assert.AreEqual("idle", (string?)tail.Updates.Single().Update["state"]);
        Assert.AreEqual(NativeCommitResult.Gap, await NativeHostRead.ReceiveAsync(host, Session, store, ct));
        var scope = new NativeScope(name, Session);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Session, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.AreEqual(NativeIngress.ResumeCoverage.RootProjection, ingress.InspectResume(Session));
        Assert.AreEqual(NativeCommitResult.Gap, await writer.ReceiveAsync(ct, install: (_, _, _, _, _) =>
            throw new InvalidOperationException("resume cannot authorize base installation")));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = writer.RunAsync(TimeSpan.FromMilliseconds(15), TimeSpan.FromSeconds(5), stop.Token);
        await LinkHarness.Until(() => store.ReadTailEnd(scope, replay.End) == tail.Next.Position,
            "first observed suffix").WaitAsync(ct);
        await host.RouteOf(Session)!.Rpc.SendRequestAsync("session/load", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }, ct);
        var second = ingress.ReadReplay(Session);
        Assert.IsNotNull(second);
        Assert.AreNotEqual(replay.End, second.End);
        await LinkHarness.Until(() => store.ReadTailEnd(scope, second.End) == second.End.Position + 1,
            "second observed suffix").WaitAsync(ct);
        stop.Cancel();
        Assert.AreEqual(AgentHost.NativeWriter.Stop.Cancelled, await run.WaitAsync(ct));
        Assert.AreEqual(before, new SqliteNativeIngressStore(path).ReadCheckpoint(scope));
        using var db = StorageDatabase.Open(path);
        Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT count(DISTINCT resume_position) FROM native_diagnostic_tail"));
        Assert.AreEqual(2L, StorageDatabase.Scalar(db, """
            SELECT count(*) FROM native_diagnostic_tail t, json_each(t.rows_json) r
            WHERE t.incomplete=1 AND json_extract(r.value,'$.update.state')='idle'
            """));
        Assert.AreEqual(0L, StorageDatabase.Scalar(db, """
            SELECT count(*) FROM native_diagnostic_tail t, json_each(t.rows_json) r
            WHERE json_extract(r.value,'$.history')=1
            """));
        Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
    }

    sealed class CheckpointStore(NativeScope scope, string hostId) : INativeIngressStore
    {
        readonly object gate = new();
        internal NativeIngress.Cursor? Saved;
        internal readonly List<NativeSessionUpdate> Rows = [];
        internal bool FailBefore, FailAfter;
        internal Barrier? ConcurrentReads;

        public NativeIngress.Cursor? ReadCheckpoint(NativeScope key)
        {
            Assert.AreEqual(scope, key);
            NativeIngress.Cursor? snapshot;
            lock (gate) snapshot = Saved;
            if (ConcurrentReads is { } barrier)
                Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
            return snapshot;
        }

        public NativeCommitResult TryCommit(NativeScope key, NativeIngress.Cursor? expected,
            NativeIngress.Batch batch, string source)
        {
            Assert.AreEqual(scope, key);
            Assert.AreEqual(hostId, source);
            Assert.IsFalse(batch.Gap);
            lock (gate)
            {
                if (FailBefore) throw new IOException("before commit");
                if (Saved != expected) return NativeCommitResult.Conflict;
                if (expected == batch.Next)
                {
                    Assert.IsEmpty(batch.Updates);
                    return NativeCommitResult.Unchanged;
                }
                Rows.AddRange(batch.Updates);
                Saved = batch.Next;
                if (FailAfter) throw new IOException("reply lost");
                return NativeCommitResult.Committed;
            }
        }
    }

    [TestMethod]
    public async Task NativeReadRetriesAfterConductorRestartWithoutShadow()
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
        Task<NativeIngress.Batch?> Pull(NativeIngress.Cursor? after) =>
            NativeHostRead.ReadAsync(service.Agent(name), Session, after, ct);
        try
        {
            await using var client = await TestClient.ConnectAsync(service, "test");
            var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                    Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
            Assert.AreEqual(Session, created.SessionId);
            var baseline = await Pull(null);
            Assert.IsNotNull(baseline);
            Assert.IsFalse(baseline.Gap);
            const string patch = """{"sessionUpdate":"plan_removed","_meta":{"provider/null":null}}""";
            await Emit(patch);
            await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 1, "native patch").WaitAsync(ct);
            var lost = await Pull(baseline.Next);
            Assert.IsNotNull(lost);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(patch), lost.Updates.Single().Update));
            // A second independent reader persists its checkpoint before the conductor restart.
            var dbPath = Path.Combine(TestDirs.New(), "ingress.db");
            var durable = new SqliteNativeIngressStore(dbPath);
            var scope = new NativeScope(name, Session);
            var initialLink = service.Agent(name).RouteOf(Session)!;
            Assert.AreEqual(ingress.ConnectionId, initialLink.NativeConnectionId);
            await using var first = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, durable, null, ct);
            Assert.IsNotNull(first);
            var original = durable.ReadRoute(scope)!.Value;
            var previousWriter = durable.Bind(scope, original.Token);
            Assert.AreEqual(NativeCommitResult.Committed, await first.ReceiveAsync(ct));
            Assert.AreEqual(lost.Next, durable.ReadCheckpoint(scope));
            var store = new CheckpointStore(new(name, Session), service.Agent(name).RouteOf(Session)!.HostId!);
            Task<NativeCommitResult?> Receive() => NativeHostRead.ReceiveAsync(service.Agent(name), Session, store, ct);
            store.FailBefore = true;
            await Assert.ThrowsExactlyAsync<IOException>(() => Receive());
            Assert.IsNull(store.Saved);
            Assert.IsEmpty(store.Rows);
            store.FailBefore = false;
            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts);
            await Emit("""{"sessionUpdate":"future","blocks":[null,1]}""");
            await LinkHarness.Until(() => ingress.Read(Session).Updates.Count == 2, "offline patch").WaitAsync(ct);
            service = HostTests.Next(data, hosts, null, adapter);
            await LinkHarness.Until(() => service.Agent(name).IsLive(Session), "reattach").WaitAsync(ct);
            var retry = await Pull(baseline.Next);
            Assert.IsNotNull(retry);
            Assert.IsFalse(retry.Gap);
            Assert.HasCount(2, retry.Updates);
            Assert.IsTrue(JsonNode.DeepEquals(lost.Updates.Single().Update, retry.Updates[0].Update));
            Assert.AreEqual("future", (string?)retry.Updates[1].Update["sessionUpdate"]);
            Assert.IsEmpty((await Pull(retry.Next))!.Updates);
            Assert.IsNull(await NativeHostRead.ReadAsync(service.Agent(name), "other", null, ct));
            durable = new SqliteNativeIngressStore(dbPath);
            var reattached = service.Agent(name).RouteOf(Session)!;
            Assert.AreNotSame(initialLink, reattached);
            Assert.AreEqual(initialLink.NativeConnectionId, reattached.NativeConnectionId);
            await first.Completion.WaitAsync(ct);
            var revoked = durable.ReadRoute(scope)!.Value;
            Assert.IsNull(revoked.Connection);
            await using var next = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, durable, revoked.Token, ct);
            Assert.IsNotNull(next);
            var current = durable.ReadRoute(scope)!.Value;
            Assert.AreEqual(original.Connection, current.Connection);
            Assert.AreEqual(NativeCommitResult.Conflict, await NativeHostRead.ReceiveAsync(service.Agent(name), Session, previousWriter, ct));
            Assert.AreEqual(lost.Next, durable.ReadCheckpoint(scope));
            var writer = durable.Bind(scope, current.Token);
            Assert.AreEqual(NativeCommitResult.Committed, await next.ReceiveAsync(ct));
            Assert.AreEqual(retry.Next, durable.ReadCheckpoint(new(name, Session)));
            Assert.AreEqual(NativeCommitResult.Unchanged, await NativeHostRead.ReceiveAsync(service.Agent(name), Session, writer, ct));
            using (var db = StorageDatabase.Open(dbPath))
            {
                Assert.AreEqual(2L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
                Assert.IsTrue(JsonNode.DeepEquals(retry.Updates[1].Update, JsonNode.Parse(
                    (string)StorageDatabase.Scalar(db, "SELECT patch FROM native_patches ORDER BY next_position DESC LIMIT 1")!)));
            }
            store.FailAfter = true;
            await Assert.ThrowsExactlyAsync<IOException>(() => Receive());
            store.FailAfter = false;
            Assert.AreEqual(retry.Next, store.Saved);
            Assert.HasCount(2, store.Rows);
            await Emit(patch);
            await LinkHarness.Until(() => ingress.Read(Session, retry.Next).Updates.Count == 1, "longer tail").WaitAsync(ct);
            using var barrier = new Barrier(2);
            store.ConcurrentReads = barrier;
            var results = await Task.WhenAll(Task.Run(Receive, ct), Task.Run(Receive, ct));
            store.ConcurrentReads = null;
            Assert.HasCount(1, results.Where(r => r == NativeCommitResult.Committed));
            Assert.HasCount(1, results.Where(r => r == NativeCommitResult.Conflict));
            Assert.AreEqual(NativeCommitResult.Unchanged, await Receive());
            Assert.HasCount(3, store.Rows);
            var prior = store.Saved!.Value;
            ingress.Append(new("other", null, new() { ["sessionUpdate"] = "future" }));
            Assert.AreEqual(NativeCommitResult.Committed, await Receive());
            Assert.HasCount(3, store.Rows);
            Assert.AreEqual(prior.Position + 1, store.Saved!.Value.Position);
            var committed = store.Saved.Value;
            store.Saved = committed with { Connection = Guid.NewGuid() };
            Assert.AreEqual(NativeCommitResult.Gap, await Receive());
            Assert.AreNotEqual(committed, store.Saved);
            store.Saved = committed;
            for (var i = 0; i < 5; i++) await Emit(patch);
            await LinkHarness.Until(() => ingress.Read(Session, committed).Gap, "eviction").WaitAsync(ct);
            Assert.AreEqual(NativeCommitResult.Gap, await Receive());
            Assert.AreEqual(committed, store.Saved);
            Assert.HasCount(3, store.Rows);
            var gap = await Pull(retry.Next);
            Assert.IsNotNull(gap);
            Assert.IsTrue(gap.Gap);
            Assert.IsEmpty(gap.Updates);

            // A readable suffix after the reported high-water mark cannot repair the missing prefix.
            Assert.AreEqual(NativeCommitResult.Gap, await NativeHostRead.ReceiveAsync(service.Agent(name), Session, writer, ct));
            await Emit("""{"sessionUpdate":"future","tail":true}""");
            await LinkHarness.Until(() => ingress.Read(Session, gap.Next).Updates.Any(
                r => (bool?)r.Update["tail"] == true), "post-gap tail").WaitAsync(ct);
            var suffix = await Pull(gap.Next);
            Assert.IsNotNull(suffix);
            Assert.IsFalse(suffix.Gap);
            Assert.IsTrue((bool?)suffix.Updates.Last().Update["tail"] == true);
            durable = new SqliteNativeIngressStore(dbPath);
            writer = durable.Bind(scope, current.Token);
            Assert.AreEqual(NativeCommitResult.Gap, await NativeHostRead.ReceiveAsync(service.Agent(name), Session, writer, ct));
            Assert.AreEqual(retry.Next, durable.ReadCheckpoint(new(name, Session)));
            using (var check = StorageDatabase.OpenReadOnly(dbPath))
                Assert.AreEqual(2L, StorageDatabase.Scalar(check, "SELECT count(*) FROM native_patches"));
            Assert.AreEqual(1, hosts.Launches);
        }
        finally { await service.DisposeAsync(); hosts.BreakAll(); }
    }

    [TestMethod]
    public async Task KeyedInsertOnlyKeepsDistinctIntentAndNeverFallsBackToPrompt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var attempts = 0;
        var prompts = 0;
        var refuse = true;
        var agent = new ScriptedAdapter("a", (_, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize": return Task.FromResult(ScriptedAgent.Init(steering: true));
                case "session/new": return Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = Session });
                case "session/prompt": Interlocked.Increment(ref prompts); break;
                case GorynychProtocol.MethodSteering:
                    Assert.AreEqual("promptRequired", (string?)req.Params?["_meta"]?["steering"]?["idleBehavior"]);
                    Interlocked.Increment(ref attempts);
                    return Task.FromResult<JsonNode?>(refuse ? AcpSteering.PromptRequiredResult() : AcpSteering.Result(AcpSteering.Injected));
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        var dir = TestDirs.New();
        Task<Conductor.InsertResult> Submit(Conductor runtime, string key) =>
            runtime.SubmitInsertOnlyAsync(Session, [new TextContent { Text = "same" }], key, ct);
        string acceptedId;
        await using (var service = TestDirs.Conductor(dir, agent))
        {
            await using var caller = await TestClient.ConnectAsync(service);
            await caller.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            service.Store.Update(Session, "a", row => row.Draft = false);
            var feed = service.Feed(Session);
            using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                await feed.ForwardGate.WaitAsync(ct);
                try
                {
                    var waiting = service.SubmitInsertOnlyAsync(Session,
                        [new TextContent { Text = "same" }], "first", cancelled.Token);
                    await LinkHarness.Until(() => feed.HasSteeringInFlight, "steer waiting for admission").WaitAsync(ct);
                    cancelled.Cancel();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
                }
                finally { feed.ForwardGate.Release(); }
            }
            await Assert.ThrowsAsync<JsonRpcException>(() => service.SubmitInsertOnlyAsync(Session,
                [new ImageContent { Data = "AA==", MimeType = "image/png" }], "first", ct));
            Assert.AreEqual(0, attempts);
            Assert.AreEqual(Conductor.InsertOutcome.PromptRequired, (await Submit(service, "first")).Outcome);
            refuse = false;
            var first = await Submit(service, "first");
            Assert.AreEqual(Conductor.InsertOutcome.Injected, first.Outcome);
            Assert.IsNull(first.Dispatch, "no client execution was forwarded");
            acceptedId = first.MessageId;
            var second = await Submit(service, "second");
            Assert.AreEqual(Conductor.InsertOutcome.Injected, second.Outcome);
            Assert.AreNotEqual(first.MessageId, second.MessageId);
            Assert.AreEqual(3, attempts);
        }
        await using var restarted = TestDirs.Conductor(dir, agent);
        var retry = await Submit(restarted, "first");
        Assert.AreEqual(Conductor.InsertOutcome.Injected, retry.Outcome);
        Assert.AreEqual(acceptedId, retry.MessageId);
        Assert.IsNull(retry.Dispatch);
        Assert.AreEqual(3, attempts);
        Assert.AreEqual(0, prompts);
    }

    // The producer observes the insertion before the host disappears. Neither a tool
    // completion nor an echo proves acceptance to the next observer.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task KeyedSteerDuringOpenToolDoesNotRedispatchAfterHostChange(bool writeV2, bool acknowledged)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string name = "claude-acp";
        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var insertions = 0;
        const string tool = """{"sessionUpdate":"tool_call_update","toolCallId":"open","title":"Work","status":"in_progress"}""";
        static Task Emit(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true}}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/resume":
                    if (req.Params?["replayFrom"] is not null)
                    {
                        await Emit(transport.Rpc, tool);
                        await Emit(transport.Rpc, """{"sessionUpdate":"replay_complete"}""");
                    }
                    await Emit(transport.Rpc, """{"sessionUpdate":"state_update","state":"idle"}""");
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    Interlocked.Increment(ref executions);
                    return new JsonObject { ["messageId"] = "unexpected" };
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref insertions);
                    inserted.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return AcpSteering.Result(AcpSteering.Injected);
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "runtime-test", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token, WriteV2JournalRecords = writeV2,
        }, [adapter]);
        hosts.Service = service;
        await using var caller = await TestClient.ConnectAsync(service);
        var cwd = Path.GetTempPath();
        await caller.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = cwd, ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name },
        }, ct);
        var native = agent.Current!.Rpc;
        Interlocked.Increment(ref executions);
        await Emit(native, """{"sessionUpdate":"state_update","state":"running"}""");
        await Emit(native, tool);
        var feed = service.Feed(Session);
        await LinkHarness.Until(() => feed.Journal.ReadModel().Any(row =>
            (string?)row["toolCallId"] == "open"), "the active tool reached the conductor").WaitAsync(ct);

        Task<Conductor.InsertResult> Submit() => service.SubmitInsertOnlyAsync(Session,
            [new TextContent { Text = "adjust" }], "runtime-attempt", ct);
        var steer = Submit();
        Conductor.InsertResult first;
        try
        {
            await Task.WhenAny(inserted.Task, steer).WaitAsync(ct);
            if (!inserted.Task.IsCompleted) Assert.Fail($"Unexpected early outcome: {(await steer).Outcome}");
            await inserted.Task.WaitAsync(ct);
            var concurrent = await Submit();
            Assert.AreEqual(Conductor.InsertOutcome.Uncertain, concurrent.Outcome);
            if (acknowledged)
            {
                release.TrySetResult();
                await steer;
            }
            await hosts.KillAsync(name);
            first = await steer;
            Assert.AreEqual(acknowledged ? Conductor.InsertOutcome.Injected : Conductor.InsertOutcome.Uncertain, first.Outcome);
            Assert.AreEqual(concurrent.MessageId, first.MessageId);
        }
        finally { release.TrySetResult(); }

        // Progressive open can serve the cached transcript before a replacement
        // route exists. Require real host replacement before exercising retry.
        var record = service.Store.Get(Session)!;
        await LinkHarness.Until(() => service.HostOf(record).RouteOf(Session) is null ||
            agent.Current?.Rpc != native, "old host route retired").WaitAsync(ct);
        await service.EnsureLiveAsync(record, ct);
        Assert.AreNotSame(native, agent.Current!.Rpc);
        await using var observer = await ConnectAsync(service, 2, ct);
        await observer.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = cwd, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        Assert.HasCount(1, observer.Rows.Where(row => (string?)row["sessionUpdate"] == "replay_complete"));
        Assert.IsTrue(observer.Rows.Any(row => (string?)row["toolCallId"] == "open"));
        Assert.AreEqual(1, insertions);
        Assert.AreEqual(1, executions);
        var retry = await Submit();
        Assert.AreEqual(first.Outcome, retry.Outcome);
        Assert.AreEqual(first.MessageId, retry.MessageId);
        Assert.AreEqual(1, insertions);
        Assert.AreEqual(1, executions);
    }
}
