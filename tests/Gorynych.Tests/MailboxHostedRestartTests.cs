using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MailboxHostedRestartTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [TestMethod]
    [DataRow(false, DisplayName = "one of two hosts reconnects across two restarts")]
    [DataRow(true, DisplayName = "no host reconnects before the recovery bound")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task PartialHostReconnectLeavesOnlyMissingHostUncertain(bool blockAll)
    {
        var directory = TestDirs.New();
        var firstAgent = new LifecycleAgent("claude", canDelete: false);
        var secondAgent = new LifecycleAgent("kimi", canDelete: false);
        var senderAgent = new LifecycleAgent("dsh", canDelete: false);
        var hosts = new InProcessHosts(name => name == "claude" ? firstAgent.Adapter : name == "kimi" ? secondAgent.Adapter : senderAgent.Adapter);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockMissing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? missingHost = null;
        string? firstSession = null;
        Conductor Next()
        {
            var service = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "partial-host-restart",
                Hosts = hosts, HostToken = InProcessHosts.Token,
                MailboxRecoveryWaitForSessionForTests = id => !blockAll && id == firstSession ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(5),
                BeforeHostAdoptionForTests = id => id == missingHost ? blockMissing.Task : Task.CompletedTask },
                [firstAgent.Adapter, secondAgent.Adapter, senderAgent.Adapter]);
            hosts.Service = service;
            return service;
        }
        var service = Next(); var client = await TestClient.ConnectAsync(service);
        async Task<string> New(string agent)
        {
            var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = directory, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } })).SessionId;
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = "native history" }] });
            return id;
        }
        try
        {
            var first = await New("claude"); firstSession = first; var second = await New("kimi"); var sender = await New("dsh");
            var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            firstAgent.BeforePrompt = async id => { if (id == first) { enteredFirst.TrySetResult(); await releaseFirst.Task; } };
            secondAgent.BeforePrompt = async id => { if (id == second) { enteredSecond.TrySetResult(); await releaseSecond.Task; } };
            async Task Send(string target, string message) => _ = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage,
                new JsonObject { ["sessionId"] = target, ["text"] = message, ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerToken] = service.Store.Get(sender)!.PeerToken, [GorynychProtocol.MetaMessageRequestId] = message } });
            await Send(first, "partial-first"); await Send(second, "partial-second");
            await Task.WhenAll(enteredFirst.Task, enteredSecond.Task).WaitAsync(Wait);
            missingHost = service.Agents["kimi"].RouteOf(second)!.HostId;
            await HostTests.RestartAsync(service); await HostTests.GoneAsync(service, null, hosts);
            if (blockAll) hosts.ConnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.DisposeAsync(); service = Next(); client = await TestClient.ConnectAsync(service);
            if (blockAll)
            {
                await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("partial-first")?["handoffUncertain"] == true &&
                    (bool?)service.ReplyMailbox.Find("partial-second")?["handoffUncertain"] == true,
                    "neither host reconnected").WaitAsync(Wait);
                lock (firstAgent.Prompts) Assert.AreEqual(1, firstAgent.Prompts.Count(p => p.Text.Contains("partial-first", StringComparison.Ordinal)));
                lock (secondAgent.Prompts) Assert.AreEqual(1, secondAgent.Prompts.Count(p => p.Text.Contains("partial-second", StringComparison.Ordinal)));
                return;
            }
            await LinkHarness.Until(() => service.Feed(first).Adopted is not null &&
                (bool?)service.ReplyMailbox.Find("partial-second")?["handoffUncertain"] == true,
                "one host adopted while the other timed out").WaitAsync(Wait);
            Assert.AreEqual(false, (bool?)service.ReplyMailbox.Find("partial-first")?["delivered"]);
            // Restart again with the first adopted turn still waiting. The missing
            // host is allowed to reconnect only after this conductor has stopped.
            await HostTests.RestartAsync(service); hosts.Service = null; blockMissing.TrySetResult();
            await HostTests.GoneAsync(service, null, hosts); await client.DisposeAsync();
            missingHost = null; service = Next(); client = await TestClient.ConnectAsync(service);
            await LinkHarness.Until(() => service.Feed(first).Adopted is not null,
                "the first turn survives a second restart").WaitAsync(Wait);
            releaseFirst.TrySetResult();
            await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("partial-first")?["delivered"] == true,
                "surviving host settled its claim").WaitAsync(Wait);
            Assert.AreEqual(true, (bool?)service.ReplyMailbox.Find("partial-second")?["handoffUncertain"]);
            lock (secondAgent.Prompts)
                Assert.AreEqual(1, secondAgent.Prompts.Count(p => p.Text.Contains("partial-second", StringComparison.Ordinal)));
        }
        finally
        {
            releaseFirst.TrySetResult(); releaseSecond.TrySetResult(); blockMissing.TrySetResult();
            hosts.ConnectGate?.TrySetResult();
            await client.DisposeAsync(); await service.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(false, false, false, DisplayName = "accepted message queued behind a surviving native turn")]
    [DataRow(true, false, false, DisplayName = "mailbox turn already handed to a surviving host")]
    [DataRow(false, true, false, DisplayName = "delegation retry across restart behind a surviving native turn")]
    [DataRow(true, true, false, DisplayName = "cancelled delegation after claim across hosted restart")]
    [DataRow(true, true, true, DisplayName = "late terminal reconciles a timed out adoption")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task HostedRestart_PreservesTheQueue_AndNeverSilentlyReplaysAnUncertainHandoff(bool inFlight, bool delegation, bool timeout)
    {
        var directory = TestDirs.New();
        var recipient = new LifecycleAgent("claude", canDelete: false);
        var sender = new LifecycleAgent("kimi", canDelete: true);
        var hosts = new InProcessHosts(name => name == "claude" ? recipient.Adapter : sender.Adapter);
        string? blockedHost = null;
        var allowTakeover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeoverBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Conductor Next()
        {
            var next = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "mailbox-restart",
                Hosts = hosts, HostToken = InProcessHosts.Token, PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
                BeforeHostAdoptionForTests = id => { if (id != blockedHost) return Task.CompletedTask; takeoverBlocked.TrySetResult(); return allowTakeover.Task; },
                MailboxRecoveryWaitForTests = timeout ? TimeSpan.FromMilliseconds(500) : null },
                [recipient.Adapter, sender.Adapter]);
            hosts.Service = next;
            return next;
        }
        var service = Next();
        var client = await TestClient.ConnectAsync(service);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PromptResponse> Prompt(TestClient connection, string id, string text) => connection.Rpc.RequestAsync<PromptRequest, PromptResponse>(
            AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = text }] });
        async Task<string> New(string agent)
        {
            var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = directory, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent } })).SessionId;
            await Prompt(client, id, "native history");
            return id;
        }
        try
        {
            var to = await New("claude");
            var from = await New("kimi");
            service.Store.Update(to, "claude", r => { r.ParentSessionId = from; r.ReportToParent = true; });
            const string marker = "HOSTED_RESTART_MAILBOX_PAYLOAD";
            const string secondMarker = "HOSTED_RESTART_QUEUED_AFTER_INFLIGHT";
            recipient.BeforePrompt = async id =>
            {
                string text;
                lock (recipient.Prompts) text = recipient.Prompts.Last(p => p.SessionId == id).Text;
                if (id == to && (inFlight ? text.Contains(marker, StringComparison.Ordinal) : text == "busy"))
                { entered.TrySetResult(); await hold.Task; }
            };
            Task<PromptResponse>? busy = null;
            if (!inFlight)
            {
                busy = Prompt(client, to, "busy");
                await entered.Task.WaitAsync(Wait);
            }
            var messageId = Guid.NewGuid().ToString("N");
            JsonObject Message() => new()
            {
                ["sessionId"] = to, ["text"] = marker, ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerToken] = service.Store.Get(from)!.PeerToken,
                    [GorynychProtocol.MetaMessageRequestId] = messageId },
            };
            var receipt = await (delegation ? LegacyDelegationFixture.AcceptAsync(service, Message()) : client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, Message())).WaitAsync(Wait);
            Assert.AreEqual("accepted", (string?)receipt!["status"]);
            if (delegation) Assert.AreEqual(messageId, (string?)receipt["assignmentId"]);
            if (inFlight) await entered.Task.WaitAsync(Wait);
            if (inFlight && delegation)
            {
                var cancelled = service.ReplyMailbox.TransitionAssignment(messageId, from, 1, "cancel-op", "cancelled", "withdrawn", generation: (string)service.ReplyMailbox.FindAssignment(messageId, from)!["generation"]!);
                Assert.AreEqual("started", (string?)cancelled["delivery"]);
            }
            if (inFlight)
            {
                var queued = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
                {
                    ["sessionId"] = to, ["text"] = secondMarker, ["_meta"] = new JsonObject
                    { [GorynychProtocol.MetaPeerToken] = service.Store.Get(from)!.PeerToken,
                        [GorynychProtocol.MetaMessageRequestId] = Guid.NewGuid().ToString("N") },
                }).WaitAsync(Wait);
                Assert.AreEqual("accepted", (string?)queued!["status"]);
            }
            if (timeout) { blockedHost = service.Agents["claude"].RouteOf(to)!.HostId; Assert.IsNotNull(blockedHost); }
            var restart = await HostTests.RestartAsync(service);
            Assert.AreEqual(true, (bool?)restart["restarted"]);
            await HostTests.GoneAsync(service, null, hosts);
            if (busy is not null) await Assert.ThrowsAsync<Exception>(async () => await busy.WaitAsync(Wait));
            await client.DisposeAsync();
            service = Next();
            client = await TestClient.ConnectAsync(service);
            if (timeout)
            {
                await takeoverBlocked.Task.WaitAsync(Wait);
                await LinkHarness.Until(() => (string?)service.ReplyMailbox.FindAssignment(messageId, from)?["delivery"] == "uncertain",
                    "timed out handoff is uncertain").WaitAsync(Wait);
                allowTakeover.TrySetResult();
            }
            await LinkHarness.Until(() => service.Feed(to).Adopted is not null,
                "the new conductor adopts the turn still running in its surviving host");

            if (delegation)
            {
                var retry = await (delegation ? LegacyDelegationFixture.AcceptAsync(service, Message()) : client.Rpc.SendRequestAsync(GorynychProtocol.MethodSendMessage, Message())).WaitAsync(Wait);
                Assert.AreEqual(messageId, (string?)retry!["assignmentId"]);
                Assert.AreEqual(messageId, (string?)retry["messageId"]);
            }

            if (inFlight && delegation)
            {
                var recovered = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodReadAssignment, new JsonObject
                { ["source"] = "delegation", ["assignmentId"] = messageId,
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(from)!.PeerToken } }).WaitAsync(Wait);
                Assert.AreEqual("cancelled", (string?)recovered!["status"]);
                Assert.AreEqual(timeout ? "uncertain" : "started", (string?)recovered["delivery"]);
            }
            hold.TrySetResult();
            if (!inFlight)
                await LinkHarness.Until(() =>
                {
                    lock (recipient.Prompts) return recipient.Prompts.Any(p => p.Text.Contains(marker, StringComparison.Ordinal));
                }, "queued accepted message delivered after hosted restart");
            else
                await LinkHarness.Until(() =>
                {
                    lock (recipient.Prompts) return recipient.Prompts.Any(p => p.Text.Contains(secondMarker, StringComparison.Ordinal));
                }, "second queued message follows the surviving mailbox turn");
            await Prompt(client, to, "post-restart barrier").WaitAsync(Wait);
            if (inFlight && delegation)
            {
                var late = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodReadAssignment, new JsonObject
                { ["source"] = "delegation", ["assignmentId"] = messageId,
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = service.Store.Get(from)!.PeerToken } }).WaitAsync(Wait);
                Assert.AreEqual("cancelled", (string?)late!["status"], "late turn/report cannot reopen the assignment");
                Assert.AreEqual("delivered", (string?)late["delivery"]);
            }
            // Lifecycle-correlated delegation reports are retained instead of sending a
            // separate [Report] prompt. Other turns still deliver ordinary reports.
            if (delegation)
            {
                var initial = service.ReplyMailbox.FindAssignment(messageId, from)!;
                var exactGeneration = (string)initial["generation"]!;
                await LinkHarness.Until(() =>
                {
                    var reports = service.ReportStorage.List(to).Items;
                    return reports.Count(r => r.ProducerAck && r.Status is "completed" or "retained") >= 3 &&
                        reports.Any(r => r.Identity.AssignmentId == messageId && r.Identity.AssignmentGeneration == exactGeneration &&
                            r.ProducerAck && r.Status == "retained");
                }, "three retained or delivered child reports").WaitAsync(Wait);
                var exactReport = service.ReportStorage.List(to).Items.Single(r => r.Identity.AssignmentId == messageId &&
                    r.Identity.AssignmentGeneration == exactGeneration);
                Assert.AreEqual("retained", exactReport.Status);
                Assert.IsNotNull(service.ReportStorage.Read(exactReport.ReportId, from).Text);
                if (!inFlight)
                    await LinkHarness.Until(() => { lock (sender.Prompts) return sender.Prompts.Count(p => p.SessionId == from &&
                        p.Text.Contains($"assignment_id {messageId}", StringComparison.Ordinal)) == 1; }, "one factual lifecycle notice").WaitAsync(Wait);
                else
                    Assert.AreEqual("cancelled", (string?)service.ReplyMailbox.FindAssignment(messageId, from)!["status"]);
            }
            // Await native end marks, not the host's perpetual stale-generation sweep.
            await LinkHarness.Until(() => HostTests.EndMarks(service, from) == (inFlight && delegation && !timeout ? 3 : 4),
                "ordinary reports and lifecycle or recovery notice completed in the parent");
            lock (recipient.Prompts)
            {
                Assert.AreEqual(1, recipient.Prompts.Count(p => p.SessionId == to && p.Text.Contains(marker, StringComparison.Ordinal)),
                    "accepted payload reaches the surviving native agent once, never a blind replay");
                if (delegation) StringAssert.Contains(recipient.Prompts.Single(p => p.SessionId == to && p.Text.Contains(marker, StringComparison.Ordinal)).Text,
                    $"assignment_id {messageId}");
                if (inFlight) Assert.AreEqual(1, recipient.Prompts.Count(p => p.SessionId == to && p.Text.Contains(secondMarker, StringComparison.Ordinal)));
            }
            Assert.AreEqual(4, HostTests.EndMarks(service, to), "each native turn ends exactly once across adoption");
            lock (sender.Prompts)
            {
                Assert.AreEqual(timeout ? 1 : 0, sender.Prompts.Count(p => p.SessionId == from && p.Text.Contains("processing is uncertain", StringComparison.Ordinal)));
                Assert.AreEqual(delegation ? 2 : 3, sender.Prompts.Count(p => p.SessionId == from && p.Text.StartsWith("[Report", StringComparison.Ordinal)),
                    "ordinary child turns report once; the exact delegation report is retained");
                if (delegation)
                    Assert.AreEqual(inFlight ? 0 : 1, sender.Prompts.Count(p => p.SessionId == from &&
                        p.Text.Contains($"assignment_id {messageId}", StringComparison.Ordinal)),
                        "cancelled delegation has no stale lifecycle notice; open delegation has one");
            }
            Assert.AreEqual(2, hosts.Launches, "both adapter hosts survived; this was not a cold-start-only recovery test");
        }
        finally
        {
            allowTakeover.TrySetResult();
            hold.TrySetResult();
            await client.DisposeAsync();
            await service.DisposeAsync();
        }
    }
}
