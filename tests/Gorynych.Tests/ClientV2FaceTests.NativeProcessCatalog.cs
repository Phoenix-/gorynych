using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string CatalogMode = "catalog";

    [TestMethod, DoNotParallelize]
    [DataRow("omp")]
    [DataRow("missing-adapter")]
    public async Task NativeProcessCatalogRefusesAnUnavailableProviderBeforeSync(string missing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        // A complete, empty listing would tell a client to discard imported cards.
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () =>
        {
            await using var unexpected = await lab.ClientAsync(CatalogMode, true, ct, scope: missing);
        });
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        StringAssert.Contains(error.Message, missing);
        Assert.IsFalse(File.Exists(Path.Combine(sample.Home, "calls.jsonl")));
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
            Assert.IsNotEmpty((await DiscoveryList(user, null, ct))["sessions"]!.AsArray());
        await lab.StopAsync(restart: false);
    }

    sealed partial class ProcessLab
    {
        internal string? SecondAdapterHome { get; private set; }
        internal bool ListOnly { get; init; }

        internal void ConfigureCatalog(string? second = null, bool peers = false, string[]? allowed = null)
        {
            DataFolder.Claim(Data);
            SecondAdapterHome = second;
            if (second is not null) Assert.AreEqual("codex-acp", name);
            var adapters = second is not null ? new[] { name, "claude-acp" } : [name];
            var settings = new JsonObject
            {
                ["nativeSessions"] = true, ["hosts"] = "on", ["noPeers"] = !peers,
                ["upstreamAcpV2"] = true, ["agents"] = new JsonArray(),
                ["defaultAgent"] = name,
            };
            if (allowed is not null)
                settings["nativePeerRoots"] = new JsonArray(allowed.Select(root => (JsonNode)root).ToArray());
            foreach (var adapter in adapters)
            {
                settings["agents"]!.AsArray().Add(JsonValue.Create(adapter));
                settings[adapter == "codex-acp" ? "codexAcpExecutable" : "claudeAcpExecutable"] =
                    ListOnly ? entry ?? throw new InvalidOperationException() : ClaudeHeadlessTests.FakeClaude();
                if (!ListOnly) File.WriteAllText(Path.Combine(home, TestDirs.Exe(adapter.Split('-')[0])), "");
            }
            File.WriteAllText(Path.Combine(Data, "settings.json"), settings.ToJsonString());
        }

        internal void CheckCatalogFiles()
        {
            Assert.IsFalse(Directory.Exists(Path.Combine(Data, "journal")));
            Assert.IsFalse(Directory.Exists(Path.Combine(Data, "reports")));
            foreach (var item in new[] { "gorynych.db", "sessions.clean", "sessions.json", "mailbox.json" })
                Assert.IsFalse(File.Exists(Path.Combine(Data, item)), item);
            Assert.IsFalse(RememberedServiceOptions.Read(Data).Any(a => a.StartsWith("--native-test-", StringComparison.Ordinal)));
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogOpensBeyondThePilotInventory(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        var created = new List<string>();
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            // A restored tab can open before Zed asks for its first page.
            await user.Resume(sample.Outside, ct);
            await PilotWait(user, sample.Outside, "Outside reply 1", ct);
            Assert.AreEqual("input-2", await PilotSend(user, sample.Outside, ct));
            await PilotWait(user, sample.Outside, "Outside reply 2", ct);
            await lab.CheckHostAsync(user, 1, ct);
            for (var i = 0; i < NativeDiscovery.Limit + 3; i++)
                created.Add(await PilotNew(user, lab.Workspace, ct));
            var page = await DiscoveryList(user, null, ct);
            Assert.HasCount(created.Count + 4, page["sessions"]!.AsArray());
            Assert.AreEqual("input-1", await PilotSend(user, created[^1], ct));
            await PilotWait(user, created[^1], $"New sample {created.Count + 4} reply 1", ct);
            Assert.HasCount(2, lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: true);
        await lab.StartAsync(CatalogMode, ct);
        await using (var second = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await second.Resume(created[^1], ct);
            await PilotWait(second, created[^1], $"New sample {created.Count + 4} reply 1", ct);
            await lab.CheckHostAsync(second, 1, ct);
            Assert.AreEqual("input-2", await PilotSend(second, created[^1], ct));
            await PilotWait(second, created[^1], $"New sample {created.Count + 4} reply 2", ct);
        }
        await lab.StopAsync(restart: false);
        await lab.StartAsync(CatalogMode, ct);
        await using (var cold = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await cold.Resume(sample.Outside, ct);
            await cold.Resume(created[^1], ct);
            await PilotWait(cold, sample.Outside, "Outside reply 2", ct);
            await PilotWait(cold, created[^1], $"New sample {created.Count + 4} reply 2", ct);
            await lab.CheckHostAsync(cold, 2, ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(3, lab.Calls("session/prompt"));
        Assert.HasCount(created.Count, lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogReportsAllPagesAndValidatesColdOpen(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(sample.Second, ct);
            await PilotWait(user, sample.Second, sample.Answer(sample.Second), ct);
            Assert.HasCount(3, lab.Calls("session/list"));
            var first = await DiscoveryList(user, null, ct);
            Assert.AreEqual("", (string?)first["nextCursor"]);
            Assert.HasCount(2, first["sessions"]!.AsArray());
            var mid = await DiscoveryList(user, "", ct);
            Assert.AreEqual(PageTwo, (string?)mid["nextCursor"]);
            Assert.HasCount(1, mid["sessions"]!.AsArray());
            var last = await DiscoveryList(user, PageTwo, ct);
            Assert.IsNull(last["nextCursor"]);
            Assert.AreEqual(sample.Second, (string?)last["sessions"]![0]!["sessionId"]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume("not-listed", ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(user, "invalid", ct));
            Assert.HasCount(1, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: false);
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogListsAlongsideAnotherWindowCreating(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog();
        File.WriteAllText(Path.Combine(sample.Home, "hold-new"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var observer = await lab.ClientAsync(CatalogMode, true, ct))
        {
            var creation = PilotNew(user, lab.Workspace, ct);
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")), "entered creation").WaitAsync(ct);
            var listing = DiscoveryList(observer, null, ct);
            try
            {
                await Task.WhenAny(listing, Task.Delay(350, ct));
                Assert.IsFalse(listing.IsCompleted, "A pending creation must neither leak nor invalidate a list.");
                Assert.IsEmpty(lab.Calls("session/list"));
            }
            finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
            var created = await creation;
            var rows = (await listing)["sessions"]!.AsArray();
            Assert.IsTrue(rows.Count >= 4);
            Assert.IsTrue(rows.Any(s => (string?)s?["sessionId"] == sample.First));
            await LinkHarness.Until(() => observer.ListChanges.Any(r => (string?)r["sessionId"] == created),
                "publication after response", 10000).WaitAsync(ct);
            Assert.IsTrue((await DiscoveryList(observer, null, ct))["sessions"]!.AsArray()
                .Any(s => (string?)s?["sessionId"] == created));
            await observer.Resume(created, ct);
            Assert.HasCount(1, lab.Calls("session/new"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogNeverRedirectsCollidingIdsAcrossProviders()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var first = new PilotCase();
        var second = new PilotCase();
        await using var lab = first.Prepare("codex-acp");
        await using var other = second.Prepare("claude-acp");
        foreach (var file in new[] { "pilot.json", "pilot-events.jsonl" })
        {
            var path = Path.Combine(second.Home, file);
            File.WriteAllText(path, File.ReadAllText(path).Replace(second.Outside, first.Outside, StringComparison.Ordinal));
        }
        lab.ConfigureCatalog(second.Home);
        await lab.StartAsync(CatalogMode, ct);
        await using (var a = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var b = await lab.ClientAsync(CatalogMode, true, ct, scope: "claude-acp"))
        {
            await a.Resume(first.Outside, ct);
            await PilotWait(a, first.Outside, "Outside reply 1", ct);
            Assert.HasCount(4, (await DiscoveryList(b, null, ct))["sessions"]!.AsArray());
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => b.Resume(first.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(b, first.Outside, ct));
            Assert.IsEmpty(other.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
            // One ambiguous address must not hide another tab on that provider.
            await b.Resume(second.Second, ct);
            await PilotWait(b, second.Second, "Blue reply 1", ct);
            Assert.AreEqual("input-2", await PilotSend(a, first.Outside, ct));
            await PilotWait(a, first.Outside, "Outside reply 2", ct);
            Assert.IsFalse(b.Routed.Any(row => row.Address == first.Outside));
        }
        await lab.StopAsync(restart: false);
        Assert.IsEmpty(other.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogBootsFromTwoOrdinaryBridges()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var first = new PilotCase();
        var second = new PilotCase();
        await using var lab = first.Prepare("codex-acp");
        await using var other = second.Prepare("claude-acp");
        lab.ConfigureCatalog(second.Home);
        lab.ExpectBridgeLaunch();
        var clients = new[] { lab.ClientAsync(CatalogMode, true, ct),
            lab.ClientAsync(CatalogMode, true, ct, scope: "claude-acp") };
        Task<string> a, b;
        try
        {
            var users = await Task.WhenAll(clients);
            a = users[0].BridgeErrors!;
            b = users[1].BridgeErrors!;
            var results = await Task.WhenAll(users.Select(u =>
                u.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct)));
            Assert.AreEqual((int)results[0]!["processId"]!, (int)results[1]!["processId"]!);
            await Task.WhenAll(users[0].Resume(first.First, ct), users[1].Resume(second.Second, ct));
            var created = await Task.WhenAll(PilotNew(users[0], lab.Workspace, ct), PilotNew(users[1], other.Workspace, ct));
            Assert.AreNotEqual(created[0], created[1]);
            await lab.CheckHostAsync(users[0], 1, ct);
            await Task.WhenAll(PilotSend(users[0], created[0], ct), PilotSend(users[1], created[1], ct));
            await Task.WhenAll(PilotWait(users[0], created[0], "New sample 5 reply 1", ct),
                PilotWait(users[1], created[1], "New sample 5 reply 1", ct));
        }
        finally
        {
            foreach (var client in clients)
            {
                await ((Task)client).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (client.IsCompletedSuccessfully) await (await client).DisposeAsync();
            }
        }
        await lab.StopReattachedAsync();
        await CheckSingleLaunchAsync(lab, a, b, ct);
        foreach (var source in new[] { lab, other })
        {
            Assert.HasCount(1, source.Calls("initialize"));
            Assert.HasCount(1, source.Calls("session/new"));
            Assert.HasCount(1, source.Calls("session/prompt"));
            Assert.IsEmpty(source.Calls("session/cancel"));
        }
        lab.CheckCatalogFiles();
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogScopesBothEditorsOnOnePipe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var first = new PilotCase();
        var second = new PilotCase();
        await using var lab = first.Prepare("codex-acp");
        await using var other = second.Prepare("claude-acp");
        lab.ConfigureCatalog(second.Home);
        await lab.StartAsync(CatalogMode, ct);
        await using (var a = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var b = await lab.ClientAsync(CatalogMode, true, ct, scope: "claude-acp"))
        {
            var pages = await Task.WhenAll(DiscoveryList(a, null, ct), DiscoveryList(b, null, ct));
            foreach (var (page, home, agent) in new[] { (pages[0], lab, "codex-acp"), (pages[1], other, "claude-acp") })
            {
                var rows = page["sessions"]!.AsArray();
                Assert.HasCount(4, rows);
                Assert.IsTrue(rows.All(s => (string?)s?["cwd"] == home.Workspace &&
                    (string?)s?["_meta"]?[GorynychProtocol.MetaAgent] == agent));
                Assert.IsEmpty(home.Calls("session/resume"));
                Assert.IsEmpty(home.Calls("session/prompt"));
            }
            await Task.WhenAll(a.Resume(first.Outside, ct), b.Resume(second.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Resume(second.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => b.Resume(first.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(a, second.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(b, first.Outside, ct));
            var responses = await Task.WhenAll(PilotSend(a, first.Outside, ct), PilotSend(b, second.Outside, ct));
            CollectionAssert.AreEqual(new[] { "input-2", "input-2" }, responses);
            await Task.WhenAll(PilotWait(a, first.Outside, "Outside reply 2", ct),
                PilotWait(b, second.Outside, "Outside reply 2", ct));
            Assert.IsFalse(a.Routed.Any(row => row.Address == second.Outside));
            Assert.IsFalse(b.Routed.Any(row => row.Address == first.Outside));
            await lab.CheckHostAsync(a, 1, ct);
        }
        await lab.StopAsync(restart: false);
        foreach (var source in new[] { lab, other })
        {
            Assert.HasCount(1, source.Calls("session/resume"));
            Assert.HasCount(1, source.Calls("session/prompt"));
            Assert.IsEmpty(source.Calls("session/cancel"));
        }
        lab.CheckCatalogFiles();
    }
}
