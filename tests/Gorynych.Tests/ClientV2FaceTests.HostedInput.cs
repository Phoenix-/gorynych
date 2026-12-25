using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [DataRow(false, true)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    public async Task HostedInputUsesOnlyTheWinningClaimAcrossHostLoss(bool loseReply, bool failSettlement = false, bool drain = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        const string name = "claude-acp";
        var dir = TestDirs.New();
        var db = Path.Combine(dir, "gorynych.db");
        var chat = new InputChat(Session, Session, "generation");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0, steers = 0;
        var agent = new ScriptedAdapter(name, async (transport, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    return JsonNode.Parse("""
                        {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},
                         "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}
                        """);
                case "session/new":
                    return new JsonObject { ["sessionId"] = Session };
                case "session/resume":
                    if (req.Params?["replayFrom"] is not null)
                        await Emit(transport.Rpc, """{"sessionUpdate":"replay_complete"}""");
                    await Emit(transport.Rpc, """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    Interlocked.Increment(ref prompts);
                    Assert.AreEqual("edited", (string?)req.Params?["prompt"]?[0]?["text"]);
                    await Emit(transport.Rpc, """{"sessionUpdate":"state_update","state":"running","background":[]}""");
                    return new JsonObject { ["messageId"] = "native-prompt" };
                case GorynychProtocol.MethodSteering:
                    Assert.AreEqual("promptRequired", (string?)req.Params?["_meta"]?["steering"]?["idleBehavior"]);
                    if (Interlocked.Increment(ref steers) == 1) return AcpSteering.PromptRequiredResult();
                    Assert.AreEqual("one", (string?)req.Params?["prompt"]?[0]?["text"]);
                    Assert.AreEqual("two", (string?)req.Params?["prompt"]?[1]?["text"]);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return JsonNode.Parse("""{"outcome":"injected","_meta":{"gorynych/steeringMessageId":"native-s"}}""");
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        static Task Emit(JsonRpcConnection rpc, string update) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(update) });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        Conductor Start() => new(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "hosted", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        Task<Conductor.HostedDispatch?> Dispatch(Conductor service, SqliteInputQueue owner, HostedInput item,
            string actor = "actor") => service.TryDispatchHostedAsync(owner, chat, item.Revision, item.Kind, actor,
                service.Feed(Session).Clients().Single(), 1, ct, retryDigest: item.Id, retryAfter: item.RetryAfter);

        HostedInput queued, steering;
        InputClaim sent;
        await using (var service = Start())
        {
            hosts.Service = service;
            await using var live = await ConnectAsync(service, 2, ct);
            await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            var queue = new SqliteInputQueue(db);
            var blocks = Prompt("one");
            blocks["prompt"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "two" });
            var initial = queue.Set(chat, "s", "actor", InputKind.Steering, blocks.ToJsonString())!;
            var original = queue.Set(chat, "q", "actor", InputKind.Queued, Prompt("original").ToJsonString())!;
            queued = queue.Set(chat, "q", "actor", InputKind.Queued, Prompt("edited").ToJsonString(), original.Revision)!;
            var invalid = queue.Set(chat, "bad", "actor", InputKind.Steering, Prompt("wrong", "elsewhere").ToJsonString())!;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Dispatch(service, queue, invalid));
            Assert.IsTrue(queue.Remove(chat, invalid.Revision));
            Assert.IsNull(await Dispatch(service, queue, original));
            Assert.IsNull(await Dispatch(service, queue, queued, "other"));
            var refused = await Dispatch(service, queue, initial);
            Assert.AreEqual(Conductor.InsertOutcome.PromptRequired, refused?.Steering?.Outcome);
            Assert.AreEqual(0, prompts);
            steering = queue.Read(chat).Single(r => r.Id == "s");
            Assert.AreEqual(refused!.Claim.Attempt, steering.RetryAfter);
            Assert.IsNull(await Dispatch(service, queue, initial));
            var started = await Dispatch(service, queue, queued);
            Assert.IsNotNull(started);
            await LinkHarness.Until(() => prompts == 1, "queued prompt reached host").WaitAsync(ct);
            Assert.IsNull(await Dispatch(service, queue, queued));
            var feed = service.Feed(Session);
            Assert.IsTrue(feed.Journal.ReadAll().Any(r => (string?)r["messageId"] == started.Claim.ServiceMessageId));
            var attempt = Dispatch(service, queue, steering);
            try
            {
                await entered.Task.WaitAsync(ct);
                var other = new SqliteInputQueue(db);
                sent = other.Read(chat).Single(r => r.Id == "s").Claim!;
                Assert.IsNull(await Dispatch(service, other, steering));
                Assert.IsFalse(other.Handed(chat, refused.Claim.Attempt, "stale"));
                if (failSettlement)
                {
                    using var connection = StorageDatabase.Open(db);
                    StorageDatabase.Execute(connection, """
                        CREATE TRIGGER interrupt_settlement AFTER UPDATE ON hosted_inputs
                        WHEN NEW.pending='s' AND NEW.state='Handed'
                        BEGIN SELECT RAISE(ABORT,'settlement interrupted'); END;
                        """);
                }
                var draining = drain ? other.DrainAsync(chat, ct) : Task.CompletedTask;
                if (drain)
                {
                    Assert.IsTrue(queue.IsClosing(chat));
                    Assert.IsFalse(draining.IsCompleted);
                    Assert.IsFalse(queue.Retire(chat));
                    Assert.IsNull(queue.Set(chat, "late", "actor", steering.Kind, steering.Envelope));
                }
                if (loseReply) await hosts.KillAsync(name);
                else release.TrySetResult();
                if (failSettlement)
                {
                    await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(() => attempt.WaitAsync(ct));
                    using var connection = StorageDatabase.Open(db);
                    StorageDatabase.Execute(connection, "DROP TRIGGER interrupt_settlement");
                }
                else
                {
                    var result = await attempt.WaitAsync(ct);
                    Assert.AreEqual(sent, result?.Claim);
                    Assert.AreEqual(sent.ServiceMessageId, result?.Steering?.MessageId);
                    Assert.AreEqual(loseReply ? Conductor.InsertOutcome.Uncertain : Conductor.InsertOutcome.Injected,
                        result?.Steering?.Outcome);
                }
                await draining.WaitAsync(ct);
                if (!loseReply)
                {
                    Assert.HasCount(2, feed.Journal.ReadAll().Where(r => (string?)r["messageId"] == sent.ServiceMessageId));
                    await Emit(agent.Current!.Rpc, """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
                    await LinkHarness.Until(() => feed.Journal.EndMarkedPromptIds().Count > 0, "queued turn ended").WaitAsync(ct);
                }
            }
            finally { release.TrySetResult(); }
            await HostTests.RestartAsync(service);
            hosts.Service = null;
        }
        hosts.BreakAll();
        await using var cold = Start();
        hosts.Service = cold;
        var recovered = new SqliteInputQueue(db);
        await cold.EnsureLiveAsync(cold.Store.Get(Session)!, ct);
        await using var reader = await ConnectAsync(cold, 2, ct);
        await reader.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        var rows = recovered.Read(chat);
        Assert.AreEqual(InputState.Handed, rows.Single(r => r.Id == "q").State);
        var saved = rows.Single(r => r.Id == "s");
        Assert.AreEqual(sent, saved.Claim);
        var unresolved = loseReply || failSettlement;
        Assert.AreEqual(unresolved ? InputState.Claimed : InputState.Handed, saved.State);
        Assert.AreEqual(unresolved ? null : "native-s", saved.NativeId);
        Assert.AreEqual(steering.Envelope, saved.Envelope);
        Assert.IsNull(await Dispatch(cold, recovered, steering));
        Assert.IsNull(await Dispatch(cold, recovered, queued));
        Assert.AreEqual(1, prompts);
        Assert.AreEqual(2, steers);
        if (drain)
        {
            Assert.AreEqual(chat, recovered.ClosingChats().Single());
            Assert.IsTrue(recovered.Retire(chat));
            Assert.IsEmpty(recovered.Read(chat, true));
        }
        Assert.IsEmpty(Directory.GetFiles(dir, "*.prompt-receipts.json", SearchOption.AllDirectories));
    }
}
