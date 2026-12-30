using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Codex can expose the previous unload on the next resume. The two
    // traces differ only in which side of the response the snapshot lands.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true, true)]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("claude-acp", false, true)]
    public async Task NativeProcessPilotChecksTheSnapshotAtTheReopenReply(string name, bool onTime, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        string Frame(JsonObject row) => new JsonObject { ["sessionId"] = root, ["update"] = row }.ToJsonString();
        var wire = Path.Combine(home, "wire-1.jsonl");
        const string answer = """{"reply":true}""";
        // Use both a streamed prefix and a small shared opening.
        var text = name == "codex-acp" ? "old reply" + new string('x', NativeIngress.PageBytes) : "old reply";
        var history = Frame(new()
        {
            ["sessionUpdate"] = "agent_message", ["messageId"] = "saved",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        });
        var marker = Frame(new() { ["sessionUpdate"] = "replay_complete" });
        var quiet = Frame(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
        File.WriteAllLines(wire, [history, marker, quiet, answer]);
        await using var lab = new ProcessLab(name, home, root) { Recording = wire, PilotWriters = [root] };
        await lab.StartAsync(PilotMode, ct);
        await using (var first = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            await first.Resume(root, ct);
            await lab.CheckHostAsync(first, 1, ct);
            await DiscoveryClose(first, root, ct);
        }
        Assert.HasCount(1, lab.Calls("session/close"));
        File.WriteAllLines(wire, [history, marker,
            Frame(FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":null}""")),
            Frame(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"codex":{"threadStatus":{"type":"notLoaded"}}}}""")),
            Frame(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":null}""")),
            Frame(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"codex":{"threadStatus":{"type":"idle"}}}}""")),
            onTime ? quiet : answer, onTime ? answer : quiet]);
        await using (var back = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            if (onTime)
            {
                await back.Resume(root, ct);
                await lab.CheckHostAsync(back, 1, ct);
                Assert.IsTrue(back.Routed.All(row => row.Address == root));
                Assert.AreEqual(("agent_message", "saved", text), NativeMessages(back.Rows).Single());
                Assert.AreEqual(1, back.Rows.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
                var states = back.Rows.Where(row => (string?)row["sessionUpdate"] == "state_update").ToArray();
                CollectionAssert.AreEqual(new[] { "unknown", "idle", "idle" }, states.Select(r => (string)r["state"]!).ToArray());
                Assert.IsNull(states[1]["background"]);
                Assert.IsTrue(states[2]["background"] is JsonArray { Count: 0 });
                Assert.IsEmpty(lab.Calls("session/prompt"));
                var id = await PilotSend(back, root, ct);
                await PilotWait(back, root, "reply-" + id, ct);
                await back.WaitForTurn(ct);
            }
            else
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => back.Resume(root, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(back, root, ct));
            }
        }
        await lab.StopAsync(false);
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(onTime ? 1 : 0, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk("old reply", PilotText);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotReopenedEditorNeedsFreshIdleForPeers(string name, bool quiet)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        var root = sample.First;
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        await using var lab = sample.Prepare(name);
        lab.PeerPins = [offer.Pin(name, root)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        await lab.StartAsync(PilotMode, ct);
        await using (var first = await lab.ClientAsync(PilotMode, true, ct))
        {
            await first.Resume(root, ct);
            await lab.CheckHostAsync(first, 1, ct);
            await DiscoveryClose(first, root, ct);
        }
        Assert.HasCount(1, lab.Calls("session/close"));
        var events = File.ReadLines(Path.Combine(sample.Home, "pilot-events.jsonl"))
            .Select(line => JsonNode.Parse(line)!).Where(e => (string?)e["sessionId"] == root)
            .Select(e => e["update"]!.ToJsonString()).ToList();
        if (!quiet) events.Add("""{"sessionUpdate":"terminal_update","terminalId":"log"}""");
        events.Add("""{"sessionUpdate":"replay_complete"}""");
        events.Add("""{"sessionUpdate":"state_update","state":"unknown","background":null}""");
        events.Add("""{"sessionUpdate":"state_update","state":"idle","background":null}""");
        events.Add(quiet ? """{"sessionUpdate":"state_update","state":"idle","background":[]}"""
            : """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"log"}]}""");
        File.WriteAllLines(Path.Combine(sample.Home, "peer-opening.jsonl"), events);

        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(root, ct);
        await lab.CheckHostAsync(editor, 1, ct);
        var displayed = editor.Rows.Last(r => (string?)r["sessionUpdate"] == "state_update");
        Assert.AreEqual("idle", (string?)displayed["state"]);
        Assert.HasCount(quiet ? 0 : 1, displayed["background"]!.AsArray());
        await using var owner = await lab.ClientAsync(PilotMode, false, ct);
        if (quiet)
        {
            await Bind(owner, root, offer, ct);
            CollectionAssert.AreEqual(new[] { "", "", offer.Server }, OpenServers(lab, root));
            await LinkHarness.Until(() => editor.Rows.Count(r => (string?)r["state"] == "idle") == 4,
                "confirmed reset after reopen").WaitAsync(ct);
            CollectionAssert.AreEqual(NativeMessages(editor.Rows), NativeMessages(owner.Rows));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => owner.Rpc.SendRequestAsync("session/resume",
                offer.Resume(root, PeerExecutable()), ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(owner, root, ct));
            CollectionAssert.AreEqual(new[] { "", "" }, OpenServers(lab, root));
        }
        Assert.HasCount(2, NativeMessages(editor.Rows));
        Assert.AreEqual(1, editor.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await lab.StopAsync(false);
        lab.CheckDisk(offer.Token);
    }

    // Only the ordinary reopening can complete with a background hold.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NativeStreamingRestoresABackgroundHoldAfterInitialUnknown(bool peerReset)
    {
        var transcript = new NativeTranscript(Session, follow: true, work: true, streaming: true);
        transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "terminal_update", ["terminalId"] = "log" })
            { History = true });
        transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "replay_complete" }));
        var lost = FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":null}""");
        transcript.Project(new(Session, null, lost) { PeerReset = peerReset });
        transcript.Project(new(Session, null, FollowRow("""{"sessionUpdate":"state_update","state":"idle"}""")));
        transcript.Project(new(Session, null, FollowRow("""
            {"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"log"}]}
            """)));
        Assert.IsTrue(transcript.HasBackground);
        Assert.IsFalse(transcript.ExplicitIdle);
        Assert.AreEqual(peerReset, transcript.AwaitingQuiet);
        if (peerReset)
        {
            Assert.IsFalse(transcript.CanSnapshot);
            Assert.ThrowsExactly<JsonRpcException>(transcript.ValidateOpening);
            return;
        }
        transcript.ValidateOpening();
        Assert.IsTrue(transcript.CanSnapshot);
        Assert.ThrowsExactly<JsonRpcException>(() => transcript.Project(new(Session, null, lost)));
        Assert.IsTrue(transcript.HasBackground);
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("idle")]
    [DataRow("running")]
    [DataRow("other-session")]
    public void NativeStreamingUnconfirmedResumeNeedsARootSnapshot(string missing)
    {
        var transcript = new NativeTranscript(Session, follow: true, work: true, streaming: true);
        if (missing == "other-session")
        {
            transcript.Project(new(Session, null, DeclareWorker()) { History = true });
            transcript.Project(new(WorkerId, Session, new() { ["sessionUpdate"] = "replay_complete" }));
        }
        transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "replay_complete" }));
        transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "state_update", ["state"] = "unknown" }));
        if (missing == "other-session")
            transcript.Project(new(WorkerId, Session, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")));
        if (missing is "idle" or "running")
            transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "state_update", ["state"] = missing }));
        Assert.ThrowsExactly<JsonRpcException>(transcript.ValidateOpening);
    }

    [TestMethod]
    [DataRow("created")]
    [DataRow("ordinary")]
    [DataRow("before-marker")]
    [DataRow("active")]
    [DataRow("already-running")]
    [DataRow("malformed")]
    [DataRow("listed")]
    [DataRow("terminal")]
    [DataRow("error")]
    [DataRow("pending-running")]
    [DataRow("interval")]
    public void NativeStreamingUnknownCannotReplaceAnEstablishedOwner(string scenario)
    {
        var transcript = new NativeTranscript(Session, follow: true, created: scenario == "created", work: true,
            streaming: scenario != "ordinary");
        if (scenario is not ("created" or "before-marker"))
            transcript.Project(new(Session, null, new() { ["sessionUpdate"] = "replay_complete" }));
        if (scenario is "active" or "already-running")
        {
            transcript.Project(new(Session, null, FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""")));
            if (scenario == "active") transcript.ValidateOpening();
        }
        var state = FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":null}""");
        if (scenario == "pending-running")
        {
            transcript.Project(new(Session, null, state));
            transcript.Project(new(Session, null, FollowRow("""{"sessionUpdate":"state_update","state":"running"}""")));
        }
        if (scenario == "terminal") state["stopReason"] = "end_turn";
        if (scenario == "error") state["error"] = new JsonObject();
        if (scenario == "malformed") state["background"] = "idle";
        if (scenario == "listed") state["background"] = new JsonArray(new JsonObject { ["type"] = "_test/work" });
        Assert.ThrowsExactly<JsonRpcException>(() => transcript.Project(new NativeSessionUpdate(Session, null, state)
            { ForegroundInterval = scenario == "interval" ? Guid.NewGuid() : null }));
    }
}
