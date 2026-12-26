using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // The test owns a single fresh root and records the adapter callback independently of ingress.
    // Compare the ordered patches before the replay projector can mask a loss.
    static void CheckColdDialogue(string path, NativeScope scope, NativeIngress.Cursor end,
        NativeSessionUpdate[] source,
        SessionJournal journal, JsonObject[] live)
    {
        Assert.AreEqual(end.Position, (long)source.Length);
        var copy = Path.Combine(TestDirs.New(), "cold.db");
        using (var original = StorageDatabase.OpenReadOnly(path))
        using (var target = StorageDatabase.Open(copy))
            original.BackupDatabase(target);
        var cold = new SqliteNativeIngressStore(copy);
        var raw = cold.ReadVerifiedView(scope)!;
        Assert.AreEqual(end, raw.Checkpoint);
        static bool State(NativeSessionUpdate row) => (string?)row.Update["sessionUpdate"] == "state_update";
        // A base collapses state only within the cut. Every tail state must survive.
        var cut = checked((int)raw.Base!.End.Position);
        var opening = source[..cut];
        var expected = opening.Where(x => !State(x)).Append(opening.Last(State)).Concat(source[cut..]).ToArray();
        var actual = raw.Base.Rows.Concat(raw.Tail).ToArray();
        Assert.AreEqual(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(expected[i].SessionId, actual[i].SessionId);
            Assert.AreEqual(expected[i].OwnerSessionId, actual[i].OwnerSessionId);
            Assert.AreEqual(expected[i].History, actual[i].History);
            Assert.AreEqual(expected[i].ForegroundInterval, actual[i].ForegroundInterval);
            Assert.IsTrue(JsonNode.DeepEquals(expected[i].Update, actual[i].Update), $"Native patch {i}");
        }

        var history = SessionFeed.ReadDialogue(scope, cold)!;
        var replay = journal.CaptureReplay();
        var entries = replay.Events(scope.Root).Where(x => x.IsInput).ToArray();
        // The compatibility journal may combine adjacent chunks. Compare
        // text by role in this single-root fixture, and check identity on
        // the service inputs independently of chunk boundaries.
        static string Text(IEnumerable<JsonObject> rows, string role) =>
            string.Concat(rows.Where(x => (string?)x["sessionUpdate"] == role)
                .Select(x => (string?)x["content"]?["text"]));
        var legacy = replay.V1().OfType<JsonObject>().ToArray();
        foreach (var role in new[] { "user_message_chunk", "agent_message_chunk", "agent_thought_chunk" })
            Assert.IsTrue(Text(legacy, role) == Text(live, role), $"Journal text differs for {role}");
        static string[] Tools(IEnumerable<JsonObject> rows) =>
            rows.Where(x => (string?)x["sessionUpdate"] is "tool_call" or "tool_call_update")
                .Select(x => (string)x["toolCallId"]!).Distinct(StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(Tools(live), Tools(legacy));
        Assert.IsTrue(history.History.All(x => x.Target == scope.Root));
        Assert.HasCount(2, entries);
        Assert.IsFalse(entries[0].IsSteeredInput);
        Assert.IsTrue(entries[1].IsSteeredInput);
        CollectionAssert.AreEqual(entries.Select(x => x.MessageId).ToArray(), history.Inputs.Select(x => x.Id).ToArray());
        CollectionAssert.AreEqual(DialogueSequence(live), DialogueSequence(history.History.Select(x => x.Patch)));
        Console.WriteLine($"{scope.Adapter}: native={source.Length}, base={raw.Base.Rows.Count}, " +
            $"tail={raw.Tail.Count}, inputs={entries.Length}, history={history.History.Count}");

        // Remove the independent service inputs without moving the native
        // checkpoint. A verified graph alone must not authorize dialogue.
        var damaged = Path.Combine(Path.GetDirectoryName(copy)!, "damaged.db");
        using (var original = StorageDatabase.OpenReadOnly(copy))
        using (var target = StorageDatabase.Open(damaged))
        {
            original.BackupDatabase(target);
            StorageDatabase.Execute(target, "DELETE FROM native_dialogue_v1");
        }
        var missing = new SqliteNativeIngressStore(damaged);
        Assert.AreEqual(end, missing.ReadVerifiedView(scope)!.Checkpoint);
        Assert.IsNull(SessionFeed.ReadDialogue(scope, missing));
    }

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    public async Task NativeDialogueLive(string name, string variable)
    {
        var entry = Environment.GetEnvironmentVariable(variable);
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || string.IsNullOrEmpty(entry))
            Assert.Inconclusive($"Set GORYNYCH_LIVE=1 and {variable} for this adapter.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var dir = TestDirs.New();
        await CaptureToolDialogueAsync(name, entry, TestDirs.New(), dir, Path.Combine(dir, "capture.db"), ct);
    }

    static async Task<string> CaptureToolDialogueAsync(string name, string entry, string cwd,
        string dir, string path, CancellationToken ct, bool forReplacement = false, string steerText = "Say done.",
        IdentityProbe? identity = null)
    {
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var observed = new System.Collections.Concurrent.ConcurrentQueue<NativeSessionUpdate>();
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress, observed.Enqueue,
            identity == null ? null : identity.Prompts.Enqueue);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "live-dialogue", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        var command = name == "claude-acp" ? "sleep 5" : "Start-Sleep -Seconds 5";
        JsonObject Answer(JsonRpcRequest request)
        {
            var allow = request.Method == "session/request_permission" &&
                (string?)request.Params?["toolCall"]?["rawInput"]?["command"] == command;
            var option = (request.Params?["options"] as JsonArray)?.FirstOrDefault(o =>
                (string?)o?["kind"] == (allow ? "allow_once" : "reject_once"));
            return (string?)option?["optionId"] is { } id ? Select(id) :
                new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        }
        await using var wire = await ConnectAsync(service, 2, ct, Answer);
        var created = await wire.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
            ["_meta"] = name == "claude-acp" ? JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""") : null,
        }, ct);
        var root = (string)created!["sessionId"]!;
        var scope = new NativeScope(name, root);
        var store = new SqliteNativeIngressStore(path);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), root, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.IsTrue(await writer.ArmDialogueAsync(service.Feed(root), ct));
        var tool = name == "claude-acp" ? "Bash" : "PowerShell";
        var offset = wire.Rows.Count;
        await wire.Rpc.SendRequestAsync("session/prompt", Prompt(
            $"Use {tool} once with the exact command {command} and then say done. No other tools.", root), ct);
        bool Done() => wire.Rows.Skip(offset).Any(x => (string?)x["state"] == "idle" && x["stopReason"] != null);
        await LinkHarness.Until(() => Done() || wire.Rows.Skip(offset).Any(x => x["toolCallId"] != null && (string?)x["status"] == "in_progress"),
            "open tool").WaitAsync(ct);
        if (Done()) Assert.Fail("Provider ended before tool: " +
            ingress.Read(root).Updates.LastOrDefault(x => (string?)x.Update["state"] == "idle").Update?["error"]?.ToJsonString());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = writer.RunAsync(TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), stop.Token,
            dialogue: service.Feed(root));
        try
        {
            var toolId = (string)wire.Rows.Skip(offset).First(x => x["toolCallId"] != null &&
                (string?)x["status"] == "in_progress")["toolCallId"]!;
            bool Finished() => wire.Rows.Skip(offset).Any(x => (string?)x["toolCallId"] == toolId &&
                (string?)x["status"] is "completed" or "failed");
            Assert.IsFalse(Finished());
            var steer = await service.SubmitInsertOnlyAsync(root, [new Gorynych.Acp.TextContent { Text = steerText }], "live", ct);
            Assert.IsFalse(Finished(), "Tool finished before Steer response");
            await LinkHarness.Until(Done, "provider idle").WaitAsync(ct);
            if (forReplacement)
            {
                // end_turn can leave the shell running. Keep the first host
                // alive so shutdown cannot be mistaken for natural completion.
                for (int i = 0; i < 150; i++)
                {
                    var state = wire.Rows.LastOrDefault(x => (string?)x["sessionUpdate"] == "state_update");
                    if (Finished() && state?["background"] is JsonArray { Count: 0 }) break;
                    await Task.Delay(100, ct);
                }
            }
            string Trace() => $"{name} steer={steer.Outcome}, loop={loop.Status}, cut={ingress.Capture(root)?.End.Position}, " +
                $"checkpoint={store.ReadCheckpoint(scope)?.Position}, inputs={store.ReadDialogueData(scope) != null}, " +
                string.Join(",", ingress.Read(root).Updates.Select(r => (string?)r.Update["sessionUpdate"]));
            Assert.AreEqual(Conductor.InsertOutcome.Injected, steer.Outcome, Trace());
            if (identity != null)
            {
                Assert.IsTrue(Finished());
                identity.Native = steer.Native;
                identity.Steer = steer.MessageId;
                int start = wire.Rows.Count;
                var response = await wire.Rpc.SendRequestAsync("session/prompt", Prompt(steerText, root), ct);
                await LinkHarness.Until(() => identity.Prompts.Count == 2 &&
                    wire.Rows.Skip(start).Any(x => x["stopReason"] != null), "second idle").WaitAsync(ct);
                var inputs = service.Feed(root).Journal.CaptureReplay().Events(root).Where(e => e.IsInput).ToArray();
                Assert.HasCount(3, inputs);
                Assert.IsTrue(inputs[1].IsSteeredInput);
                CollectionAssert.AreEqual(new[] { identity.Prompts.First().ServiceMessageId, steer.MessageId,
                    identity.Prompts.Last().ServiceMessageId }, inputs.Select(e => e.MessageId).ToArray());
                Assert.AreEqual((string?)response!["messageId"], inputs[2].MessageId);
                File.WriteAllLines(Path.Combine(dir, "live.jsonl"), wire.Rows.Skip(offset).Select(x => x.ToJsonString()));
                File.WriteAllLines(Path.Combine(dir, "source.jsonl"), observed.Select(x => x.Update.ToJsonString()));
                return root;
            }
            for (int attempt = 0; attempt < 30 && !loop.IsCompleted; attempt++)
            {
                if (store.ReadCheckpoint(scope) == ingress.Read(root).Next &&
                    SessionFeed.ReadDialogue(scope, store) is { } view)
                {
                    if (forReplacement)
                    {
                        File.WriteAllLines(Path.Combine(dir, "live.jsonl"), wire.Rows.Skip(offset).Select(x => x.ToJsonString()));
                        File.WriteAllLines(Path.Combine(dir, "history.jsonl"), view.History.Select(x => x.Patch.ToJsonString()));
                        File.WriteAllLines(Path.Combine(dir, "source.jsonl"), observed.Select(x => x.Update.ToJsonString()));
                    }
                    Assert.HasCount(2, view.Inputs);
                    if (forReplacement)
                    {
                        Assert.IsTrue(Finished(), "No terminal tool status after the settlement window");
                        Assert.IsEmpty(view.RootState["background"]!.AsArray());
                    }
                    Assert.IsTrue(view.Inputs[1].Steer);
                    Assert.AreEqual(steer.MessageId, view.Inputs[1].Id);
                    if (forReplacement || steer.Native != null)
                    {
                        Assert.IsNotNull(steer.Native);
                        Assert.AreEqual(steer.Native.MessageId, view.Inputs[1].NativeId);
                    }
                    var statuses = view.History.Select(x => x.Patch)
                        .Where(x => (string?)x["toolCallId"] == toolId && x["status"] != null)
                        .Select(x => (string)x["status"]!).ToArray();
                    Assert.Contains("in_progress", statuses);
                    Console.WriteLine($"Observed tool statuses: {string.Join(",", statuses)}");
                    CollectionAssert.AreEqual(DialogueSequence(wire.Rows.Skip(offset)),
                        DialogueSequence(view.History.Select(x => x.Patch)));
                    static JsonObject[] Work(IEnumerable<JsonObject> rows) => rows.Where(r =>
                        (string?)r["sessionUpdate"] is "terminal_update" or "terminal_output_chunk" or
                            "tool_call_update" or "tool_call_content_chunk").ToArray();
                    var actual = Work(view.History.Select(x => x.Patch));
                    var live = wire.Rows.Skip(offset).ToList();
                    // Every live background terminal reference has an ID-only
                    // introduction immediately before its state. Check these
                    // separately from the durable terminal patches.
                    for (int j = live.Count - 1; j >= 0; j--)
                    {
                        if ((string?)live[j]["sessionUpdate"] != "state_update" ||
                            live[j]["background"] is not JsonArray list) continue;
                        foreach (var terminal in list.OfType<JsonObject>().Where(x => (string?)x["type"] == "terminal").Reverse())
                        {
                            var header = live[--j];
                            Assert.AreEqual(2, header.Count);
                            Assert.AreEqual("terminal_update", (string?)header["sessionUpdate"]);
                            Assert.AreEqual((string?)terminal["terminalId"], (string?)header["terminalId"]);
                            live.RemoveAt(j);
                        }
                    }
                    var expected = Work(live);
                    Assert.AreEqual(expected.Length, actual.Length);
                    for (int i = 0; i < actual.Length; i++)
                        Assert.IsTrue(JsonNode.DeepEquals(expected[i], actual[i]), $"Work patch {i}");
                    Assert.AreEqual("idle", (string?)view.RootState["state"]);
                    var background = wire.Rows.Last(r => r["background"] is JsonArray)["background"];
                    Assert.IsTrue(JsonNode.DeepEquals(background, view.RootState["background"]));
                    CheckColdDialogue(path, scope, view.Checkpoint, observed.ToArray(),
                        service.Feed(root).Journal, live.ToArray());
                    return root;
                }
                await Task.Delay(100, ct);
            }
            throw new AssertFailedException(Trace());
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(ct);
            if (forReplacement) await hosts.KillAsync(name);
        }
    }
}
