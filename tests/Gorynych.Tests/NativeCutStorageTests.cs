using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Microsoft.Data.Sqlite;

namespace Gorynych.Tests;

// Storage experiment only. A single test producer owns the complete state of a
// root and one child. No real adapter is assumed to provide this guarantee.
[TestClass]
public sealed class NativeCutStorageTests
{
    static readonly NativeScope Scope = new("test", "root");
    sealed record Cut(Guid Attachment, NativeIngress.Cursor At, string State);

    sealed class Producer
    {
        public readonly NativeIngress Stream = new(2, 4096);
        readonly JsonObject state = new() { ["root"] = "", ["child"] = "" };

        public void Add(string session, string text)
        {
            state[session] = (string)state[session]! + text;
            Stream.Append(new(session, session == "root" ? null : "root", new()
            {
                ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = session,
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
            }));
        }

        // Calls to Add and Capture are serialized by the test. The gap high-water
        // mark is usable here only because the producer has an independent fold.
        public Cut Capture(Guid attachment) =>
            new(attachment, Stream.Read(Scope.Root).Next, state.ToJsonString());
    }

    sealed class Lab
    {
        public readonly string Path = System.IO.Path.Combine(TestDirs.New(), "ingress.db");
        public readonly SqliteNativeIngressStore Store;

        public Lab()
        {
            Store = new(Path);
            using var db = StorageDatabase.Open(Path);
            StorageDatabase.Execute(db, """
                CREATE TABLE test_base(adapter TEXT, root TEXT, connection TEXT, position INTEGER, state TEXT,
                    PRIMARY KEY(adapter,root));
                """);
        }

        // A simulated route authority. Production would need to fence route
        // changes against this write, including a reattach on the same connection.
        public Guid Attach(Producer producer) => Attach(producer.Stream);

        public Guid Attach(NativeIngress stream)
        {
            var change = new NativeRouteChange(Scope, Store.ReadRoute(Scope)?.Token,
                stream.Read("root").Next.Connection);
            Assert.AreEqual(NativeCommitResult.Committed, Store.ChangeRoute(change));
            Writer = Store.Bind(Scope, change.Token);
            return change.Token;
        }

        public INativeIngressStore Writer { get; private set; } = null!;

