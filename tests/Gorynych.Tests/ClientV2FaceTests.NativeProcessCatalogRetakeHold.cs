using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessCatalogKeepsUserStopAfterBusyRetake(string name, bool resumeBeforeNewGrant)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true);
        await lab.StartAsync(CatalogMode, ct);
        var waiting = Path.Combine(sample.Home, "await-cancel");
        const string letter = "queued before handing over the running turn";
        const string manual = "resume by explicit input";
        await using (var observer = new PairObserver(sample.Home))
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            await using var sender = PairTools((await observer.Servers.WaitAsync(ct))[a]);
            await sender.InitializeAsync(ct);
            File.WriteAllText(waiting, b);
            await PilotSend(user, b, ct, "start a long task");
            await LinkHarness.Until(() => PilotRunning(user, b), "running before handover").WaitAsync(ct);
            await sender.CallAsync(false, b, letter, false, ct);
            await PeerStatus(user, 2, ct, pending: 1);
        }

        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(b, ct);
            await LinkHarness.Until(() => PilotRunning(user, b), "running after handover").WaitAsync(ct);
            // A busy turn survives, but its old MCP token is gone.
            await PeerStatus(user, 0, ct, pending: 1);
            File.WriteAllText(waiting, "");
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = b });
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == b &&
                (string?)r.Update["stopReason"] == "cancelled"), "stopped after handover").WaitAsync(ct);
            await PeerStatus(user, 0, ct, pending: 1, held: 1);
            if (resumeBeforeNewGrant)
            {
                await PilotSend(user, b, ct, manual);
                await PilotWait(user, b, "Blue reply 3", ct);
                await PeerStatus(user, 0, ct, pending: 1);
            }
        }

        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var observer = new PairObserver(sample.Home))
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            Assert.HasCount(2, await observer.Servers.WaitAsync(ct));
            if (!resumeBeforeNewGrant)
            {
                // Both endpoints are back. A queued delivery must still wait.
                await PeerStatus(user, 2, ct, pending: 1, held: 1);
                Assert.HasCount(1, lab.Calls("session/prompt"), "Queue advanced without explicit user input.");
                await PilotSend(user, b, ct, manual);
            }
            await PilotWait(user, b, "Blue reply 4", ct);
            await PeerStatus(user, 2, ct);
            var calls = lab.Calls("session/prompt");
            Assert.HasCount(3, calls);
            Assert.AreEqual(manual, (string?)calls[1]["params"]!["prompt"]![0]!["text"]);
            StringAssert.Contains((string)calls[2]["params"]!["prompt"]![0]!["text"]!, "\n" + letter + "\n");
            Assert.HasCount(1, lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogLateReceiptCannotReleaseANewerUserStop(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string root = sample.Second;
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true, allowed: [name + "/" + root]);
        var waiting = Path.Combine(sample.Home, "await-cancel");
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(root, ct);
            await PeerStatus(user, 1, ct);
            File.WriteAllText(waiting, root);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "busy before restart").WaitAsync(ct);
        }
        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var sibling = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(root, ct);
            await PeerStatus(user, 0, ct);
            File.WriteAllText(waiting, "");
            var stop = new JsonObject { ["sessionId"] = root };
            await user.Rpc.SendNotificationAsync("session/cancel", stop);
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == root &&
                (string?)r.Update["stopReason"] == "cancelled"), "first stop").WaitAsync(ct);
            await PeerStatus(user, 0, ct, held: 1);

            File.WriteAllText(Path.Combine(sample.Home, "answer-during-new"), "");
            var submitted = PilotSend(user, root, ct, "acknowledged late");
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "ack-held")), "delayed receipt").WaitAsync(ct);
            Assert.IsFalse(submitted.IsCompleted);
            await user.Rpc.SendNotificationAsync("session/cancel", stop.DeepClone());
            await LinkHarness.Until(() => lab.Calls("session/cancel").Length == 2, "second stop").WaitAsync(ct);
            // The scripted adapter releases the older ACK on a sibling creation.
            await PilotNew(sibling, lab.Workspace, ct);
            Assert.AreEqual("input-3", await submitted);
            await PilotWait(user, root, "Blue reply 3", ct);
            await PeerStatus(user, 0, ct, held: 1);
            await PilotSend(user, root, ct, "explicitly resume");
            await PilotWait(user, root, "Blue reply 4", ct);
            await PeerStatus(user, 0, ct);
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "chunk")]
    [DataRow("claude-acp", "ack-first")]
    [DataRow("codex-acp", "late")]
    [DataRow("claude-acp", "late")]
    public async Task NativeProcessCatalogRetakenStopNeedsAnAcceptedSteer(string name, string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string root = sample.Second;
        SetupPair(sample, lab, false);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), scenario);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
        lab.ConfigureCatalog(peers: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(root, ct);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "busy before handover").WaitAsync(ct);
        }
        await lab.StopAsync(restart: true);
        // Model a stop recorded by the old service just before it left.
        var flags = new NativeRootFlags(Path.Combine(lab.Data, "Gorynych-native-coordination"), "holds");
        Assert.IsTrue(flags.Set(new(name, root), true));
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(root, ct);
            await PeerStatus(user, 0, ct, held: 1);
            var outcome = (string?)(await PilotInject(user, root, ct))?["outcome"];
            Assert.AreEqual(scenario == "late" ? "promptRequired" : "injected", outcome);
            await PeerStatus(user, 0, ct, held: scenario == "late" ? 1 : 0);
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.HasCount(1, lab.Calls("_session/steering"));
        }
        await lab.StopAsync(restart: false);
    }
}
