using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Claude;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClaudeHeadlessTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task MachineMessageUsesHostedPeerTerminalAndExactReplySuppression(bool explicitReply)
    {
        var dir = TestDirs.New(); var data = TestDirs.New(); var homeDir = TestDirs.New();
        var serviceExe = PeerServiceExecutable();
        var pipe = "machine-result-" + Guid.NewGuid().ToString("N");
        await using var launcher = new CompletionProcessHost(dir, data, FakeClaude(), peer: true);
        var adapter = new ClaudeAdapter(Options(dir, fetchCatalog: false, liveNotes: true));
        await using var work = new Conductor(new ConductorOptions { DataDirectory = data, ServiceId = "work", MachineName = "work",
            Hosts = launcher, HostToken = InProcessHosts.Token, PeerTurnReplies = true,
            PeerServerCommand = [serviceExe, "peers", "--pipe", pipe, "--peer-turn-replies"] }, [adapter]);
        launcher.Service = work; using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        var inputs = new ConcurrentQueue<string>();
        var homeAdapter = new ScriptedAdapter("fake", (agent, request, ct) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(ScriptedAgent.Init());
            if (request.Method == AcpMethods.Agent.SessionResume) return Task.FromResult<JsonNode?>(new JsonObject());
            if (request.Method == AcpMethods.Agent.SessionPrompt)
            {
                inputs.Enqueue((string?)request.Params?["prompt"]?[0]?["text"] ?? "");
                return Task.FromResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
            }
            throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
        });
        PeerConfiguration.Write(PeerConfiguration.PathIn(homeDir), [new PeerEntry("work", serviceExe, ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        await using var home = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [homeAdapter]);
        home.Store.Update("home-id", "fake", r => { r.Title = "Home"; r.Cwd = dir; });
        await using var client = await TestClient.ConnectAsync(work);
        try
        {
            var receiver = await NewAsync(client, dir);
            work.Store.Update(receiver, "claude", r => { r.Draft = false; r.Title = "Worker"; }, durable: true);
            await LinkHarness.Until(() => home.MachineConnection("work") is not null &&
                ((JsonArray)home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!)
                .Any(x => (string?)x?["session_id"] == receiver), "machine directory").WaitAsync(TimeSpan.FromSeconds(20));
            var sent = await home.SendMachineMessageAsync("home-id", receiver,
                explicitReply ? "peer-real-reply-probe" : "ordinary peer message", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            var sourceId = (string)sent!["messageId"]!;
            await LinkHarness.Until(() => home.ReplyMailbox.Read("home-id", 0, 50).Count(e => (string?)e["replyTo"] == sourceId) == 1 &&
                work.ReportStorage.Inventory(null, 100).Items.Any(r => r.Identity.PeerRoute?.MessageId == sourceId && r.PeerMailboxAck),
                "remote peer result settled").WaitAsync(TimeSpan.FromSeconds(40));
            var replies = home.ReplyMailbox.Read("home-id", 0, 50).Where(e => (string?)e["replyTo"] == sourceId).ToArray();
            Assert.AreEqual(1, replies.Length);
            Assert.AreEqual(!explicitReply, (bool?)replies[0]["peerAutoReply"] == true);
            var report = work.ReportStorage.Inventory(null, 100).Items.Single(r => r.Identity.PeerRoute?.MessageId == sourceId);
            Assert.IsNotNull(report.PeerEvidence);
            if (explicitReply) Assert.AreEqual((string?)replies[0]["id"], report.PeerEvidence.AcceptedMessageId);
            else Assert.IsNull(report.PeerEvidence.AcceptedMessageId);
        }
        finally { await home.DisposeAsync(); stop.Cancel(); await listener; await launcher.CloseNativeGracefully(); }
    }
}
