using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    sealed class DialogueProcess(string entry, string cwd, string name = "claude-acp", NativeIngress? ingress = null,
        Action<NativeSessionUpdate>? observe = null, Action<NativePromptBinding>? binding = null,
        System.Collections.Concurrent.ConcurrentQueue<string>? replayCalls = null,
        System.Collections.Concurrent.ConcurrentQueue<string>? permittedInputs = null, PromptFault? fault = null) : IAgentAdapter
    {
        internal Process? OwnedProcess { get; private set; }
        public string Name => name;
        public string DisplayName => Name;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
            UpstreamV2Adapter.Project(await StartNativeAsync(ct), Name, relaySteering: true, ingress: ingress, observeNative: observe, observeBinding: binding);

        internal Task<AgentInstance> StartNativeAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo("node")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, WorkingDirectory = cwd, ArgumentList = { entry }
            };
            if (Name == "claude-acp") start.Environment["CLAUDE_AGENT_ACP_PROTOCOL"] = "v2";
            var process = Process.Start(start)!;
            OwnedProcess = process;
            var exited = process.WaitForExitAsync();
            int stopping = 0;
            var output = process.StandardInput.BaseStream;
            var input = process.StandardOutput.BaseStream;
            var native = new AgentInstance(fault == null ? input : new PromptFaultStream(input, fault),
                replayCalls == null ? output : new ReplayOutput(output, replayCalls, permittedInputs, fault),
                exited, async () =>
                {
                    if (Interlocked.Exchange(ref stopping, 1) != 0) return;
                    if (!process.WaitForExit(5000)) process.Kill(entireProcessTree: true);
                    await exited;
                    process.Dispose();
                });
            return Task.FromResult(native);
        }
    }

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public async Task HostedHaikuSteeringAfterHostReconnect()
    {
        var entry = Environment.GetEnvironmentVariable("GORYNYCH_CLAUDE_PROCESSING_ENTRY");
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || string.IsNullOrEmpty(entry))
            Assert.Inconclusive("Set GORYNYCH_LIVE=1 and GORYNYCH_CLAUDE_PROCESSING_ENTRY to the prototype dist/index.js");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var cwd = TestDirs.New();
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "gorynych.db");
        var queue = new SqliteInputQueue(path);
        var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd);
        var hosts = new InProcessHosts(_ => adapter);
        Conductor Start() => new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "haiku", AcpV2 = true, HostedSteeringQueue = queue, HostedActor = _ => "actor",
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        JsonObject Answer(JsonRpcRequest request)
        {
            var allow = request.Method == "session/request_permission" &&
                (string?)request.Params?["toolCall"]?["rawInput"]?["command"] == "sleep 5";
            var option = (request.Params?["options"] as JsonArray)?.FirstOrDefault(o =>
                (string?)o?["kind"] == (allow ? "allow_once" : "reject_once"));
            return (string?)option?["optionId"] is { } id ? Select(id) :
                new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        }
        try
        {
            string session;
            InputChat chat;
            async Task Turn(Conductor service, V2Wire wire, string prefix, bool cancel)
            {
                var listed = await wire.Rpc.SendRequestAsync(Conductor.PendingList, new JsonObject { ["sessionId"] = session }, ct);
                Assert.AreEqual(chat.Incarnation, (string?)listed?["incarnation"]);
                Assert.IsEmpty(listed!["items"]!.AsArray());
                var offset = wire.Rows.Count;
                var prompt = Prompt("Use Bash once with the exact command sleep 5 and then say done. No other tools.", session);
                await wire.Rpc.SendRequestAsync("session/prompt", prompt, ct);
                await LinkHarness.Until(() => wire.Rows.Skip(offset).Any(r =>
                    (string?)r["sessionUpdate"] == "tool_call_update" || r["stopReason"] != null), "Haiku tool", 60000).WaitAsync(ct);
                Assert.IsTrue(wire.Rows.Skip(offset).Any(r => (string?)r["sessionUpdate"] == "tool_call_update"));
                foreach (var id in new[] { prefix + "1", prefix + "2" })
                {
                    var input = Prompt("Say done.", session);
                    input["_meta"] = new JsonObject
                    {
                        ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
                        [Conductor.PendingCapability] = new JsonObject { ["id"] = id, ["incarnation"] = chat.Incarnation }
                    };
                    var reply = await wire.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, input, ct);
                    Assert.AreEqual("injected", (string?)reply?["outcome"]);
                }
                if (cancel)
                    await wire.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = session });
                await LinkHarness.Until(() => wire.Rows.Skip(offset).Any(r =>
                    (string?)r["stopReason"] == (cancel ? "cancelled" : "end_turn")), "Haiku idle", 60000).WaitAsync(ct);
                await LinkHarness.Until(() => service.PendingProcessing == 0, "processing drained").WaitAsync(ct);
                var pair = new SqliteInputQueue(path).Read(chat, true).Where(r => r.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                Assert.HasCount(2, pair);
                Console.WriteLine($"cancel={cancel}: {string.Join(", ", pair.Select(r => $"{r.State} {r.Proof?.Kind}"))}");
                foreach (var row in pair)
                {
                    Assert.IsNotNull(row.NativeId);
                    Assert.AreEqual(cancel ? InputState.Handed : InputState.Consumed, row.State);
                    if (cancel) Assert.IsNull(row.Proof);
                    else Assert.AreEqual(InputProofKind.ProviderConsumption, row.Proof?.Kind);
                }
            }

            string? oldHost;
            await using (var first = Start())
            {
                hosts.Service = first;
                await using var live = await ConnectAsync(first, 2, ct, Answer, pendingSteering: true);
                var opened = await live.Rpc.SendRequestAsync("session/new", new JsonObject
                {
                    ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                    ["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""")
                }, ct);
                session = (string)opened!["sessionId"]!;
                var initial = await live.Rpc.SendRequestAsync(Conductor.PendingList, new JsonObject { ["sessionId"] = session }, ct);
                chat = new InputChat(session, session, (string)initial!["incarnation"]!);
                await Turn(first, live, "a", false);
                Assert.IsFalse(live.Notifications.Contains(UpstreamV2Connection.ProcessedMethod));
                oldHost = first.Agent(adapter.Name).RouteOf(session)!.HostId;
                Assert.IsNotNull(oldHost);
                await HostTests.RestartAsync(first);
                hosts.Service = null;
            }
            hosts.BreakAll();
            queue = new SqliteInputQueue(path);
            await using var cold = Start();
            hosts.Service = cold;
            await LinkHarness.Until(() => cold.Agent(adapter.Name).RouteOf(session)?.HostId == oldHost,
                "same host reattached", 30000).WaitAsync(ct);
            await cold.EnsureLiveAsync(cold.Store.Get(session)!, ct);
            await using var wire = await ConnectAsync(cold, 2, ct, Answer, pendingSteering: true);
            await wire.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = session, ["cwd"] = cwd, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            await Turn(cold, wire, "b", false);
            await Turn(cold, wire, "c", true);
            var rows = new SqliteInputQueue(path).Read(chat, true);
            Assert.HasCount(6, rows);
            Assert.AreEqual(6, rows.Select(r => r.NativeId).Distinct().Count());
            Assert.AreEqual(6, rows.Select(r => r.Claim!.Attempt).Distinct().Count());
            Assert.AreEqual(4, rows.Where(r => r.Proof != null).Select(r => r.Proof).Distinct().Count());
            Assert.AreEqual(2, rows.Select(r => r.Source).Distinct().Count());
            // Cancellation leaves both attempts unresolved. Confirm dismissal
            // of just one, then reconstruct the pending view without the host.
            var pending = HostedPending.Restore(new(path), chat, "actor");
            CollectionAssert.AreEqual(new[] { "c1", "c2" }, pending.Ordered.Select(i => i.Id).ToArray());
            var selected = pending.Ordered[1];
            Assert.AreEqual(selected.Revision, pending.SteeringSlot);
            var snapshot = await wire.Rpc.SendRequestAsync(Conductor.PendingList, new JsonObject { ["sessionId"] = session }, ct);
            var after = await wire.Rpc.SendRequestAsync(Conductor.PendingDismiss, new JsonObject
            {
                ["sessionId"] = session, ["id"] = "c2", ["confirmed"] = true,
                ["confirmation"] = snapshot!["items"]![1]!["confirmation"]!.DeepClone()
            }, ct);
            Assert.AreEqual("c1", (string?)after!["items"]!.AsArray().Single()?["id"]);
            var recovered = new SqliteInputQueue(path);
            var view = HostedPending.Restore(recovered, chat, "actor");
            Assert.AreEqual("c1", view.Ordered.Single().Id);
            Assert.IsNull(view.SteeringSlot);
            var dismissed = recovered.Read(chat, true).Single(i => i.Id == "c2");
            Assert.IsTrue(dismissed.Dismissed);
            Assert.AreEqual(InputState.Handed, dismissed.State);
            Assert.IsNull(dismissed.Proof);
            Assert.AreEqual("", dismissed.Envelope);
            Assert.AreEqual(rows.Single(i => i.Id == "c2").Claim, dismissed.Claim);
            Assert.IsNull(recovered.TryClaim(chat, selected.Revision, selected.Kind));
            Assert.AreEqual(1, hosts.Launches);
            Assert.IsFalse(wire.Notifications.Contains(UpstreamV2Connection.ProcessedMethod));
        }
        finally
        {
            if (hosts.Launches > 0) await hosts.KillAsync(adapter.Name);
        }
    }
}
