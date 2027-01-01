using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessCatalogKeepsOnePeerPerOpeningAndRotatesOnRestart(string name, bool paged)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        SetupPair(sample, lab, paged);
        lab.ConfigureCatalog(peers: true, allowed: [name + "/" + a, name + "/" + b]);
        var observer = new PairObserver(sample.Home);
        await using var lifetime = observer;
        await lab.StartAsync(CatalogMode, ct);
        JsonObject old;
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            var pair = await observer.Servers.WaitAsync(ct);
            old = pair[a];
            await using var original = PairTools(old);
            await original.InitializeAsync(ct);
            await original.ListPeerAsync(b, ct);
            await using var another = new PairObserver(sample.Home, 1);
            await using var next = await lab.ClientAsync(CatalogMode, true, ct);
            await next.Resume(a, ct);
            if (paged)
            {
                var second = (await another.Servers.WaitAsync(ct))[a];
                Assert.IsTrue(JsonNode.DeepEquals(old, second));
            }
            Assert.HasCount(paged ? 2 : 1, OpenServers(lab, a));
            await user.DisposeAsync();
            await PeerStatus(next, 1, ct);
            Assert.AreEqual("input-2", await PilotSend(next, a, ct));
            await PilotWait(next, a, "Amber reply 2", ct);
        }

        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await PeerStatus(user, 0, ct);
            await using var resumed = new PairObserver(sample.Home);
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            var fresh = (await resumed.Servers.WaitAsync(ct))[a];
            Assert.AreNotEqual((string)old["name"]!, (string)fresh["name"]!);
            Assert.IsFalse(JsonNode.DeepEquals(old["args"], fresh["args"]));
            await using var tools = PairTools(fresh);
            await tools.InitializeAsync(ct);
            await tools.ListPeerAsync(b, ct);
            await tools.CallAsync(false, b, "after restart", false, ct);
            await PilotWait(user, b, "Blue reply 2", ct);
            await PeerStatus(user, 2, ct);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.HasCount(paged ? 5 : 4, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogDoesNotSharePeerSelectionOrTakeUntrustedServers(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true, allowed: [name + "/" + sample.First]);
        await using var observed = new PairObserver(sample.Home, 1);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var direct = await lab.ClientAsync(CatalogMode, false, ct))
        {
            Assert.HasCount(4, await NativeAllCards(user, ct));
            var created = await PilotNew(user, lab.Workspace, ct);
            await user.Resume(sample.Second, ct);
            await PeerStatus(user, 0, ct);
            Assert.AreEqual("", OpenServers(lab, sample.Second).Single());
            Assert.AreEqual("input-1", await PilotSend(user, created, ct));
            await user.Resume(sample.First, ct);
            await PeerStatus(user, 1, ct);
            var server = (await observed.Servers.WaitAsync(ct))[sample.First];
            foreach (var reader in new[] { user, direct })
            {
                foreach (var method in new[] { "session/new", "session/resume" })
                {
                    var request = new JsonObject
                    {
                        ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(server.DeepClone()),
                    };
                    if (method == "session/resume") request["sessionId"] = sample.Outside;
                    var rejection = await Assert.ThrowsExactlyAsync<JsonRpcException>(
                        () => reader.Rpc.SendRequestAsync(method, request, ct));
                    Assert.AreEqual(JsonRpcException.InvalidParams, rejection.Code);
                }
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync(
                    "session/delete", new JsonObject { ["sessionId"] = sample.First }, ct));
            }
            Assert.IsEmpty(lab.Calls("session/delete"));
            await PeerStatus(user, 1, ct);
            Assert.HasCount(1, lab.Calls("session/new"));
            Assert.HasCount(2, lab.Calls("session/resume"));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsFalse(user.Rows.Any(row => row.ToJsonString().Contains((string)server["args"]![4]!)));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "overwritten")]
    [DataRow("claude-acp", "late-idle")]
    [DataRow("claude-acp", "late")]
    [DataRow("codex-acp", "late")]
    public async Task NativeProcessCatalogWithholdsGrantAtUnconfirmedIdle(string name, string stage)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true);
        var mode = stage == "late" ? "peer-refresh" : "peer-background";
        File.WriteAllText(Path.Combine(sample.Home, mode), stage);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            if (stage == "late")
            {
                // A reset to unknown also invalidates the transcript. A subsequent
                // idle cannot retroactively complete the first session/resume.
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(sample.First, ct));
                Assert.IsFalse(string.IsNullOrEmpty(OpenServers(lab, sample.First).Single()));
                await PeerStatus(user, 0, ct);
                Assert.IsEmpty(lab.Calls("session/prompt"));
                File.WriteAllText(Path.Combine(sample.Home, mode), "complete");
                await user.Resume(sample.First, ct);
                await PeerStatus(user, 1, ct);
                Assert.HasCount(2, lab.Calls("session/resume"));
            }
            else
            {
                await user.Resume(sample.First, ct);
                Assert.IsFalse(string.IsNullOrEmpty(OpenServers(lab, sample.First).Single()));
                await PeerStatus(user, 0, ct);
            }
            await PilotWait(user, sample.First, "Amber reply 1", ct);
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            await PeerStatus(user, stage == "late" ? 1 : 0, ct);
        }
        await lab.StopAsync(restart: false);
    }
}
