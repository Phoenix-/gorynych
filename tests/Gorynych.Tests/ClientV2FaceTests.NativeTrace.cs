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
    [DataRow(false)]
    [DataRow(true)]
    public async Task MixedSteeringAndQueuedPromptSurviveLateReplyAndReconnect(bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var prompts = new ConcurrentQueue<string>();
        var attempts = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string name = "claude-acp";
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true}}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    var text = (string)req.Params!["prompt"]![0]!["text"]!;
                    prompts.Enqueue(text);
                    await State(transport.Rpc, "running");
                    return new JsonObject { ["messageId"] = "native-" + text };
                case GorynychProtocol.MethodSteering:
                    Assert.AreEqual("promptRequired", (string?)req.Params?["_meta"]?["steering"]?["idleBehavior"]);
                    var key = (string)req.Params!["prompt"]![0]!["text"]!;
                    attempts.Enqueue(key);
                    if (key == "s1")
                    {
                        await release.Task.WaitAsync(token);
                        return AcpSteering.Result(AcpSteering.Injected);
                    }
                    await idle.Task.WaitAsync(token);
                    return AcpSteering.PromptRequiredResult();
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "mixed", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token, WriteV2JournalRecords = versioned,
        }, [adapter]);
        hosts.Service = service;
        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        var native = agent.Current!.Rpc;
        await live.Rpc.SendRequestAsync("session/prompt", Prompt("initial"), ct);
        await LinkHarness.Until(() => prompts.Count == 1, "initial execution").WaitAsync(ct);
        var first = Steer("s1");
        try
        {
            await LinkHarness.Until(() => attempts.Count == 1, "s1 at producer").WaitAsync(ct);
            var queued = live.Rpc.SendRequestAsync("session/prompt", Keyed(Session, "q1", "q1"), ct);
            await LinkHarness.Until(() => feed.PromptsInProgress().Length == 2, "q1 waiting for turn").WaitAsync(ct);
            var second = Steer("s2");
            await LinkHarness.Until(() => attempts.Count == 2, "s2 at producer").WaitAsync(ct);
            await State(native, "idle");
            await LinkHarness.Until(() => live.Rows.Any(r => r["stopReason"] is not null), "initial idle").WaitAsync(ct);
            idle.TrySetResult();
            Assert.AreEqual(Conductor.InsertOutcome.PromptRequired, (await second.WaitAsync(ct)).Outcome);
            await using var reader = await ConnectAsync(service, 2, ct);
            await reader.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(),
                ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            Assert.HasCount(1, reader.Rows.Where(r => (string?)r["sessionUpdate"] == "replay_complete"));
            Assert.IsFalse(first.IsCompleted);
            var pending = await Steer("s1");
            Assert.AreEqual(Conductor.InsertOutcome.Uncertain, pending.Outcome);
            var retry = await reader.Rpc.StartRequestAsync("session/prompt", Keyed(Session, "q1", "q1"), ct);
            CollectionAssert.AreEqual(new[] { "initial" }, prompts.ToArray());
            release.TrySetResult();
            var accepted = await first.WaitAsync(ct);
            Assert.AreEqual(Conductor.InsertOutcome.Injected, accepted.Outcome);
            var reply = await queued.WaitAsync(ct);
            Assert.AreEqual(pending.MessageId, accepted.MessageId);
            Assert.AreEqual((string?)reply!["messageId"], (string?)(await retry.WaitAsync(ct))!["messageId"]);
            var settled = await Steer("s1");
            Assert.AreEqual(Conductor.InsertOutcome.Injected, settled.Outcome);
            Assert.AreEqual(accepted.MessageId, settled.MessageId);
            await LinkHarness.Until(() => prompts.Count >= 2, "queued execution").WaitAsync(ct);
            await State(native, "idle");
            await LinkHarness.Until(() => feed.Journal.EndMarkedPromptIds().Count >= 2, "both ends").WaitAsync(ct);
            CollectionAssert.AreEqual(new[] { "initial", "q1" }, prompts.ToArray());
            CollectionAssert.AreEqual(new[] { "s1", "s2" }, attempts.ToArray());
            var rows = feed.Journal.ReadAll().ToArray();
            // The next input may be journaled before the previous deferred end.
            // Match both ends by prompt identity, independently of adjacency.
            var initial = rows.Single(r => (string?)r["content"]?["text"] == "initial");
            var next = rows.Single(r => (string?)r["messageId"] == (string?)reply["messageId"]);
            var initialId = (string)initial["_meta"]![GorynychProtocol.MetaPromptId]!;
            var nextId = (string)next["_meta"]![GorynychProtocol.MetaPromptId]!;
            Assert.AreNotEqual(initialId, nextId);
            Assert.AreEqual(initialId, accepted.Turn?.PromptId);
            Assert.IsNull(pending.Dispatch);
            Assert.IsNotNull(accepted.Dispatch);
            Assert.AreNotEqual(Guid.Empty, accepted.Dispatch.ExecutionId);
            Assert.AreEqual(initialId, accepted.Dispatch.PromptId);
            Assert.AreEqual((string?)initial["messageId"], accepted.Dispatch.PromptMessageId);
            Assert.AreEqual(accepted.Dispatch, settled.Dispatch);
            var ends = rows.Where(r => (string?)r["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended").ToArray();
            CollectionAssert.AreEquivalent(new[] { initialId, nextId },
                ends.Select(r => (string)r["_meta"]![GorynychProtocol.MetaPromptId]!).ToArray());
            var firstEnd = ends.Single(r => (string?)r["_meta"]?[GorynychProtocol.MetaPromptId] == initialId);
            var inserted = rows.Single(r => (string?)r["messageId"] == accepted.MessageId);
            Assert.IsTrue(Array.IndexOf(rows, inserted) < Array.IndexOf(rows, firstEnd));
            Assert.IsFalse(rows.Any(r => (string?)r["content"]?["text"] == "s2"));
        }
        finally
        {
            idle.TrySetResult();
            release.TrySetResult();
        }

        Task<Conductor.InsertResult> Steer(string key) =>
            service.SubmitInsertOnlyAsync(Session, [new TextContent { Text = key }], key, ct);
        static Task State(JsonRpcConnection rpc, string state)
        {
            var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() };
            if (state == "idle") update["stopReason"] = "end_turn";
            return rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = Session, ["update"] = update });
        }
    }

    [TestMethod]
    public async Task KeyedInsertsShareOnlyTheExecutionTheyTargeted()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var releases = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        int starts = 0, inserts = 0;
        var agent = new ScriptedAdapter("a", async (_, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize": return ScriptedAgent.Init(steering: true);
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    await releases[Interlocked.Increment(ref starts) - 1].Task.WaitAsync(token);
                    return new JsonObject { ["stopReason"] = "end_turn" };
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref inserts);
                    return AcpSteering.Result(AcpSteering.Injected);
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "dispatch", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        Task<Conductor.InsertResult> Submit(string key) =>
            service.SubmitInsertOnlyAsync(Session, [new TextContent { Text = "same" }], key, ct);
        try
        {
            DispatchExecution? previous = null;
            for (var i = 0; i < releases.Length; i++)
            {
                var response = await client.Rpc.SendRequestAsync("session/prompt", Prompt("same"), ct);
                await LinkHarness.Until(() => Volatile.Read(ref starts) == i + 1, "prompt dispatched").WaitAsync(ct);
                var a = await Submit($"a{i}");
                var b = await Submit($"b{i}");
                Assert.IsNotNull(a.Dispatch);
                Assert.AreEqual((string?)response!["messageId"], a.Dispatch.PromptMessageId);
                Assert.AreEqual(a.Dispatch, b.Dispatch);
                Assert.AreNotEqual(a.MessageId, b.MessageId);
                if (previous is not null)
                {
                    Assert.AreNotEqual(previous.ExecutionId, a.Dispatch.ExecutionId);
                    Assert.AreEqual(previous, (await Submit("a0")).Dispatch);
                }
                previous = a.Dispatch;
                releases[i].TrySetResult();
            }
            Assert.AreEqual(4, inserts);
            Assert.AreEqual(2, starts);
        }
        finally { foreach (var release in releases) release.TrySetResult(); }
    }

    [TestMethod]
    public void DispatchReceiptSurvivesWithoutHistoryAndExpiresWithItsReservation()
    {
        var path = Path.Combine(TestDirs.New(), "history.jsonl");
        const string key = "steer:test";
        var at = DateTimeOffset.UtcNow;
        var journal = new SessionJournal(path, 5000, true);
        var original = journal.ReservePromptReceipt(key, at);
        var execution = new DispatchExecution(Guid.NewGuid(), "prompt", "message");
        journal.UpdatePromptReceipt(key, original.MessageId, at, SessionJournal.PromptReceiptState.Handed, execution);
        var reopened = new SessionJournal(path, 5000, true);
        Assert.AreEqual(execution, reopened.ReservePromptReceipt(key, at).Dispatch);
        var later = at + SessionJournal.PromptReceiptRetention + TimeSpan.FromMilliseconds(1);
        var fresh = reopened.ReservePromptReceipt(key, later);
        Assert.IsFalse(fresh.Existing);
        Assert.IsNull(fresh.Dispatch);
        Assert.ThrowsExactly<IOException>(() => journal.UpdatePromptReceipt(key, original.MessageId, later,
            SessionJournal.PromptReceiptState.Handed, execution));
        Assert.IsNull(reopened.ReservePromptReceipt(key, later).Dispatch);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("""{"executionId":"bad","promptId":"other","promptMessageId":"message"}""")]
    [DataRow("""{"executionId":"116417dc-c91a-4e31-ae20-51840d367236","promptId":"other"}""")]
    public void LegacyOrIncompleteDispatchKeepsDeduplication(string? binding)
    {
        var path = Path.Combine(TestDirs.New(), "history.jsonl");
        var at = DateTimeOffset.UtcNow;
        var row = new JsonObject
        {
            ["messageId"] = "original", ["state"] = "Handed", ["updatedAt"] = at.ToUnixTimeMilliseconds(),
        };
        if (binding is not null) row["dispatch"] = JsonNode.Parse(binding);
        File.WriteAllText(path + ".prompt-receipts.json", new JsonObject { ["steer:test"] = row }.ToJsonString());
        var receipt = new SessionJournal(path, 5000, true).ReservePromptReceipt("steer:test", at);
        Assert.IsTrue(receipt.Existing);
        Assert.AreEqual("original", receipt.MessageId);
        Assert.AreEqual(SessionJournal.PromptReceiptState.Handed, receipt.State);
        Assert.IsNull(receipt.Dispatch);
    }

    // One trace across both writers. The harness loses the steer response and its
    // cold history omits the spawn result and all service-specific provenance.
    [TestMethod]
    [DataRow(false, false, false, false)]
    [DataRow(true, false, false, false)]
    [DataRow(false, true, false, false)]
    [DataRow(true, true, false, false)]
    [DataRow(false, false, true, false)]
    [DataRow(true, false, true, false)]
    [DataRow(false, true, true, false)]
    [DataRow(true, true, true, false)]
    [DataRow(false, false, true, true)]
    [DataRow(true, false, true, true)]
    [DataRow(false, true, true, true, true)]
    [DataRow(true, true, true, true, true)]
    public async Task NativeTraceAcrossHostLossAndColdRebuild(bool versioned, bool settled, bool acknowledged, bool late,
        bool contentResult = false)
    {
        // Opening clients, replacing a host and flushing SQLite can exhaust a
        // single 30s budget on the Windows runner before cold recovery begins.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        const string name = "claude-acp", child = "worker", assignment = "job";
        const string running = """{"sessionUpdate":"state_update","state":"running","background":[]}""";
        const string open = """{"sessionUpdate":"tool_call_update","toolCallId":"spawn","name":"mcp__gorynych__spawn_session","title":"Delegate","status":"in_progress"}""";
        const string chunk = """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"spawn","content":{"type":"content","content":{"type":"text","text":"chunk"}}}""";
        const string summary = """{"sessionUpdate":"compaction_summary_chunk","compactionId":"compact","content":{"type":"text","text":"summary"}}""";
        var result = contentResult
            ? """{"sessionUpdate":"tool_call_update","toolCallId":"spawn","content":[{"type":"content","content":{"type":"text","text":"{\"session_id\":\"worker\",\"assignment_id\":\"job\"}"}}],"status":"completed"}"""
            : """{"sessionUpdate":"tool_call_update","toolCallId":"spawn","rawOutput":{"session_id":"worker","assignment_id":"job"},"status":"completed"}""";
        const string terminal = """{"sessionUpdate":"terminal_update","terminalId":"monitor","cwd":null}""";
        const string idle = """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"terminal","terminalId":"monitor"}]}""";
        const string sparse = """{"sessionUpdate":"tool_call_update","toolCallId":"spawn","name":"mcp__gorynych__spawn_session","title":"Delegate","status":"completed"}""";
        var dir = TestDirs.New();
        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var samples = new ConcurrentQueue<NativeHostSample>();
        int executions = 0, insertions = 0;
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true}}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    Interlocked.Increment(ref executions);
                    await Emit(transport.Rpc, running);
                    await Emit(transport.Rpc, open);
                    return new JsonObject { ["messageId"] = "native-prompt" };
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref insertions);
                    inserted.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return AcpSteering.Result(AcpSteering.Injected);
                case "session/resume":
                    if (req.Params?["replayFrom"] is not null)
                    {
                        await Emit(transport.Rpc, sparse);
                        await Emit(transport.Rpc, """{"sessionUpdate":"replay_complete"}""");
                    }
                    await Emit(transport.Rpc, """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                    return new JsonObject { ["sessionId"] = Session };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });

        var shadow = new NativeHostShadow();
        var adapter = new V2Upstream(agent, shadow: shadow);
        var hosts = new InProcessHosts(_ => adapter) { Shadow = shadow };
        Conductor Start() => new(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "trace", AcpV2 = true, ObserveNative = samples.Enqueue,
            Hosts = hosts, HostToken = InProcessHosts.Token, WriteV2JournalRecords = versioned,
        }, [adapter]);
        Task<Conductor.InsertResult> Steer(Conductor service) => service.SubmitInsertOnlyAsync(Session,
            [new TextContent { Text = "adjust" }], "trace-steer", ct);
        void Once()
        {
            Assert.AreEqual(1, Volatile.Read(ref insertions), "native insertions");
            Assert.AreEqual(1, Volatile.Read(ref executions), "native executions");
        }

        DispatchExecution? dispatch = null;
        string reportId, attemptId, messageId, steerId, creationGeneration;
        await using (var service = Start())
        {
            hosts.Service = service;
            await service.StartupReportRecovery.WaitAsync(ct);
            await using var live = await ConnectAsync(service, 2, ct);
            await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            var native = agent.Current!.Rpc;
            // A correctly shaped sample on an unnegotiated path must not enter the queue.
            // Seven real negotiated samples below serve as the ordered barrier.
            var owner = service.Agent(name);
            var connection = owner.RouteOf(Session)!;
            var unsolicited = new JsonObject
            {
                ["_meta"] = new JsonObject { [NativeHostShadow.Key] = new JsonObject
                {
                    ["attachment"] = Guid.NewGuid().ToString("D"), ["sequence"] = 1L,
                    ["sessionId"] = Session, ["history"] = false, ["update"] = JsonNode.Parse(running),
                } },
            };
            await service.OnAgentNotificationAsync(owner, GorynychProtocol.MethodHostState,
                unsolicited, connection.Rpc, connection.HostId);
            await live.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            await LinkHarness.Until(() => live.Rows.Any(row => (string?)row["toolCallId"] == "spawn"),
                "native tool opened").WaitAsync(ct);
            var steer = Steer(service);
            try
            {
                await Task.WhenAny(steer, inserted.Task).WaitAsync(ct);
                if (!inserted.Task.IsCompleted) Assert.Fail($"Unexpected steer outcome {(await steer).Outcome}");
                var stale = JsonNode.Parse(idle)!.AsObject();
                stale["promptId"] = "previous-execution";
                await service.Feed(Session).ObserveUpstreamForegroundAsync(stale, connection.Rpc);
                if (acknowledged && !late)
                {
                    release.TrySetResult();
                    Assert.AreEqual(Conductor.InsertOutcome.Injected, (await steer.WaitAsync(ct)).Outcome);
                }
                service.Store.Update(child, name, r => r.PendingSpawn = true, durable: true);
                var committed = service.Store.CommitSpawnAssignment(child, assignment, parentSessionId: Session);
                creationGeneration = (string)committed.SpawnAssignment!["generation"]!;
                Assert.IsFalse(string.IsNullOrWhiteSpace(creationGeneration));
                if (late)
                {
                    var completed = JsonNode.Parse(result)!;
                    if (contentResult)
                    {
                        var block = completed["content"]![0]!["content"]!;
                        var payload = JsonNode.Parse((string)block["text"]!)!;
                        payload["generation"] = creationGeneration;
                        block["text"] = payload.ToJsonString();
                    }
                    else completed["rawOutput"]!["generation"] = creationGeneration;
                    result = completed.ToJsonString();
                }
                await Emit(native, chunk);
                await Emit(native, summary);
                await Emit(native, result);
                await Emit(native, terminal);
                await Emit(native, idle);
                await LinkHarness.Until(() => samples.Count >= 7, "native events", 4000).WaitAsync(ct);
                await LinkHarness.Until(() => live.Rows.Any(Background), "monitor during unresolved handoff").WaitAsync(ct);
                Assert.AreEqual("idle", (string?)samples.Last().Observation.Update["state"]);
                var captured = samples.ToArray();
                var expected = new[] { running, open, chunk, summary, result, terminal, idle };
                Assert.HasCount(expected.Length, captured);
                for (int i = 0; i < expected.Length; i++)
                {
                    Assert.AreEqual(i + 1L, captured[i].Sequence);
                    Assert.AreEqual(captured[0].Attachment, captured[i].Attachment);
                    Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected[i]), captured[i].Observation.Update));
                }
                Assert.IsNotNull(captured[0].Observation.ForegroundInterval);
                Assert.IsTrue(captured.All(s => s.Observation.ForegroundInterval == captured[0].Observation.ForegroundInterval));
                var link = new SpawnLink(Session, "spawn", child, assignment);
                var evidence = RuntimeSpawnLinks.ResolveEvidence(captured.Select(s => s.Observation), service.Store.Get).Single();
                Assert.AreEqual(link, evidence.Link);
                Assert.AreEqual(contentResult ? "tool_call_update.content" : "tool_call_update.rawOutput", evidence.ToolEvidenceSource);
                // Model the future reliable ingress with the producer's original patches.
                // Shadow samples above are comparison data only.
                var original = RuntimeSpawnLinks.ResolveEvidence(expected.Select(json =>
                    new NativeSessionUpdate(Session, null, JsonNode.Parse(json)!.AsObject())), service.Store.Get).Single();
                Assert.AreEqual(original, evidence);
                Assert.AreEqual(late ? creationGeneration : null, original.OriginalGeneration);
                Assert.AreEqual(late ? SpawnOriginResult.Recorded : SpawnOriginResult.Unknown,
                    RuntimeSpawnLinks.Record(service.Store, original));
                await LinkHarness.Until(() => live.Rows.Any(row => Background(row) && (string?)row["state"] == "idle" &&
                    (string?)row["stopReason"] == "end_turn"), "native end independent of steering", 4000).WaitAsync(ct);
                if (!acknowledged || late)
                {
                    Assert.IsTrue(service.Feed(Session).HasSteeringInFlight);
                    Assert.IsFalse(steer.IsCompleted);
                    Assert.IsEmpty(service.Feed(Session).Journal.EndMarkedPromptIds());
                }
                Assert.HasCount(1, live.Rows.Where(row => row["stopReason"] is not null));
                CheckBackground(live.Rows);
                CheckContent(live.Rows, live: true);
                foreach (var replay in new[] { false, true })
                {
                    await using var reader = await ConnectAsync(service, 2, ct);
                    await Resume(reader, replay);
                    CheckBackground(reader.Rows);
                    Assert.AreEqual("idle", (string?)reader.Rows.Last(Background)["state"]);
                    if (replay) CheckContent(reader.Rows, live: false);
                    if (replay)
                        Assert.AreEqual(link, RuntimeSpawnLinks.Resolve(reader.Rows.Select(row =>
                            new NativeSessionUpdate(Session, null, row)), service.Store.Get).Single());
                    else Assert.IsFalse(reader.Rows.Any(row => (string?)row["toolCallId"] == "spawn"));
                    Once();
                }
                if (late)
                {
                    release.TrySetResult();
                    var accepted = await steer.WaitAsync(ct);
                    Assert.AreEqual(Conductor.InsertOutcome.Injected, accepted.Outcome);
                    var log = service.Feed(Session).Journal;
                    await LinkHarness.Until(() => log.EndMarkedPromptIds().Count > 0, "delayed end marker").WaitAsync(ct);
                    var rows = log.ReadAll().ToArray();
                    var insertion = Array.FindIndex(rows, row => (string?)row["messageId"] == accepted.MessageId);
                    var end = Array.FindIndex(rows, row => (string?)row["_meta"]?[GorynychProtocol.MetaAgentTurn] == "ended");
                    Assert.IsTrue(insertion >= 0 && insertion < end, "journal orders accepted steer before the end");
                    await Emit(native, """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                    await LinkHarness.Until(() => live.Rows.Last(row => row["state"] is not null)["background"] is JsonArray { Count: 0 },
                        "live tail after settlement").WaitAsync(ct);
                    Assert.HasCount(1, live.Rows.Where(row => row["stopReason"] is not null));
                }
                await hosts.KillAsync(name);
                var outcome = await steer.WaitAsync(ct);
                Assert.AreEqual(acknowledged ? Conductor.InsertOutcome.Injected : Conductor.InsertOutcome.Uncertain, outcome.Outcome);
                steerId = outcome.MessageId;
                dispatch = outcome.Dispatch;
                Assert.AreEqual(acknowledged, dispatch is not null);
                if (dispatch is not null)
                {
                    var originalPrompt = service.Feed(Session).Journal.ReadAll().Single(row =>
                        (string?)row["messageId"] == dispatch.PromptMessageId);
                    Assert.AreEqual("work", (string?)originalPrompt["content"]?["text"]);
                    Assert.AreEqual(dispatch.PromptId, (string?)originalPrompt["_meta"]?[GorynychProtocol.MetaPromptId]);
                }
            }
            finally { release.TrySetResult(); }

            var parent = service.Store.Get(Session)!;
            await LinkHarness.Until(() => service.HostOf(parent).RouteOf(Session) is null ||
                agent.Current?.Rpc != native, "route retired").WaitAsync(ct);
            await service.EnsureLiveAsync(parent, ct);
            Assert.AreNotSame(native, agent.Current!.Rpc);
            Once();
            await Retry(service, steerId);

            // Seed Coordination at the crash boundary after dispatch. The
            // claim is real, but no second native steer is issued by this fixture.
            var store = service.ReportStorage;
            reportId = store.Reserve(new ReportIdentity("turn", child, Session,
                ReportCause.Delegation, "prompt", assignment, "message")).ReportId;
            using (var capture = store.OpenCapture(reportId))
            {
                capture.Append("result");
                capture.Seal("ended");
                store.Commit(reportId, capture);
            }
            store.AcknowledgeProducer(reportId);
            var claim = store.ClaimDelivery(reportId, Session, "host", "generation", "steer");
            attemptId = claim.AttemptId;
            messageId = claim.MessageId;
            store.StartDelivery(reportId, attemptId);
            if (settled) store.SettleReportSteer(reportId, Session, attemptId, injected: true);
            await HostTests.RestartAsync(service);
            hosts.Service = null;
        }
        hosts.BreakAll();

        var path = Path.Combine(dir, "journal", SessionJournal.FileNameFor(Session));
        var journal = new SessionJournal(path, 5000, versioned);
        var input = new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = messageId,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "result" },
        };
        var tool = new UpstreamV2Updates().Convert(JsonNode.Parse(sparse)!.AsObject())!;
        var plan = HistoryCatchUp.Make([], [tool, input], HistoryCatchUp.Replayed.All, "Claude");
        journal.Replace(plan.Updates, DateTimeOffset.UtcNow, null, false);
        var overlay = new SessionStore(Path.Combine(dir, "gorynych.db"));
        overlay.Update(Session, name, r => { r.HostSeen = null; r.OtherHostSeen = null; }, durable: true);
        ct.ThrowIfCancellationRequested();
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        await using var cold = Start();
        hosts.Service = cold;
        await cold.StartupReportRecovery.WaitAsync(ct);
        var status = settled ? "completed" : "uncertain";
        await LinkHarness.Until(() => cold.ReportStorage.GetReport(reportId).Status == status,
            "delivery reconciliation").WaitAsync(ct);
        Assert.AreEqual(attemptId, cold.ReportStorage.GetReport(reportId).Delivery?.AttemptId);
        Assert.AreEqual(assignment, cold.Store.Get(child)?.SpawnAssignmentId);
        Assert.AreEqual(creationGeneration, (string?)cold.Store.Get(child)?.SpawnAssignment?["generation"]);
        var restored = RuntimeSpawnLinks.Restore(cold.Store, child, creationGeneration, Session, Session);
        if (late)
        {
            Assert.AreEqual(new SpawnToolEvidence(new(Session, "spawn", child, assignment), Session,
                contentResult ? "tool_call_update.content" : "tool_call_update.rawOutput", creationGeneration), restored);
            Assert.IsNull(cold.Store.ReadSpawnOrigin(child, creationGeneration)!.ParentExecutionId);
        }
        else Assert.IsNull(restored);
        var rebuilt = cold.Feed(Session).Journal.ReadModel().ToArray();
        Assert.IsTrue(rebuilt.Any(row => (string?)row["messageId"] == messageId));
        Assert.IsTrue(rebuilt.Any(row => (string?)row["toolCallId"] == "spawn"));
        Assert.IsEmpty(RuntimeSpawnLinks.Resolve(rebuilt.Select(row => new NativeSessionUpdate(Session, null, row)),
            cold.Store.Get), "missing spawn outcome cannot establish a tool link");
        Once();
        await using var reopened = await ConnectAsync(cold, 2, ct);
        await Resume(reopened, true);
        Assert.IsFalse(reopened.Rows.Any(Background));
        Assert.IsTrue(reopened.Rows.Any(row => (string?)row["toolCallId"] == "spawn"));
        Assert.IsEmpty(RuntimeSpawnLinks.Resolve(reopened.Rows.Select(row =>
            new NativeSessionUpdate(Session, null, row)), cold.Store.Get));
        Assert.AreEqual(status, cold.ReportStorage.GetReport(reportId).Status);
        Once();
        await Retry(cold, steerId);

        async Task Retry(Conductor service, string id)
        {
            var retry = await Steer(service);
            Assert.AreEqual(acknowledged ? Conductor.InsertOutcome.Injected : Conductor.InsertOutcome.Uncertain, retry.Outcome);
            Assert.AreEqual(id, retry.MessageId);
            Assert.AreEqual(dispatch, retry.Dispatch);
            Once();
        }
        static Task Emit(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        static bool Background(JsonObject row) =>
            row["background"] is JsonArray { Count: 1 } work && (string?)work[0]?["terminalId"] == "monitor";
        static void CheckContent(IEnumerable<JsonObject> rows, bool live)
        {
            Assert.HasCount(1, rows.Where(row => (string?)row["sessionUpdate"] == "compaction_summary_chunk" &&
                (string?)row["content"]?["text"] == "summary"));
            var chunks = rows.Where(row => (string?)row["sessionUpdate"] == "tool_call_content_chunk").ToArray();
            Assert.HasCount(live ? 1 : 0, chunks);
            if (live) Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(chunk), chunks.Single()));
            Assert.AreEqual(!live, rows.Any(row => (string?)row["toolCallId"] == "spawn" &&
                row["content"] is JsonArray { Count: 1 } content && (string?)content[0]?["content"]?["text"] == "chunk"));
        }
        static void CheckBackground(IEnumerable<JsonObject> rows)
        {
            Assert.IsTrue(rows.Any(Background));
            Assert.IsTrue(rows.TakeWhile(row => !Background(row)).Any(row =>
                (string?)row["terminalId"] == "monitor" && (string?)row["sessionUpdate"] == "terminal_update"));
        }
        async Task Resume(V2Wire reader, bool replay)
        {
            var args = new JsonObject { ["sessionId"] = Session, ["cwd"] = Path.GetTempPath() };
            if (replay) args["replayFrom"] = new JsonObject { ["type"] = "start" };
            await reader.Rpc.SendRequestAsync("session/resume", args, ct);
            Assert.HasCount(replay ? 1 : 0, reader.Rows.Where(row => (string?)row["sessionUpdate"] == "replay_complete"));
        }
    }

    [TestMethod]
    public async Task NativeShadowCannotBlockPermissionOrPrompt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        const string name = "claude-acp";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    Task Emit(string json) => transport.Rpc.SendNotificationAsync("session/update",
                        new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
                    await Emit("""{"sessionUpdate":"state_update","state":"running"}""");
                    await Emit("""{"sessionUpdate":"user_message_chunk","messageId":"prompt","content":{"type":"text","text":"work"}}""");
                    await entered.Task.WaitAsync(token);
                    for (int i = 0; i < 96; i++)
                        await Emit("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"pending","title":"Run"}""");
                    var allowed = await transport.Rpc.SendRequestAsync("session/request_permission", JsonNode.Parse("""
                        {"sessionId":"v2-face-session","title":"Allow?","subject":{"type":"tool_call","toolCall":{"toolCallId":"tool"}},
                         "options":[{"optionId":"allow","name":"Allow once","kind":"allow_once"},{"optionId":"deny","name":"Deny","kind":"reject_once"}]}
                        """), token);
                    answered.TrySetResult((string?)allowed?["outcome"]?["optionId"]);
                    await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
                    return new JsonObject { ["messageId"] = "prompt" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var shadow = new NativeHostShadow();
        var adapter = new V2Upstream(agent, shadow: shadow);
        var hosts = new InProcessHosts(_ => adapter) { Shadow = shadow };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "blocked", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
            ObserveNative = _ =>
            {
                if (entered.TrySetResult()) unblock.Task.Wait(ct);
            },
        }, [adapter]);
        hosts.Service = service;
        await using var client = await ConnectAsync(service, 2, ct, _ => Select("allow"));
        try
        {
            await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            await client.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            Assert.AreEqual("allow", await answered.Task.WaitAsync(ct));
            await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["stopReason"] == "end_turn"),
                "ordinary traffic progressed during blocked observation").WaitAsync(ct);
        }
        finally { unblock.TrySetResult(); }
    }

    [TestMethod]
    public async Task RejectConflictingNativeChildBeforeNotification()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "routes", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        async Task<string> Root() => (string)(await client.Rpc.SendRequestAsync("session/new",
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct))!["sessionId"]!;
        var a = await Root();
        var b = await Root();
        Assert.AreNotEqual(a, b);
        var target = service.Feed(a).Clients().Single();
        Assert.AreSame(target, service.Feed(b).Clients().Single());
        Task<bool> Send(string root, string parent, string child, bool inline = false)
        {
            var row = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child };
            if (inline) row["state"] = JsonNode.Parse("""{"state":"idle","background":[{"type":"terminal","terminalId":"leak"}]}""");
            return service.Feed(root).SendNativeV2Async(target, new(parent, parent == root ? null : root, row), ct);
        }
        Assert.IsTrue(await Send(a, a, "worker"));
        Assert.IsTrue(await Send(a, a, "sibling"));
        Assert.IsFalse(await Send(b, b, "worker"));
        Assert.IsFalse(await Send(b, b, "worker", true));
        Assert.IsFalse(await Send(a, "sibling", "worker"));
        Assert.IsTrue(await Send(a, a, "barrier"));
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["sessionId"] == "barrier"), "route barrier").WaitAsync(ct);
        Assert.HasCount(1, client.RoutedRows.Where(r => (string?)r.Update["sessionId"] == "worker"));
        Assert.IsFalse(client.Rows.Any(row => (string?)row["terminalId"] == "leak"));
    }
}
