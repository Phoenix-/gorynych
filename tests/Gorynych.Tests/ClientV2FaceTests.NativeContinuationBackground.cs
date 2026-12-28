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
    [DataRow("idle")]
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
            case "idle": list["state"] = "idle"; break;
            case "missing": Project(BusyChild()); list.Remove("background"); break;
            case "null": Project(BusyChild()); list["background"] = null; break;
        }
        Assert.ThrowsExactly<JsonRpcException>(() => Project(list));
    }
}
