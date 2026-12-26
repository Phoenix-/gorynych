using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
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
        var cwd = TestDirs.New();
        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "live-dialogue", AcpV2 = true,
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
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var store = new SqliteNativeIngressStore(path);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), root, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.IsTrue(await writer.ArmDialogueAsync(service.Feed(root), ct));
        var tool = name == "claude-acp" ? "Bash" : "PowerShell";
        var offset = wire.Rows.Count;
        await wire.Rpc.SendRequestAsync("session/prompt", Prompt(
            $"Use {tool} once with the exact command {command} and then say done. No other tools.", root), ct);
        bool Done() => wire.Rows.Skip(offset).Any(x => (string?)x["state"] == "idle" && x["stopReason"] != null);
        await LinkHarness.Until(() => Done() || wire.Rows.Skip(offset).Any(x => x["toolCallId"] != null),
            "open tool").WaitAsync(ct);
        if (Done()) Assert.Fail("Provider ended before tool: " +
            ingress.Read(root).Updates.LastOrDefault(x => (string?)x.Update["state"] == "idle").Update?["error"]?.ToJsonString());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = writer.RunAsync(TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), stop.Token,
            dialogue: service.Feed(root));
        try
        {
            var steer = await service.SubmitInsertOnlyAsync(root, [new Gorynych.Acp.TextContent { Text = "Say done." }], "live", ct);
            await LinkHarness.Until(Done, "provider idle").WaitAsync(ct);
            string Trace() => $"{name} steer={steer.Outcome}, loop={loop.Status}, cut={ingress.Capture(root)?.End.Position}, " +
                $"checkpoint={store.ReadCheckpoint(scope)?.Position}, inputs={store.ReadDialogueData(scope) != null}, " +
                string.Join(",", ingress.Read(root).Updates.Select(r => (string?)r.Update["sessionUpdate"]));
            Assert.AreEqual(Conductor.InsertOutcome.Injected, steer.Outcome, Trace());
            for (int attempt = 0; attempt < 30 && !loop.IsCompleted; attempt++)
            {
                if (store.ReadCheckpoint(scope) == ingress.Read(root).Next &&
                    SessionFeed.ReadDialogue(scope, store) is { } view)
                {
                    Assert.HasCount(2, view.Inputs);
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
                    return;
                }
                await Task.Delay(100, ct);
            }
            Assert.Fail(Trace());
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(ct);
        }
    }
}
