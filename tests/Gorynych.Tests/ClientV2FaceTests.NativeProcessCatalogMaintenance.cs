using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Management;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static Task<JsonNode?> CatalogManagement(ProcessReader user, string method, string name, CancellationToken ct) =>
        user.Rpc.SendRequestAsync(method, new JsonObject { ["agents"] = new JsonArray(name) }, ct);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogCanStopAndStartWithoutCancelling(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var control = await lab.ClientAsync(CatalogMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await PilotWait(user, sample.First, "Amber reply 1", ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.First);
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == sample.First &&
                (string?)r.Update["state"] == "running"), "turn running").WaitAsync(ct);
            var status = await control.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            var row = status!["sessionDetails"]!.AsArray().Single()!;
            Assert.AreEqual("running", (string?)row["state"]);
            Assert.IsTrue((bool)row["turnRunning"]!);
            var refused = await CatalogManagement(control, GorynychProtocol.MethodStop, name, ct);
            Assert.IsFalse((bool)refused!["stopped"]!);
            Assert.IsFalse(ManagementState.Read(lab.Data).IsStopped(name));
            Assert.IsEmpty(lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));

            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = sample.First });
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == sample.First &&
                (string?)r.Update["stopReason"] == "cancelled"), "turn cancelled by user").WaitAsync(ct);
            var result = await control.Rpc.SendRequestAsync(GorynychProtocol.MethodStop, new JsonObject
            {
                ["agents"] = new JsonArray(name), ["wait"] = true, ["timeoutSeconds"] = 10,
            }, ct);
            Assert.IsTrue((bool)result!["stopped"]!, result.ToJsonString());
            Assert.IsTrue(ManagementState.Read(lab.Data).IsStopped(name));
            Assert.HasCount(1, lab.Calls("session/close"));
            Assert.HasCount(1, lab.Calls("session/cancel"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(control, null, ct));
            await CatalogManagement(control, GorynychProtocol.MethodStart, name, ct);
            Assert.IsFalse(ManagementState.Read(lab.Data).IsStopped(name));
        }
        await using (var again = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await again.Resume(sample.First, ct);
            await PilotWait(again, sample.First, "Amber reply 1", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(2, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/cancel"));
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogProtectsUnobservedReturningHost(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await PilotWait(user, sample.First, "Amber reply 1", ct);
            await lab.CheckHostAsync(user, 1, ct);
        }
        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var control = await lab.ClientAsync(CatalogMode, false, ct))
        {
            await lab.CheckHostAsync(control, 1, ct);
            var refused = await CatalogManagement(control, GorynychProtocol.MethodStop, name, ct);
            Assert.IsFalse((bool)refused!["stopped"]!);
            Assert.IsTrue(refused["blockers"]!.AsArray().Any(b => (string?)b?["sessionId"] == sample.First));
            Assert.IsEmpty(lab.Calls("session/close"));
            await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
            {
                await user.Resume(sample.First, ct);
                await PilotWait(user, sample.First, "Amber reply 1", ct);
            }
            var result = await control.Rpc.SendRequestAsync(GorynychProtocol.MethodStop, new JsonObject
            {
                ["agents"] = new JsonArray(name), ["wait"] = true, ["timeoutSeconds"] = 10,
            }, ct);
            Assert.IsTrue((bool)result!["stopped"]!, result.ToJsonString());
            await CatalogManagement(control, GorynychProtocol.MethodStart, name, ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/close"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        lab.CheckCatalogFiles();
    }
}
