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
    public async Task NativeFollowLive(string name, string variable)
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
        string? root = null;
        foreach (bool resume in new[] { false, true })
        {
            var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
            var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            var store = new SqliteNativeIngressStore(path);
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = dir, ServiceId = "live-follow", AcpV2 = true,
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
                    var checkpoint = store.ReadCheckpoint(scope);
                    await using var client = await TestClient.ConnectAsync(service, "test");
                    await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject
                    {
                        ["sessionId"] = root, ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name }
                    }, ct);
                    var token = store.ReadRoute(scope)!.Value.Token;
                    await using var writer = await Writer.OpenAsync(service.Agent(name), root, store, token, ct);
                    Assert.IsNotNull(writer);
                    await using var observer = new ObserverWire(writer);
                    await observer.InitializeAsync(ct);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var loop = observer.Output.FollowAsync(TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), stop.Token);
                    try
                    {
                        await LinkHarness.Until(() => loop.IsCompleted || observer.Output.LastPublished != null && observer.Rows.Any(x =>
                            (string?)x.Patch["sessionUpdate"] == "state_update"), "resume output").WaitAsync(ct);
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
