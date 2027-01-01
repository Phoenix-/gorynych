using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static Task<JsonNode?> ArchiveNative(ProcessReader user, string root, bool archived, CancellationToken ct,
        JsonObject? meta = null) =>
        user.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject
        {
            ["sessionId"] = root, ["archived"] = archived, ["_meta"] = meta,
        }, ct);

    static async Task<JsonArray> NativeAllCards(ProcessReader user, CancellationToken ct, string? cursor = null)
    {
        var result = await user.Rpc.SendRequestAsync("session/list", new JsonObject
        {
            ["cursor"] = cursor, ["_meta"] = new JsonObject { [GorynychProtocol.MetaIncludeArchived] = true },
        }, ct);
        return result!["sessions"]!.AsArray();
    }

    static bool Hidden(JsonArray page, string id) => (bool)page.Single(row =>
        (string?)row?["sessionId"] == id)!["_meta"]![GorynychProtocol.MetaArchived]!;

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogKeepsArchiveAcrossPagesAndRestart(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await ArchiveNative(user, sample.First, true, ct);
            await ArchiveNative(user, sample.Outside, true, ct);
            await ArchiveNative(user, sample.Outside, true, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ArchiveNative(user, "missing", true, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ArchiveNative(user, sample.Second, true, ct,
                new JsonObject { [GorynychProtocol.MetaPeerToken] = "forged" }));
            var page = await DiscoveryList(user, null, ct);
            Assert.AreEqual("", (string?)page["nextCursor"]);
            Assert.IsEmpty(page["sessions"]!.AsArray());
            Assert.IsTrue(Hidden(await NativeAllCards(user, ct), sample.First));
            Assert.IsTrue(Hidden(await NativeAllCards(user, ct, ""), sample.Outside));
            Assert.IsFalse(Hidden(await NativeAllCards(user, ct, PageTwo), sample.Second));
            Assert.IsEmpty(lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: false);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            Assert.IsTrue(Hidden(await NativeAllCards(user, ct), sample.First));
            await user.Resume(sample.First, ct);
            await ArchiveNative(user, sample.First, false, ct);
            await LinkHarness.Until(() => user.ListChanges.Any(item => (string?)item["sessionId"] == sample.First &&
                (string?)item["change"] == "updated") && user.Rows.Any(row => (string?)row["sessionUpdate"] == "session_info_update" &&
                (bool?)row["_meta"]?[GorynychProtocol.MetaArchived] == false), "visible card and live flag").WaitAsync(ct);
            Assert.IsFalse(Hidden(await NativeAllCards(user, ct), sample.First));
            Assert.IsTrue(Hidden(await NativeAllCards(user, ct), sample.Outside));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogRestoresArchiveOnlyOnConfirmedInput(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var other = await lab.ClientAsync(CatalogMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await other.Resume(sample.First, ct);
            await ArchiveNative(user, sample.First, true, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.First, ct, "   "));
            Assert.IsTrue(Hidden(await NativeAllCards(other, ct), sample.First));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            Assert.IsFalse(Hidden(await NativeAllCards(other, ct), sample.First));
            foreach (var reader in new[] { user, other })
            {
                await PilotWait(reader, sample.First, "Amber reply 2", ct);
                await LinkHarness.Until(() => reader.Rows.Any(row =>
                    (bool?)row["_meta"]?[GorynychProtocol.MetaArchived] == false), "restored flag").WaitAsync(ct);
                CollectionAssert.AreEqual(new[] { true, false }, reader.Rows.Select(row =>
                    (bool?)row["_meta"]?[GorynychProtocol.MetaArchived]).OfType<bool>().ToArray());
            }
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        lab.CheckCatalogFiles();
    }
}
