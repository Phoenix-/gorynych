using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Match the sizes and page boundaries of a two-provider rehearsal,
    // with freshly generated identities and no editor or harness input.
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessZedCopyProjectsBothCatalogsWithoutOpeningAnyRoot()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        const string codex = "codex-acp", claude = "claude-acp";
        var first = new DiscoveryCase();
        var second = new DiscoveryCase();
        await using var lab = first.Prepare(codex);
        await using var other = second.Prepare(claude);
        lab.ConfigureCatalog(second.Home, peers: true);
        var flags = new JsonArray();

        static string Cursor(int page) => page == 1 ? "" : $"page/{page}?+%2F=";

        string[] Inventory(DiscoveryCase sample, string agent, int count, int width, int hidden, int absent)
        {
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString()).ToArray();
            foreach (var id in ids.Take(hidden)) flags.Add(new JsonArray(agent, id));
            for (int i = 0; i < absent; ++i) flags.Add(new JsonArray(agent, Guid.NewGuid().ToString()));
            using var pages = File.CreateText(Path.Combine(sample.Home, "pages.jsonl"));
            int page = 0;
            foreach (var batch in ids.Chunk(width))
            {
                var sessions = new JsonArray();
                foreach (var id in batch)
                    sessions.Add(new JsonObject { ["sessionId"] = id, ["title"] = "Same title", ["cwd"] = sample.Cwd });
                var response = new JsonObject { ["sessions"] = sessions };
                if (++page * width < count) response["nextCursor"] = Cursor(page);
                pages.WriteLine(response.ToJsonString());
            }
            return ids;
        }

        var left = Inventory(first, codex, 596, 25, 323, 27);
        var right = Inventory(second, claude, 228, 228, 96, 13);
        Assert.HasCount(459, flags);
        var directory = Directory.CreateDirectory(Path.Combine(lab.Data, "native-archive")).FullName;
        var path = Path.Combine(directory, "archive.json");
        var json = new JsonObject { ["version"] = 1, ["roots"] = flags }.ToJsonString();
        File.WriteAllText(path, json);

        async Task Walk(ProcessReader client, string[] ids, int width, int hidden, bool include)
        {
            string? cursor = null;
            int page = 0, index = 0;
            foreach (var batch in ids.Chunk(width))
            {
                var request = new JsonObject();
                if (include) request["_meta"] = new JsonObject { [GorynychProtocol.MetaIncludeArchived] = true };
                if (cursor is not null) request["cursor"] = cursor;
                var response = await client.Rpc.SendRequestAsync("session/list", request, ct);
                var rows = response!["sessions"]!.AsArray();
                int seen = 0;
                foreach (var id in batch)
                {
                    bool archived = index++ < hidden;
                    if (!include && archived) continue;
                    var row = rows[seen++]!;
                    Assert.AreEqual(id, (string?)row["sessionId"]);
                    Assert.AreEqual(archived, (bool?)row["_meta"]?[GorynychProtocol.MetaArchived]);
                }
                Assert.HasCount(seen, rows);
                cursor = (string?)response["nextCursor"];
                // Filtering can leave consecutive pages empty. Keep the
                // exact opaque cursor, including the first empty string.
                Assert.AreEqual(++page * width < ids.Length ? Cursor(page) : null, cursor);
            }
        }

        lab.ExpectBridgeLaunch();
        await using (var x = await lab.ClientAsync(CatalogMode, true, ct, scope: codex))
        await using (var y = await lab.ClientAsync(CatalogMode, true, ct, scope: claude))
        {
            foreach (var include in new[] { true, false })
                await Task.WhenAll(Walk(x, left, 25, 323, include), Walk(y, right, 228, 96, include));
            var status = await CatalogStatus(x, ct);
            Assert.AreEqual("on", (string?)status["peers"]);
            Assert.AreEqual(0, (int)status["openings"]!);
        }
        await lab.StopReattachedAsync();
        Assert.AreEqual(json, File.ReadAllText(path));
        Assert.HasCount(48, lab.Calls("session/list"));
        Assert.HasCount(2, other.Calls("session/list"));
        foreach (var source in new[] { lab, other })
            foreach (var method in new[] { "session/resume", "session/new", "session/prompt", "_session/steering", "session/cancel" })
                Assert.IsEmpty(source.Calls(method), method);
        lab.CheckCatalogFiles();
    }
}
