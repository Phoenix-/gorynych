using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotPeersDisconnectWithoutInterruptingTheEditor(string name, bool close)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First;
        var approval = new NativePeerCoordinator.Offer(ToolPipe());
        lab.PeerPins = [approval.Pin(name, a)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), a);
        await lab.StartAsync(PilotMode, ct);
        await using (var editor = await lab.ClientAsync(PilotMode, true, ct))
        {
            await editor.Resume(a, ct);
            await using (var owner = await lab.ClientAsync(PilotMode, false, ct))
            {
                await Bind(owner, a, approval, ct);
                await PilotSend(editor, a, ct);
                await LinkHarness.Until(() => PilotRunning(editor, a) && PilotRunning(owner, a),
                    "editor turn before departure").WaitAsync(ct);
                if (close)
                {
                    await DiscoveryClose(owner, a, ct);
                    await LinkHarness.Until(() => owner.Rpc.IsClosed, "closed enrollment").WaitAsync(ct);
                }
            }
            Assert.IsEmpty(lab.Calls("session/cancel"));
            Assert.IsEmpty(lab.Calls("session/close"));
            Assert.IsTrue(PilotRunning(editor, a));
            await editor.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(a, "after departure"), ct);
            await editor.WaitForTurn(ct);
            await using var late = await lab.ClientAsync(PilotMode, false, ct);
            await late.Resume(a, ct);
            Assert.AreEqual(1, editor.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            CollectionAssert.AreEqual(new[] { "", approval.Server, "" }, OpenServers(lab, a));
            Assert.IsTrue(PilotAnswers(late, a).Last().StartsWith("received ", StringComparison.Ordinal));
            await lab.CheckHostAsync(editor, 1, ct);
        }
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        lab.CheckDisk(approval.Token);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotPeersNeedFreshGrantsOnReturn(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First;
        var first = new NativePeerCoordinator.Offer(ToolPipe());
        var unused = new NativePeerCoordinator.Offer(first.Pipe);
        var next = new NativePeerCoordinator.Offer(ToolPipe());
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        lab.PeerPins = [first.Pin(name, a), unused.Pin(name, a)];
        await lab.StartAsync(PilotMode, ct);
        await using (var initial = await lab.ClientAsync(PilotMode, false, ct))
        await using (var owner = await lab.ClientAsync(PilotMode, false, ct))
        {
            await initial.Resume(a, ct);
            await Bind(owner, a, first, ct);
            await lab.CheckHostAsync(initial, 1, ct);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(true);
            await LinkHarness.Until(() => owner.Rpc.IsClosed && initial.Rpc.IsClosed, "lost clients").WaitAsync(ct);
        }
        lab.PeerPins = [next.Pin(name, a)];
        await lab.StartAsync(PilotMode, ct);
        await using (var editor = await lab.ClientAsync(PilotMode, true, ct))
        await using (var owner = await lab.ClientAsync(PilotMode, false, ct))
        {
            await editor.Resume(a, ct);
            await lab.CheckHostAsync(editor, 1, ct);
            CollectionAssert.AreEqual(new[] { "", first.Server, "" }, OpenServers(lab, a));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(owner, a, first, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(owner, a, unused, ct));
            await Bind(owner, a, next, ct);
            CollectionAssert.AreEqual(new[] { "", first.Server, "", next.Server }, OpenServers(lab, a));
        }
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        lab.CheckDisk(first.Token, next.Token, unused.Token);
    }
}
