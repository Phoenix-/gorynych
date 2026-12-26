using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("claude-acp", "tree-nested")]
    [DataRow("codex-acp", "tree-nested")]
    [DataRow("claude-acp", "tree-root-first")]
    [DataRow("codex-acp", "tree-child-first")]
    [DataRow("claude-acp", "tree-early")]
    [DataRow("codex-acp", "tree-no-state")]
    [DataRow("claude-acp", "tree-missing")]
    [DataRow("codex-acp", "tree-duplicate")]
    [DataRow("claude-acp", "tree-content")]
    [DataRow("codex-acp", "tree-reference")]
    [DataRow("claude-acp", "standalone")]
    [DataRow("codex-acp", "standalone")]
    [DataRow("claude-acp", "monitor")]
    [DataRow("codex-acp", "monitor")]
    [DataRow("codex-acp", "tool-reordered")]
    [DataRow("claude-acp", "cleared")]
    [DataRow("codex-acp", "bytes")]
    [DataRow("claude-acp", "tool-id")]
    [DataRow("claude-acp", "follow-replay")]
    [DataRow("codex-acp", "follow-receipt")]
    [DataRow("claude-acp", "follow-cancel")]
    [DataRow("codex-acp", "follow-route")]
    [DataRow("codex-acp", "meta-changed")]
    [DataRow("codex-acp", "header-swap")]
    [DataRow("claude-acp", "writer-swap")]
    [DataRow("codex-acp", "sqlite-swap")]
    [DataRow("claude-acp", "receipt")]
    [DataRow("codex-acp", "cancel")]
    [DataRow("claude-acp", "exact")]
    [DataRow("codex-acp", "exact")]
    [DataRow("claude-acp", "evict")]
    [DataRow("codex-acp", "id")]
    [DataRow("claude-acp", "id")]
    [DataRow("codex-acp", "order")]
    [DataRow("claude-acp", "changed")]
    [DataRow("codex-acp", "duplicate")]
    [DataRow("claude-acp", "reuse")]
    [DataRow("codex-acp", "missing")]
    [DataRow("claude-acp", "split")]
    public async Task NativeHandoffRequiresExactOverlap(string name, string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "capture.db");
        var scope = new NativeScope(name, Session);
        const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        const string late = """{"sessionUpdate":"agent_message_chunk","messageId":"late","content":{"type":"text","text":"late"}}""";
        bool work = scenario is "tool-reordered" or "header-swap" or "monitor" or "cleared" or "bytes" or "tool-id";
        const string terminal = """{"sessionUpdate":"terminal_update","terminalId":"term","output":{"data":"AAE="}}""";
        const string tool = """{"sessionUpdate":"tool_call_update","toolCallId":"watch","title":"Monitor","status":"in_progress","content":[]}""";
        const string watching = """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"tool_call","toolCallId":"watch"},{"type":"terminal","terminalId":"term"}]}""";
        bool tree = scenario.StartsWith("tree-", StringComparison.Ordinal);
        var calls = 0;
        Guid? previous = null;
        string? serviceId = null;
        static Task Emit(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        foreach (var replacement in new[] { false, true })
        {
            var store = new SqliteNativeIngressStore(path);
            var ingress = new NativeIngress(64, 65536, trackPublication: true);
            var agent = new ScriptedAdapter(name, async (transport, req, _) =>
            {
                var rpc = transport.Rpc;
                switch (req.Method)
                {
                    case "initialize":
                        return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                    case "session/new":
                        return new JsonObject { ["sessionId"] = Session };
                    case "session/prompt":
                    case GorynychProtocol.MethodSteering:
                        Interlocked.Increment(ref calls);
                        await Emit(rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                        return new JsonObject { ["messageId"] = "native-prompt" };
                    case "session/resume":
                        Assert.IsTrue(replacement);
                        Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                        const string user = """{"sessionUpdate":"user_message","messageId":"native-prompt","content":[{"type":"text","text":"work"}]}""";
                        const string reply = """{"sessionUpdate":"agent_message","messageId":"a","content":[{"type":"text","text":"done"}]}""";
                        if (scenario == "duplicate") await Emit(rpc, user);
                        if (scenario == "order") await Emit(rpc, reply);
                        await Emit(rpc, scenario == "id" ? user.Replace("native-prompt", "other") : user);
                        if (scenario is not ("missing" or "order"))
                            await Emit(rpc, scenario switch
                            {
                                "follow-route" => reply.Insert(1, "\"_meta\":null,"),
                                "meta-changed" => reply.Insert(1, "\"_meta\":{\"extra\":1},"),
                                "changed" => reply.Replace("done", "other"),
                                "split" => reply.Replace("done", "do\"},{\"type\":\"text\",\"text\":\"ne"),
                                _ => reply,
                            });
                        if (work)
                        {
                            await Emit(rpc, scenario == "bytes" ? terminal.Replace("AAE=", "AAI=") : terminal);
                            await Emit(rpc, scenario == "tool-id" ? tool.Replace("watch", "other") : tool);
                        }
                        if (tree)
                        {
                            await EmitTreeAsync(rpc, scenario, true);
                            return new JsonObject();
                        }
                        await Emit(rpc, """{"sessionUpdate":"replay_complete"}""");
                        if (scenario == "follow-route")
                        {
                            await Emit(rpc, """{"sessionUpdate":"session_info_update","title":"OK","_meta":null}""");
                            await Emit(rpc, """{"sessionUpdate":"usage_update","used":17,"size":4096}""");
                        }
                        await Emit(rpc, scenario == "reuse" ? late.Replace("\"messageId\":\"late\"", "\"messageId\":\"a\"") : late);
                        await Emit(rpc, scenario is "monitor" or "header-swap" ? watching : idle);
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
                    DataDirectory = dir, ServiceId = "handoff", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
                }, [adapter]);
                hosts.Service = service;
                if (!replacement)
                {
                    await using var live = await ConnectAsync(service, 2, ct);
                    await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
                    var feed = service.Feed(Session);
                    await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, store, null, ct);
                    Assert.IsNotNull(writer);
                    Assert.IsTrue(await writer.ArmDialogueAsync(feed, ct));
                    var rpc = agent.Current!.Rpc;
                    await Emit(rpc, idle);
                    await LinkHarness.Until(() => ingress.Capture(Session) != null, "opening").WaitAsync(ct);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var run = writer.RunAsync(TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(10), stop.Token, dialogue: feed);
                    await LinkHarness.Until(() => store.ReadCheckpoint(scope) != null, "base").WaitAsync(ct);
                    var answer = await live.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
                    serviceId = (string)answer!["messageId"]!;
                    // Client acceptance can precede upstream dispatch.
                    await LinkHarness.Until(() => ingress.Capture(Session)?.Rows.Any(row =>
                        (string?)row.Update["state"] == "running") == true, "native running").WaitAsync(ct);
                    const string answerChunk = """{"sessionUpdate":"agent_message_chunk","messageId":"a","content":{"type":"text","text":"done"}}""";
                    if (scenario != "tool-reordered") await Emit(rpc, answerChunk);
                    if (tree) await EmitTreeAsync(rpc, scenario, false);
                    if (work)
                    {
                        await Emit(rpc, terminal);
                        await Emit(rpc, tool);
                    }
                    if (scenario == "tool-reordered") await Emit(rpc, answerChunk);
                    await Emit(rpc, (work ? watching : idle).Replace("\"background\"", "\"stopReason\":\"end_turn\",\"background\""));
                    await LinkHarness.Until(() => SessionFeed.ReadDialogue(scope, store) is
                        { Inputs: [{ NativeId: "native-prompt" }] } snapshot &&
                        (string?)snapshot.RootState["stopReason"] == "end_turn", "bound idle dialogue").WaitAsync(ct);
                    stop.Cancel();
                    Assert.AreEqual(AgentHost.NativeWriter.Stop.Cancelled, await run.WaitAsync(ct));
                    previous = store.ReadRoute(scope)!.Value.Token;
                }
                else
                {
                    var before = SessionFeed.ReadDialogue(scope, store)!;
                    var saved = store.ReadDialogueData(scope);
                    await using var client = await TestClient.ConnectAsync(service, "test");
                    await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                    {
                        ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name }
                    }, ct);
                    await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, store, previous, ct);
                    Assert.IsNotNull(writer);
                    Assert.AreEqual(tree ? NativeIngress.ResumeCoverage.Child : NativeIngress.ResumeCoverage.RootProjection, ingress.InspectResume(Session));
                    var sample = await writer.ObserveReplacementAsync(null, ct);
                    if (scenario is "tree-root-first" or "tree-child-first" or "tree-nested")
                    {
                        Assert.IsNotNull(sample);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        var retained = new SqliteNativeIngressStore(path).ReadContinuation(scope, sample);
                        Assert.IsNotNull(retained);
                        Assert.AreEqual("idle", (string?)retained.LastState["state"]);
                        await CheckObserverAsync(writer, service.Feed(Session), sample, ct);
                        var links = RuntimeSpawnLinks.References(retained);
                        Assert.HasCount(scenario == "tree-nested" ? 2 : 1, links);
                        Assert.Contains(new RuntimeSpawnLinks.SessionReference(Session, Session, "delegate", "child"), links);
                        Assert.IsNull(service.Store.ReadSpawnOrigin("child"));
                        if (scenario == "tree-nested")
                        {
                            Assert.Contains(new RuntimeSpawnLinks.SessionReference(Session, "child", "delegate", "leaf"), links);
                            Assert.AreEqual("child", (string?)retained.LastState["background"]![0]!["sessionId"]);
                            ingress.Append(new("child", Session, JsonNode.Parse(
                                """{"sessionUpdate":"tool_call_update","toolCallId":"delegate","content":null}""")!.AsObject()));
                            var cleared = await writer.ObserveReplacementAsync(sample, ct);
                            Assert.IsNotNull(cleared);
                            Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, cleared));
                            Assert.IsNull(store.ReadContinuation(scope, sample));
                            Assert.AreEqual("child", RuntimeSpawnLinks.References(store.ReadContinuation(scope, cleared)!).Single().Child);
                            ingress.Append(new("child", Session, JsonNode.Parse(
                                """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"delegate","content":{"type":"session","sessionId":"leaf"}}""")!.AsObject()));
                            var restored = await writer.ObserveReplacementAsync(cleared, ct);
                            Assert.IsNotNull(restored);
                            Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, restored));
                            CollectionAssert.AreEquivalent(links, RuntimeSpawnLinks.References(store.ReadContinuation(scope, restored)!));
                        }
                        var child = retained.Rows.Single(r => r.SessionId == "child" && r.Update["state"] != null);
                        Assert.AreEqual(Session, child.OwnerSessionId);
                        Assert.AreEqual("running", (string?)child.Update["state"]);
                        Assert.IsFalse(retained.Rows.Any(r => r.History || (string?)r.Update["sessionUpdate"] == "replay_complete"));
                        Assert.AreEqual(1, retained.Rows.Count(r => (string?)r.Update["messageId"] == "fresh"));
                    }
                    else if (scenario == "tool-reordered")
                    {
                        Assert.IsNull(sample);
                        await using var rejected = new ObserverWire(writer);
                        await rejected.InitializeAsync(ct);
                        var result = await rejected.Output.FollowAsync(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), ct);
                        Assert.AreEqual(AgentHost.NativeWriter.Stop.InvalidResponse, result);
                        await rejected.FlushAsync(ct);
                        Assert.IsEmpty(rejected.Rows);
                        Assert.IsNull(store.ReadContinuation(scope));
                    }
                    else if (scenario.StartsWith("follow-", StringComparison.Ordinal))
                    {
                        Assert.IsNotNull(sample);
                        await CheckFollowAsync(writer, service.Feed(Session), store, scope, ingress, sample,
                            () => Emit(agent.Current!.Rpc, late), scenario, ct);
                    }
                    else if (scenario is "writer-swap" or "sqlite-swap" or "header-swap")
                    {
                        Assert.IsNotNull(sample);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        await CheckObserverFenceAsync(service.Agent(name), store, scope, writer, sample,
                            scenario, ct);
                    }
                    else if (scenario is "receipt" or "cancel")
                    {
                        Assert.IsNotNull(sample);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        await CheckInterruptedObserverAsync(writer, service.Feed(Session), sample, scenario, ct);
                    }
                    else if (scenario == "standalone")
                    {
                        Assert.IsNotNull(sample);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        await CheckStandaloneTerminal(writer, store, path, scope, ingress, sample, ct);
                    }
                    else if (scenario is "monitor" or "cleared")
                    {
                        Assert.IsNotNull(sample);
                        Assert.HasCount(2, before.RootState["background"]!.AsArray());
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(scenario == "monitor" ? watching : idle),
                            sample.CurrentState));
                        if (scenario == "monitor")
                            await CheckMonitorExit(writer, store, path, scope, ingress, sample, ct);
                        else
                        {
                            var view = new SqliteNativeIngressStore(path).ReadContinuation(scope)!;
                            Assert.IsEmpty(view.LastState["background"]!.AsArray());
                            Assert.IsFalse(view.Rows.Any(row => row.Update.ContainsKey("exitStatus") ||
                                row.Update.ContainsKey("status")));
                        }
                    }
                    else if (scenario is "exact" or "evict")
                    {
                        Assert.IsNotNull(sample, before.RootState.ToJsonString());
                        Assert.AreEqual(serviceId, sample.Previous.Inputs.Single().Id);
                        Assert.AreNotEqual(before.Checkpoint.Connection, sample.Next.Connection);
                        Assert.AreEqual("idle", (string?)sample.CurrentState["state"]);
                        Assert.AreEqual("late", (string?)sample.Delta.First().Update["messageId"]);
                        Assert.IsNull(await writer.ObserveReplacementAsync(sample with
                        {
                            Previous = sample.Previous with { Digest = "other" }
                        }, ct));
                        Assert.IsEmpty((await writer.ObserveReplacementAsync(sample, ct))!.Delta);
                        Assert.IsNull(sample.PreviousEnd);
                        Assert.IsNull(sample.PreviousPrefix);
                        Assert.IsNull(store.ReadContinuation(scope));
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, sample));
                        // A verified overlap does not establish a publication chain on resume.
                        Assert.AreEqual(SessionFeed.ContinuationBoundary.Untracked,
                            await writer.ProbeContinuationAsync(service.Feed(Session), sample, ct));
                        await CheckObserverAsync(writer, service.Feed(Session), sample, ct);
                        await using var observer = new ObserverWire(writer);
                        await observer.InitializeAsync(ct);
                        Assert.IsNotNull(await observer.Output.PublishAsync(sample, ct));
                        await observer.FlushAsync(ct);
                        var initialFrames = observer.Rows.Count;
                        // Simulate a lost reply. Reopen SQLite without changing the route.
                        var reopened = new SqliteNativeIngressStore(path);
                        Assert.AreEqual(NativeCommitResult.Unchanged, reopened.CommitContinuation(scope, sample));
                        var first = reopened.ReadContinuation(scope)!;
                        Assert.AreEqual(sample.Next, first.End);
                        Assert.AreEqual(sample.Marker, first.Marker);
                        Assert.AreEqual(before.Digest, first.Previous.Digest);
                        Assert.AreEqual(serviceId, first.Previous.Inputs.Single().Id);
                        Assert.IsTrue(JsonNode.DeepEquals(sample.CurrentState, first.LastState));

                        // The connection advances without adding a row to this root.
                        ingress.Created("other", ingress.BeforeNew());
                        ingress.Append(new("other", null, JsonNode.Parse(idle)!.AsObject()));
                        var empty = await writer.ObserveReplacementAsync(sample, ct);
                        Assert.IsNotNull(empty);
                        Assert.IsEmpty(empty.Delta);
                        Assert.AreEqual(sample.Next, empty.PreviousEnd);
                        Assert.AreEqual(sample.Prefix, empty.PreviousPrefix);
                        Assert.AreEqual(sample.Prefix.Count, empty.Prefix.Count);
                        Assert.AreNotEqual(sample.Prefix, empty.Prefix);
                        Assert.AreEqual(sample.Next.Position + 1, empty.Next.Position);
                        Assert.AreEqual(NativeCommitResult.Committed, reopened.CommitContinuation(scope, empty));
                        Assert.AreEqual(empty.Next, store.ReadContinuation(scope)!.End);
                        Assert.AreEqual(NativeCommitResult.Conflict, store.CommitContinuation(scope, sample));
                        Assert.IsNull(await observer.Output.PublishAsync(sample, ct));
                        Assert.AreEqual(empty.Next, (await observer.Output.PublishAsync(empty, ct))?.End);
                        await observer.FlushAsync(ct);
                        Assert.AreEqual(initialFrames, observer.Rows.Count);

                        ingress.Append(new(Session, null, JsonNode.Parse(late)!.AsObject()));
                        // A second observer missed the empty advance. Same row count,
                        // same new bytes, but a stale predecessor cannot extend the range.
                        var stale = await writer.ObserveReplacementAsync(sample, ct);
                        Assert.IsNotNull(stale);
                        Assert.AreEqual(NativeCommitResult.Conflict, reopened.CommitContinuation(scope, stale));
                        Assert.AreEqual(empty.Next, store.ReadContinuation(scope)!.End);
                        var next = await writer.ObserveReplacementAsync(empty, ct);
                        Assert.AreEqual(stale.Prefix, next!.Prefix);
                        Assert.AreEqual("late", (string?)next!.Delta.Single().Update["messageId"]);
                        Assert.AreEqual(empty.Next, next.PreviousEnd);
                        Assert.AreEqual(empty.Prefix, next.PreviousPrefix);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, next));
                        Assert.AreEqual(NativeCommitResult.Unchanged, reopened.CommitContinuation(scope, next));
                        Assert.AreEqual(next.Next, (await observer.Output.PublishAsync(next, ct))?.End);
                        Assert.AreEqual(next.Next, (await observer.Output.PublishAsync(next, ct))?.End);
                        await observer.FlushAsync(ct);
                        Assert.AreEqual(initialFrames + 1, observer.Rows.Count);
                        Assert.AreEqual("late", (string?)observer.Rows.Last().Patch["messageId"]);
                        if (scenario == "evict")
                            for (int i = 0; i < 65; i++)
                                ingress.Append(new(Session, null, JsonNode.Parse(idle)!.AsObject()));
                        else if (name == "claude-acp")
                        {
                            var route = store.ReadRoute(scope)!.Value;
                            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(
                                new NativeRouteChange(scope, route.Token, route.Connection)));
                        }
                        else ingress.BeginReplay(Session);
                        Assert.IsNull(await writer.ObserveReplacementAsync(next, ct));
                        Assert.IsNull(await observer.Output.PublishAsync(next, ct));
                        if (scenario == "exact" && name == "claude-acp")
                            Assert.AreEqual(NativeCommitResult.Conflict, reopened.CommitContinuation(scope, next));
                        var retained = new SqliteNativeIngressStore(path).ReadContinuation(scope)!;
                        Assert.AreEqual(next.Next, retained.End);
                        Assert.AreEqual(first.Rows.Count + 1, retained.Rows.Count);
                        Assert.AreEqual(2, retained.Rows.Count(row => (string?)row.Update["messageId"] == "late"));
                        Assert.AreEqual(next.Prefix, NativeRangeProof.Create(retained.Marker.Position,
                            retained.End, retained.Rows));
                    }
                    else Assert.IsNull(sample);
                    Assert.AreEqual(before.Checkpoint, store.ReadCheckpoint(scope));
                    Assert.AreEqual(saved, store.ReadDialogueData(scope));
                    Assert.AreEqual(1, calls);
                }
            }
            finally { hosts.BreakAll(); }
        }
    }

    static async Task EmitTreeAsync(JsonRpcConnection rpc, string scenario, bool replay)
    {
        Task Send(string target, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = target, ["update"] = JsonNode.Parse(json) });
        const string marker = """{"sessionUpdate":"replay_complete"}""";
        const string association = """{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}""";
        const string link = """{"sessionUpdate":"tool_call_update","toolCallId":"delegate","status":"completed","content":[{"type":"session","sessionId":"child"}]}""";
        const string message = """{"sessionUpdate":"agent_message","messageId":"a","content":[{"type":"text","text":"old"}]}""";
        const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        const string fresh = """{"sessionUpdate":"agent_message_chunk","messageId":"fresh","content":{"type":"text","text":"new"}}""";
        if (replay && scenario == "tree-early") await Send("child", message);
        await Send(Session, association);
        await Send(Session, replay && scenario == "tree-reference" ? link.Replace("child", "other") : link);
        if (replay && scenario != "tree-child-first")
        {
            await Send(Session, marker);
            await Send(Session, fresh);
            await Send(Session, scenario == "tree-nested"
                ? """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"subagent","sessionId":"child"}]}"""
                : idle);
        }
        await Send("child", replay && scenario == "tree-content" ? message.Replace("old", "changed") : message);
        if (scenario == "tree-nested")
        {
            await Send("child", association.Replace("child", "leaf"));
            await Send("child", link.Replace("child", "leaf"));
            if (replay) await Send("leaf", marker);
            await Send("leaf", idle);
        }
        if (!replay)
        {
            await Send("child", idle);
            return;
        }
        if (scenario != "tree-missing") await Send("child", marker);
        if (scenario == "tree-duplicate") await Send("child", marker);
        if (scenario != "tree-no-state") await Send("child", idle.Replace("idle", "running"));
        if (scenario == "tree-child-first")
        {
            await Send("child", fresh);
            await Send(Session, marker);
            await Send(Session, idle);
        }
    }

    static async Task CheckStandaloneTerminal(AgentHost.NativeWriter writer, SqliteNativeIngressStore store,
        string path, NativeScope scope, NativeIngress ingress, AgentHost.NativeWriter.Observation initial,
        CancellationToken ct)
    {
        void Append(string json) => ingress.Append(new(Session, null, JsonNode.Parse(json)!.AsObject()));
        Append("""{"sessionUpdate":"terminal_update","terminalId":"solo"}""");
        Append("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"solo"}]}""");
        var listed = await writer.ObserveReplacementAsync(initial, ct);
        Assert.IsNotNull(listed);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, listed));
        Assert.AreEqual("solo", (string?)store.ReadContinuation(scope)!.LastState["background"]![0]!["terminalId"]);
        Append("""{"sessionUpdate":"terminal_update","terminalId":"solo","exitStatus":{"exitCode":0}}""");
        Append("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        var exited = await writer.ObserveReplacementAsync(listed, ct);
        Assert.IsNotNull(exited);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, exited));
        var retained = new SqliteNativeIngressStore(path).ReadContinuation(scope)!;
        Assert.IsEmpty(retained.LastState["background"]!.AsArray());
        Assert.AreEqual(0, (int?)retained.Rows.Single(r => r.Update["exitStatus"] != null).Update["exitStatus"]!["exitCode"]);
        Append("""{"sessionUpdate":"terminal_output_chunk","terminalId":"unknown","data":"AA=="}""");
        Assert.IsNull(await writer.ObserveReplacementAsync(exited, ct));
    }

    static async Task CheckMonitorExit(AgentHost.NativeWriter writer, SqliteNativeIngressStore store,
        string path, NativeScope scope, NativeIngress ingress, AgentHost.NativeWriter.Observation active,
        CancellationToken ct)
    {
        void Append(string json) => ingress.Append(new(Session, null, JsonNode.Parse(json)!.AsObject()));
        Append("""{"sessionUpdate":"terminal_output_chunk","terminalId":"term","data":"AP8="}""");
        Append("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"watch","content":{"type":"content","content":{"type":"text","text":"done"}}}""");
        Append("""{"sessionUpdate":"terminal_update","terminalId":"term","exitStatus":{"exitCode":7}}""");
        // The last state still lists the exited terminal. Keep the saved prefix until refreshed.
        Assert.IsNull(await writer.ObserveReplacementAsync(active, ct));
        Assert.AreEqual(active.Next, store.ReadContinuation(scope)!.End);
        Append("""{"sessionUpdate":"tool_call_update","toolCallId":"watch","status":"completed"}""");
        Append("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        var done = await writer.ObserveReplacementAsync(active, ct);
        Assert.IsNotNull(done);
        Assert.HasCount(5, done.Delta);
        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, done));
        var reopened = new SqliteNativeIngressStore(path);
        Assert.AreEqual(NativeCommitResult.Unchanged, reopened.CommitContinuation(scope, done));
        var saved = reopened.ReadContinuation(scope)!;
        Assert.IsEmpty(saved.LastState["background"]!.AsArray());
        var patches = saved.Rows.Select(r => r.Update).ToArray();
        Assert.AreEqual("AP8=", (string?)patches.Single(p => p.ContainsKey("data"))["data"]);
        Assert.AreEqual(7, (int?)patches.Single(p => p.ContainsKey("exitStatus"))["exitStatus"]!["exitCode"]);
        Assert.AreEqual("completed", (string?)patches.Single(p => p.ContainsKey("status"))["status"]);
        Append("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"tool_call","toolCallId":"watch"}]}""");
        Assert.IsNull(await writer.ObserveReplacementAsync(done, ct));
        Assert.AreEqual(done.Next, reopened.ReadContinuation(scope)!.End);
    }
}
