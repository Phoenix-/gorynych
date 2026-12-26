using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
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
                                "changed" => reply.Replace("done", "other"),
                                "split" => reply.Replace("done", "do\"},{\"type\":\"text\",\"text\":\"ne"),
                                _ => reply,
                            });
                        await Emit(rpc, """{"sessionUpdate":"replay_complete"}""");
                        await Emit(rpc, scenario == "reuse" ? late.Replace("\"messageId\":\"late\"", "\"messageId\":\"a\"") : late);
                        await Emit(rpc, idle);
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
                    await Emit(rpc, """{"sessionUpdate":"agent_message_chunk","messageId":"a","content":{"type":"text","text":"done"}}""");
                    await Emit(rpc, """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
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
                    Assert.AreEqual(NativeIngress.ResumeCoverage.RootProjection, ingress.InspectResume(Session));
                    var sample = await writer.ObserveReplacementAsync(null, ct);
                    if (scenario is "exact" or "evict")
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

                        ingress.Append(new(Session, null, JsonNode.Parse(late)!.AsObject()));
                        var next = await writer.ObserveReplacementAsync(empty, ct);
                        Assert.AreEqual("late", (string?)next!.Delta.Single().Update["messageId"]);
                        Assert.AreEqual(empty.Next, next.PreviousEnd);
                        Assert.AreEqual(empty.Prefix, next.PreviousPrefix);
                        Assert.AreEqual(NativeCommitResult.Committed, store.CommitContinuation(scope, next));
                        Assert.AreEqual(NativeCommitResult.Unchanged, reopened.CommitContinuation(scope, next));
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
}
