using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class DeferredPromptEndTests
{
    const string Session = "race", Prompt = "outer", Letter = "letter";
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [TestMethod]
    [DataRow("current")]
    [DataRow("revoked")]
    [DataRow("retired")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task OnlyTheCurrentHandedTurnCanFinishBeforeOutput(string mode)
    {
        var adapter = new ScriptedAdapter("codex", (_, request, _) => Task.FromResult<JsonNode?>(request.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(steering: true),
            AcpMethods.Agent.SessionNew => AcpJson.ToNode(new NewSessionResponse { SessionId = Session }),
            _ => new JsonObject()
        }));
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(TestDirs.New(), adapter);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } });
        var feed = service.Feed(Session);
        var host = service.Agents["codex"];
        var link = host.RouteOf(Session)!;
        var key = feed.BeginPrompt(Prompt);
        var next = feed.BeginPrompt(Prompt);
        try
        {
            Assert.IsNull(feed.RegisterDeferredEnd(Prompt, link));
            feed.Handed(key);
            var terminal = feed.RegisterDeferredEnd(Prompt, link);
            Assert.IsNotNull(terminal);
            Assert.IsNull(feed.RegisterDeferredEnd(Prompt, link));
            Assert.IsTrue(feed.WaitForDeferredEndAsync(next, link.Rpc, host).IsCompletedSuccessfully);
            if (mode == "revoked") host.MarkClosed(Session, link.Rpc);
            if (mode == "retired") feed.Retire();
            terminal.Settled.SetResult();
            var wait = feed.WaitForDeferredEndAsync(key, link.Rpc, host);
            Assert.AreEqual(mode == "current", wait.IsCompletedSuccessfully);
            terminal.Finished.SetResult();
            await wait.WaitAsync(Wait);
        }
        finally
        {
            feed.EndPrompt(key);
            feed.EndPrompt(next);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task NumberedEndPrecedesFallbackForClientAndMail(bool mail, bool step)
    {
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Signal();
        var finish = Signal();
        var received = Signal();
        var confirm = Signal();
        var promptCount = 0;
        var insertCount = 0;
        string? retryId = null;
        var adapter = new ScriptedAdapter("codex", async (agent, request, ct) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize: return ScriptedAgent.Init(steering: true);
                case AcpMethods.Agent.SessionNew: return AcpJson.ToNode(new NewSessionResponse { SessionId = Session });
                case GorynychProtocol.MethodSteering:
                    Interlocked.Increment(ref insertCount);
                    return AcpSteering.Result(AcpSteering.Injected);
                case AcpMethods.Agent.SessionPrompt:
                    if (Interlocked.Increment(ref promptCount) == 1)
                    {
                        await agent.Update(Session, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "before" } });
                        started.TrySetResult();
                        await finish.Task.WaitAsync(ct);
                        if (step) await agent.Update(Session, new SessionUpdateAgentThoughtChunk { Content = new TextContent { Text = "inside" } });
                    }
                    else retryId = (string?)request.Params?["_meta"]?[GorynychProtocol.MetaMessageId];
                    return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
                default: return new JsonObject();
            }
        });
        var data = TestDirs.New();
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = hosts.Conductor(data, adapter);
        hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "codex" } });
        var box = service.ReplyMailbox;
        var feed = service.Feed(Session);
        service.BeforeSteerConfirmationForTests = () =>
        {
            received.TrySetResult();
            return confirm.Task.WaitAsync(Wait);
        };

        // Let every frame through in order. Delay only the local confirmation.
        var terminal = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = hosts.WireOf(hosts["codex"]);
        wire.HoldBackFromService(line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            var frame = JsonNode.Parse(line)!;
            if ((string?)frame["method"] == GorynychProtocol.MethodTurnEnded)
                terminal.TrySetResult(frame["params"]!);
            return false;
        });
        Task prompt;
        if (mail)
            prompt = service.AcceptMailboxAsync("outside:sender", Session, "work", "initial", false,
                CancellationToken.None, requestedDelivery: "queue");
        else prompt = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = Session, Prompt = [new TextContent { Text = "work" }],
                Meta = new JsonObject { [GorynychProtocol.MetaPromptId] = Prompt } });
        try
        {
            await started.Task.WaitAsync(Wait);
            await service.AcceptMailboxAsync("outside:sender", Session, "correction", Letter, false,
                CancellationToken.None, requestedDelivery: "steer");
            await received.Task.WaitAsync(Wait);
            Assert.IsTrue(feed.HasSteeringInFlight);
            finish.SetResult();
            var report = await terminal.Task.WaitAsync(Wait);
            var stamp = (string)report["_meta"]![GorynychProtocol.MetaHostSeq]!;
            var id = (string)report["promptId"]!;
            Assert.IsTrue(SessionJournal.TryParseHostSeq(stamp, out var host, out var end));
            await service.Agents["codex"].RouteOf(Session)!.Rpc.SendRequestAsync("test/barrier", new JsonObject()).WaitAsync(Wait);
            Assert.IsFalse(feed.HasEndMark(id));
            confirm.SetResult();
            await prompt.WaitAsync(Wait);
            await LinkHarness.Until(() => feed.HostCursor(host) >= end, "numbered terminal processed").WaitAsync(Wait);

            var mark = feed.Journal.RootEvents(Session).Single(e => e.Boundary == JournalBoundary.End && e.PromptId == id);
            Assert.AreEqual(stamp, (string?)mark.Row["_meta"]?[GorynychProtocol.MetaHostSeq]);
            var expected = step ? "step" : "noStep";
            await LinkHarness.Until(() => box.Find(Letter)!["steerReadResult"] != null, "steer settled").WaitAsync(Wait);
            Assert.AreEqual(expected, (string?)box.Find(Letter)!["steerReadResult"]);
            if (expected == "noStep")
                await LinkHarness.Until(() => Volatile.Read(ref promptCount) > 1, "one unread replay").WaitAsync(Wait);
            await LinkHarness.Until(() => !service.MailboxRunningForTests(Session), "mailbox worker stopped").WaitAsync(Wait);
            Assert.AreEqual(step ? null : "mailbox-letter", retryId);
            Assert.AreEqual(expected == "noStep" ? 2 : 1, promptCount);
            Assert.AreEqual(1, insertCount);
            Assert.AreEqual(1, hosts.Launches);
            var snapshot = Path.Combine(TestDirs.New(), "gorynych.db");
            using (var original = StorageDatabase.OpenReadOnly(Path.Combine(data, "gorynych.db")))
            using (var copy = StorageDatabase.Open(snapshot)) original.BackupDatabase(copy);
            var cold = new MailboxStore(snapshot);
            Assert.IsEmpty(cold.PendingSteerReadChecks());
            Assert.IsEmpty(cold.UnreadSteerBatch(Session, Letter));
            Assert.AreEqual(expected, (string?)cold.Find(Letter)!["steerReadResult"]);
        }
        finally
        {
            finish.TrySetResult();
            confirm.TrySetResult();
            await wire.LetGoToServiceAsync();
        }
    }
}
