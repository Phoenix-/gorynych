using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static JsonObject BusyChild() => FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[{"type":"subagent","sessionId":"nested-worker"}]}""");
    static JsonObject ChildMirror() => FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":{"state":"running","background":[]}}""");
    static JsonObject DeclareWorker() => FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","title":"Worker"}""");

    [TestMethod]
    public async Task NativeContinuationJoinRequiresAnActualChildMirror()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var original = a.Rows.Count;
        await lab.Emit(DeclareWorker());
        await lab.Emit(BusyChild());
        await LinkHarness.Until(() => a.Rpc.IsClosed || a.Rows.Count >= original + 2, "live list").WaitAsync(ct);
        Assert.IsFalse(a.Rpc.IsClosed);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(b, ct));
        Assert.IsEmpty(b.RoutedRows);
        await lab.Active(1, ct);

        await lab.Emit(ChildMirror());
        await LinkHarness.Until(() => a.Rows.Count >= original + 3, "live mirror").WaitAsync(ct);
        await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        var snapshot = b.RoutedRows.ToArray();
        int marker = Array.FindIndex(snapshot, r => r.SessionId == Session && (string?)r.Update["sessionUpdate"] == "replay_complete");
        int mirror = Array.FindIndex(snapshot, r => r.SessionId == Session && JsonNode.DeepEquals(r.Update, ChildMirror()));
        int state = Array.FindIndex(snapshot, r => r.SessionId == Session && JsonNode.DeepEquals(r.Update, BusyChild()));
        Assert.IsTrue(marker >= 0 && marker < mirror && mirror < state);
        Assert.IsTrue(JsonNode.DeepEquals(a.Rows.ElementAt(original + 1), BusyChild()));
        Assert.IsTrue(JsonNode.DeepEquals(a.Rows.ElementAt(original + 2), ChildMirror()));
        Assert.AreEqual(1, lab.Resumes);
        await lab.State("running"); // Moving work to the foreground does not end it.
        await lab.State("idle");
        await LinkHarness.Until(() => b.Rows.Count >= snapshot.Length + 2, "foreground").WaitAsync(ct);
        Assert.IsFalse(b.RoutedRows.Any(r => r.SessionId == WorkerId && (string?)r.Update["sessionUpdate"] == "state_update"));
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("running")]
    [DataRow("history")]
    [DataRow("cleared")]
    [DataRow("late")]
    public async Task NativeContinuationIdleOpeningNeedsCurrentChildState(string state)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var known = state is "running" or "unknown";
        var idle = BusyChild();
        idle["state"] = "idle";
        var mirror = ChildMirror();
        mirror["state"]!["state"] = known ? state : "unknown";
        var frames = new List<byte[]>
        {
            RecordingFrame(Session, state == "history" ? mirror : DeclareWorker()),
            RecordingFrame(WorkerId, new() { ["sessionUpdate"] = "replay_complete" }),
            RecordingFrame(Session, new() { ["sessionUpdate"] = "replay_complete" }),
        };
        if (state is not ("history" or "late")) frames.Add(RecordingFrame(Session, mirror));
        if (state == "cleared") frames.Add(RecordingFrame(Session,
            FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":null}""")));
        frames.Add(RecordingFrame(Session, idle));
        if (state == "late") frames.Add(RecordingFrame(Session, mirror));
        var (service, adapter, journal) = RecordedService("codex-acp", Session, frames.ToArray());
        await using var release = service;
        await using var first = await ConnectAsync(service, 2, ct);
        if (!known)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(first, ct));
            Assert.IsEmpty(first.RoutedRows);
            Assert.IsFalse(service.Feed(Session).HasBackgroundWork);
        }
        else
        {
            await FollowLab.Open(first, ct);
            await using var joined = await ConnectAsync(service, 2, ct);
            await FollowLab.Open(joined, ct);
            await ActiveReaders(service, "codex-acp", Session, 2, ct);
            Assert.IsTrue(service.Feed(Session).HasBackgroundWork);
            foreach (var reader in new[] { first, joined })
            {
                var rows = reader.RoutedRows.ToArray();
                Assert.AreEqual(2, rows.Count(r => (string?)r.Update["sessionUpdate"] == "replay_complete"));
                Assert.IsTrue(JsonNode.DeepEquals(rows[^2].Update, mirror));
                Assert.IsTrue(JsonNode.DeepEquals(rows[^1].Update, idle));
            }
        }
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
        Assert.IsFalse(File.Exists(journal));
    }

    [TestMethod]
    public async Task NativeContinuationDisconnectDuringOpeningRetainsTheBackgroundUntilCleared()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var listed = BusyChild();
        listed["state"] = "idle";
        var (service, adapter, journal) = RecordedService("codex-acp", Session,
        [
            RecordingFrame(Session, DeclareWorker()),
            RecordingFrame(Session, new() { ["sessionUpdate"] = "replay_complete" }),
            RecordingFrame(WorkerId, new() { ["sessionUpdate"] = "replay_complete" }),
            RecordingFrame(Session, ChildMirror()),
            RecordingFrame(Session, listed),
        ]);
        await using var release = service;
        var wire = new Wire(service, "interrupted native replay");
        await using var first = await ConnectAsync(service, 2, ct, wire: wire);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains("replay_complete") && paused.TrySetResult()) await resume.Task.WaitAsync(ct);
        });
        var open = FollowLab.Open(first, ct);
        var feed = service.Feed(Session);
        try
        {
            await paused.Task.WaitAsync(ct);
            Assert.IsTrue(feed.HasBackgroundWork);
            Assert.IsEmpty(feed.Clients());
            wire.Break();
        }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsExactlyAsync<IOException>(() => open.WaitAsync(ct));
        await LinkHarness.Until(() => feed.UsersOutsideBackground == 0, "disconnected reader released").WaitAsync(ct);
        Assert.IsTrue(feed.HasBackgroundWork);
        await SendRecordedUpdate(adapter, Session, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
        await LinkHarness.Until(() => feed.Users == 0, "received empty list after interrupted replay").WaitAsync(ct);
        Assert.IsFalse(feed.HasBackgroundWork);
        Assert.IsEmpty(feed.Clients());
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
        Assert.IsFalse(File.Exists(journal));
    }

    [TestMethod]
    public void NativeContinuationLosingAChildMirrorDoesNotClearItsBackground()
    {
        var transcript = new NativeTranscript(Session, follow: true, work: true);
        void Project(JsonObject row) => transcript.Project(new NativeSessionUpdate(Session, null, row));
        Project(new() { ["sessionUpdate"] = "replay_complete" });
        Project(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
        transcript.ValidateOpening();
        var mirror = ChildMirror();
        mirror["state"]!["background"]!.AsArray().Add(new JsonObject { ["type"] = "_custom/task" });
        Project(mirror);
        Assert.IsTrue(transcript.HasBackground);
        Assert.ThrowsExactly<JsonRpcException>(() =>
            Project(FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":null}""")));
        Assert.IsTrue(transcript.HasBackground);
    }

    [TestMethod]
    [DataRow("rejoin")]
    [DataRow("close")]
    [DataRow("clear")]
    [DataRow("gap")]
    [DataRow("revoke")]
    public async Task NativeContinuationForegroundIdleDoesNotEndAnUnknownChild(string next)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        var listed = BusyChild();
        listed["state"] = "idle";
        listed["stopReason"] = "end_turn";
        var unknown = FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":[]}""");
        var mirror = ChildMirror();
        mirror["state"]!["state"] = "unknown";
        await using (var a = await lab.Connect(ct))
        await using (var b = await lab.Connect(ct))
        {
            await FollowLab.Open(a, ct);
            await lab.Active(1, ct);
            await lab.State("running");
            await lab.Emit(DeclareWorker());
            await lab.Emit(unknown, WorkerId);
            await lab.Emit(mirror);
            await lab.Emit(listed);
            await LinkHarness.Until(() => a.Rpc.IsClosed || a.Rows.Any(r => JsonNode.DeepEquals(r, listed)),
                "live foreground idle").WaitAsync(ct);
            Assert.IsFalse(a.Rpc.IsClosed);
            await FollowLab.Open(b, ct);
            await lab.Active(2, ct);
            foreach (var reader in new[] { a, b })
            {
                var rows = reader.RoutedRows.ToArray();
                var child = Array.FindIndex(rows, r => r.SessionId == WorkerId && JsonNode.DeepEquals(r.Update, unknown));
                var current = Array.FindIndex(rows, r => r.SessionId == Session && JsonNode.DeepEquals(r.Update, mirror));
                Assert.IsTrue(child >= 0 && current >= 0 && current < rows.Length - 1);
                Assert.IsTrue(JsonNode.DeepEquals(rows.Last().Update, listed));
            }
            Assert.IsTrue(lab.Feed.HasBackgroundWork);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Close(b, ct));
            await lab.Active(2, ct);
        }

        await lab.Active(0, ct);
        Assert.IsTrue(lab.Feed.HasBackgroundWork);
        Assert.AreEqual(1, lab.Feed.Users);
        Assert.AreEqual(0, lab.Feed.UsersOutsideBackground);
        var route = lab.Route;
        switch (next)
        {
            case "close":
            case "rejoin":
                await using (var c = await lab.Connect(ct))
                {
                    await FollowLab.Open(c, ct);
                    await lab.Active(1, ct);
                    Assert.IsTrue(JsonNode.DeepEquals(c.Rows.Last(), listed));
                    if (next == "close")
                    {
                        await FollowLab.Close(c, ct);
                        Assert.IsNull(lab.Host.RouteOf(Session));
                        Assert.IsFalse(c.Rpc.IsClosed);
                        break;
                    }
                    await lab.State("idle");
                    await LinkHarness.Until(() => !lab.Feed.HasBackgroundWork &&
                        c.Rows.Last()["background"] is JsonArray { Count: 0 }, "owner cleared the list").WaitAsync(ct);
                }
                break;
            case "clear":
                await lab.State("idle");
                await LinkHarness.Until(() => !lab.Feed.HasBackgroundWork, "clear without clients").WaitAsync(ct);
                break;
            case "gap":
                lab.Ingress.Forget(Session);
                await using (var reader = await lab.Connect(ct))
                {
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(reader, ct));
                    Assert.IsEmpty(reader.Rows);
                    Assert.IsTrue(lab.Feed.HasBackgroundWork);
                }
                goto case "revoke";
            case "revoke":
                lab.Host.MarkClosed(Session, route.Rpc);
                break;
        }
        await LinkHarness.Until(() => lab.Feed.Users == 0, "native route no longer pinned").WaitAsync(ct);
        Assert.IsFalse(lab.Feed.HasBackgroundWork);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeContinuationListDuringReplayStaysLiveAfterTheReply()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        var wire = new Wire(lab.Service, "reader at replay marker");
        await using var b = await lab.Connect(ct, wire);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new ConcurrentQueue<string>();
        wire.AfterWriteToLink(async line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var frame = JsonNode.Parse(line)!;
            if (frame["result"] is not null) delivered.Enqueue("reply");
            if (frame["params"]?["update"] is not JsonObject row) return;
            if (JsonNode.DeepEquals(row, BusyChild())) delivered.Enqueue("list");
            if (JsonNode.DeepEquals(row, ChildMirror())) delivered.Enqueue("mirror");
            if ((string?)row["sessionUpdate"] == "replay_complete" && paused.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        var open = FollowLab.Open(b, ct);
        try
        {
            await paused.Task.WaitAsync(ct);
            await lab.Emit(DeclareWorker());
            await lab.Emit(BusyChild());
            await LinkHarness.Until(() => a.Rows.Any(r => JsonNode.DeepEquals(r, BusyChild())), "live background").WaitAsync(ct);
        }
        finally { release.TrySetResult(); }
        await open.WaitAsync(ct);
        await lab.Active(2, ct);
        await lab.Emit(ChildMirror());
        await LinkHarness.Until(() => delivered.Contains("mirror"), "mirror after reply").WaitAsync(ct);
        CollectionAssert.AreEqual(new[] { "reply", "list", "mirror" }, delivered.ToArray());
        Assert.AreEqual(1, b.RoutedRows.Count(r => r.SessionId == WorkerId && (string?)r.Update["sessionUpdate"] == "replay_complete"));
        await lab.State("idle");
    }

    [TestMethod]
    [DataRow("terminal")]
    [DataRow("tool_call")]
    public async Task NativeContinuationJoinDoesNotReviveFinishedWork(string type)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        await using var c = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var original = a.Rows.Count;
        var field = type == "terminal" ? "terminalId" : "toolCallId";
        var declaration = new JsonObject { ["sessionUpdate"] = type + "_update", [field] = "one" };
        if (type == "tool_call") declaration["status"] = "in_progress";
        var end = new JsonObject { ["sessionUpdate"] = type + "_update", [field] = "one" };
        if (type == "terminal") end["exitStatus"] = new JsonObject { ["exitCode"] = 0 };
        else end["status"] = "completed";
        var list = new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = "running",
            ["background"] = new JsonArray(new JsonObject { ["type"] = type, [field] = "one" }),
        };
        await lab.Emit(declaration);
        await lab.Emit(list);
        await LinkHarness.Until(() => a.Rows.Count >= original + 2, "listed work").WaitAsync(ct);
        await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        Assert.IsTrue(JsonNode.DeepEquals(b.Rows.Last(), list));
        await lab.Emit(end);
        await LinkHarness.Until(() => b.Rows.Any(r => JsonNode.DeepEquals(r, end)), "terminal result").WaitAsync(ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(c, ct));
        Assert.IsEmpty(c.Rows);
        await lab.State("idle");
        await LinkHarness.Until(() => a.Rows.Count >= original + 4, "empty background").WaitAsync(ct);
        await FollowLab.Open(c, ct);
        await lab.Active(3, ct);
        Assert.IsTrue(c.Rows.Last()["background"] is JsonArray { Count: 0 });
        Assert.AreEqual(1, c.Rows.Count(r => JsonNode.DeepEquals(r, end)));
        Assert.AreEqual(1, lab.Resumes);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("unannounced")]
    [DataRow("duplicate")]
    [DataRow("wrong-kind")]
    [DataRow("idle-opaque")]
    [DataRow("idle-unannounced")]
    [DataRow("idle-mixed-unknown-terminal")]
    [DataRow("missing")]
    [DataRow("null")]
    [DataRow("no-mirror")]
    public void NativeContinuationRejectsUnprovenBackground(string fault)
    {
        var transcript = new NativeTranscript(Session, follow: true, work: true);
        void Project(JsonObject row) => transcript.Project(new NativeSessionUpdate(Session, null, row));
        Project(new() { ["sessionUpdate"] = "replay_complete" });
        var list = BusyChild();
        if (fault == "no-mirror") Project(DeclareWorker());
        else
        {
            Project(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
            transcript.ValidateOpening();
            if (fault != "unannounced") Project(ChildMirror());
        }
        switch (fault)
        {
            case "duplicate": list["background"]!.AsArray().Add(list["background"]![0]!.DeepClone()); break;
            case "wrong-kind": list["background"]![0] = new JsonObject { ["type"] = "terminal", ["terminalId"] = WorkerId }; break;
            case "idle-opaque":
                list["state"] = "idle";
                list["background"]![0] = new JsonObject { ["type"] = "_custom/task" };
                break;
            case "idle-unannounced":
                list["state"] = "idle";
                list["background"]![0]!["sessionId"] = "other-child";
                break;
            case "idle-mixed-unknown-terminal":
                list["state"] = "idle";
                Project(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"other-shell"}"""));
                list["background"]!.AsArray().Add(new JsonObject { ["type"] = "terminal", ["terminalId"] = "shell" });
                break;
            case "missing": Project(BusyChild()); list.Remove("background"); break;
            case "null": Project(BusyChild()); list["background"] = null; break;
        }
        Assert.ThrowsExactly<JsonRpcException>(() => Project(list));
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeContinuationReturnsToAReplayedChildWithoutRevivingItsIdleMirror(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name);
        var idle = FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"nested-worker","state":{"state":"idle","background":[]}}""");
        lab.History = async () =>
        {
            await lab.Emit(DeclareWorker());
            await lab.Emit(FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"prior","content":[{"type":"session","sessionId":"nested-worker"}],"status":"completed"}"""));
            await lab.Emit(FollowRow("""{"sessionUpdate":"agent_message","messageId":"then","content":[{"type":"text","text":"old"}]}"""), WorkerId);
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "replay_complete" }, WorkerId);
            await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""), WorkerId);
        };
        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        await lab.Emit(idle);
        await LinkHarness.Until(() => a.Rows.Any(r => JsonNode.DeepEquals(r, idle)), "old idle mirror").WaitAsync(ct);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "input", "continue");
            await lab.Emit(BusyChild());
            return new JsonObject { ["messageId"] = "input" };
        };
        var accepted = await a.Rpc.SendRequestAsync("session/prompt", Prompt("continue"), ct);
        Assert.AreEqual("input", (string?)accepted?["messageId"]);
        await LinkHarness.Until(() => a.Rows.Any(r => JsonNode.DeepEquals(r, BusyChild())), "child active again").WaitAsync(ct);
        // An old mirror of a quiet child cannot describe the listed work.
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(b, ct));
        Assert.IsEmpty(b.Rows);
        await lab.Emit(ChildMirror());
        await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}"""), WorkerId);
        await lab.Emit(FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"now","content":{"type":"text","text":"new"}}"""), WorkerId);
        await LinkHarness.Until(() => a.Rows.Any(r => (string?)r["messageId"] == "now"), "returning child").WaitAsync(ct);
        await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""), WorkerId);
        await lab.Emit(idle.DeepClone().AsObject());
        await lab.State("idle");
        foreach (var reader in new[] { a, b })
        {
            await LinkHarness.Until(() => reader.RoutedRows.Any(r => r.SessionId == Session &&
                (string?)r.Update["stopReason"] == "end_turn"), "root terminal").WaitAsync(ct);
            var child = reader.RoutedRows.Where(r => r.SessionId == WorkerId).Select(r => r.Update).ToArray();
            Assert.AreEqual(1, child.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            CollectionAssert.AreEqual(new[] { "old", "new" }, NativeMessages(child).Select(m => m.Text).ToArray());
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["toolCallId"] == "prior"));
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["messageId"] == "input"));
        }
        Assert.AreEqual(1, lab.Resumes);
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }
}
