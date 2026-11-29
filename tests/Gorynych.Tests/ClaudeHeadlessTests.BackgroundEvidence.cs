using System.Diagnostics;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Adapters.Claude;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClaudeHeadlessTests
{
    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task HostedFakeClaudePublishesComparableBackgroundEvidence()
    {
        var dir = TestDirs.New(); var adapter = new ClaudeAdapter(Options(dir, fetchCatalog: false));
        var hosts = new InProcessHosts(_ => adapter); var service = hosts.Conductor(dir, adapter); hosts.Service = service;
        var client = await TestClient.ConnectAsync(service); string? sid = null;
        try
        {
            sid = await NewAsync(client, dir);
            await PromptAsync(client, sid, "background snapshot probe").WaitAsync(TimeSpan.FromSeconds(20));
            var id = sid;
            var feed = service.Feed(id);
            var route = service.Agents["claude"].RouteOf(id)!;
            await LinkHarness.Until(() => feed.BackgroundEvidenceFor(route)?.Items.Contains("fake-background") == true,
                "actual FakeClaude background task").WaitAsync(TimeSpan.FromSeconds(20));
            var first = feed.BackgroundEvidenceFor(route)!;
            File.WriteAllText(Path.Combine(dir, "release-background"), "release");
            await LinkHarness.Until(() => feed.BackgroundEvidenceFor(route) is { } next && next.Revision > first.Revision && next.Items.Length == 0,
                "actual FakeClaude background disappearance").WaitAsync(TimeSpan.FromSeconds(20));
            var later = feed.BackgroundEvidenceFor(route)!;
            Assert.AreEqual(first.Stream, later.Stream); Assert.AreEqual(first.HostId, later.HostId);
        }
        finally
        {
            File.WriteAllText(Path.Combine(dir, "release-background"), "release");
            if (sid is not null)
                await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sid }).WaitAsync(TimeSpan.FromSeconds(20));
            await client.DisposeAsync(); await service.DisposeAsync(); hosts.BreakAll();
        }
    }
}
