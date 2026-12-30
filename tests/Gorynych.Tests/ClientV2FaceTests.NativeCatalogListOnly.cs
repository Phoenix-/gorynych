using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Opt in separately from all model tests. Never resume a root, execute a
    // prompt or log a directory entry. The optional comparison contains only
    // SHA-256 values of UTF-8 session IDs, sorted for an offline comparison.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CATALOG_CODEX_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CATALOG_CLAUDE_ENTRY")]
    public async Task NativeCatalogListOnly(string agent, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_CATALOG_LIST_ONLY") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive("Requires an explicit ACP adapter entry for catalog listing only.");
            return;
        }
        Assert.IsTrue(Path.IsPathFullyQualified(entry) && File.Exists(entry));
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        var home = TestDirs.New();
        var marker = "list-only-" + Guid.NewGuid().ToString("N");
        await using var lab = new ProcessLab(agent, home, marker, NativeProcessTrace(home, entry, marker))
            { ListOnly = true };
        lab.ConfigureCatalog();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        int pages = 0, repeated = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            string? cursor = null;
            do
            {
                var page = await DiscoveryList(user, cursor, ct);
                ++pages;
                foreach (var row in page["sessions"]!.AsArray())
                {
                    Assert.AreEqual(agent, (string?)row?["_meta"]?[GorynychProtocol.MetaAgent]);
                    Assert.IsTrue(Path.IsPathFullyQualified((string)row!["cwd"]!));
                    var id = (string)row["sessionId"]!;
                    if (!ids.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))))) repeated++;
                }
                cursor = (string?)page["nextCursor"];
                if (cursor is not null) Assert.IsTrue(cursors.Add(cursor), "The native cursor repeated.");
            } while (cursor is not null);
            Console.WriteLine($"CATALOG {agent} pages={pages} distinct={ids.Count} repeated={repeated} ms={clock.ElapsedMilliseconds}");
            await lab.CheckHostAsync(user, 1, ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(pages, lab.Calls("session/list"));
        foreach (var method in new[] { "session/new", "session/resume", "session/load", "session/prompt", "session/cancel", GorynychProtocol.MethodSteering })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckCatalogFiles();
        if (Environment.GetEnvironmentVariable("GORYNYCH_CATALOG_AUDIT_DIRECTORY") is { Length: > 0 } target)
        {
            Assert.IsTrue(Path.IsPathFullyQualified(target));
            using var output = new StreamWriter(new FileStream(Path.Combine(target, agent + ".sha256"), FileMode.CreateNew));
            foreach (var digest in ids.Order(StringComparer.Ordinal)) output.WriteLine(digest);
        }
    }
}
