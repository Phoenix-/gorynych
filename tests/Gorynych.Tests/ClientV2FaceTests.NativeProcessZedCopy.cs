using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Match the editor's two ordinary providers on a fresh endpoint. Only
    // synthetic IDs enter the fake agents. An imported flag is not an address.
    [TestMethod, DoNotParallelize]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeProcessZedCopyStartsBothProvidersWithAnExistingArchive(bool codexFirst)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        const string codex = "codex-acp", claude = "claude-acp";
        var first = new PilotCase();
        var second = new PilotCase();
        await using var lab = first.Prepare(codex);
        await using var other = second.Prepare(claude);
        lab.ConfigureCatalog(second.Home);
        var directory = Directory.CreateDirectory(Path.Combine(lab.Data, "native-archive")).FullName;
        var absent = Guid.NewGuid().ToString();
        var rows = new JsonArray(new JsonArray(codex, first.First), new JsonArray(claude, second.Second),
            new JsonArray(codex, absent), new JsonArray(claude, first.Watch));
        File.WriteAllText(Path.Combine(directory, "archive.json"),
            new JsonObject { ["version"] = 1, ["roots"] = rows }.ToJsonString());

        for (int pass = 0; pass < 2; pass++)
        {
            lab.ExpectBridgeLaunch();
            var left = (pass == 0) == codexFirst ? codex : claude;
            var right = left == codex ? claude : codex;
            await using (var a = await lab.ClientAsync(CatalogMode, true, ct, scope: left))
            await using (var b = await lab.ClientAsync(CatalogMode, true, ct, scope: right))
            {
                var x = left == codex ? a : b;
                var y = left == codex ? b : a;
                var status = await Task.WhenAll(new[] { x, y }.Select(reader =>
                    reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct)));
                Assert.AreEqual((int)status[0]!["processId"]!, (int)status[1]!["processId"]!);
                var pages = await Task.WhenAll(NativeAllCards(x, ct), NativeAllCards(y, ct));
                foreach (var page in pages)
                {
                    Assert.HasCount(4, page);
                    Assert.IsFalse(page.Any(row => (string?)row!["sessionId"] == absent));
                    Assert.IsTrue(page.All(row => row!["_meta"]![GorynychProtocol.MetaArchived] is JsonValue));
                }
                Assert.AreEqual(pass == 0, Hidden(pages[0], first.First));
                Assert.AreEqual(pass == 1, Hidden(pages[1], second.First));
                Assert.IsFalse(Hidden(pages[0], first.Watch));
                Assert.IsTrue(Hidden(pages[1], second.Second));
                if (pass == 0)
                {
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ArchiveNative(x, absent, false, ct));
                    await Task.WhenAll(ArchiveNative(x, first.First, false, ct), ArchiveNative(y, second.First, true, ct));
                }
            }
            await lab.StopReattachedAsync();
            var overlay = new NativeArchiveOverlay(directory);
            Assert.IsTrue(overlay.IsArchived(codex, absent));
            Assert.IsTrue(overlay.IsArchived(claude, first.Watch));
            Assert.IsFalse(overlay.IsArchived(codex, first.First));
            Assert.IsTrue(overlay.IsArchived(claude, second.First));
        }
        foreach (var source in new[] { lab, other })
        {
            Assert.IsEmpty(source.Calls("session/resume"));
            Assert.IsEmpty(source.Calls("session/new"));
            Assert.IsEmpty(source.Calls("session/prompt"));
            Assert.IsEmpty(source.Calls("session/cancel"));
        }
        lab.CheckCatalogFiles();
    }
}
