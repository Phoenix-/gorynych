using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // The operator pilot used to drop both direct readers after two minutes
    // while the actual prompt was still awaiting compaction. Exercise the
    // real writer and peer processes with no extra resume or new client.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogKeepsBothToolsDuringDelayedSteer(string name)
    {
        bool longWait = name == "codex-acp" &&
            Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_COMPACTION") == "1";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(longWait ? 6 : 2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, large: true);
        lab.ConfigureCatalog(peers: true);
        await using var observed = new PairObserver(sample.Home);
        var a = sample.First;
        var b = sample.Second;
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
        File.WriteAllText(Path.Combine(sample.Home, "compacting"), "");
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
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["state"] == "running"), "active turn", 10000).WaitAsync(ct);
            var original = (await first.CallAsync(false, b, "correction during compaction", true, ct))!;
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")),
                    "hold the correction inside the adapter", 10000).WaitAsync(ct);
                if (longWait) await Task.Delay(TimeSpan.FromSeconds(125), ct);
                await CheckInFlight();
                await first.ListPeerAsync(b, ct);
                await second.ListPeerAsync(a, ct);
                if (longWait)
                {
                    await Task.Delay(TimeSpan.FromSeconds(90), ct);
                    await CheckInFlight();
                    await first.ListPeerAsync(b, ct);
                }
            }
            finally
            {
                File.WriteAllText(Path.Combine(sample.Home, "release"), "");
            }
            await PeerStatus(user, 2, ct);
            var response = await second.CallAsync(true, original, "linked answer after compaction", false, ct);
            Assert.AreNotEqual(original, response);
            await PilotWait(user, a, "Amber reply 2", ct);
            await PeerStatus(user, 2, ct);
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.HasCount(2, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/cancel"));

            async Task CheckInFlight()
            {
                var state = await CatalogStatus(user, ct);
                Assert.AreEqual(2, (int?)state["openings"]);
                Assert.AreEqual(1, (int?)state["inFlight"]);
                Assert.AreEqual(0, (int?)state["uncertain"]);
                Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
                Assert.HasCount(1, lab.Calls("session/prompt"));
            }
        }
        await lab.StopAsync(restart: false);
        lab.CheckCatalogFiles();
    }
}