        public NativeCommitResult Install(NativeIngress.Cursor? expected, Cut cut, string hostId = "test-host")
        {
            if (cut.At.Root != Scope.Root || cut.At.Position < 0 || cut.At.Connection == Guid.Empty)
                throw new ArgumentException("Wrong cut");
            using var db = StorageDatabase.Open(Path);
            using var tx = db.BeginTransaction(deferred: false);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$c", cut.At.Connection.ToString("D"));
            cmd.Parameters.AddWithValue("$p", cut.At.Position);
            cmd.Parameters.AddWithValue("$state", cut.State);
            cmd.Parameters.AddWithValue("$host", hostId);

            if (!SqliteNativeIngressStore.MayWrite(db, tx, Scope, cut.Attachment, cut.At.Connection))
                return NativeCommitResult.Conflict;

            cmd.CommandText = """
                SELECT state FROM test_base WHERE adapter='test' AND root='root'
                    AND connection=$c AND position=$p
                """;
            if (cmd.ExecuteScalar() is string previous)
                return previous == cut.State ? NativeCommitResult.Unchanged : NativeCommitResult.Conflict;

            NativeIngress.Cursor? actual = null;
            cmd.CommandText = "SELECT connection,position FROM native_checkpoints WHERE adapter='test' AND root='root'";
            using (var row = cmd.ExecuteReader())
                if (row.Read()) actual = new(Guid.Parse(row.GetString(0)), Scope.Root, row.GetInt64(1));
            if (actual != expected || actual is { } cursor &&
                cursor.Connection == cut.At.Connection && cursor.Position > cut.At.Position)
                return NativeCommitResult.Conflict;

            // Only temporary data. Removing the prior tail here is a test of
            // atomic replacement, not a production retention policy.
            cmd.CommandText = """
                INSERT OR REPLACE INTO test_base VALUES('test','root',$c,$p,$state);
                DELETE FROM native_patches WHERE adapter='test' AND root='root';
                INSERT OR REPLACE INTO native_checkpoints VALUES('test','root',$c,$p,$host);
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
            return NativeCommitResult.Committed;
        }

        public string Rebuild()
        {
            using var db = StorageDatabase.OpenReadOnly(Path);
            using var tx = db.BeginTransaction(deferred: true);
            var state = JsonNode.Parse((string)StorageDatabase.Scalar(db,
                "SELECT state FROM test_base WHERE adapter='test' AND root='root'", tx)!)!.AsObject();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT session_id,patch FROM native_patches WHERE adapter='test' AND root='root'
                ORDER BY next_position,ordinal
                """;
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                var id = rows.GetString(0);
                var patch = JsonNode.Parse(rows.GetString(1))!;
                state[id] = (string)state[id]! + (string)patch["content"]!["text"]!;
            }
            return state.ToJsonString();
        }
    }

    [TestMethod]
    public async Task NativeReadRecoversMonitorAcrossHostLinkAndReopensAtExactTail()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter(Scope.Adapter, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Scope.Root },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var ingress = new NativeIngress(6, 8192);
        var adapter = new ClientV2FaceTests.V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var data = TestDirs.New();
        var service = HostTests.Next(data, hosts, null, adapter);
        try
        {
            await using var client = await TestClient.ConnectAsync(service, "test");
            await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [],
                    Meta = new JsonObject { [GorynychProtocol.MetaAgent] = Scope.Adapter } });
            var host = service.Agent(Scope.Adapter);
            var path = Path.Combine(TestDirs.New(), "ingress.db");
            var store = new SqliteNativeIngressStore(path);
            await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Scope.Root, store, null, ct);
            Assert.IsNotNull(writer);
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            // A different root can overflow the window without losing our history.
            for (int i = 0; i < 10; i++)
                ingress.Append(new("other", null, new() { ["sessionUpdate"] = "plan_removed" }));
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct,
                install: (_, _, _, _, _) => throw new InvalidOperationException("unrelated eviction")));
            var before = store.ReadCheckpoint(Scope);
            void Add(string json) => ingress.Append(new(Scope.Root, null, JsonNode.Parse(json)!.AsObject()));
            Add("""{"sessionUpdate":"tool_call_update","toolCallId":"a","title":"Monitor","status":"in_progress"}""");
            Add("""{"sessionUpdate":"subagent_update","sessionId":"child"}""");
            var interval = Guid.NewGuid();
            ingress.Append(new("child", Scope.Root, JsonNode.Parse(
                """{"sessionUpdate":"state_update","state":"idle","background":[]}""")!.AsObject())
                { ForegroundInterval = interval });
            const string work = """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"tool_call","toolCallId":"a"}]}""";
            for (int i = 0; i < 8; i++) Add(work);
            Assert.AreEqual(NativeCommitResult.Gap, await writer.ReceiveAsync(ct));
            Assert.AreEqual(before, store.ReadCheckpoint(Scope));
            var at = ingress.Capture(Scope.Root)!.End;
            const string done = """{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"completed"}""";
            const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
            NativeCommitResult Install(NativeScope scope, Guid token, NativeIngress.Cursor? checkpoint,
                NativeIngress.HostCut snapshot, string hostId)
            {
                Assert.AreEqual(Scope, scope);
                Assert.AreEqual(before, checkpoint);
                Assert.AreEqual(at, snapshot.End);
                Assert.AreEqual(host.RouteOf(Scope.Root)!.HostId, hostId);
                Add(done);
                var result = store.InstallBase(scope, token, checkpoint, snapshot, hostId);
                Assert.AreEqual(NativeCommitResult.Committed, result);
                throw new IOException("lost commit response");
            }
            await Assert.ThrowsExactlyAsync<IOException>(() => writer.ReceiveAsync(ct, install: Install));
            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts);
            await writer.Completion.WaitAsync(ct);
            Add(idle); // Completion was concurrent with install, removal happened offline.
            store = new SqliteNativeIngressStore(path);
            var cold = store.ReadView(Scope);
            Assert.IsNotNull(cold);
            Assert.AreEqual(at, cold.Checkpoint);
            Assert.IsEmpty(cold.Tail);
            Assert.IsNotNull(cold.Base);
            var restored = NativeIngress.RestoreProjection(cold.Base, cold.Tail);
            Assert.IsNotNull(restored);
            Assert.HasCount(4, restored);
            Assert.AreEqual("Monitor", (string?)restored[0].Update["title"]);
            var child = restored.Single(row => row.SessionId == "child");
            Assert.AreEqual(Scope.Root, child.OwnerSessionId);
            Assert.AreEqual(interval, child.ForegroundInterval);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(work), restored[^1].Update));

            service = HostTests.Next(data, hosts, null, adapter);
            host = service.Agent(Scope.Adapter);
            await LinkHarness.Until(() => host.IsLive(Scope.Root), "reattach").WaitAsync(ct);
            var revoked = store.ReadRoute(Scope)!.Value;
            Assert.IsNull(revoked.Connection);
            await using var next = await AgentHost.NativeWriter.OpenAsync(host, Scope.Root, store, revoked.Token, ct);
            Assert.IsNotNull(next);
            Assert.AreEqual(NativeCommitResult.Committed, await next.ReceiveAsync(ct, install: store.InstallBase));
            Assert.AreEqual(NativeCommitResult.Unchanged, await next.ReceiveAsync(ct, install: store.InstallBase));
            var view = new SqliteNativeIngressStore(path).ReadView(Scope);
            Assert.IsNotNull(view);
            Assert.IsNotNull(view.Base);
            Assert.AreEqual(at, view.Base.End);
            Assert.AreEqual(at.Position + 2, view.Checkpoint.Position);
            Assert.HasCount(2, view.Tail);
            Assert.AreEqual(done, view.Tail[0].Update.ToJsonString());
            Assert.AreEqual(idle, view.Tail[1].Update.ToJsonString());
            Assert.IsNull(NativeIngress.RestoreProjection(view.Base, [view.Tail[0]]));
            var recovered = NativeIngress.RestoreProjection(view.Base, view.Tail);
            Assert.IsNotNull(recovered);
            var continuous = ingress.Capture(Scope.Root)!.Rows;
            Assert.HasCount(continuous.Count, recovered);
            for (int i = 0; i < continuous.Count; i++)
            {
                Assert.AreEqual(continuous[i].SessionId, recovered[i].SessionId);
                Assert.AreEqual(continuous[i].OwnerSessionId, recovered[i].OwnerSessionId);
                Assert.AreEqual(continuous[i].ForegroundInterval, recovered[i].ForegroundInterval);
                Assert.IsTrue(JsonNode.DeepEquals(continuous[i].Update, recovered[i].Update));
            }
            Assert.AreEqual(1, hosts.Launches);

            // Exercise the normal installer without fault injection. The previous
            // outcome is now in the new base and must not also appear in its tail.
            for (int i = 0; i < 8; i++) Add(idle);
            Assert.AreEqual(NativeCommitResult.Committed, await next.ReceiveAsync(ct, install: store.InstallBase));
            var replaced = new SqliteNativeIngressStore(path).ReadView(Scope);
            Assert.IsNotNull(replaced);
            Assert.IsNotNull(replaced.Base);
            Assert.AreEqual(ingress.Capture(Scope.Root)!.End, replaced.Base.End);
            Assert.AreEqual(replaced.Base.End, replaced.Checkpoint);
            Assert.IsEmpty(replaced.Tail);
            var active = NativeIngress.RestoreProjection(replaced.Base, replaced.Tail);
            Assert.IsNotNull(active);
            Assert.AreEqual(1, active.Count(row => (string?)row.Update["status"] == "completed"));
            var saved = store.ReadCheckpoint(Scope);
            for (int i = 0; i < 8; i++) Add(idle);
            NativeCommitResult ReplaceWriter(NativeScope scope, Guid token, NativeIngress.Cursor? checkpoint,
                NativeIngress.HostCut snapshot, string hostId)
            {
                var change = new NativeRouteChange(scope, token, snapshot.End.Connection);
                Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(change));
                return store.InstallBase(scope, token, checkpoint, snapshot, hostId);
            }
            Assert.AreEqual(NativeCommitResult.Conflict, await next.ReceiveAsync(ct, install: ReplaceWriter));
            Assert.AreEqual(saved, store.ReadCheckpoint(Scope));
            Add("""{"sessionUpdate":"future"}""");
            for (int i = 0; i < 8; i++) Add(idle);
            Assert.AreEqual(NativeCommitResult.Gap, await next.ReceiveAsync(ct, install: store.InstallBase));
            Assert.AreEqual(saved, store.ReadCheckpoint(Scope));
        }
        finally { await service.DisposeAsync(); hosts.BreakAll(); }
    }

    [TestMethod]
    public void RealHostWindowSuppliesAnAtomicBaseAndRetainsLaterTextExactlyOnce()
    {
        var stream = new NativeIngress(6, 4096);
        var lab = new Lab();
        var token = lab.Attach(stream);
        stream.Created("root", stream.BeforeNew());
        void Add(string json) => stream.Append(new("root", null, JsonNode.Parse(json)!.AsObject()));
        Add("""{"sessionUpdate":"agent_message","messageId":"m","content":[]}""");
        Add("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"first"}}""");
        var first = stream.Read("root");
        Assert.AreEqual(NativeCommitResult.Committed, lab.Writer.TryCommit(Scope, null, first, "host"));
        for (int i = 0; i < 10; i++) Add("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        Assert.IsTrue(stream.Read("root", first.Next).Gap);
        var snapshot = stream.Capture("root");
        Assert.IsNotNull(snapshot);
        var state = new JsonArray();
        foreach (var row in snapshot.Rows) state.Add(row.Update.DeepClone());
        var cut = new Cut(token, snapshot.End, state.ToJsonString());
        Add("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"second"}}""");
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(first.Next, cut));
        var reopened = new SqliteNativeIngressStore(lab.Path);
        var checkpoint = reopened.ReadCheckpoint(Scope);
        Assert.AreEqual(snapshot.End, checkpoint);
        var tail = stream.Read("root", checkpoint);
        Assert.AreEqual(NativeCommitResult.Committed, reopened.Bind(Scope, cut.Attachment).TryCommit(Scope, checkpoint, tail, "host"));
        Assert.AreEqual(NativeCommitResult.Unchanged, lab.Install(first.Next, cut));
        using var db = StorageDatabase.OpenReadOnly(lab.Path);
        var restored = JsonNode.Parse((string)StorageDatabase.Scalar(db, "SELECT state FROM test_base")!)!.AsArray();
        Assert.HasCount(3, restored);
        Assert.AreEqual("running", (string?)restored[2]!["state"]);
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
        var last = JsonNode.Parse((string)StorageDatabase.Scalar(db, "SELECT patch FROM native_patches")!)!;
        Assert.AreEqual("firstsecond", (string)restored[1]!["content"]!["text"]! + (string)last["content"]!["text"]!);
    }

    [TestMethod]
    public void GapRecoveryKeepsConcurrentTailAndSurvivesLostCommitReply()
    {
        var lab = new Lab();
        var producer = new Producer();
        var attachment = lab.Attach(producer);
        producer.Add("root", "a");
        var first = producer.Stream.Read("root");
        Assert.AreEqual(NativeCommitResult.Committed, lab.Writer.TryCommit(Scope, null, first, "host"));
        var other = new NativeScope("other", "root");
        Assert.AreEqual(NativeCommitResult.Committed, lab.Store.TryCommit(other, null, first, "other-host"));
        producer.Add("child", "b");
        producer.Add("root", "a");
        producer.Add("child", "c");
        Assert.IsTrue(producer.Stream.Read("root", first.Next).Gap);
        var cut = producer.Capture(attachment);
        producer.Add("child", "d");
        producer.Add("root", "a");
        lab.Install(first.Next, cut); // response lost
        var reopened = new SqliteNativeIngressStore(lab.Path);
        Assert.AreEqual(cut.At, reopened.ReadCheckpoint(Scope));
        Assert.AreEqual(NativeCommitResult.Unchanged, lab.Install(first.Next, cut));
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(cut.At, cut with { State = "{}" }));
        Assert.AreEqual(cut.State, lab.Rebuild());
        var tail = producer.Stream.Read("root", cut.At);
        Assert.AreEqual(NativeCommitResult.Committed, reopened.Bind(Scope, cut.Attachment).TryCommit(Scope, cut.At, tail, "host"));
        Assert.AreEqual(NativeCommitResult.Unchanged, lab.Install(first.Next, cut));
        Assert.AreEqual(tail.Next, reopened.ReadCheckpoint(Scope));
        Assert.AreEqual(producer.Capture(attachment).State, lab.Rebuild());
        Assert.AreEqual(first.Next, reopened.ReadCheckpoint(other));
        using var db = StorageDatabase.OpenReadOnly(lab.Path);
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches WHERE adapter='other'"));
    }

    [TestMethod]
    public void ReattachmentInvalidatesOldEvidenceEvenWhenCheckpointIsUnchanged()
    {
        var lab = new Lab();
        var source = new Producer();
        var old = lab.Attach(source);
        source.Add("root", "one");
        var early = source.Capture(old);
        source.Add("root", "two");
        var delayed = source.Capture(old);
        var current = lab.Attach(source);
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(null, delayed));
        Assert.IsNull(lab.Store.ReadCheckpoint(Scope));
        var fresh = source.Capture(current);
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(null, fresh));
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(fresh.At, early with { Attachment = current }));
        var replacement = new Producer();
        var next = replacement.Capture(lab.Attach(replacement));
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(fresh.At, fresh));
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(fresh.At, next));
        Assert.AreEqual(next.At, lab.Store.ReadCheckpoint(Scope));
        Assert.AreEqual(next.State, lab.Rebuild());
    }

    [TestMethod]
    public void FaultAfterTailRemovalRestoresAllThreeParts()
    {
        var lab = new Lab();
        var producer = new Producer();
        var id = lab.Attach(producer);
        var start = producer.Capture(id);
        lab.Install(null, start);
        producer.Add("child", "retained");
        var batch = producer.Stream.Read("root", start.At);
        lab.Writer.TryCommit(Scope, start.At, batch, "host");
        var previous = lab.Rebuild();
        producer.Add("root", "pending");
        using var db = StorageDatabase.Open(lab.Path);
        StorageDatabase.Execute(db, """
            CREATE TRIGGER fault BEFORE INSERT ON native_checkpoints
            BEGIN SELECT RAISE(ABORT,'checkpoint fault'); END;
            """);
        Assert.ThrowsExactly<SqliteException>(() => lab.Install(batch.Next, producer.Capture(id)));
        Assert.AreEqual(batch.Next, new SqliteNativeIngressStore(lab.Path).ReadCheckpoint(Scope));
        Assert.AreEqual(previous, lab.Rebuild());
        Assert.AreEqual(start.State, StorageDatabase.Scalar(db, "SELECT state FROM test_base"));
        Assert.AreEqual(1L, StorageDatabase.Scalar(db, "SELECT count(*) FROM native_patches"));
    }

    [TestMethod]
    public void EvictionDuringInstallationRequiresAnotherBase()
    {
        var lab = new Lab();
        var producer = new Producer();
        var id = lab.Attach(producer);
        var start = producer.Capture(id);
        for (int i = 0; i < 3; i++) producer.Add("child", "x");
        lab.Install(null, start);
        var gap = producer.Stream.Read("root", start.At);
        Assert.AreEqual(NativeCommitResult.Gap, lab.Writer.TryCommit(Scope, start.At, gap, "host"));
        Assert.AreEqual(start.At, lab.Store.ReadCheckpoint(Scope));
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(start.At, producer.Capture(id)));
        Assert.AreEqual(producer.Capture(id).State, lab.Rebuild());
    }

    [TestMethod]
    public async Task TailAndReplacementCannotBothWinTheSameCheckpoint()
    {
        var lab = new Lab();
        var producer = new Producer();
        var id = lab.Attach(producer);
        var start = producer.Capture(id);
        lab.Install(null, start);
        producer.Add("root", "one");
        var tail = producer.Stream.Read("root", start.At);
        producer.Add("child", "two");
        var replacement = producer.Capture(id);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Task.Run(async () => { await go.Task; return lab.Writer.TryCommit(Scope, start.At, tail, "host"); });
        var b = Task.Run(async () => { await go.Task; return lab.Install(start.At, replacement); });
        go.SetResult();
        var outcomes = await Task.WhenAll(a, b);
        CollectionAssert.AreEquivalent(new[] { NativeCommitResult.Conflict, NativeCommitResult.Committed }, outcomes);
        var saved = lab.Store.ReadCheckpoint(Scope);
        Assert.AreEqual(outcomes[0] == NativeCommitResult.Committed ? tail.Next : replacement.At, saved);
        if (saved == tail.Next)
            Assert.AreEqual(NativeCommitResult.Committed, lab.Install(saved, replacement));
        Assert.AreEqual(replacement.State, lab.Rebuild());
    }

    [TestMethod]
    public void SameCursorAfterReattachmentRejectsOldTailAndBase()
    {
        var lab = new Lab();
        var producer = new Producer();
        var first = lab.Attach(producer);
        var original = producer.Capture(first);
        lab.Install(null, original);
        producer.Add("root", "arrived on the first attachment");
        var oldWriter = lab.Writer;
        var delayed = producer.Stream.Read("root", original.At);
        var staleCut = producer.Capture(first);
        var current = lab.Attach(producer);
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(original.At, staleCut));

        Assert.AreEqual(NativeCommitResult.Conflict, oldWriter.TryCommit(Scope, original.At, delayed, "old"));
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(original.At, original));
        Assert.AreEqual(original.At, lab.Store.ReadCheckpoint(Scope));
        Assert.AreEqual(original.State, lab.Rebuild());
        var verified = producer.Capture(current);
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(original.At, verified));
        Assert.AreEqual(verified.State, lab.Rebuild());
    }

    [TestMethod]
    public void DelayedCutMustNotRewindEvenWhenTheCallerRefreshesExpected()
    {
        var lab = new Lab();
        var producer = new Producer();
        var id = lab.Attach(producer);
        var delayed = producer.Capture(id);
        producer.Add("root", "later");
        var newer = producer.Capture(id);
        Assert.AreEqual(NativeCommitResult.Committed, lab.Install(null, newer));
        Assert.AreEqual(NativeCommitResult.Conflict, lab.Install(newer.At, delayed));
        Assert.AreEqual(newer.State, lab.Rebuild());
        Assert.AreEqual(newer.At, lab.Store.ReadCheckpoint(Scope));
    }
}
