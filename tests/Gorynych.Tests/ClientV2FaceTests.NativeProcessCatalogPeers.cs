using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task<JsonObject> CatalogStatus(ProcessReader client, CancellationToken ct)
    {
        var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
        return result!["_meta"]!["gorynych/nativeSessions"]!.AsObject();
    }

    [TestMethod, DoNotParallelize]
    [DataRow("off")]
    [DataRow("unavailable")]
    [DataRow("on")]
    public async Task NativeProcessCatalogKeepsTransportIndependentOfCoordination(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        lab.ConfigureCatalog(peers: mode != "off", allowed: ["codex-acp/" + sample.Second]);
        var channel = Path.Combine(lab.Data, "Gorynych-native-coordination");
        if (mode == "unavailable") File.WriteAllText(channel, "not a directory");
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            var status = await CatalogStatus(user, ct);
            Assert.AreEqual(mode, (string?)status["peers"]);
            Assert.IsTrue((bool)status["archive"]!);
            Assert.HasCount(4, await NativeAllCards(user, ct));
            await user.Resume(sample.First, ct);
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            Assert.AreEqual(0, (int?)(await CatalogStatus(user, ct))["openings"] ?? 0);
        }
        await lab.StopAsync(restart: false);
        Assert.AreEqual(mode == "on", Directory.Exists(channel));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        lab.CheckCatalogFiles();
    }
}
