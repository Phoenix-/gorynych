using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // A partial copy cannot tell the editor that every archived card
    // became visible or authorize mail to a stopped session. A direct
    // tab on another root must still reach its original adapter.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessZedCopyDoesNotPublishDefaultsFromInterruptedFlags(string agent, bool damagedArchive)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(agent);
        lab.ConfigureCatalog(peers: true);

        string FileIn(string folder, string name) =>
            Path.Combine(Directory.CreateDirectory(Path.Combine(lab.Data, folder)).FullName, name);
        var archive = FileIn("native-archive", "archive.json");
        var holds = FileIn("Gorynych-native-coordination", "holds.json");
        var flags = new JsonObject
        {
            ["version"] = 1, ["roots"] = new JsonArray(new JsonArray(agent, sample.Second)),
        }.ToJsonString();
        var stopped = new JsonObject
        {
            ["version"] = 1, ["roots"] = new JsonArray(new JsonArray(agent, sample.Second, "parent")),
        }.ToJsonString();
        var chosen = damagedArchive ? archive : holds;
        var complete = damagedArchive ? flags : stopped;
        File.WriteAllText(archive, flags);
        File.WriteAllText(holds, stopped);
        File.WriteAllText(chosen, complete[..^1]);

        await lab.StartAsync(CatalogMode, ct);
        await using (var tab = await lab.ClientAsync(CatalogMode, true, ct, expectCatalogArchive: !damagedArchive))
        {
            var status = await CatalogStatus(tab, ct);
            Assert.AreEqual(!damagedArchive, (bool)status["archive"]!);
            Assert.AreEqual("unavailable", (string?)status["peers"]);
            if (damagedArchive)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeAllCards(tab, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(tab, null, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ArchiveNative(tab, sample.Second, false, ct));
            }
            else Assert.IsTrue(Hidden(await NativeAllCards(tab, ct), sample.Second));
            await tab.Resume(sample.First, ct);
            await PilotWait(tab, sample.First, "Amber reply 1", ct);
            Assert.AreEqual("", OpenServers(lab, sample.First).Single());
            Assert.AreEqual("input-2", await PilotSend(tab, sample.First, ct));
            await PilotWait(tab, sample.First, "Amber reply 2", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.AreEqual(complete[..^1], File.ReadAllText(chosen));
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(holds)!, "coordinator.db")));

        // Replace only the damaged fixture after the private service exits.
        File.WriteAllText(chosen, complete);
        await lab.StartAsync(CatalogMode, ct);
        await using (var tab = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await PeerStatus(tab, 0, ct, held: 1);
            Assert.IsTrue(Hidden(await NativeAllCards(tab, ct), sample.Second));
            await tab.Resume(sample.Second, ct);
            await PilotWait(tab, sample.Second, "Blue reply 1", ct);
            await PeerStatus(tab, 1, ct, held: 1);
            Assert.IsFalse(string.IsNullOrEmpty(OpenServers(lab, sample.Second).Single()));
        }
        await lab.StopAsync(restart: false);
        Assert.AreEqual(flags, File.ReadAllText(archive));
        Assert.AreEqual(stopped, File.ReadAllText(holds));
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("_session/steering"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckCatalogFiles();
    }
}
