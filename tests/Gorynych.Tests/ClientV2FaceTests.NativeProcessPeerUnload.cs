using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPilotPeersRequireFreshGrantsAfterClose(string name) =>
        RunPeerUnloadAsync(name, timed: false);

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPilotPeersAfterIdleUnload()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_IDLE=1 for the ten-minute process test.");
        await Task.WhenAll(RunPeerUnloadAsync("codex-acp", timed: true), RunPeerUnloadAsync("claude-acp", timed: true));
    }

    // One writer and its dedicated peer reader go away. The other writer
    // stays attached to the same adapter. Reopening must first remove the
    // old server, even when the host still has a short replay of that root.
    static async Task RunPeerUnloadAsync(string name, bool timed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2) +
            (timed ? ConductorOptions.DefaultUnloadAfter : TimeSpan.Zero));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        var first = new NativePeerCoordinator.Offer(ToolPipe());
        var next = new NativePeerCoordinator.Offer(ToolPipe());
        var neighbor = new NativePeerCoordinator.Offer(ToolPipe());
        lab.PeerPins = [first.Pin(name, a), next.Pin(name, a), neighbor.Pin(name, b)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        await lab.StartAsync(PilotMode, ct);
        await using (var editor = await lab.ClientAsync(PilotMode, true, ct))
        await using (var retained = await lab.ClientAsync(PilotMode, false, ct))
        {
            await editor.Resume(b, ct);
            await Bind(retained, b, neighbor, ct);
            Stopwatch elapsed;
            await using (var tab = await lab.ClientAsync(PilotMode, true, ct))
            {
                await tab.Resume(a, ct);
                await using var owner = await lab.ClientAsync(PilotMode, false, ct);
                await Bind(owner, a, first, ct);
                await lab.CheckHostAsync(tab, 1, ct);
                await DiscoveryClose(owner, a, ct);
                await LinkHarness.Until(() => owner.Rpc.IsClosed, "peer detached").WaitAsync(ct);
                Assert.IsEmpty(lab.Calls("session/close"));
                elapsed = Stopwatch.StartNew();
                if (!timed) await DiscoveryClose(tab, a, ct);
            }

            // A new turn on the retained root must not change its neighbor's
            // confirmed idle position.
            var closed = timed ? WaitForNativeIdleCloseAsync(lab, name, a, elapsed, ct) : Task.CompletedTask;
            Assert.AreEqual("input-2", await PilotSend(retained, b, ct, "retained input"));
            await PilotWait(editor, b, "Blue reply 2", ct);
            await retained.WaitForTurn(ct);
            await closed;
            Assert.AreEqual(a, (string?)lab.Calls("session/close").Single()["params"]?["sessionId"]);
            await lab.CheckHostAsync(editor, 1, ct);
            Assert.IsFalse(editor.Routed.Any(row => row.Address == a));
            await using var renewed = await lab.ClientAsync(PilotMode, false, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(renewed, a, next, ct));
            CollectionAssert.AreEqual(new[] { "", first.Server }, OpenServers(lab, a));
            await editor.Resume(a, ct);
            CollectionAssert.AreEqual(new[] { "Amber reply 1" }, PilotAnswers(editor, a));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(renewed, a, first, ct));
            CollectionAssert.AreEqual(new[] { "", first.Server, "" }, OpenServers(lab, a));
            await Bind(renewed, a, next, ct);
            Assert.AreEqual("input-2", await PilotSend(renewed, a, ct, "renewed input"));
            await PilotWait(editor, a, "Amber reply 2", ct);
            await renewed.WaitForTurn(ct);
            Assert.IsFalse(retained.Routed.Any(row => row.Address != b));
            Assert.IsFalse(renewed.Routed.Any(row => row.Address != a));
        }
        await lab.StopAsync(false);
        CollectionAssert.AreEqual(new[] { "", first.Server, "", next.Server }, OpenServers(lab, a));
        CollectionAssert.AreEqual(new[] { "", neighbor.Server }, OpenServers(lab, b));
        CollectionAssert.AreEqual(new[] { b, a },
            lab.Calls("session/prompt").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.HasCount(1, lab.Calls("session/close"));
        lab.CheckDisk(first.Token, next.Token, neighbor.Token, "retained input", "renewed input");
    }
}
