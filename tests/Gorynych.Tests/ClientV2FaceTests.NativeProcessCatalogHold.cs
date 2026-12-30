using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessCatalogKeepsMailOnHoldAcrossUserCancellation(string name, bool restart)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true);
        await using var observer = new PairObserver(sample.Home);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            await using var tools = PairTools((await observer.Servers.WaitAsync(ct))[a]);
            await tools.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
            await PilotSend(user, b, ct, "user starts original work");
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["state"] == "running"), "active human input").WaitAsync(ct);
            await tools.CallAsync(false, b, "queued for later", false, ct);
            await PeerStatus(user, 2, ct, pending: 1);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = b });
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["stopReason"] == "cancelled"), "cancellation").WaitAsync(ct);
            await PeerStatus(user, 2, ct, pending: 1, held: 1);
            await tools.CallAsync(false, b, "too late", true, ct, denied: true);
            await PilotSend(user, a, ct, "a different root");
            await PilotWait(user, a, "Amber reply 2", ct);
            await PeerStatus(user, 2, ct, pending: 1, held: 1);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            if (!restart) await Release(user);
        }
        if (restart)
        {
            await lab.StopAsync(restart: true);
            await lab.StartAsync(CatalogMode, ct);
            await using var user = await lab.ClientAsync(CatalogMode, true, ct);
            await using var reconnected = new PairObserver(sample.Home);
            await user.Resume(b, ct);
            await user.Resume(a, ct);
            Assert.HasCount(2, await reconnected.Servers.WaitAsync(ct));
            await PeerStatus(user, 2, ct, pending: 1, held: 1);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            await Release(user);
        }
        await lab.StopAsync(restart: false);

        async Task Release(ProcessReader reader)
        {
            await PilotSend(reader, b, ct, "resume explicitly");
            await PilotWait(reader, b, "Blue reply 4", ct);
            await PeerStatus(reader, 2, ct);
            var calls = lab.Calls("session/prompt");
            Assert.HasCount(4, calls);
            Assert.AreEqual("resume explicitly", (string?)calls[2]["params"]!["prompt"]![0]!["text"]);
            StringAssert.Contains((string)calls[3]["params"]!["prompt"]![0]!["text"]!, "\nqueued for later\n");
            Assert.HasCount(1, lab.Calls("session/cancel"));
        }
    }
}
