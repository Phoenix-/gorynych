using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static Task<JsonNode?> ChangeSetting(ProcessReader client, string root, string id, JsonNode value, CancellationToken ct) =>
        client.Rpc.SendRequestAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = root, ["configId"] = id, ["value"] = value,
            ["type"] = value.AsValue().TryGetValue<bool>(out _) ? "boolean" : "id",
        }, ct);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessCatalogSettingsReachBothReaders(string name, bool create)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: false);
        File.WriteAllText(Path.Combine(sample.Home, "settings-enabled"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using var editor = await lab.ClientAsync(CatalogMode, true, ct);
        await using var other = await lab.ClientAsync(CatalogMode, true, ct);
        var root = sample.First;
        if (create)
        {
            var result = await editor.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            root = (string)result!["sessionId"]!;
        }
        else await editor.Resume(root, ct);
        await ChangeSetting(editor, root, "reasoning_effort", "high", ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ChangeSetting(other, root, "model", "wrong", ct));
        var joined = await other.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        Assert.AreEqual("high", (string?)joined!["configOptions"]![0]!["currentValue"]);
        var before = lab.Calls("session/resume").Count();
        foreach (var (id, value) in new (string, JsonNode)[] { ("model", "selected"), ("fast", true), ("mode", "agent") })
        {
            var response = await ChangeSetting(editor, root, id, value, ct);
            var expected = response!["configOptions"]!;
            Assert.AreEqual(id, (string?)expected[0]!["configId"]);
            Assert.IsTrue(JsonNode.DeepEquals(value, expected[0]!["currentValue"]));
            await LinkHarness.Until(() => other.Routed.Any(x => x.Address == root &&
                (string?)x.Update["sessionUpdate"] == "config_option_update" &&
                JsonNode.DeepEquals(x.Update["configOptions"], expected)), "settings on the second reader").WaitAsync(ct);
        }
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ChangeSetting(editor, root, "model", "refused", ct));
        Assert.AreEqual(-32602, error.Code);
        Assert.HasCount(5, lab.Calls("session/set_config_option"));
        Assert.HasCount(before, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "agent-full-access")]
    [DataRow("claude-acp", "bypassPermissions")]
    public async Task NativeProcessCatalogSettingsGuardPeerInput(string name, string elevated)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true);
        File.WriteAllText(Path.Combine(sample.Home, "settings-enabled"), "");
        await using var observer = new PairObserver(sample.Home);
        await lab.StartAsync(CatalogMode, ct);
        await using var sender = await lab.ClientAsync(CatalogMode, true, ct);
        await using var recipient = await lab.ClientAsync(CatalogMode, true, ct);
        int permissions = 0;
        sender.Rpc.RequestHandler = (req, _) =>
        {
            Assert.AreEqual("session/request_permission", req.Method);
            Interlocked.Increment(ref permissions);
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "decline" },
            });
        };
        await sender.Resume(sample.First, ct);
        await recipient.Resume(sample.Second, ct);
        await PeerStatus(sender, 2, ct);
        await using var tools = PairTools((await observer.Servers.WaitAsync(ct))[sample.First]);
        await tools.InitializeAsync(ct);
        await ChangeSetting(recipient, sample.Second, "mode", elevated, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ChangeSetting(recipient, sample.Second, "mode", "refused", ct));
        await tools.CallAsync(false, sample.Second, "requires approval", false, ct);
        await PeerStatus(sender, 2, ct, rejected: 1);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        await ChangeSetting(recipient, sample.Second, "mode", "normal", ct);
        await tools.CallAsync(false, sample.Second, "ordinary input", false, ct);
        await PilotWait(recipient, sample.Second, "Blue reply 2", ct);
        Assert.AreEqual(1, permissions);
        Assert.HasCount(1, lab.Calls("session/prompt"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogSettingsRenameStoredAndOpen(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: false);
        File.WriteAllText(Path.Combine(sample.Home, "settings-enabled"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using var user = await lab.ClientAsync(CatalogMode, true, ct);
        Task<JsonNode?> Rename(string title) => user.Rpc.SendRequestAsync("session/set_title",
            new JsonObject { ["sessionId"] = sample.First, ["title"] = title }, ct);
        Assert.AreEqual("Cold", (string?)(await Rename(" Cold "))!["title"]);
        Assert.IsEmpty(lab.Calls("session/resume"));
        await user.Resume(sample.First, ct);
        Assert.AreEqual("New", (string?)(await Rename(" New "))!["title"]);
        await LinkHarness.Until(() => user.Routed.Any(x => x.Address == sample.First &&
            (string?)x.Update["title"] == "New"), "confirmed title").WaitAsync(ct);
        Assert.HasCount(2, lab.Calls("session/set_title"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
    }
}
