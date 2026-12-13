using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// Service turns (opinions and reports) for a session that is not loaded in its agent, or whose
/// agent is not running (Claude): the service loads or starts it for the turn, and closes it
/// again after its last service turn, unless a client has it open by then
/// (docs/adapter-contract.md, "Service turns").
/// </summary>
[TestClass]
public sealed class WakeTests
{
    static readonly string Cwd = Path.GetTempPath();
    const string Resume = AcpMethods.Agent.SessionResume;
    const string Prompt = AcpMethods.Agent.SessionPrompt;
    const string Close = AcpMethods.Agent.SessionClose;
    const string Opinion = "_gorynych/opinion";
    const string Note = GorynychProtocol.MethodNote;

    static Conductor Conductor(params IAgentAdapter[] adapters) => new(new ConductorOptions
    {
        DataDirectory = TestDirs.New(),
        ServiceId = "t",
        PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        UnloadAfter = TimeSpan.Zero, CleanupQuietPeriod = TimeSpan.Zero, // at once, as --unload-after 0; DisconnectTests time the wait
    }, adapters);

    static async Task<string> NewPromptedAsync(TestClient client, string agent, string text)
    {
        var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = Cwd,
            McpServers = [],
            Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent },
        })).SessionId;
        await PromptAsync(client, id, text);
        return id;
    }

    static Task PromptAsync(TestClient client, string sessionId, string text) =>
        client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] });

    static Task CloseAsync(TestClient client, string sessionId) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId });

    static Task<JsonNode?> AskAsync(TestClient client, string token, string target) =>
        client.Rpc.SendRequestAsync("_gorynych/opinion",
            new JsonObject { ["sessionId"] = target, ["text"] = "Done?", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token } });

    /// <summary>
    /// A session one client made and prompted, then left: with <c>session/close</c>
    /// (<paramref name="close"/>) or by going away without it. Either way it is closed in its agent.
    /// </summary>
    static async Task<string> LeftSessionAsync(Conductor conductor, string agent, string text, bool close)
    {
        string id;
        await using (var owner = await TestClient.ConnectAsync(conductor, "owner"))
        {
            id = await NewPromptedAsync(owner, agent, text);
            if (close) await CloseAsync(owner, id);
        }
        await conductor.CleanupsIdleAsync();
        Assert.IsFalse(conductor.Agents[agent].IsLive(id), "closed in its agent once its client left");
        return id;
    }

    /// <summary>The calls for the session from <paramref name="first"/> on.</summary>
    static string[] CallsFrom(LifecycleAgent agent, string sessionId, string first)
    {
        var calls = agent.CallsFor(sessionId);
        return calls[Array.LastIndexOf(calls, first)..];
    }

    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"timed out waiting for {what}");
    }

    // ---------------------------------------------------------------- wake, then close again






    [TestMethod]
    public async Task Report_ToAParentThatIsNotLoadedOrNotRunning_WakesIt_AndClosesItAgain()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var claude = new LifecycleAgent("claude", canDelete: false) { HasChannel = true, Running = false };
        var holdChildren = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var conductor = Conductor(kimi.Adapter, claude.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var kimiParent = await NewPromptedAsync(zed, "kimi", "Coordinate the release");
        var claudeParent = await NewPromptedAsync(zed, "claude", "Plan the docs");
        // Every prompt but the parents' own is a child's first turn, held until both parents are
        // closed: a child's turn may begin before its spawn returns its ID.
        kimi.BeforePrompt = id => id != kimiParent ? holdChildren.Task : Task.CompletedTask;
        claude.BeforePrompt = id => id != claudeParent ? holdChildren.Task : Task.CompletedTask;
        var kimiChild = (string)(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject
        {
            ["agent"] = "claude", ["prompt"] = "Write the notes", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = kimi.Tokens[kimiParent] },
        }))!["sessionId"]!;
        var claudeChild = (string)(await zed.Rpc.SendRequestAsync(GorynychProtocol.MethodSpawn, new JsonObject
        {
            ["agent"] = "kimi", ["prompt"] = "Fix the flaky test", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = claude.Tokens[claudeParent] },
        }))!["sessionId"]!;
        await CloseAsync(zed, kimiParent);   // unloaded in Kimi
        await CloseAsync(zed, claudeParent); // Claude's process gone

        holdChildren.SetResult();
        await conductor.BackgroundTurnsIdleAsync();
        // Woken and closed again: the close before the wake does not count.
        static bool ClosedAgain(LifecycleAgent agent, string id) => agent.CallsFor(id) is var calls && calls.Contains(Resume) && calls.Last() == Close;
        await Until(() => ClosedAgain(kimi, kimiParent) && ClosedAgain(claude, claudeParent), "both parents woken and closed again");

        CollectionAssert.AreEqual(new[] { Resume, Prompt, Close }, CallsFrom(kimi, kimiParent, Resume));
        CollectionAssert.AreEqual(new[] { Resume, Prompt, Close }, CallsFrom(claude, claudeParent, Resume));
        foreach (var (parent, child, adapter) in new[] { (kimiParent, kimiChild, kimi), (claudeParent, claudeChild, claude) })
        {
            var report = conductor.ReportStorage.List(child).Items.Single(x => x.Identity.Child == child && x.Identity.Parent == parent);
            Assert.AreEqual("completed", report.Status); Assert.AreEqual("queued", report.Delivery?.Route);
            string[] parentPrompts; lock (adapter.Prompts) parentPrompts = adapter.Prompts.Where(p => p.SessionId == parent).Select(p => p.Text).ToArray();
            var delivery = parentPrompts.Single(p => p.Contains($"report_id {report.ReportId}", StringComparison.Ordinal));
            StringAssert.Contains(delivery, child); StringAssert.Contains(delivery, "read_report");
            Assert.AreEqual(2, parentPrompts.Length, "one user prompt and one durable report delivery");
        }
        Assert.AreEqual(0, claude.Notes.Count, "legacy HasChannel does not provide durable note receipts");
    }

    // ---------------------------------------------------------------- a real failure to start

}
