using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    public Task NativeFollowLive(string name, string variable) => FollowLiveAsync(name, variable, false);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    public Task NativeFollowToolSteerLive(string name, string variable) => FollowLiveAsync(name, variable, true);

    // An independent negative control. Equal messages and a matching exit
    // are insufficient when replay moves the first tool frame past Steer.
    static bool CheckToolReplay(SessionFeed.HistoricalDialogue old, NativeIngress.ReplaySlice replay)
    {
        Assert.AreNotEqual(old.Checkpoint.Connection, replay.End.Connection);
        var saved = old.History.Select(x => x.Patch).ToArray();
        var rows = replay.History.Select(x => x.Update).ToArray();
        Assert.IsTrue(old.Inputs.All(x => !string.IsNullOrEmpty(x.NativeId)));
        var bindings = old.Inputs.ToDictionary(x => x.Id, x => x.NativeId!);
        Assert.HasCount(2, bindings.Values.Distinct().ToArray());
        var steer = old.Inputs.Single(x => x.Steer);
        var tool = saved.First(x => (string?)x["status"] == "in_progress");
        var id = (string)tool["toolCallId"]!;
        var terminal = (string)tool["content"]!.AsArray().Single(x => (string?)x?["type"] == "terminal")!["terminalId"]!;

        // Compare message identity and text separately. This does not
        // normalize chunk boundaries for admission to the actual reader.
        (string Kind, string Id, string Text)[] Messages(JsonObject[] stream, bool map) =>
            stream.Where(x => (string?)x["sessionUpdate"] is "user_message" or "agent_message").Select(x =>
            {
                var kind = (string)x["sessionUpdate"]!;
                var key = (string)x["messageId"]!;
                var text = string.Concat(x["content"]!.AsArray().Select(b => (string?)b?["text"])) +
                    string.Concat(stream.Where(r => (string?)r["messageId"] == key &&
                        (string?)r["sessionUpdate"] == kind + "_chunk").Select(r => (string?)r["content"]?["text"]));
                return (kind, map && kind == "user_message" ? bindings[key] : key, text);
            }).ToArray();
        CollectionAssert.AreEqual(Messages(saved, true), Messages(rows, false));
        foreach (var stream in new[] { saved, rows })
        {
            var status = stream.Last(x => (string?)x["toolCallId"] == id && x["status"] != null);
            Assert.AreEqual("completed", (string?)status["status"]);
            var exit = stream.Last(x => (string?)x["terminalId"] == terminal && x["exitStatus"] != null);
            Assert.AreEqual(0, (int?)exit["exitStatus"]?["exitCode"]);
        }
        int Tool(JsonObject[] stream) => Array.FindIndex(stream, x => (string?)x["toolCallId"] == id);
        int Input(JsonObject[] stream, string key) => Array.FindIndex(stream, x => (string?)x["messageId"] == key);
        Assert.IsTrue(Tool(saved) < Input(saved, steer.Id));
        int resumed = Input(rows, steer.NativeId!);
        Assert.IsGreaterThanOrEqualTo(0, resumed);
        return Tool(rows) > resumed;
    }

    static async Task CheckHybridWireAsync(Writer writer, SessionFeed.HistoricalDialogue original,
        IReadOnlyList<NativeSessionUpdate> tail, CancellationToken ct, string? dir = null)
    {
        await using var wire = new ObserverWire(writer);
        await wire.InitializeAsync(ct);
        bool accepted = await wire.Output.PreviewSettledAsync(ct);
        await wire.FlushAsync(ct);
        var frames = wire.Rows.ToArray();
        if (dir != null)
            File.WriteAllLines(Path.Combine(dir, "hybrid.jsonl"), frames.Select(x => x.Patch.ToJsonString()));
        Assert.IsTrue(accepted, $"Hybrid rejected after {frames.Length} frames");
        Assert.IsNull(wire.Output.LastPublished);
        var expected = original.History.Select(x => x.Patch)
            .Append(new JsonObject { ["sessionUpdate"] = "replay_complete" })
            .Concat(tail.Select(row => V2ClientProjection.Update(row, false))).ToArray();
        Assert.AreEqual(expected.Length, frames.Length);
        for (int i = 0; i < frames.Length; i++)
        {
            Assert.AreEqual(original.Checkpoint.Root, frames[i].Target);
            Assert.IsTrue(JsonNode.DeepEquals(expected[i], frames[i].Patch), $"Hybrid frame {i}");
        }
        Assert.IsFalse(await wire.Output.PreviewSettledAsync(ct));
        await wire.FlushAsync(ct);
        Assert.HasCount(frames.Length, wire.Rows);
        Console.WriteLine($"Hybrid verified {original.History.Count} + 1 + {tail.Count} frames");
    }

    static async Task FollowLiveAsync(string name, string variable, bool toolSteer)
    {
        var entry = Environment.GetEnvironmentVariable(variable);
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || string.IsNullOrEmpty(entry))
            Assert.Inconclusive($"Set GORYNYCH_LIVE=1 and {variable} for this adapter.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var cwd = TestDirs.New();
        var path = Path.Combine(dir, "capture.db");
        Console.WriteLine($"{name} evidence {dir}");
        string? root = toolSteer ? await CaptureToolDialogueAsync(name, entry, cwd, dir, path, ct, forReplacement: true) : null;
        foreach (bool resume in new[] { false, true })
        {
            if (!resume && toolSteer) continue;
            var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
            var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            var store = new SqliteNativeIngressStore(path);
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = dir, ServiceId = toolSteer ? "live-dialogue" : "live-follow", AcpV2 = true,
                    Hosts = hosts, HostToken = InProcessHosts.Token,
                }, [adapter]);
                hosts.Service = service;
                if (!resume)
                {
                    await using var wire = await ConnectAsync(service, 2, ct);
                    var created = await wire.Rpc.SendRequestAsync("session/new", new JsonObject
                    {
                        ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                        ["_meta"] = name == "claude-acp" ? JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""") : null,
                    }, ct);
                    root = (string)created!["sessionId"]!;
                    var scope = new NativeScope(name, root);
                    await using var writer = await Writer.OpenAsync(service.Agent(name), root, store, null, ct);
                    Assert.IsNotNull(writer);
                    Assert.IsTrue(await writer.ArmDialogueAsync(service.Feed(root), ct));
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var offset = wire.Rows.Count;
                    await wire.Rpc.SendRequestAsync("session/prompt", Prompt("Reply with only OK. Do not use any tools.", root), ct);
                    while (!wire.Rows.Skip(offset).Any(x => (string?)x["state"] == "idle" && x["stopReason"] != null))
                        await Task.Delay(100, ct);
                    var last = ingress.Read(root).Updates.LastOrDefault(x => (string?)x.Update["state"] == "idle");
                    if (last.Update?["error"] is { } error) Assert.Fail(error.ToJsonString());
                    var run = writer.RunAsync(TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), stop.Token,
                        dialogue: service.Feed(root));
                    try
                    {
                        while (!run.IsCompleted)
                        {
                            if (store.ReadCheckpoint(scope) == ingress.Read(root).Next &&
                                SessionFeed.ReadDialogue(scope, store) is { Inputs.Length: 1 } view &&
                                (string?)view.RootState["state"] == "idle" && view.RootState["stopReason"] != null)
                            {
                                File.WriteAllLines(Path.Combine(dir, "history.jsonl"), view.History.Select(x => x.Patch.ToJsonString()));
                                break;
                            }
                            await Task.Delay(150, ct);
                        }
                        if (run.IsCompleted) Assert.Fail($"Capture stopped: {await run}");
                    }
                    finally { stop.Cancel(); await run; }
                }
                else
                {
                    Assert.IsNotNull(root);
                    var scope = new NativeScope(name, root);
                    var original = SessionFeed.ReadDialogue(scope, store)!;
                    var checkpoint = original.Checkpoint;
                    var inputs = store.ReadDialogueData(scope);
                    await using var client = await TestClient.ConnectAsync(service, "test");
                    await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                    {
                        ["sessionId"] = root, ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name }
                    }, ct);
                    bool reordered = toolSteer && name == "codex-acp" &&
                        CheckToolReplay(original, ingress.ReadReplay(root)!);
                    var token = store.ReadRoute(scope)!.Value.Token;
                    await using var writer = await Writer.OpenAsync(service.Agent(name), root, store, token, ct);
                    Assert.IsNotNull(writer);
                    if (reordered)
                    {
                        var replay = ingress.ReadReplay(root)!;
                        var expectedTail = ingress.Read(root, replay.End).Updates;
                        await CheckHybridWireAsync(writer, original, expectedTail, ct, dir);
                        Assert.IsNull(store.ReadContinuation(scope));
                        Assert.AreEqual(checkpoint, store.ReadCheckpoint(scope));
                        Assert.AreEqual(inputs, store.ReadDialogueData(scope));
                    }
                    await using var observer = new ObserverWire(writer);
                    await observer.InitializeAsync(ct);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var loop = observer.Output.FollowAsync(TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), stop.Token);
                    try
                    {
                        await LinkHarness.Until(() => loop.IsCompleted || observer.Output.LastPublished != null && observer.Rows.Any(x =>
                            (string?)x.Patch["sessionUpdate"] == "state_update"), "resume output").WaitAsync(ct);
                        if (reordered)
                        {
                            Assert.IsTrue(loop.IsCompleted, "Reordered work reached the observer");
                            Assert.AreEqual(Writer.Stop.InvalidResponse, await loop);
                            await observer.FlushAsync(ct);
                            Assert.IsEmpty(observer.Rows);
                            Assert.IsNull(observer.Output.LastPublished);
                            Assert.IsNull(store.ReadContinuation(scope));
                            Assert.AreEqual(checkpoint, store.ReadCheckpoint(scope));
                            Assert.AreEqual(inputs, store.ReadDialogueData(scope));
                            Assert.AreEqual(original.Digest, SessionFeed.ReadDialogue(scope, store)?.Digest);
                            Console.WriteLine("Reordered tool replay refused before output.");
                            return;
                        }
                        if (loop.IsCompleted) Assert.Fail($"Follow stopped: {await loop}, coverage {ingress.InspectResume(root)}");
                        await observer.FlushAsync(ct);
                        Assert.AreEqual(1, observer.Rows.Count(x => (string?)x.Patch["sessionUpdate"] == "replay_complete"));
                        Assert.AreEqual(checkpoint, store.ReadCheckpoint(scope));
                        var saved = store.ReadContinuation(scope);
                        Assert.IsNotNull(saved);
                        Assert.AreEqual(saved.End, observer.Output.LastPublished?.End);
                        var expected = saved.Previous.History.Select(x => x.Patch)
                            .Append(new JsonObject { ["sessionUpdate"] = "replay_complete" })
                            .Concat(saved.Rows.Select(row => V2ClientProjection.Update(row, false))).ToArray();
                        var frames = observer.Rows.ToArray();
                        Assert.AreEqual(expected.Length, frames.Length);
                        for (int i = 0; i < frames.Length; i++)
                        {
                            Assert.AreEqual(root, frames[i].Target);
                            Assert.IsTrue(JsonNode.DeepEquals(expected[i], frames[i].Patch), $"Frame {i}");
                        }
                    }
                    finally
                    {
                        stop.Cancel();
                        await loop;
                        File.WriteAllLines(Path.Combine(dir, "resume.jsonl"), ingress.ReadReplay(root)?.History.Select(x => x.Update.ToJsonString()) ?? []);
                        if (ingress.ReadReplay(root) is { } replay)
                            File.WriteAllLines(Path.Combine(dir, "suffix.jsonl"), ingress.Read(root, replay.End).Updates.Select(x => x.Update.ToJsonString()));
                        File.WriteAllLines(Path.Combine(dir, "observer.jsonl"), observer.Rows.Select(x => x.Patch.ToJsonString()));
                    }
                }
            }
            finally { hosts.BreakAll(); }
        }
    }
}
