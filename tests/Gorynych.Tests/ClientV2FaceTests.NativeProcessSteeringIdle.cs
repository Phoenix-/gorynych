using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One foreground turn lasts longer than the default unload interval.
    // The correction must still reach that turn after its neighbor closes.
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPilotSteerAfterNeighborUnload()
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
            var active = sample.First;
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), active);
            File.WriteAllText(Path.Combine(sample.Home, "steering"), name == "codex-acp" ? "chunk" : "ack-first");
            await lab.StartAsync(PilotMode, ct);
            await using (var user = await lab.ClientAsync(PilotMode, true, ct, steeringIds: true))
            {
                await user.Resume(active, ct);
                Stopwatch timer;
                await using (var leaving = await lab.ClientAsync(PilotMode, false, ct))
                {
                    await leaving.Resume(sample.Second, ct);
                    await lab.CheckHostAsync(leaving, 1, ct);
                    await PilotSend(user, active, ct);
                    await LinkHarness.Until(() => PilotRunning(user, active), "foreground turn").WaitAsync(ct);
                    timer = Stopwatch.StartNew();
                }

                await WaitForNativeIdleCloseAsync(lab, name, sample.Second, timer, ct);
                Assert.IsFalse(user.Rows.Any(TurnEnd));
                var response = await PilotInject(user, active, ct);
                Assert.AreEqual("injected", (string?)response?["outcome"]);
                var edit = (string)response!["_meta"]![SteeringId]!;
                await PilotWait(user, active, "received " + edit, ct);
                await user.WaitForTurn(ct);
                Assert.AreEqual(1, user.Rows.Count(TurnEnd));
                Assert.AreEqual(1, user.Routed.Count(r => r.Address == active && (string?)r.Update["messageId"] == edit));
                Assert.IsFalse(user.Routed.Any(r => r.Address == sample.Second));
            }
            await lab.StopAsync(false);
            Assert.AreEqual(active, (string?)lab.Calls("session/prompt").Single()["params"]?["sessionId"]);
            Assert.AreEqual(active, (string?)lab.Calls(GorynychProtocol.MethodSteering).Single()["params"]?["sessionId"]);
            Assert.IsEmpty(lab.Calls("session/cancel"));
            Assert.HasCount(2, lab.Calls("session/resume"));
            Assert.HasCount(1, lab.Calls("session/close"));
            lab.CheckDisk(PilotText, "untrusted");
        }
    }
}
