using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    public async Task IdenticalSteersKeepDistinctReceiptsAcrossPartialColdReplay(string name, bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var source = TestDirs.New();
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sends = 0, prompts = 0;
        string? first = null, second = null;
        static Task Emit(JsonRpcConnection rpc, JsonObject update) =>
            rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = Session, ["update"] = update });
        Task<Conductor.InsertResult> Submit(Conductor service, string key) =>
            service.SubmitInsertOnlyAsync(Session, [new TextContent { Text = "same" }], key, ct);

        async Task Run(string directory, string? replayId)
        {
            int resumes = 0;
            var native = new ScriptedAdapter(name, async (transport, req, token) =>
            {
                switch (req.Method)
                {
                    case "initialize":
                        Assert.IsTrue((bool?)req.Params?["capabilities"]?["_meta"]?["gorynych/steeringMessageId"] == true);
                        return JsonNode.Parse("""
                            {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},
                             "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}
                            """);
                    case "session/new" when replayId is null:
                        return new JsonObject { ["sessionId"] = Session };
                    case "session/prompt":
                        Interlocked.Increment(ref prompts);
                        throw new InvalidOperationException("Recovery may not start work");
                    case GorynychProtocol.MethodSteering:
                        int number = Interlocked.Increment(ref sends);
                        if (number == 2)
                        {
                            secondSent.TrySetResult();
                            await release.Task.WaitAsync(token);
                        }
                        return new JsonObject
                        {
                            ["outcome"] = "injected",
                            ["_meta"] = new JsonObject { ["gorynych/steeringMessageId"] = $"native-{number}" }
                        };
                    case "session/resume" when replayId != null:
                        Interlocked.Increment(ref resumes);
                        Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                        await Emit(transport.Rpc, new JsonObject
                        {
                            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = replayId,
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same" }
                        });
                        await Emit(transport.Rpc, new JsonObject { ["sessionUpdate"] = "replay_complete" });
                        await Emit(transport.Rpc, new JsonObject
                        {
                            ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray()
                        });
                        return new JsonObject { ["sessionId"] = Session };
                    default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                }
            });
            var adapter = new V2Upstream(native);
            var hosts = new InProcessHosts(_ => adapter);
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = directory, ServiceId = "cold-steers", AcpV2 = true, WriteV2JournalRecords = versioned,
                    Hosts = hosts, HostToken = InProcessHosts.Token
                }, [adapter]);
                hosts.Service = service;
                var feed = service.Feed(Session);
                if (replayId is null)
                {
                    await using var caller = await TestClient.ConnectAsync(service);
                    await caller.Rpc.SendRequestAsync("session/new", new JsonObject
                    {
                        ["cwd"] = Path.GetTempPath(), ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name }
                    }, ct);
                    var rpc = native.Current!.Rpc;
                    await Emit(rpc, new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running", ["background"] = new JsonArray() });
                    await Emit(rpc, new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "open", ["title"] = "Tool", ["status"] = "in_progress" });
                    await LinkHarness.Until(() => feed.Journal.ReadModel().Any(r => (string?)r["toolCallId"] == "open"), "open tool").WaitAsync(ct);
                    var accepted = await Submit(service, "s1");
                    Assert.AreEqual(Conductor.InsertOutcome.Injected, accepted.Outcome);
                    first = accepted.MessageId;
                    var pending = Submit(service, "s2");
                    await secondSent.Task.WaitAsync(ct);
                    await hosts.KillAsync(name);
                    var lost = await pending.WaitAsync(ct);
                    Assert.AreEqual(Conductor.InsertOutcome.Uncertain, lost.Outcome);
                    second = lost.MessageId;
                    Assert.AreNotEqual(first, second);
                    return;
                }

                Assert.IsEmpty(feed.Journal.ReadModel());
                await service.EnsureLiveAsync(service.Store.Get(Session)!, ct);
                await using var observer = await ConnectAsync(service, 2, ct);
                await observer.Rpc.SendRequestAsync("session/resume", new JsonObject
                {
                    ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["replayFrom"] = new JsonObject { ["type"] = "start" }
                }, ct);
                Assert.AreEqual(1, resumes);
                var input = observer.Rows.Single(r => (string?)r["sessionUpdate"] == "user_message_chunk");
                Assert.AreEqual(replayId, (string?)input["messageId"]);
                Assert.IsFalse(feed.Journal.ReadModel().Any(r => (bool?)r["_meta"]?[GorynychProtocol.MetaSteered] == true));
                // Retry in reverse order. A replay row cannot settle either operation by text.
                var retry2 = await Submit(service, "s2");
                Assert.AreEqual(Conductor.InsertOutcome.Uncertain, retry2.Outcome);
                Assert.AreEqual(second, retry2.MessageId);
                var retry1 = await Submit(service, "s1");
                Assert.AreEqual(Conductor.InsertOutcome.Injected, retry1.Outcome);
                Assert.AreEqual(first, retry1.MessageId);
                Assert.AreEqual(2, sends);
                Assert.AreEqual(0, prompts);
            }
            finally
            {
                release.TrySetResult();
                hosts.BreakAll();
            }
        }

        await Run(source, null);
        foreach (var id in new[] { "native-1", "native-2", "unrelated" })
            await Run(CopyColdRuntime(source, capture: false, journal: false), id);
    }
}
