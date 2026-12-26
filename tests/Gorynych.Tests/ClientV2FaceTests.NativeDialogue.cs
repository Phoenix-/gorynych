using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string ColdDialogueDirectory = "GORYNYCH_TEST_COLD_DIALOGUE";

    [TestMethod]
    public void NativeDialogueOfflineReader()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable(ColdDialogueDirectory), "N", out var id))
        {
            var empty = new SqliteNativeIngressStore(Path.Combine(TestDirs.New(), "capture.db"));
            Assert.IsNull(SessionFeed.ReadDialogue(new("codex-acp", Session), empty));
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), "gorynych-tests", id.ToString("N"));
        var store = new SqliteNativeIngressStore(Path.Combine(dir, "capture.db"));
        var dialogue = SessionFeed.ReadDialogue(new("codex-acp", Session), store);
        Assert.IsNotNull(dialogue);
        Assert.AreEqual("native-prompt", dialogue.Inputs[0].NativeId);
        Assert.AreEqual("native-steer", dialogue.Inputs[1].NativeId);
        File.WriteAllLines(Path.Combine(dir, "offline.txt"), DialogueSequence(dialogue.History.Select(x => x.Patch)));
    }

    static string[] DialogueSequence(IEnumerable<JsonObject> rows) => rows
        .Where(r => (string?)r["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk" or "tool_call_update")
        .Select(r => $"{r["messageId"] ?? r["toolCallId"]}/{(r["content"] as JsonObject)?["text"] ?? r["status"]}").ToArray();

    [TestMethod]
    [DataRow("claude-acp", "continuation")]
    [DataRow("claude-acp", "budget")]
    [DataRow("claude-acp", "none")]
    [DataRow("codex-acp", "none")]
    [DataRow("codex-acp", "collision")]
    [DataRow("claude-acp", "echo")]
    [DataRow("codex-acp", "echo")]
    [DataRow("codex-acp", "unknown")]
    [DataRow("claude-acp", "changed")]
    [DataRow("codex-acp", "blocks")]
    [DataRow("claude-acp", "partial")]
    public async Task NativeDialogueReplaysPublishedInputsOnce(string name, string scenario)
    {
        var multi = scenario is "blocks" or "partial";
        var echo = multi || scenario is "echo" or "unknown" or "changed";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = limit.Token;
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var store = scenario == "budget" ? BudgetStore(path) : new SqliteNativeIngressStore(path);
        var ingress = new NativeIngress(8, 65536, trackPublication: true);
        var prompts = 0;
        var inserts = 0;
        static Task Emit(JsonRpcConnection rpc, string json) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        var agent = new ScriptedAdapter(name, async (transport, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    Interlocked.Increment(ref prompts);
                    if (echo) await Emit(transport.Rpc, """{"sessionUpdate":"user_message_chunk","messageId":"native-prompt","content":{"type":"text","text":"work"}}""");
                    if (scenario == "blocks")
                        await Emit(transport.Rpc, """{"sessionUpdate":"user_message_chunk","messageId":"native-prompt","content":{"type":"text","text":"additional"}}""");
                    await Emit(transport.Rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                    await Emit(transport.Rpc, """{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"Run","status":"in_progress"}""");
                    return new JsonObject { ["messageId"] = "native-prompt" };
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref inserts);
                    if (!echo) return AcpSteering.Result(AcpSteering.Injected);
                    var text = scenario == "changed" ? "different" : "work";
                    await Emit(transport.Rpc, $$$"""{"sessionUpdate":"user_message_chunk","messageId":"native-steer","content":{"type":"text","text":"{{{text}}}"}}""");
                    return new JsonObject
                    {
                        ["outcome"] = "injected",
                        ["_meta"] = new JsonObject { ["gorynych/steeringMessageId"] = scenario == "unknown" ? "other" : "native-steer" },
                    };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var observed = new System.Collections.Concurrent.ConcurrentQueue<NativeSessionUpdate>();
        var adapter = new V2Upstream(agent, observed.Enqueue, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "dialogue", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        var first = feed.Clients().Single();
        var rpc = agent.Current!.Rpc;
        for (int i = 0; i < 9; i++)
            await Emit(rpc, """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        await LinkHarness.Until(() => ingress.Capture(Session)?.End.Position == 9, "opening cut").WaitAsync(ct);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct, install: store.InstallBase));
        await using var observer = await ConnectAsync(service, 2, ct);
        await observer.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var target = feed.Clients().Single(c => c != first);
        var prompt = Prompt("work");
        if (multi) prompt["prompt"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "additional" });
        var answer = await live.Rpc.SendRequestAsync("session/prompt", prompt, ct);
        await LinkHarness.Until(() => live.Rows.Any(r => (string?)r["toolCallId"] == "t"), "tool").WaitAsync(ct);
        var steer = await service.SubmitInsertOnlyAsync(Session, [new TextContent { Text = "work" }], "key", ct);
        Assert.AreEqual(Conductor.InsertOutcome.Injected, steer.Outcome);
        await Emit(rpc, """{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}""");
        var id = scenario == "collision" ? (string)answer!["messageId"]! : "reply";
        await Emit(rpc, $$$"""{"sessionUpdate":"agent_message_chunk","messageId":"{{{id}}}","content":{"type":"text","text":"done"}}""");
        await Emit(rpc, """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
        await LinkHarness.Until(() => observer.Rows.Any(r => (string?)r["stopReason"] == "end_turn"), "idle").WaitAsync(ct);
        Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
        var verified = new SqliteNativeIngressStore(path).ReadVerifiedView(new(name, Session));
        Assert.AreEqual(scenario == "blocks" ? 17L : echo ? 16L : 14L, verified?.Checkpoint.Position);
        var before = observer.Rows.Count();
        if (scenario == "continuation")
        {
            // Simulate receipt completion during the final route lookup.
            // No frame advances. Rejection must unregister the tentative tail
            // so the real replay immediately below can still run.
            var route = store.ReadRoute(new(name, Session))!.Value;
            var checkedRoute = false;
            Assert.IsFalse(await feed.TryReplayNativeAsync(target, new(name, Session), store, _ =>
            {
                checkedRoute = true;
                feed.NativeReceiptChanged();
                return verified!.Checkpoint;
            }, null, new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null),
                ct, route.Token));
            Assert.IsTrue(checkedRoute);
            Assert.AreEqual(before, observer.Rows.Count());
        }
        var accepted = await writer.TryReplayAsync(feed, target,
            new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null), ct);
        Assert.AreEqual(scenario is "continuation" or "budget" or "none" or "echo" or "blocks", accepted);
        var scope = new NativeScope(name, Session);
        Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
        Assert.AreEqual(accepted, await writer.SaveDialogueAsync(feed, ct));
        if (accepted)
        {
            await LinkHarness.Until(() => observer.Rows.Skip(before).Any(r => (string?)r["sessionUpdate"] == "replay_complete"),
                "history boundary").WaitAsync(ct);
            var expected = DialogueSequence(observer.Rows.Take(before));
            Assert.HasCount(multi ? 6 : 5, expected);
            Assert.AreEqual($"{answer!["messageId"]}/work", expected[0]);
            if (multi) Assert.AreEqual($"{answer["messageId"]}/additional", expected[1]);
            Assert.AreEqual("t/in_progress", expected[^4]);
            Assert.AreNotEqual(expected[0], expected[^3]);
            Assert.AreEqual("t/completed", expected[^2]);
            Assert.AreEqual("reply/done", expected[^1]);
            CollectionAssert.AreEqual(expected, DialogueSequence(observer.Rows.Skip(before)));
            Assert.IsTrue(await writer.SaveDialogueAsync(feed, ct));
            var cold = SessionFeed.ReadDialogue(scope, new(path));
            Assert.IsNotNull(cold);
            Assert.AreEqual(verified!.Checkpoint, cold.Checkpoint);
            Assert.HasCount(2, cold.Inputs);
            Assert.IsFalse(cold.Inputs[0].Steer);
            Assert.IsTrue(cold.Inputs[1].Steer);
            Assert.AreEqual("native-prompt", cold.Inputs[0].NativeId);
            Assert.AreEqual(echo ? "native-steer" : null, cold.Inputs[1].NativeId);
            CollectionAssert.AreEqual(expected, DialogueSequence(cold.History.Select(x => x.Patch)));

            if (scenario is "none" or "echo")
                CheckColdDialogue(path, scope, cold.Checkpoint, observed.ToArray(), feed.Journal,
                    observer.Rows.Take(before).ToArray());
            var data = store.ReadDialogueData(scope)!;
            var token = store.ReadRoute(scope)!.Value.Token;
            var different = data with { Digest = "different" };
            Assert.IsFalse(store.SaveDialogueData(scope, token, cold.Checkpoint, null, different));
            Assert.IsFalse(store.SaveDialogueData(scope, Guid.NewGuid(), cold.Checkpoint, data.Digest, different));
            Assert.AreEqual(data, store.ReadDialogueData(scope));
            if (scenario == "continuation")
                await CheckContinuationAsync(path, scope, token, cold, ct);
            else if (scenario == "budget")
                await CheckDialoguePressure(path, scope, ingress, feed, writer, ct);
            else if (multi)
            {
                await writer.DisposeAsync();
                Assert.IsFalse(await writer.SaveDialogueAsync(feed, ct));
                var dir = Path.GetDirectoryName(path)!;
                var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Tests")),
                    ["--filter", $"FullyQualifiedName~{nameof(NativeDialogueOfflineReader)}"])
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
                };
                info.Environment[ColdDialogueDirectory] = Path.GetFileName(dir);
                using var process = Process.Start(info)!;
                try { await process.WaitForExitAsync(ct); }
                finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                Assert.AreEqual(0, process.ExitCode);
                CollectionAssert.AreEqual(expected, File.ReadAllLines(Path.Combine(dir, "offline.txt")));
            }
            else if (echo)
            {
                await Emit(rpc, """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                await LinkHarness.Until(() => ingress.Capture(Session)?.End.Position == 17, "advance").WaitAsync(ct);
                Assert.AreEqual(NativeCommitResult.Committed, await writer.ReceiveAsync(ct));
                Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
            }
            else
            {
                using var db = StorageDatabase.Open(path);
                StorageDatabase.Execute(db, """
                    CREATE TRIGGER abort_save AFTER UPDATE ON native_dialogue_v1
                    BEGIN SELECT RAISE(ABORT,'abort_save'); END
                    """);
                Assert.ThrowsExactly<IOException>(() =>
                    store.SaveDialogueData(scope, token, cold.Checkpoint, data.Digest, different));
                Assert.AreEqual(data, store.ReadDialogueData(scope));
                StorageDatabase.Execute(db, "DROP TRIGGER abort_save");
                StorageDatabase.Execute(db, "UPDATE native_dialogue_v1 SET inputs='[]'");
                Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
            }
        }
        else
        {
            Assert.IsNull(SessionFeed.ReadDialogue(scope, store));
            Assert.AreEqual(before, observer.Rows.Count());
        }
        Assert.AreEqual(1, prompts);
        Assert.AreEqual(1, inserts);
    }
}
