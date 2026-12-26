using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Kill only our test process. Its durable files are the only communication
    // channel after the crash. The adapter log is independent of capture.
    [TestMethod, DoNotParallelize]
    [DataRow("prompt")]
    [DataRow("tool")]
    [DataRow("sent")]
    [DataRow("ack")]
    [DataRow("handed")]
    [DataRow("between")]
    [DataRow("cut")]
    [DataRow("advanced")]
    [DataRow("early")]
    public async Task NativeDialogueCrash(string point)
    {
        const string key = "GORYNYCH_DIALOGUE_CRASH";
        const string name = "codex-acp";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var selected = Environment.GetEnvironmentVariable(key)?.Split('/');
        if (selected != null && selected[0] != point) return;
        var worker = selected != null;
        var dir = worker ? Path.Combine(Path.GetTempPath(), "gorynych-tests", Guid.ParseExact(selected![1], "N").ToString("N"))
            : TestDirs.New();
        var scope = new NativeScope(name, Session);
        var path = Path.Combine(dir, "capture.db");
        var ready = Path.Combine(dir, "ready");
        var calls = Path.Combine(dir, "calls");
        if (!worker)
        {
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Tests")),
                ["--filter", $"FullyQualifiedName~{nameof(NativeDialogueCrash)}"])
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
            };
            info.Environment[key] = $"{point}/{Path.GetFileName(dir)}";
            using var child = Process.Start(info)!;
            try
            {
                while (!File.Exists(ready))
                {
                    Assert.IsFalse(child.HasExited, $"Producer exited before {point}");
                    await Task.Delay(30, ct);
                }
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }
        }

        var store = new SqliteNativeIngressStore(path);
        SessionFeed.HistoricalDialogue? Read() => SessionFeed.ReadDialogue(scope, store);
        async Task Hold()
        {
            File.WriteAllText(ready, point);
            await Task.Delay(Timeout.Infinite, ct);
        }

        var ingress = new NativeIngress(64, 65536, trackPublication: true);
        var agent = new ScriptedAdapter(name, async (transport, req, _) =>
        {
            Task Emit(string json) => transport.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}""");
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    File.AppendAllText(calls, "P");
                    await Emit("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
                    if (point == "prompt") await Hold();
                    await Emit("""{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"Run","status":"in_progress"}""");
                    await Emit("""{"sessionUpdate":"state_update","state":"running","background":[{"type":"tool_call","toolCallId":"t"}]}""");
                    return new JsonObject { ["messageId"] = "native-prompt" };
                case GorynychProtocol.MethodSteering:
                    File.AppendAllText(calls, "S");
                    if (point == "sent") await Hold();
                    if (point == "early")
                        await Emit("""{"sessionUpdate":"user_message_chunk","messageId":"native-steer","content":{"type":"text","text":"work"}}""");
                    return new JsonObject
                    {
                        ["outcome"] = "injected",
                        ["_meta"] = new JsonObject { ["gorynych/steeringMessageId"] = "native-steer" },
                    };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "crash", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        Task<Conductor.InsertResult> Steer() => service.SubmitInsertOnlyAsync(Session,
            [new TextContent { Text = "work" }], "crash", ct);

        if (!worker)
        {
            var cold = Read();
            if (point == "prompt")
            {
                Assert.IsNull(cold);
                Assert.AreEqual(1L, store.ReadCheckpoint(scope)?.Position);
            }
            else
            {
                Assert.IsNotNull(cold);
                Assert.AreEqual(point is "advanced" or "early" ? 5L : 4L, cold.Checkpoint.Position);
                Assert.AreEqual(point == "advanced", cold.History.Any(x => (string?)x.Patch["messageId"] == "m"));
                Assert.AreEqual("native-prompt", cold.Inputs[0].NativeId);
                Assert.AreEqual("t", (string?)cold.RootState["background"]![0]!["toolCallId"]);
                Assert.AreEqual("in_progress", (string?)cold.History.Single(x => x.Patch["toolCallId"] != null).Patch["status"]);
                if (point is "handed" or "early") Assert.AreEqual("native-steer", cold.Inputs[1].NativeId);
                if (point == "ack")
                {
                    Assert.HasCount(2, cold.Inputs);
                    Assert.IsTrue(cold.Inputs[1].Steer);
                    Assert.IsNull(cold.Inputs[1].NativeId);
                }
            }
            if (point is "sent" or "ack" or "handed" or "early")
            {
                var retry = await Steer();
                Assert.AreEqual(point is "handed" or "early" ? Conductor.InsertOutcome.Injected : Conductor.InsertOutcome.Uncertain, retry.Outcome);
                Assert.IsNull(retry.Consumption);
                if (point is "handed" or "early") Assert.AreEqual(cold!.Inputs[1].Id, retry.MessageId);
                else Assert.IsNull(retry.Native);
            }
            Assert.AreEqual(point is "sent" or "ack" or "handed" or "early" ? "PS" : "P", File.ReadAllText(calls));
            return;
        }

        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        await using var writer = await AgentHost.NativeWriter.OpenAsync(service.Agent(name), Session, store, null, ct);
        Assert.IsNotNull(writer);
        Assert.IsTrue(await writer.ArmDialogueAsync(feed, ct));
        await agent.Current!.Rpc.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = Session, ["update"] = JsonNode.Parse("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""),
        });
        await LinkHarness.Until(() => ingress.Capture(Session) != null, "opening").WaitAsync(ct);
        Task<AgentHost.NativeWriter.Stop> Start() =>
            writer.RunAsync(TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(10), ct, dialogue: feed);
        var run = point == "cut" ? null : Start();
        if (run != null) await LinkHarness.Until(() => store.ReadCheckpoint(scope) != null, "base").WaitAsync(ct);
        await live.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        if (run is null)
        {
            await LinkHarness.Until(() => ingress.Read(Session).Next.Position == 4, "cut with inputs").WaitAsync(ct);
            run = Start();
        }
        if (point == "prompt") await Task.Delay(Timeout.Infinite, ct);
        await LinkHarness.Until(() => Read()?.Checkpoint.Position == 4 || run.IsCompleted, "tool checkpoint").WaitAsync(ct);
        Assert.IsFalse(run.IsCompleted);
        if (point is "tool" or "cut") await Hold();
        if (point is "between" or "advanced")
        {
            using var db = StorageDatabase.Open(path);
            if (point == "between") StorageDatabase.Execute(db, """
                CREATE TRIGGER abort_save AFTER UPDATE ON native_dialogue_v1
                BEGIN SELECT RAISE(ABORT,'abort_save'); END
                """);
            await agent.Current.Rpc.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = Session, ["update"] = JsonNode.Parse("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"late"}}"""),
            });
            if (point == "between")
            {
                await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(ct));
                Assert.AreEqual(4L, store.ReadCheckpoint(scope)?.Position);
                Assert.AreEqual(4L, Read()?.Checkpoint.Position);
            }
            else await LinkHarness.Until(() => Read()?.Checkpoint.Position == 5, "advance").WaitAsync(ct);
            await Hold();
        }
        if (point == "early")
        {
            service.BeforeInsertReceiptForTests = async () =>
            {
                var old = Read()!;
                var batch = ingress.Read(Session, old.Checkpoint);
                Assert.AreEqual(4L, old.Checkpoint.Position);
                Assert.AreEqual(5L, batch.Next.Position);
                // Even with the publication frontier caught up, the native
                // echo cannot be assigned before the receipt commits.
                Assert.IsNull(await feed.PrepareDialogueAsync(scope, null, batch.Next, batch.Next,
                    "test", batch.Updates, () => batch.Next, ct));
                Assert.AreEqual(old.Checkpoint, Read()!.Checkpoint);
            };
        }
        if (point is "ack" or "handed")
        {
            service.BeforeInsertReceiptForTests = async () =>
            {
                // Both cases first checkpoint the service-only input on the
                // same native cursor. Only one gets to persist the receipt.
                await LinkHarness.Until(() => Read()?.Inputs.Length == 2, "visible steer").WaitAsync(ct);
                Assert.IsNull(Read()!.Inputs[1].NativeId);
                if (point == "ack") await Hold();
            };
        }
        Assert.AreEqual(Conductor.InsertOutcome.Injected, (await Steer()).Outcome);
        await LinkHarness.Until(() => Read()?.Inputs.Last().NativeId == "native-steer", "late receipt").WaitAsync(ct);
        await Hold();
    }
}
