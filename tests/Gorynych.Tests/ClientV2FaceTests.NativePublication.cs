using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativePublicationTracksOnlyCreatedRootsAndTheirExactPredecessors()
    {
        NativeSessionUpdate Row(string id, string? owner = null) =>
            new(id, owner, JsonNode.Parse("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")!.AsObject());
        var disabled = new NativeIngress(4, 4096);
        disabled.Created(Session, disabled.BeforeNew());
        Assert.IsNull(disabled.Append(Row(Session)));
        var stream = new NativeIngress(4, 4096, trackPublication: true);
        var before = stream.BeforeNew();
        Assert.IsNull(stream.Append(Row("opening")));
        stream.Created("opening", before);
        Assert.IsNull(stream.Append(Row("opening")));
        stream.Created(Session, stream.BeforeNew());
        stream.Created("other", stream.BeforeNew());
        var first = stream.Append(Row(Session))!;
        Assert.AreEqual(0L, first.After);
        Assert.AreEqual(3L, first.Next.Position);
        Assert.AreEqual(0L, stream.Append(Row("other"))!.After);
        var child = stream.Append(Row("child", Session))!;
        Assert.AreEqual(Session, child.Next.Root);
        Assert.AreEqual(3L, child.After);
        Assert.AreEqual(5L, child.Next.Position);
        var route = new object();
        var prior = new NativePublication(route, first);
        Assert.IsTrue(new NativePublication(route, child).Follows(prior));
        Assert.IsFalse(new NativePublication(new object(), child).Follows(prior));
        Assert.IsFalse(new NativePublication(route, child).Follows(null));
        Assert.IsFalse(prior.Follows(prior));
        Assert.AreEqual(5L, stream.Append(Row(Session))!.After);
        stream.Forget("other");
        Assert.IsNull(stream.Append(Row("other")));
        stream.BeginReplay(Session);
        Assert.IsNull(stream.Append(Row(Session)));
    }

    [TestMethod]
    [DataRow("claude-acp", "gap")]
    [DataRow("codex-acp", "reopen")]
    [DataRow("codex-acp", "service")]
    [DataRow("claude-acp", "expansion")]
    [DataRow("codex-acp", "sparse")]
    [DataRow("claude-acp", "token")]
    public async Task NativePublicationLagsDurableCaptureUntilTheHostForwardsThePatch(string name, string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var scope = new NativeScope(name, Session);
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var store = new SqliteNativeIngressStore(path);
        var ingress = new NativeIngress(4, 16384, trackPublication: true);

        // Independent source schedule. Repeated state forces eviction while
        // retaining an installable cut. Identical chunks must both survive.
        const string idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        const string start = """{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"test","content":[],"status":"in_progress"}""";
        const string chunk = """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"t","content":{"type":"content","content":{"type":"text","text":"same"}}}""";
        const string end = """{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","rawOutput":null}""";
        string[] opening = [idle, idle, idle, idle, start];
        string[] tail = [chunk, chunk, end];
        var expected = new[] { start }.Concat(tail).Select(s => JsonNode.Parse(s)!.AsObject()).ToArray();
        NativeIngress.Cursor At(long n) => new(ingress.ConnectionId, Session, n);
        var baseEnd = At(opening.Length);
        var final = At(opening.Length + tail.Length);
        NativeRangeOracle.Range Range(NativeIngress.Cursor from, string[] frames) =>
            new(from.Position, from.Position + frames.Length,
                frames.Select(json => new NativeSessionUpdate(Session, null, JsonNode.Parse(json)!.AsObject())).ToArray());
        var range = Range(baseEnd, tail);
        string[] correction =
        [
            """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"old"}}""",
            """{"sessionUpdate":"agent_message","messageId":"m","content":[{"type":"text","text":"corrected"}]}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"barrier","status":"completed"}"""
        ];
        var lastRange = Range(final, correction);
        var schedule = expected.Concat(lastRange.Rows.Select(r => r.Update)).ToArray();
        var prompts = 0;
        var inserts = 0;
        var agent = new ScriptedAdapter(name, (_, req, _) =>
        {
            if (req.Method == "session/prompt") Interlocked.Increment(ref prompts);
            if (req.Method == GorynychProtocol.MethodSteering) Interlocked.Increment(ref inserts);
            return Task.FromResult<JsonNode?>(req.Method switch
            {
                "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
                "session/new" => new JsonObject { ["sessionId"] = Session },
                _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
            });
        });
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var adapter = new V2Upstream(agent, observe: row =>
        {
            // Fault injection only. This callback runs after append and before projection.
            if ((string?)row.Update["status"] != "completed") return;
            paused.TrySetResult();
            release.Wait(ct);
        }, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "publication", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        var first = feed.Clients().Single();
        Task Emit(string json) => agent.Current!.Rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        static JsonObject[] Tools(V2Wire wire) => wire.RoutedRows
            .Where(r => r.SessionId == Session && r.Update["toolCallId"] != null).Select(r => r.Update).ToArray();

        foreach (var frame in opening) await Emit(frame);
        await LinkHarness.Until(() => Tools(live).Length == 1, "opening tool on live wire").WaitAsync(ct);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct, install: store.InstallBase));
        var cut = store.ReadView(scope)!.Base!;
        Assert.AreEqual(baseEnd, cut.End);
        Assert.IsNull(NativeRangeOracle.Check(path, scope, baseEnd, baseEnd, []));
        Assert.HasCount(2, cut.Rows);
        Assert.IsTrue(JsonNode.DeepEquals(expected[0], cut.Rows[0].Update));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(idle), cut.Rows[1].Update));

        await using var observer = await ConnectAsync(service, 2, ct);
        await observer.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var target = feed.Clients().Single(c => c != first);
        var reopened = new SqliteNativeIngressStore(path);
        // Only valid for this closed schedule with a dedicated live witness,
        // known routing, one output per entity patch and a blocked or quiet producer.
        NativeIngress.Cursor? Witness(NativeScope requested)
        {
            var seen = live.RoutedRows.Where(r => r.SessionId == Session &&
                (r.Update["toolCallId"] != null || r.Update["messageId"] != null)).Select(r => r.Update).ToArray();
            if (requested != scope || seen.Length == 0 || seen.Length > schedule.Length) return null;
            for (int i = 0; i < seen.Length; i++)
                if (!JsonNode.DeepEquals(schedule[i], seen[i])) return null;
            return At(opening.Length - 1 + seen.Length);
        }
        Task<bool> Replay() => writer.TryReplayAsync(feed, target,
            new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null), ct);

        try
        {
            foreach (var frame in tail) await Emit(frame);
            await paused.Task.WaitAsync(ct);
            await LinkHarness.Until(() => Tools(live).Length == 3 && Tools(observer).Length >= 2,
                "both identical chunks crossed the host").WaitAsync(ct);
            var before = observer.Rows.Count;
            Assert.AreEqual(At(opening.Length + tail.Length - 1), Witness(scope));
            Assert.AreEqual(baseEnd, reopened.ReadVerifiedView(scope)?.Checkpoint);
            Assert.IsFalse(await Replay(), "capture is behind publication");
            Assert.IsNull(await feed.PrepareDialogueAsync(scope, null, final, final, "test",
                range.Rows, () => Witness(scope), ct), "blocked publication must defer the combined write");
            Assert.AreEqual(before, observer.Rows.Count);
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            Assert.IsNull(NativeRangeOracle.Check(path, scope, baseEnd, final, [range]));
            var view = reopened.ReadVerifiedView(scope);
            Assert.IsNotNull(view);
            Assert.AreEqual(final, view.Checkpoint);
            Assert.HasCount(tail.Length, view.Tail);
            for (int i = 0; i < tail.Length; i++)
                Assert.IsTrue(JsonNode.DeepEquals(expected[i + 1], view.Tail[i].Update));
            Assert.AreEqual(At(opening.Length + tail.Length - 1), Witness(scope));
            Assert.IsFalse(await Replay(), "capture is ahead of publication");
            Assert.AreEqual(before, observer.Rows.Count);
        }
        finally { release.Set(); }

        await LinkHarness.Until(() => Tools(live).Length == expected.Length &&
            Tools(observer).Any(r => (string?)r["status"] == "completed"), "published final patch").WaitAsync(ct);
        Assert.AreEqual(final, Witness(scope));
        var offset = Tools(observer).Length;
        Assert.IsTrue(await Replay());
        await LinkHarness.Until(() => observer.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"),
            "observer replay boundary").WaitAsync(ct);
        var history = Tools(observer).Skip(offset).ToArray();
        Assert.HasCount(expected.Length, history);
        for (int i = 0; i < expected.Length; i++)
            Assert.IsTrue(JsonNode.DeepEquals(expected[i], history[i]));
        // Compare the correction itself, independently of the following tool.
        await Emit(correction[0]);
        await LinkHarness.Until(() => live.Rows.Any(r => (string?)r["messageId"] == "m"),
            "initial text chunk").WaitAsync(ct);
        Assert.AreEqual(At(final.Position + 1), Witness(scope));
        foreach (var frame in correction.Skip(1)) await Emit(frame);
        await LinkHarness.Until(() => Tools(live).Any(r => (string?)r["toolCallId"] == "barrier"),
            "barrier after correction").WaitAsync(ct);
        Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
        var last = At(opening.Length + tail.Length + correction.Length);
        Assert.IsNull(NativeRangeOracle.Check(path, scope, baseEnd, last, [range, lastRange]));
        var messages = live.Rows.Where(r => (string?)r["sessionUpdate"] is "agent_message" or "agent_message_chunk").ToArray();
        Assert.HasCount(2, messages);
        Assert.IsTrue(JsonNode.DeepEquals(lastRange.Rows[1].Update, messages[1]));
        Assert.AreEqual("old", (string?)messages[0]["content"]?["text"]);
        var cold = new SqliteNativeIngressStore(path).ReadVerifiedView(scope);
        Assert.IsNotNull(cold);
        Assert.AreEqual(last, cold.Checkpoint);
        var restored = NativeIngress.RestoreProjection(cold.Base!, cold.Tail);
        Assert.IsNotNull(restored);
        Assert.IsTrue(restored.Any(row => JsonNode.DeepEquals(row.Update, lastRange.Rows[1].Update)));
        Assert.AreEqual(last, Witness(scope));
        await LinkHarness.Until(() => Tools(observer).Any(r => (string?)r["toolCallId"] == "barrier"),
            "observer received the live suffix").WaitAsync(ct);
        var replayStart = observer.Rows.Count;
        Assert.IsTrue(await Replay());
        await LinkHarness.Until(() => observer.Rows.Skip(replayStart).Any(r => (string?)r["sessionUpdate"] == "replay_complete"),
            "replayed correction").WaitAsync(ct);
        var replayed = observer.Rows.Skip(replayStart).Where(r => (string?)r["messageId"] == "m").ToArray();
        Assert.HasCount(3, replayed);
        Assert.AreEqual("agent_message", (string?)replayed[0]["sessionUpdate"]);
        Assert.IsEmpty(replayed[0]["content"]!.AsArray());
        Assert.IsTrue(JsonNode.DeepEquals(messages[0], replayed[1]));
        Assert.IsTrue(JsonNode.DeepEquals(messages[1], replayed[2]));
        // A verified view with matching coordinates alone must never suffice.
        var markerCount = observer.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete");
        var host = service.Agent(name);
        if (scenario == "token")
        {
            // Simulate external takeover without invalidating the local link.
            // Both the connection GUID and the published position still match.
            var active = store.ReadRoute(scope)!.Value;
            var takeover = new NativeRouteChange(scope, active.Token, active.Connection);
            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(takeover));
            Assert.AreEqual(last, reopened.ReadVerifiedView(scope, takeover.Token)?.Checkpoint);
            Assert.IsNull(reopened.ReadVerifiedView(scope, active.Token));
            Assert.IsFalse(await Replay());
            Assert.AreEqual(takeover.Token, store.ReadRoute(scope)?.Token);
        }
        else if (scenario == "sparse")
        {
            void Foreign() => ingress.Append(new("other", null, JsonNode.Parse(idle)!.AsObject()));
            Foreign();
            Foreign();
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            var empty = reopened.ReadVerifiedView(scope)!;
            Assert.AreEqual(At(last.Position + 2), empty.Checkpoint);
            Assert.AreEqual(last, empty.BeforeEmptySuffix);
            Assert.IsTrue(await Replay());
            await LinkHarness.Until(() => observer.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete") > markerCount,
                "verified empty suffix").WaitAsync(ct);
            markerCount++;
            // A foreign position before our next update can be skipped via its
            // predecessor. A foreign position after it in the same pull cannot.
            await Emit("""{"sessionUpdate":"tool_call_update","toolCallId":"between","status":"completed"}""");
            await LinkHarness.Until(() => Tools(live).Any(r => (string?)r["toolCallId"] == "between"),
                "root after foreign positions").WaitAsync(ct);
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            Assert.IsTrue(await Replay());
            await LinkHarness.Until(() => observer.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete") > markerCount,
                "sparse predecessor accepted").WaitAsync(ct);
            markerCount++;
            await Emit("""{"sessionUpdate":"tool_call_update","toolCallId":"mixed","status":"completed"}""");
            await LinkHarness.Until(() => Tools(live).Any(r => (string?)r["toolCallId"] == "mixed"),
                "mixed range").WaitAsync(ct);
            Foreign();
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            Assert.AreEqual(At(last.Position + 5), reopened.ReadVerifiedView(scope)?.Checkpoint);
            Assert.IsFalse(await Replay());
        }
        else if (scenario == "reopen")
        {
            var link = host.RouteOf(Session)!;
            host.MarkClosed(Session, link.Rpc);
            host.MarkLive(Session, link.Rpc);
            await writer.Completion.WaitAsync(ct);
            Assert.AreSame(link, host.RouteOf(Session));
            Assert.IsFalse(await Replay());
            await using var replacement = await AgentHost.NativeWriter.OpenAsync(host, Session, store,
                store.ReadRoute(scope)!.Value.Token, ct);
            Assert.IsNotNull(replacement);
            Assert.AreEqual(last, reopened.ReadVerifiedView(scope)?.Checkpoint);
            Assert.IsFalse(await replacement.TryReplayAsync(feed, target,
                new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null), ct));
        }
        else if (scenario == "service")
        {
            await feed.PublishAsync(JsonNode.Parse("""
                {"sessionUpdate":"user_message_chunk","messageId":"local","content":{"type":"text","text":"service"}}
                """)!.AsObject(), null, () => { });
            Assert.AreEqual(last, reopened.ReadVerifiedView(scope)?.Checkpoint);
            Assert.IsFalse(await Replay());
        }
        else
        {
            const string whole = """{"sessionUpdate":"agent_message","messageId":"fresh","content":[{"type":"text","text":"A"},{"type":"text","text":"B"}]}""";
            // Bypass projection for one real row, or publish it and let the next
            // entity flush two v1 expansions with no source positions of their own.
            if (scenario == "gap") ingress.Append(new(Session, null, JsonNode.Parse(whole)!.AsObject()));
            else await Emit(whole);
            await Emit("""{"sessionUpdate":"tool_call_update","toolCallId":"last","status":"completed"}""");
            await LinkHarness.Until(() => Tools(live).Any(r => (string?)r["toolCallId"] == "last"),
                "last live entity").WaitAsync(ct);
            Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
            var checkedView = reopened.ReadVerifiedView(scope)!;
            Assert.AreEqual(At(last.Position + 2), checkedView.Checkpoint);
            Assert.IsNotNull(NativeIngress.RestoreProjection(checkedView.Base!, checkedView.Tail));
            Assert.AreEqual(scenario == "expansion", await Replay());
        }
        if (scenario != "expansion")
            Assert.AreEqual(markerCount, observer.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        Assert.IsFalse(live.Rows.Concat(feed.Journal.ReadModel()).Any(row =>
            row.ToJsonString().Contains(NativePublication.Key, StringComparison.Ordinal)));
        Assert.AreEqual(0, prompts);
        Assert.AreEqual(0, inserts);
    }
}
