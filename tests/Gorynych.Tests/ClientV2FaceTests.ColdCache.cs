using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    internal static string CopyColdRuntime(string source, bool capture, bool journal, bool expectReceipts = true)
    {
        var copy = TestDirs.New();
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.StartsWith("native-capture.db", StringComparison.Ordinal) ||
                relative.StartsWith("gorynych.db", StringComparison.Ordinal)) continue;
            if (!journal && (relative.StartsWith("journal-shadow" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith("journal" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !relative.EndsWith(".prompt-receipts.json", StringComparison.Ordinal))) continue;
            var target = Path.Combine(copy, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        foreach (var name in capture ? new[] { "gorynych.db", "native-capture.db" } : ["gorynych.db"])
        {
            using var db = StorageDatabase.OpenReadOnly(Path.Combine(source, name));
            using var backup = StorageDatabase.Open(Path.Combine(copy, name));
            db.BackupDatabase(backup);
        }
        if (!journal)
        {
            var sessions = new SessionStore(Path.Combine(copy, "gorynych.db"));
            foreach (var record in sessions.All())
                sessions.Update(record.SessionId, record.Agent, row =>
                {
                    row.HostSeen = null;
                    row.OtherHostSeen = null;
                }, durable: true);
        }
        var receipts = Path.Combine(copy, "journal");
        Assert.AreEqual(expectReceipts, Directory.Exists(receipts) && Directory.EnumerateFiles(receipts, "*.prompt-receipts.json").Any());
        return copy;
    }

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    public async Task NativeColdCacheLossSeparatesReplayFromSteerSettlement(string adapterName)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var scope = new NativeScope(adapterName, Session);
        const string child = "cold-child";
        const string monitor = """{"sessionUpdate":"tool_call_update","toolCallId":"watch","title":"Monitor","status":"in_progress"}""";
        const string announcement = """{"sessionUpdate":"subagent_update","sessionId":"cold-child","title":"Worker"}""";
        const string work = """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"tool_call","toolCallId":"watch"}]}""";
        const string reply = """{"sessionUpdate":"agent_message","messageId":"c","content":[{"type":"text","text":"child reply"}]}""";
        const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        const string end = """{"sessionUpdate":"replay_complete"}""";
        int prompts = 0, insertions = 0, resumes = 0;
        var source = TestDirs.New();
        string? receipt = null;
        static Task Emit(JsonRpcConnection rpc, string json, string id = Session) =>
            rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = id, ["update"] = JsonNode.Parse(json) });
        Task<Conductor.InsertResult> Steer(Conductor service) => service.SubmitInsertOnlyAsync(Session,
            [new TextContent { Text = "adjust" }], "cold-steer", ct);

        async Task Run(string directory, bool create, bool capture, bool journal)
        {
            var agent = new ScriptedAdapter(scope.Adapter, async (transport, req, _) =>
            {
                switch (req.Method)
                {
                    case "initialize":
                        return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true}}}""");
                    case "session/new" when create:
                        return new JsonObject { ["sessionId"] = Session };
                    case "session/resume" when !create:
                        Interlocked.Increment(ref resumes);
                        Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                        await Emit(transport.Rpc, monitor);
                        await Emit(transport.Rpc, announcement);
                        await Emit(transport.Rpc, end);
                        await Emit(transport.Rpc, reply, child);
                        await Emit(transport.Rpc, end, child);
                        await Emit(transport.Rpc, idle, child);
                        await Emit(transport.Rpc, """{"sessionUpdate":"subagent_update","sessionId":"cold-child","state":{"state":"idle","background":[]},"capabilities":{"cancel":{}}}""");
                        await Emit(transport.Rpc, work);
                        return new JsonObject();
                    case "session/prompt":
                        Interlocked.Increment(ref prompts);
                        throw new InvalidOperationException("Unexpected execution");
                    case GorynychProtocol.MethodSteering:
                        Interlocked.Increment(ref insertions);
                        return AcpSteering.Result(AcpSteering.Injected);
                    default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                }
            });
            var stream = new NativeIngress(64, 65536);
            var adapter = new V2Upstream(agent, ingress: stream);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = stream };
            var store = new SqliteNativeIngressStore(Path.Combine(directory, "native-capture.db"));
            var old = store.ReadView(scope);
            Assert.AreEqual(capture, old != null);
            if (!capture) Assert.IsNull(store.ReadRoute(scope));
            if (old != null)
            {
                Assert.AreNotEqual(stream.ConnectionId, old.Checkpoint.Connection);
                Assert.IsTrue(old.Tail.Any(row => row.SessionId == child && row.OwnerSessionId == Session));
            }
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = directory, ServiceId = "cold-runtime", AcpV2 = true,
                    Hosts = hosts, HostToken = InProcessHosts.Token
                }, [adapter]);
                hosts.Service = service;
                var host = service.Agent(scope.Adapter);
                var feed = service.Feed(Session);
                bool HasSteer() => feed.Journal.ReadModel().Any(row =>
                    (bool?)row["_meta"]?[GorynychProtocol.MetaSteered] == true);
                if (create)
                {
                    await using var caller = await TestClient.ConnectAsync(service);
                    await caller.Rpc.SendRequestAsync("session/new", new JsonObject
                    {
                        ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = scope.Adapter },
                    }, ct);
                    var rpc = agent.Current!.Rpc;
                    await Emit(rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                    await Emit(rpc, monitor);
                    await LinkHarness.Until(() => feed.Journal.ReadModel().Any(row =>
                        (string?)row["toolCallId"] == "watch"), "monitor").WaitAsync(ct);
                    var first = await Steer(service);
                    Assert.AreEqual(Conductor.InsertOutcome.Injected, first.Outcome);
                    receipt = first.MessageId;
                    Assert.IsTrue(HasSteer());
                    await Emit(rpc, announcement);
                    await Emit(rpc, reply, child);
                    await Emit(rpc, idle, child);
                    await Emit(rpc, work);
                    await LinkHarness.Until(() => stream.Read(Session).Updates.Any(row =>
                        (row.Update["background"] as JsonArray)?.Count == 1), "background").WaitAsync(ct);
                    await using var initial = await AgentHost.NativeWriter.OpenAsync(host, Session, store, null, ct);
                    Assert.IsNotNull(initial);
                    Assert.AreEqual(NativeCommitResult.Committed, await initial.ReceiveAsync(ct));
                    return;
                }
                Assert.AreEqual(journal, HasSteer());
                Assert.AreEqual(journal, feed.Journal.ReadModel().Any(row => (string?)row["toolCallId"] == "watch"));
                var record = service.Store.Get(Session)!;
                if (!journal)
                {
                    Assert.IsNull(record.HostSeen);
                    Assert.IsNull(record.OtherHostSeen);
                }
                var count = resumes;
                await service.EnsureLiveAsync(record, ct);
                await using var observer = await ConnectAsync(service, 2, ct);
                await observer.Rpc.SendRequestAsync("session/resume", new JsonObject
                {
                    ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["replayFrom"] = new JsonObject { ["type"] = "start" },
                }, ct);
                Assert.AreEqual(count + 1, resumes);
                Assert.AreEqual(NativeIngress.ResumeCoverage.Child, stream.InspectResume(Session));
                Assert.IsNull(stream.Capture(Session));
                // The root marker precedes child history. Neither the route nor the
                // Monitor ID proves which tool launched the child.
                var boundary = stream.Read(Session).DiagnosticAfter;
                Assert.IsNotNull(boundary);
                var suffix = stream.Read(Session, new NativeIngress.Cursor(stream.ConnectionId, Session, boundary.Value));
                Assert.IsFalse(suffix.Gap);
                Assert.IsTrue(suffix.Updates.Any(row => row.SessionId == child && row.OwnerSessionId == Session &&
                    row.History && (string?)row.Update["messageId"] == "c"));
                Assert.IsTrue(observer.Rows.Any(row => (string?)row["toolCallId"] == "watch"));
                Assert.IsTrue(observer.RoutedRows.Any(row => row.SessionId == Session &&
                    (string?)row.Update["sessionUpdate"] == "state_update" && (string?)row.Update["state"] == "idle" && row.Update["background"] is JsonArray items &&
                    items.Any(item => (string?)item?["toolCallId"] == "watch")));
                var rows = observer.RoutedRows.ToArray();
                var announced = Array.FindIndex(rows, row => row.SessionId == Session &&
                    (string?)row.Update["sessionUpdate"] == "subagent_update" && (string?)row.Update["sessionId"] == child);
                var text = Array.FindIndex(rows, row => row.SessionId == child &&
                    row.Update["content"] is JsonObject block && (string?)block["text"] == "child reply");
                var marker = Array.FindIndex(rows, row => row.SessionId == child &&
                    (string?)row.Update["sessionUpdate"] == "replay_complete");
                var current = Array.FindIndex(rows, row => row.SessionId == Session &&
                    (string?)row.Update["sessionId"] == child && (string?)row.Update["state"]?["state"] == "idle");
                Assert.IsTrue(announced >= 0 && text > announced && marker > text && current > marker,
                    string.Join(", ", rows.Select(row => $"{row.SessionId}/{row.Update["sessionUpdate"]}")));
                Assert.HasCount(1, rows.Where(row => row.SessionId == child &&
                    (string?)row.Update["sessionUpdate"] == "replay_complete"));
                Assert.IsFalse(rows[current].Update.ContainsKey("capabilities"));
                Assert.IsNull(service.Store.ReadSpawnOrigin(child));
                await Emit(agent.Current!.Rpc, """{"sessionUpdate":"subagent_update","sessionId":"cold-child","state":{"state":"running","background":[]}}""");
                await LinkHarness.Until(() => observer.RoutedRows.Any(row => row.SessionId == Session &&
                    (string?)row.Update["sessionId"] == child && (string?)row.Update["state"]?["state"] == "running"),
                    "live child transition").WaitAsync(ct);
                Assert.HasCount(1, observer.RoutedRows.Where(row => row.SessionId == Session &&
                    (string?)row.Update["sessionId"] == child && (string?)row.Update["state"]?["state"] == "idle"));
                await using var writer = await AgentHost.NativeWriter.OpenAsync(host, Session, store, store.ReadRoute(scope)?.Token, ct);
                Assert.IsNotNull(writer);
                Assert.AreEqual(NativeCommitResult.Gap, await writer.ReceiveAsync(ct, install: store.InstallBase));
                Assert.AreEqual(old?.Checkpoint, store.ReadCheckpoint(scope));
                Assert.AreEqual(0, prompts);
                Assert.AreEqual(1, insertions);
                var retry = await Steer(service);
                Assert.AreEqual(Conductor.InsertOutcome.Injected, retry.Outcome);
                Assert.AreEqual(receipt, retry.MessageId);
                Assert.AreEqual(journal, HasSteer());
                Assert.AreEqual(0, prompts);
                Assert.AreEqual(1, insertions);
                Assert.AreEqual(count + 1, resumes);
            }
            finally { hosts.BreakAll(); }
        }

        await Run(source, create: true, capture: false, journal: false);
        foreach (var (capture, journal) in new[] { (true, true), (false, true), (false, false) })
            await Run(CopyColdRuntime(source, capture, journal), false, capture, journal);
    }
}
