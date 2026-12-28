using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static (string Target, JsonObject Row)[] NativeChildTurn() =>
    [
        (Session, FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","title":"Worker","state":{"state":"running","background":[]}}""")),
        (Session, FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"ref","content":[{"type":"session","sessionId":"nested-worker"}]}""")),
        (Session, FollowRow("""{"sessionUpdate":"session_message","messageId":"out","senderSessionId":"v2-face-session","recipientSessionId":"nested-worker","content":[]}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"session_message","messageId":"in","senderSessionId":"v2-face-session","recipientSessionId":"nested-worker","content":[]}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-helper","title":"Helper"}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"ref","content":[{"type":"session","sessionId":"nested-helper"}]}""")),
        (HelperId, FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"grandchild"}}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"child"}}""")),
        (HelperId, FollowRow("""{"sessionUpdate":"state_update","state":"unknown"}""")),
        (WorkerId, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")),
        (Session, FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":{"state":"idle","background":[]}}""")),
        (Session, FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"ref","status":"completed"}""")),
        (Session, FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"root"}}""")),
    ];

    [TestMethod]
    [DataRow("codex-acp", "live")]
    [DataRow("claude-acp", "live")]
    [DataRow("codex-acp", "during")]
    [DataRow("claude-acp", "during")]
    [DataRow("codex-acp", "after")]
    [DataRow("claude-acp", "after")]
    public async Task NativeContinuationNewChildBelongsToEachReadersOwnReplay(string name, string join)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name);
        lab.History = () => lab.Message("user_message", "old", "original");
        await using var a = await lab.Connect(ct);
        var wire = new Wire(lab.Service, "joining reader");
        await using var b = await lab.Connect(ct, wire);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonNode?>? joining = null;
        if (join == "live")
        {
            await FollowLab.Open(b, ct);
            await lab.Active(2, ct);
        }
        else if (join == "during")
        {
            wire.AfterWriteToLink(async line =>
            {
                if (line.Contains("replay_complete") && paused.TrySetResult()) await resume.Task.WaitAsync(ct);
            });
            joining = FollowLab.Open(b, ct);
        }
        var original = a.RoutedRows.Count;
        var source = NativeChildTurn();
        try
        {
            if (joining is not null) await paused.Task.WaitAsync(ct);
            lab.Answer = async (_, _) =>
            {
                await lab.State("running");
                await lab.Message("user_message", "native", "start work");
                return new JsonObject { ["messageId"] = "native" };
            };
            var accepted = await a.Rpc.SendRequestAsync("session/prompt", Prompt("start work"), ct);
            Assert.AreEqual("native", (string?)accepted?["messageId"]);
            foreach (var (target, row) in source) await lab.Emit(row, target);
            await lab.State("idle");
            await LinkHarness.Until(() => a.Rpc.IsClosed || a.RoutedRows.Count >= original + source.Length + 3,
                "new child arrived on the active stream").WaitAsync(ct);
            Assert.IsFalse(a.Rpc.IsClosed, "The live declaration invalidated the parent's subscription.");
            var live = a.RoutedRows.Skip(original + 2).ToArray();
            Assert.HasCount(source.Length + 1, live);
            for (int i = 0; i < source.Length; i++)
                Assert.IsTrue(source[i].Target == live[i].SessionId && JsonNode.DeepEquals(source[i].Row, live[i].Update),
                    $"Live child update {i} was duplicated or changed.");
        }
        finally { resume.TrySetResult(); }
        if (joining is not null) await joining.WaitAsync(ct);
        if (join == "after") await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        await LinkHarness.Until(() => b.Rows.Any(r => (string?)r["stopReason"] == "end_turn"), "reader caught up").WaitAsync(ct);
        var rows = b.RoutedRows.ToArray();
        foreach (var (child, parent, text) in new[] { (WorkerId, Session, "child"), (HelperId, WorkerId, "grandchild") })
        {
            var declared = Array.FindIndex(rows, r => r.SessionId == parent && (string?)r.Update["sessionUpdate"] == "subagent_update" &&
                (string?)r.Update["sessionId"] == child);
            int first = Array.FindIndex(rows, r => r.SessionId == child);
            Assert.IsTrue(declared >= 0 && declared < first);
            var markers = rows.Select((r, i) => (r, i)).Where(x => x.r.SessionId == child &&
                (string?)x.r.Update["sessionUpdate"] == "replay_complete").Select(x => x.i).ToArray();
            Assert.HasCount(join == "live" ? 0 : 1, markers);
            var chunk = Array.FindIndex(rows, r => r.SessionId == child && (string?)r.Update["sessionUpdate"] == "agent_message_chunk");
            Assert.AreEqual(text, (string?)rows[chunk].Update["content"]?["text"]);
            if (join == "during") Assert.IsTrue(markers.Single() == first && first < chunk);
            if (join == "after")
            {
                Assert.IsFalse(rows[declared].Update.ContainsKey("state"));
                Assert.IsTrue(chunk < markers.Single());
                Assert.IsTrue(rows[chunk - 1].SessionId == child && rows[chunk - 1].Update["content"] is JsonArray { Count: 0 });
                Assert.IsFalse(rows.Take(markers.Single()).Any(r => r.SessionId == child && (string?)r.Update["sessionUpdate"] == "state_update"));
            }
            Assert.IsNull(lab.Service.Store.Get(child));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Rpc.SendRequestAsync("session/prompt", Prompt("child", child), ct));
        }
        Assert.AreEqual(1, rows.Count(r => (string?)r.Update["messageId"] == "in" && r.SessionId == WorkerId));
        Assert.AreEqual(1, rows.Count(r => (string?)r.Update["messageId"] == "out" && r.SessionId == Session));
        Assert.AreEqual(1, rows.Count(r => r.SessionId == Session && (string?)r.Update["sessionUpdate"] == "replay_complete"));
        Assert.AreEqual("idle", (string?)rows.Last(r => r.SessionId == Session &&
            (string?)r.Update["sessionId"] == WorkerId).Update["state"]?["state"]);
        Assert.AreEqual(1, lab.Resumes);
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeContinuationChildBeforeReplyStillRequiresItsOwnMarker(bool marked)
    {
        static byte[] Marker(string session) => RecordingFrame(session, new() { ["sessionUpdate"] = "replay_complete" });
        var frames = new List<byte[]>
        {
            Marker(Session),
            RecordingFrame(Session, FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":{"state":"idle","background":[]}}""")),
            RecordingFrame(WorkerId, FollowRow("""{"sessionUpdate":"agent_message","messageId":"prior","content":[]}""")),
        };
        if (marked) frames.Add(Marker(WorkerId));
        frames.Add(RecordingFrame(Session, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")));
        var (service, _, _) = RecordedService("codex-acp", Session, frames.ToArray());
        await using var release = service;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var first = await ConnectAsync(service, 2, ct);
        if (!marked)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(first, ct));
            Assert.IsEmpty(first.RoutedRows);
            Assert.IsEmpty(service.Feed(Session).Clients());
            return;
        }

        await FollowLab.Open(first, ct);
        Assert.HasCount(frames.Count, first.RoutedRows);
        await using var second = await ConnectAsync(service, 2, ct);
        await FollowLab.Open(second, ct);
        var rows = second.RoutedRows.ToArray();
        Assert.AreEqual(WorkerId, (string?)rows[0].Update["sessionId"]);
        Assert.IsFalse(rows[0].Update.ContainsKey("state"));
        Assert.AreEqual(WorkerId, rows[1].SessionId);
        Assert.AreEqual("prior", (string?)rows[1].Update["messageId"]);
        Assert.AreEqual(1, rows.Count(r => (string?)r.Update["messageId"] == "prior"));
        foreach (var id in new[] { Session, WorkerId })
            Assert.AreEqual(1, rows.Count(r => r.SessionId == id && (string?)r.Update["sessionUpdate"] == "replay_complete"));
        int rootEnd = Array.FindIndex(rows, r => r.SessionId == Session && (string?)r.Update["sessionUpdate"] == "replay_complete");
        Assert.IsTrue(Array.FindIndex(rows, r => (string?)r.Update["sessionId"] == WorkerId &&
            (string?)r.Update["state"]?["state"] == "idle") > rootEnd);
    }

    [TestMethod]
    public void NativeContinuationReplySeparatesNewLiveChildrenFromHistory()
    {
        var session = new UpstreamV2Session();
        _ = session.BeginReplay(follow: true);
        session.ObserveBoundary(new JsonObject { ["sessionUpdate"] = "replay_complete" });
        Assert.IsTrue(session.ReplayingChildren);
        session.NativeReplayAnswered();
        Assert.IsTrue(session.Reopening);
        Assert.IsFalse(session.ReplayingChildren);
        session.EndReplay();
        Assert.IsFalse(session.ReplayingChildren);
        _ = session.BeginReplay(follow: true);
        Assert.IsTrue(session.ReplayingChildren);
        session.EndReplay(accepted: false);
    }
}
