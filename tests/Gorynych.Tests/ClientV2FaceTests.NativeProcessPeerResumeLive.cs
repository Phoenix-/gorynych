using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPilotPeersSteerAfterResume(string sender) => RunSteeringPairAsync(sender, existing: true);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPilotPeersSteerOnOneHost(string agent) =>
        RunSteeringPairAsync(agent, existing: true, shared: true);

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPilotPeersResumeLive()
    {
        var sender = Environment.GetEnvironmentVariable("GORYNYCH_LIVE_RESUMED_PAIR");
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") == "1" && sender == "codex-pair" &&
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is { Length: > 0 } shared)
        {
            await RunSteeringPairAsync("codex-acp", codex: shared, existing: true, shared: true);
            return;
        }
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || sender is not ("codex-acp" or "claude-acp") ||
            Environment.GetEnvironmentVariable("GORYNYCH_CLAUDE_PROCESSING_ENTRY") is not { Length: > 0 } claude ||
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is not { Length: > 0 } codex)
        {
            Assert.Inconclusive("Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_RESUMED_PAIR and the corresponding v2 entries.");
            return;
        }
        await RunSteeringPairAsync(sender, claude, codex, existing: true);
    }

    sealed record EarlierTurn(string Root, string Input, string Text);

    // A real run always creates a private conversation, with no tool server.
    // Close its host before allowing this root into the writer selection of
    // a *different* service. No caller-supplied native session can enter here.
    static async Task<EarlierTurn> EarlierPeerTurnAsync(PilotCase fixture, string agent, string? entry, CancellationToken ct)
    {
        if (entry is null) return new(fixture.First, "input-1", "same question");
        var home = TestDirs.New();
        var workspace = Directory.CreateDirectory(Path.Combine(fixture.Home, "workspace")).FullName;
        await using var seed = new ProcessLab(agent, home, "", NativeProcessTrace(home, entry, ""), cwd: workspace);
        await seed.StartAsync(PilotMode, ct);
        var text = "Private transport test. Say only READY. Do not use any tools, files or commands.";
        string root, input;
        await using (var user = await seed.ClientAsync(PilotMode, false, ct, requests: false))
        {
            var create = new JsonObject { ["cwd"] = workspace, ["mcpServers"] = new JsonArray() };
            if (agent == "claude-acp")
                create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
            var result = await user.Rpc.SendRequestAsync("session/new", create, ct);
            root = (string)result!["sessionId"]!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(root));
            await seed.CheckHostAsync(user, 1, ct);
            input = await PilotSend(user, root, ct, text);
            await user.WaitForTurn(ct);
            var end = user.Rows.Last(TurnEnd);
            Assert.AreEqual("end_turn", (string?)end["stopReason"]);
            Assert.IsTrue(end["background"] is JsonArray { Count: 0 });
            var prior = NativeMessages(user.Rows, trim: false);
            Assert.AreEqual(("user_message", input, text), prior.Single(m => m.Kind == "user_message"));
            Assert.IsTrue(prior.Any(m => m.Kind == "agent_message" && m.Text.Trim() == "READY"));
        }
        await seed.StopAsync(false);
        seed.CheckDisk(input, text);
        Assert.HasCount(1, seed.Calls("session/new"));
        Assert.HasCount(1, seed.Calls("session/prompt"));
        Assert.IsEmpty(seed.Calls("session/resume"));
        Assert.IsEmpty(seed.Calls("session/cancel"));
        Assert.IsEmpty(seed.Calls(GorynychProtocol.MethodSteering));
        Console.WriteLine($"earlier {agent} home={home} root={root} input={input}");
        return new(root, input, text);
    }

    static async Task OpenPeerRootAsync(ProcessLab lab, EarlierTurn prior, ProcessReader editor,
        NativePeerCoordinator.Creator owner, CancellationToken ct)
    {
        Assert.IsFalse(owner.Active);
        await editor.Resume(prior.Root, ct);
        var state = editor.Rows.Last(r => (string?)r["sessionUpdate"] == "state_update");
        Assert.AreEqual("idle", (string?)state["state"]);
        Assert.IsTrue(state["background"] is JsonArray { Count: 0 });
        Assert.AreEqual(("user_message", prior.Input, prior.Text),
            NativeMessages(editor.Rows, trim: false).Single(m => m.Kind == "user_message"));
        CollectionAssert.AreEqual(new[] { "" }, OpenServers(lab, prior.Root));
        await owner.ResumeAsync(prior.Root, ct);
        Assert.IsTrue(owner.Active);
        CollectionAssert.AreEqual(new[] { "", owner.Server }, OpenServers(lab, prior.Root));
        Assert.IsEmpty(lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
    }

    static async Task DetachPeerRootAsync(ProcessLab lab, EarlierTurn prior, ProcessReader reader,
        NativePeerCoordinator.Creator owner, CancellationToken ct)
    {
        await DiscoveryClose(reader, prior.Root, ct);
        await LinkHarness.Until(() => !owner.Active, "expired MCP connection").WaitAsync(ct);
        await using var fresh = await lab.ClientAsync(PilotMode, false, ct, requests: false);
        await fresh.Resume(prior.Root, ct);
        CollectionAssert.AreEqual(new[] { "", owner.Server, "" }, OpenServers(lab, prior.Root));
        var users = NativeMessages(fresh.Rows, trim: false).Where(m => m.Kind == "user_message").ToArray();
        Assert.HasCount(3, users);
        Assert.AreEqual(("user_message", prior.Input, prior.Text), users[0]);
    }
}
