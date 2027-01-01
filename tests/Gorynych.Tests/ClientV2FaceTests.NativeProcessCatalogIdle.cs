using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessIdleUnloadsUnobservedTabWithAutomaticCoordination()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_IDLE=1 for the ten-minute process test.");
        using var limit = new CancellationTokenSource(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await Task.WhenAll(Run("codex-acp"), Run("claude-acp"));

        async Task Run(string name)
        {
            var sample = new PilotCase();
            await using var lab = sample.Prepare(name);
            SetupPair(sample, lab, large: false);
            lab.ConfigureCatalog(peers: true);
            await using var initial = new PairObserver(sample.Home);
            await lab.StartAsync(CatalogMode, ct);
            await using (var kept = await lab.ClientAsync(CatalogMode, true, ct))
            {
                var a = sample.First;
                var b = sample.Second;
                await kept.Resume(a, ct);
                await using var leaving = await lab.ClientAsync(CatalogMode, true, ct);
                await leaving.Resume(b, ct);
                await PeerStatus(kept, 2, ct);

                // Keep the stale tool client alive beyond the real idle
                // deadline. It must neither pin the session nor authorize a
                // delivery when the same native root is opened again.
                var originals = await initial.Servers.WaitAsync(ct);
                await using var stale = PairTools(originals[b]);
                await stale.InitializeAsync(ct);
                await stale.ListPeerAsync(a, ct);
                var elapsed = Stopwatch.StartNew();
                await leaving.DisposeAsync();
                await using var sender = PairTools(originals[a]);
                await sender.InitializeAsync(ct);
                await PeerStatus(kept, 1, ct);
                await sender.CallAsync(false, b, "closed target", false, ct, denied: true);
                var closed = WaitForNativeIdleCloseAsync(lab, name, b, elapsed, ct);
                Assert.AreEqual("input-2", await PilotSend(kept, a, ct));
                await PilotWait(kept, a, "Amber reply 2", ct);
                await closed;
                await PeerStatus(kept, 1, ct);
                await using var observer = new PairObserver(sample.Home, 1);
                await using var restored = await lab.ClientAsync(CatalogMode, true, ct);
                await restored.Resume(b, ct);
                await PeerStatus(kept, 2, ct);
                var fresh = (await observer.Servers.WaitAsync(ct))[b];
                Assert.IsFalse(JsonNode.DeepEquals(originals[b]["args"], fresh["args"]));
                await stale.CallAsync(false, a, "earlier opening", false, ct, denied: true);
                await sender.ListPeerAsync(b, ct);
                var original = (await sender.CallAsync(false, b, "fresh delivery", false, ct))!;
                await PilotWait(restored, b, "Blue reply 2", ct);
                await PeerStatus(kept, 2, ct);
                await using var returning = PairTools(fresh);
                await returning.InitializeAsync(ct);
                await returning.CallAsync(true, original, "fresh reply", false, ct);
                await PilotWait(kept, a, "Amber reply 3", ct);
                await PeerStatus(kept, 2, ct);
            }
            await lab.StopAsync(restart: false);
            Assert.HasCount(3, lab.Calls("session/resume"));
            Assert.HasCount(3, lab.Calls("session/prompt"));
            Assert.HasCount(1, lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            lab.CheckCatalogFiles();
        }
    }
}
