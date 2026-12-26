using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string HybridTerminal = """{"sessionUpdate":"terminal_update","terminalId":"shell","command":"sh sleep","cwd":"tmp"}""";
    const string HybridStart = """{"sessionUpdate":"tool_call_update","toolCallId":"job","name":"exec_command","kind":"execute","status":"in_progress","rawInput":{"command":"sh sleep","cwd":"tmp"},"content":[{"type":"terminal","terminalId":"shell"}]}""";
    const string HybridExit = """{"sessionUpdate":"terminal_update","terminalId":"shell","exitStatus":{"exitCode":0,"signal":null}}""";
    const string HybridIdle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";

    static JsonObject HybridRequest(string root, string cwd) => new()
    {
        ["sessionId"] = root, ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
        ["replayFrom"] = new JsonObject { ["type"] = "start" },
        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "codex-acp" }
    };

    static async Task ResumeHybridAsync(V2Wire wire, string root, string cwd, SessionFeed.HistoricalDialogue old,
        IReadOnlyList<NativeSessionUpdate> tail, CancellationToken ct, bool concurrent = false)
    {
        await wire.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(root, cwd), ct);
        var expected = old.History.Select(x => x.Patch)
            .Append(new JsonObject { ["sessionUpdate"] = "replay_complete" })
            .Concat(tail.Select(row => V2ClientProjection.Update(row, false))).ToArray();
        var rows = wire.RoutedRows.ToArray();
        if (!concurrent) Assert.AreEqual(expected.Length, rows.Length);
        else Assert.IsTrue(rows.Length > expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(root, rows[i].SessionId);
            Assert.IsTrue(JsonNode.DeepEquals(expected[i], rows[i].Update), $"Joined frame {i}");
        }
    }

    [TestMethod]
    public void NativeHybridConcurrentTurnRequiresBindingAndFullDelivery()
    {
        var connection = Guid.NewGuid();
        var cursor = new NativeIngress.Cursor(connection, Session, 10);
        var running = JsonNode.Parse(HybridIdle.Replace("idle", "running"))!.AsObject();
        var idle = JsonNode.Parse(HybridIdle)!.AsObject();
        idle["stopReason"] = "end_turn";
        var reply = UserChunk("reply", "answer");
        reply["sessionUpdate"] = "agent_message_chunk";
        NativeSessionUpdate[] input = [new(Session, null, running), new(Session, null, UserChunk("native", "same")),
            new(Session, null, reply), new(Session, null, idle)];
        JsonObject[] sent = [running, UserChunk("service", "same"), running, reply, idle];
        var binding = (connection, "service", "native");
        Assert.IsTrue(NativeHybridPreview.Covers(cursor, input, sent, binding));
        // A second answer chunk keeps the lengths plausible even without native running.
        Assert.IsFalse(NativeHybridPreview.Covers(cursor,
            [input[1], input[2], input[2], input[3]], [running, sent[1], reply, reply, idle], binding));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor,
            [input[1], input[0], input[2], input[3]], sent, binding));
        // Corrupt one boundary at a time, keeping the other two valid.
        foreach (var field in new[] { "stopReason", "background", "error", "state" })
        {
            var bad = running.DeepClone().AsObject();
            bad[field] = field == "background" ? new JsonArray("active") : JsonValue.Create("unexpected");
            Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, [bad, sent[1], running, reply, idle], binding));
            Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, [running, sent[1], bad, reply, idle], binding));
            Assert.IsFalse(NativeHybridPreview.Covers(cursor,
                [input[0] with { Update = bad }, input[1], input[2], input[3]], sent, binding));
        }
        Assert.IsFalse(NativeHybridPreview.Covers(cursor,
            [input[0], input[1], input[0], input[2], input[3]], [running, sent[1], running, running, reply, idle], binding));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, null));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, (Guid.NewGuid(), "service", "native")));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, (connection, "other", "native")));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, (connection, "service", "other")));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent[..^1], binding));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, [.. sent, idle], binding));
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, [running, sent[1], running, reply, running], binding));
        input[2] = input[2] with { SessionId = "child" };
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, binding));
        input[2] = new(Session, null, JsonNode.Parse(HybridStart)!.AsObject());
        Assert.IsFalse(NativeHybridPreview.Covers(cursor, input, sent, binding));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeHybridRuntimeBenchmark()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_RUNTIME_BENCH") != "1")
            Assert.Inconclusive("Set GORYNYCH_RUNTIME_BENCH=1 for the isolated scripted long dialogue");
        await RunHybridScenarioAsync("benchmark");
    }

    [TestMethod]
    [DataRow("pair")]
    [DataRow("prefix")]
    [DataRow("join")]
    [DataRow("join-last-token")]
    [DataRow("join-last-local")]
    [DataRow("join-last-retire")]
    [DataRow("join-last-input")]
    [DataRow("join-input")]
    [DataRow("join-tail")]
    [DataRow("join-receipt")]
    [DataRow("join-route")]
    [DataRow("join-missing")]
    [DataRow("join-new-work")]
    [DataRow("receipt")]
    [DataRow("route")]
    [DataRow("new-work")]
    public Task NativeHybridPreviewRequiresSettledWorkAndFreshRoute(string change) => RunHybridScenarioAsync(change);

    async Task RunHybridScenarioAsync(string change)
    {
        bool benchmark = change == "benchmark";
        var reply = benchmark ? new string('x', 16 * 1024) : "received";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(benchmark ? 360 : 40));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var scope = new NativeScope("codex-acp", Session);
        var path = Path.Combine(dir, "capture.db");
        int prompts = 0, steers = 0;
        static Task Emit(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        static string Chunk(string role, string id, string text) =>
            $$$"""{"sessionUpdate":"{{{role}}}_message_chunk","messageId":"{{{id}}}","content":{"type":"text","text":"{{{text}}}"}}""";
        foreach (bool resume in new[] { false, true })
        {
            var store = new SqliteNativeIngressStore(path);
            var ingress = benchmark ? new NativeIngress(4096, 8 << 20, trackPublication: true) :
                new NativeIngress(64, 65536, trackPublication: true);
            var agent = new ScriptedAdapter(scope.Adapter, async (transport, req, _) =>
            {
                var rpc = transport.Rpc;
                switch (req.Method)
                {
                    case "initialize":
                        return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}""");
                    case "session/new": return new JsonObject { ["sessionId"] = Session };
                    case "session/prompt":
                        int ordinal = Interlocked.Increment(ref prompts);
                        if (resume)
                        {
                            await Emit(rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                            await Emit(rpc, Chunk("user", $"next-user-{ordinal}", "next"));
                            await Emit(rpc, Chunk("agent", $"next-agent-{ordinal}", reply));
                            await Emit(rpc, """{"sessionUpdate":"state_update","state":"idle","background":[],"stopReason":"end_turn"}""");
                            return new JsonObject { ["messageId"] = $"next-user-{ordinal}" };
                        }
                        await Emit(rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                        await Emit(rpc, Chunk("user", "p", "work"));
                        await Emit(rpc, Chunk("agent", "a", "on"));
                        await Emit(rpc, Chunk("agent", "a", " it"));
                        await Emit(rpc, HybridTerminal);
                        await Emit(rpc, HybridStart);
                        return new JsonObject { ["messageId"] = "p" };
                    case GorynychProtocol.MethodSteering:
                        Interlocked.Increment(ref steers);
                        await Emit(rpc, Chunk("user", "s", "finish"));
                        return JsonNode.Parse("""{"outcome":"injected","_meta":{"gorynych/steeringMessageId":"s"}}""");
                    case "session/resume":
                        foreach (var (role, id, text) in new[] { ("user","p","work"), ("agent","a","on it"),
                            ("user","s","finish"), ("agent","b","done") })
                        {
                            await Emit(rpc, $$$"""{"sessionUpdate":"{{{role}}}_message","messageId":"{{{id}}}","content":[],"_meta":null}""");
                            await Emit(rpc, Chunk(role, id, text));
                        }
                        await Emit(rpc, HybridTerminal);
                        await Emit(rpc, HybridStart.Replace("in_progress", "completed"));
                        await Emit(rpc, HybridExit);
                        await Emit(rpc, """{"sessionUpdate":"replay_complete"}""");
                        await Emit(rpc, """{"sessionUpdate":"usage_update","used":2,"size":100}""");
                        await Emit(rpc, HybridIdle);
                        return new JsonObject();
                    default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                }
            });
            var adapter = new V2Upstream(agent, ingress: ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = dir, ServiceId = "hybrid", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token
                }, [adapter]);
                hosts.Service = service;
                if (!resume)
                {
                    await using var wire = await ConnectAsync(service, 2, ct);
                    await wire.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
                    var feed = service.Feed(Session);
                    await using var owner = await Writer.OpenAsync(service.Agent(scope.Adapter), Session, store, null, ct);
                    Assert.IsNotNull(owner);
                    Assert.IsTrue(await owner.ArmDialogueAsync(feed, ct));
                    await wire.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
                    await LinkHarness.Until(() => wire.Rows.Any(x => x["toolCallId"] != null), "tool").WaitAsync(ct);
                    var insertion = await service.SubmitInsertOnlyAsync(Session, [new TextContent { Text = "finish" }], "key", ct);
                    Assert.AreEqual(Conductor.InsertOutcome.Injected, insertion.Outcome);
                    var rpc = agent.Current!.Rpc;
                    await Emit(rpc, HybridTerminal.Replace("sh sleep", "sleep"));
                    await Emit(rpc, Chunk("agent", "b", "done"));
                    await Emit(rpc, HybridExit);
                    await Emit(rpc, """{"sessionUpdate":"tool_call_update","toolCallId":"job","name":"exec_command","status":"completed"}""");
                    await Emit(rpc, """{"sessionUpdate":"terminal_update","terminalId":"shell","capabilities":null}""");
                    await Emit(rpc, HybridIdle.Replace("\"background\"", "\"stopReason\":\"end_turn\",\"background\""));
                    await LinkHarness.Until(() => wire.Rows.Any(x => x["stopReason"] != null), "idle").WaitAsync(ct);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var run = owner.RunAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), stop.Token, dialogue: feed);
                    try
                    {
                        await LinkHarness.Until(() => SessionFeed.ReadDialogue(scope, store)?.Inputs.Length == 2 ||
                            run.IsCompleted, "saved inputs").WaitAsync(ct);
                        Assert.IsFalse(run.IsCompleted);
                    }
                    finally { stop.Cancel(); await run; }
                    continue;
                }

                var old = SessionFeed.ReadDialogue(scope, store)!;
                await using var client = await TestClient.ConnectAsync(service, "test");
                await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                {
                    ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = scope.Adapter }
                }, ct);
                var token = store.ReadRoute(scope)!.Value.Token;
                await using var writer = await Writer.OpenAsync(service.Agent(scope.Adapter), Session, store, token, ct);
                Assert.IsNotNull(writer);
                Assert.IsNull(await writer.ObserveReplacementAsync(null, ct));
                var preview = await writer.ReadPreviewAsync(ct);
                Assert.IsNotNull(preview);
                CheckHybridRejections(old, preview.Sample);
                await CheckHybridWireAsync(writer, old, preview.Sample.Tail, ct);
                if (change is "pair" or "prefix" or "benchmark")
                {
                    writer.CaptureHybrid = true;
                    await using var other = await ConnectAsync(service, 2, ct, agent: scope.Adapter);
                    await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(Session, Path.GetTempPath()), ct);
                    using var release = new ManualResetEventSlim();
                    var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Pause(string direction, string frame)
                    {
                        if (direction == ">" && frame.Contains(AcpMethods.Client.SessionUpdate) && paused.TrySetResult())
                            release.Wait(ct);
                    }
                    await using var joined = await ConnectAsync(service, 2, ct, agent: scope.Adapter, diagnostic: writer, trace: Pause);
                    var opening = ResumeHybridAsync(joined, Session, Path.GetTempPath(), old, preview.Sample.Tail, ct, true);
                    async Task<string> Ask(V2Wire wire)
                    {
                        int start = wire.Rows.Count;
                        var result = await wire.Rpc.SendRequestAsync("session/prompt", Prompt("next", Session), ct);
                        while (!wire.Rows.Skip(start).Any(x => x["stopReason"] != null)) await Task.Delay(10, ct);
                        return (string)result!["messageId"]!;
                    }
                    string firstId;
                    try
                    {
                        await await Task.WhenAny(paused.Task, opening).WaitAsync(ct);
                        firstId = await Ask(other);
                    }
                    finally { release.Set(); }
                    await opening;
                    var feed = service.Feed(Session);
                    Assert.AreEqual(NativeCommitResult.Conflict, await writer.CommitHybridAsync(feed, ct));
                    Assert.IsNull(store.ReadHybrid(scope));
                    if (benchmark)
                    {
                        var times = new List<double>();
                        var bytes = new List<long>();
                        var ids = new List<string> { firstId };
                        for (int i = 1; i <= 256; i++)
                        {
                            if (i > 1) ids.Add(await Ask(joined));
                            long before = GC.GetTotalAllocatedBytes(true);
                            var watch = System.Diagnostics.Stopwatch.StartNew();
                            var result = await writer.AppendTurnAsync(feed, ct);
                            watch.Stop();
                            bytes.Add(GC.GetTotalAllocatedBytes(true) - before);
                            times.Add(watch.Elapsed.TotalMilliseconds);
                            Assert.AreEqual(NativeCommitResult.Committed, result, $"turn {i}");
                            if (i % 64 != 0) continue;
                            Console.WriteLine($"turn={i} median32_ms={times.TakeLast(32).Order().ElementAt(16):F2} " +
                                $"median32_bytes={bytes.TakeLast(32).Order().ElementAt(16)}");
                        }
                        var read = System.Diagnostics.Stopwatch.StartNew();
                        var prefix = new SqliteNativeIngressStore(path).ReadHybridPrefix(scope)!;
                        Console.WriteLine($"reopen_ms={read.Elapsed.TotalMilliseconds:F2}");
                        CollectionAssert.AreEqual(ids.ToArray(), prefix.Turns.Select(t => t.Binding.Service).ToArray());
                        Assert.AreEqual(257, prompts);
                        Assert.AreEqual(1, steers);
                        continue;
                    }
                    if (change == "prefix")
                    {
                        Assert.AreEqual(NativeCommitResult.Committed, await writer.AppendTurnAsync(feed, ct));
                        var head = new SqliteNativeIngressStore(path).ReadHybridPrefix(scope)!;
                        Assert.AreEqual((preview.Sample.Next.Connection, firstId, "next-user-2"), head.Turns.Single().Binding);
                        Assert.AreEqual(NativeCommitResult.Conflict, await writer.AppendTurnAsync(feed, ct));
                        Assert.AreEqual(head.Digest, store.ReadHybridPrefix(scope)!.Digest);

                        var nextId = await Ask(joined);
                        Assert.AreNotEqual(firstId, nextId);
                        Assert.AreEqual(NativeCommitResult.Committed, await writer.AppendTurnAsync(feed, ct));
                        var extended = new SqliteNativeIngressStore(path).ReadHybridPrefix(scope)!;
                        Assert.AreEqual(2, extended.Turns.Length);
                        Assert.AreEqual(head.Turns[0].End, extended.Turns[1].After);
                        Assert.AreEqual((preview.Sample.Next.Connection, nextId, "next-user-3"), extended.Turns[1].Binding);
                        await writer.DisposeAsync();
                        Assert.AreEqual(NativeCommitResult.Conflict, await writer.AppendTurnAsync(feed, ct));
                        Assert.AreEqual(extended.Digest, store.ReadHybridPrefix(scope)!.Digest);
                        Assert.IsNull(store.ReadHybrid(scope));
                        Assert.AreEqual(3, prompts);
                        Assert.AreEqual(1, steers);
                        continue;
                    }
                    var secondId = await Ask(joined);
                    Assert.AreNotEqual(firstId, secondId);
                    Assert.AreEqual(NativeCommitResult.Committed, await writer.CommitHybridAsync(feed, ct));
                    Assert.AreEqual(NativeCommitResult.Unchanged, await writer.CommitHybridAsync(feed, ct));
                    await writer.DisposeAsync();
                    Assert.AreEqual(NativeCommitResult.Conflict, await writer.CommitHybridAsync(feed, ct));
                    var saved = new SqliteNativeIngressStore(path).ReadHybrid(scope)!;
                    Assert.IsNotNull(saved);
                    Assert.AreEqual((preview.Sample.Next.Connection, firstId, "next-user-2"), saved.First.Binding);
                    Assert.AreEqual((preview.Sample.Next.Connection, secondId, "next-user-3"), saved.Second.Binding);
                    Assert.AreEqual(3, prompts);
                    Assert.AreEqual(1, steers);

                    var history = preview.Sample.Replay.History.ToList();
                    foreach (var ordinal in new[] { 2, 3 })
                        foreach (var role in new[] { "user", "agent" })
                        {
                            var id = $"next-{role}-{ordinal}";
                            history.Add(new(Session, null, new JsonObject
                            {
                                ["sessionUpdate"] = role + "_message", ["messageId"] = id, ["content"] = new JsonArray()
                            }) { History = true });
                            history.Add(new(Session, null, JsonNode.Parse(Chunk(role, id, role == "user" ? "next" : "received"))!.AsObject())
                                { History = true });
                        }
                    var marker = new NativeIngress.Cursor(Guid.NewGuid(), Session, history.Count + 1);
                    var sample = new NativeHostRead.ResumeSample(new(marker, history),
                        marker with { Position = marker.Position + preview.Sample.Tail.Count }, preview.Sample.Tail);
                    Assert.IsTrue(NativeHybridPreview.MatchesRestart(saved, sample));
                    var swapped = history.Take(history.Count - 8).Concat(history.TakeLast(4))
                        .Concat(history.Skip(history.Count - 8).Take(4)).ToArray();
                    Assert.IsFalse(NativeHybridPreview.MatchesRestart(saved,
                        sample with { Replay = new(marker, swapped) }));
                    history.RemoveAll(x => (string?)x.Update["messageId"] == "s");
                    Assert.IsFalse(NativeHybridPreview.MatchesRestart(saved, sample));
                    continue;
                }
                if (change.StartsWith("join", StringComparison.Ordinal))
                {
                    var feed = service.Feed(Session);
                    var before = feed.Clients().Length;
                    int count = 0;
                    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var release = new ManualResetEventSlim();
                    void Trace(string direction, string frame)
                    {
                        if (direction != ">" || !frame.Contains(AcpMethods.Client.SessionUpdate) ||
                            Interlocked.Increment(ref count) != 1) return;
                        first.SetResult();
                        release.Wait(ct);
                    }
                    await using var joined = await ConnectAsync(service, 2, ct, agent: scope.Adapter, diagnostic: writer, trace: Trace);
                    var concurrent = change is "join-input" or "join-tail" or "join-last-input";
                    bool admissionReached = false;
                    writer.BeforeAdmissionForTests = () =>
                    {
                        writer.BeforeAdmissionForTests = null;
                        admissionReached = true;
                        switch (change)
                        {
                            case "join-last-token":
                                var other = new SqliteNativeIngressStore(path);
                                var route = other.ReadRoute(scope)!.Value;
                                Assert.AreEqual(NativeCommitResult.Committed, other.ChangeRoute(new(scope, route.Token, route.Connection)));
                                break;
                            case "join-last-local": _ = writer.DisposeAsync(); break;
                            case "join-last-retire": feed.Retire(); break;
                            case "join-last-input":
                                feed.PublishAsync(UserChunk("local", "new"), null, () => { }, serviceInput: true).GetAwaiter().GetResult();
                                break;
                        }
                    };
                    var opening = ResumeHybridAsync(joined, Session, Path.GetTempPath(), old, preview.Sample.Tail, ct, concurrent);
                    try
                    {
                        await await Task.WhenAny(first.Task, opening).WaitAsync(ct);
                        Assert.IsTrue(first.Task.IsCompleted);
                        var early = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => joined.Rpc.SendRequestAsync(
                            "session/prompt", Prompt("early", Session), ct));
                        Assert.AreEqual(-32002, early.Code);
                        Assert.AreEqual(1, prompts);
                        switch (change)
                        {
                            case "join-input": await feed.PublishAsync(UserChunk("local", "new"), null, () => { }, serviceInput: true); break;
                            case "join-tail": await feed.PublishAsync(JsonNode.Parse(Chunk("agent", "late", "late"))!.AsObject(), null, () => { }); break;
                            case "join-receipt": feed.NativeReceiptChanged(); break;
                            case "join-route": _ = writer.DisposeAsync(); break;
                            case "join-missing":
                                await feed.PublishAsync(UserChunk("local", "new"), null, () => { }, serviceInput: true);
                                goto case "join-new-work";
                            case "join-new-work": ingress.Append(new(Session, null, JsonNode.Parse(HybridStart)!.AsObject())); break;
                        }
                    }
                    finally { release.Set(); }
                    if (change == "join" || concurrent)
                    {
                        await opening;
                        Assert.AreEqual(before + 1, feed.Clients().Length);
                        if (concurrent)
                        {
                            var extra = joined.Rows.Skip(old.History.Count + 1 + preview.Sample.Tail.Count).Single();
                            Assert.AreEqual(change == "join-tail" ? "late" : "new", (string?)extra["content"]?["text"]);
                        }
                        int offset = joined.Rows.Count;
                        var accepted = await joined.Rpc.SendRequestAsync("session/prompt", Prompt("next", Session), ct);
                        while (!joined.Rows.Skip(offset).Any(x => x["stopReason"] != null)) await Task.Delay(10, ct);
                        var live = joined.Rows.Skip(offset).ToArray();
                        Assert.AreEqual((string)accepted!["messageId"]!, (string)live.Single(x =>
                            (string?)x["sessionUpdate"] == "user_message_chunk")["messageId"]!);
                        Assert.AreEqual("received", (string?)live.Single(x =>
                            (string?)x["sessionUpdate"] == "agent_message_chunk")["content"]!["text"]);
                        Assert.AreEqual(1, joined.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
                        Assert.AreEqual(2, prompts);
                    }
                    else
                    {
                        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening);
                        Assert.IsTrue(count > 0);
                        Assert.AreEqual(change == "join-last-retire" ? 0 : before, feed.Clients().Length);
                        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => joined.Rpc.SendRequestAsync(
                            "session/prompt", Prompt("next", Session), ct));
                        Assert.AreEqual(1, prompts);
                    }
                    if (change.StartsWith("join-last-", StringComparison.Ordinal)) Assert.IsTrue(admissionReached);
                    Assert.AreEqual(1, steers);
                    Assert.IsNull(store.ReadContinuation(scope));
                    Assert.AreEqual(old.Checkpoint, store.ReadCheckpoint(scope));
                    continue;
                }
                await using var interrupted = new ObserverWire(writer);
                await interrupted.InitializeAsync(ct);
                interrupted.Output.Trace = (direction, frame) =>
                {
                    if (direction != ">" || !frame.Contains(AcpMethods.Client.SessionUpdate)) return;
                    interrupted.Output.Trace = null;
                    switch (change)
                    {
                        case "receipt": service.Feed(Session).NativeReceiptChanged(); break;
                        case "route": _ = writer.DisposeAsync(); break;
                        case "new-work": ingress.Append(new(Session, null, JsonNode.Parse(HybridStart)!.AsObject())); break;
                    }
                };
                Assert.IsFalse(await interrupted.Output.PreviewSettledAsync(ct));
                await interrupted.FlushAsync(ct);
                Assert.IsNotEmpty(interrupted.Rows);
                if (change != "new-work") Assert.HasCount(1, interrupted.Rows);
                Assert.IsFalse(await interrupted.Output.PreviewSettledAsync(ct));
                Assert.IsNull(interrupted.Output.LastPublished);
                await using var blocked = new ObserverWire(writer);
                await blocked.InitializeAsync(ct);
                Assert.IsFalse(await blocked.Output.PreviewSettledAsync(ct));
                await blocked.FlushAsync(ct);
                Assert.IsEmpty(blocked.Rows);
                Assert.IsNull(store.ReadContinuation(scope));
                Assert.AreEqual(old.Checkpoint, store.ReadCheckpoint(scope));
                Assert.AreEqual(1, prompts);
                Assert.AreEqual(1, steers);
            }
            finally { hosts.BreakAll(); }
        }
    }

    static void CheckHybridRejections(SessionFeed.HistoricalDialogue old, NativeHostRead.ResumeSample sample)
    {
        Assert.IsTrue(NativeHybridPreview.Matches(old, sample));
        var answerLast = old with { History = old.History.OrderBy(x => (string?)x.Patch["messageId"] == "b").ToArray() };
        var later = sample with { Replay = sample.Replay with
        {
            History = sample.Replay.History.OrderBy(x => (string?)x.Update["messageId"] == "b").ToArray()
        } };
        Assert.IsTrue(NativeHybridPreview.Matches(answerLast, later));
        Assert.IsFalse(NativeHybridPreview.Matches(old, later));
        Assert.IsFalse(NativeHybridPreview.Matches(answerLast, sample));
        void Reject(Func<JsonObject, bool> select, Action<JsonObject> mutate)
        {
            var row = sample.Replay.History.First(x => select(x.Update));
            var changed = row.Update.DeepClone().AsObject();
            mutate(changed);
            var replay = sample.Replay with { History = sample.Replay.History.Select(x =>
                x == row ? x with { Update = changed } : x).ToArray() };
            Assert.IsFalse(NativeHybridPreview.Matches(old, sample with { Replay = replay }));
        }
        Reject(x => x["toolCallId"] != null, x => x["status"] = "failed");
        Reject(x => x["toolCallId"] != null, x => x["rawInput"]!["command"] = "different");
        Reject(x => x["toolCallId"] != null, x => x["content"]![0]!["terminalId"] = "other");
        Reject(x => x["exitStatus"] != null, x => x["exitStatus"]!["exitCode"] = -1);
        Reject(x => (string?)x["messageId"] == "s", x => x["messageId"] = "other");
        Reject(x => (string?)x["messageId"] == "a" && x["content"] is JsonObject, x => x["content"]!["text"] = "changed");
        var tail = sample.Tail;
        Assert.IsFalse(NativeHybridPreview.Matches(old, sample with { Tail = [tail[^1], tail[^1]] }));
        Assert.IsFalse(NativeHybridPreview.Matches(old, sample with { Tail = [tail[^1] with { OwnerSessionId = Session }] }));
        Assert.IsFalse(NativeHybridPreview.Matches(old, sample with { Tail = [
            new(Session, null, JsonNode.Parse(HybridStart)!.AsObject()), tail[^1]] }));
        Assert.IsFalse(NativeHybridPreview.Matches(old with { History = old.History
            .Where(x => x.Patch["exitStatus"] == null).ToArray() }, sample));
    }
}
