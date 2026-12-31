using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task<JsonObject> PeerStatus(ProcessReader client, int openings, CancellationToken ct,
        int pending = 0, int held = 0, int rejected = 0, int uncertain = 0)
    {
        for (int i = 0; ; i++)
        {
            var status = await CatalogStatus(client, ct);
            Assert.AreEqual("on", (string?)status["peers"]);
            if ((int?)status["openings"] == openings && (int?)status["pending"] == pending &&
                (int?)status["inFlight"] == 0 && (int?)status["uncertain"] == uncertain &&
                (int?)status["held"] == held && (int?)status["rejected"] == rejected)
                return status;
            Assert.IsLessThan(150, i, status.ToJsonString());
            await Task.Delay(60, ct);
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeProcessCatalogChecksSteerSupportBeforeAcceptance(bool automaticReply)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("claude-acp");
        SetupPair(sample, lab, large: false);
        lab.ConfigureCatalog(peers: true);
        await using var observed = new PairObserver(sample.Home);
        var a = sample.First;
        var b = sample.Second;
        // The released adapter advertises steering but cannot confirm the input ID.
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "unidentified");
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            var servers = await observed.Servers.WaitAsync(ct);
            await using var first = PairTools(servers[a]);
            await using var second = PairTools(servers[b]);
            await first.InitializeAsync(ct);
            await second.InitializeAsync(ct);
            await PilotSend(user, b, ct, "human starts this turn");
            try
            {
                await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                    (string?)r.Update["state"] == "running"), "active turn", 10000).WaitAsync(ct);
                var original = await second.CallAsync(false, a, "question", false, ct);
                await PeerStatus(user, 2, ct);
                if (automaticReply)
                    await first.CallAsync(true, original!, "answer", false, ct, omitDelivery: true);
                else
                    await first.CallAsync(false, b, "correction", true, ct, denied: true);
                await PeerStatus(user, 2, ct, pending: automaticReply ? 1 : 0);
                Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
                Assert.HasCount(2, lab.Calls("session/prompt"));
                Assert.IsEmpty(lab.Calls("session/cancel"));
            }
            finally
            {
                await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = b });
                await user.WaitForTurn(ct);
            }
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["stopReason"] == "cancelled"), "cancellation").WaitAsync(ct);
            await PeerStatus(user, 2, ct, pending: automaticReply ? 1 : 0, held: 1);
            // Only a new human input releases the hold. A rejected correction
            // must not appear then, and an accepted reply must arrive once.
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
            await PilotSend(user, b, ct, "resume explicitly");
            await PilotWait(user, b, automaticReply ? "Blue reply 4" : "Blue reply 3", ct);
            await PeerStatus(user, 2, ct);
            var calls = lab.Calls("session/prompt");
            Assert.HasCount(automaticReply ? 4 : 3, calls);
            Assert.AreEqual("resume explicitly", (string?)calls[2]["params"]!["prompt"]![0]!["text"]);
            if (automaticReply)
                StringAssert.Contains((string)calls[3]["params"]!["prompt"]![0]!["text"]!, "\nanswer\n");
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            Assert.HasCount(1, lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessCatalogUsesTheEditorsTwoOpeningsForPeers(string name, bool reverse)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, large: true);
        lab.ConfigureCatalog(peers: true);
        await using var observed = new PairObserver(sample.Home);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            Assert.HasCount(4, await NativeAllCards(user, ct));
            await PeerStatus(user, 0, ct);
            var (a, b) = reverse ? (sample.Second, sample.First) : (sample.First, sample.Second);
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            var servers = await observed.Servers.WaitAsync(ct);
            await using var first = PairTools(servers[a]);
            await using var second = PairTools(servers[b]);
            await first.InitializeAsync(ct);
            await second.InitializeAsync(ct);
            await first.ListPeerAsync(b, ct);
            await second.ListPeerAsync(a, ct);
            await first.CallAsync(false, sample.Outside, "hidden", false, ct, denied: true);
            foreach (var root in new[] { a, b })
            {
                Assert.AreEqual(PairRows, user.Routed.Count(r => r.Address == root &&
                    ((string?)r.Update["messageId"])?.StartsWith("long-", StringComparison.Ordinal) == true));
                Assert.HasCount(1, OpenServers(lab, root));
            }
            Assert.IsEmpty(lab.Calls("session/prompt"));
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
            await PilotSend(user, b, ct, "human starts this turn");
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["state"] == "running"), "active turn", 10000).WaitAsync(ct);
            var original = (await first.CallAsync(false, b, "correction sent from " + a, true, ct))!;
            await PeerStatus(user, 2, ct);
            var reply = await second.CallAsync(true, original, "linked answer", false, ct);
            await PilotWait(user, a, (reverse ? "Blue" : "Amber") + " reply 2", ct);
            await PeerStatus(user, 2, ct);
            Assert.AreNotEqual(original, reply);
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.HasCount(2, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeProcessCatalogRoutesBetweenEditorsOnDifferentAdapters(bool create)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var codex = new PilotCase();
        var claude = new PilotCase();
        await using var lab = codex.Prepare("codex-acp");
        await using var other = claude.Prepare("claude-acp");
        SetupPair(codex, lab, false);
        SetupPair(claude, other, false);
        lab.ConfigureCatalog(claude.Home, peers: true);
        await using var one = new PairObserver(codex.Home, 1);
        await using var two = new PairObserver(claude.Home, 1);
        await lab.StartAsync(CatalogMode, ct);
        await using (var alice = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var bob = await lab.ClientAsync(CatalogMode, true, ct, scope: "claude-acp"))
        {
            string a = codex.First, b = claude.Second;
            if (create)
            {
                a = await PilotNew(alice, lab.Workspace, ct);
                b = await PilotNew(bob, other.Workspace, ct);
            }
            else
            {
                await alice.Resume(a, ct);
                await bob.Resume(b, ct);
            }
            await PeerStatus(alice, 2, ct);
            await using var first = PairTools((await one.Servers.WaitAsync(ct))[a]);
            await using var second = PairTools((await two.Servers.WaitAsync(ct))[b]);
            await first.InitializeAsync(ct);
            await second.InitializeAsync(ct);
            await first.ListPeerAsync(b, ct);
            await second.ListPeerAsync(a, ct);
            var id = (await first.CallAsync(false, b, "first message", false, ct))!;
            await PilotWait(bob, b, create ? "New sample 5 reply 1" : "Blue reply 2", ct);
            await PeerStatus(alice, 2, ct);
            await second.CallAsync(true, id, "return route", false, ct);
            await PilotWait(alice, a, create ? "New sample 5 reply 1" : "Amber reply 2", ct);
            await PeerStatus(bob, 2, ct);
            foreach (var trace in new[] { lab, other })
            {
                Assert.HasCount(create ? 1 : 0, trace.Calls("session/new"));
                Assert.HasCount(create ? 0 : 1, trace.Calls("session/resume"));
                Assert.HasCount(1, trace.Calls("session/prompt"));
                Assert.IsEmpty(trace.Calls("session/cancel"));
            }
            await bob.DisposeAsync();
            await PeerStatus(alice, 1, ct);
            await second.CallAsync(false, a, "stale after disconnect", false, ct, denied: true);
            Assert.HasCount(1, lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: false);
        lab.CheckCatalogFiles();
    }
}
