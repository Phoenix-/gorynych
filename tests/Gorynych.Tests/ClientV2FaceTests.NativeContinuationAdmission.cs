using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("prepared")]
    [DataRow("writing")]
    public async Task NativeContinuationJoinCannotOvertakeTheCreatorsResponse(string phase)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Hold()
        {
            pending.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
        await using var lab = new NativeSessionLab(answering: _ => phase == "prepared" ? Hold() : Task.CompletedTask);
        var wire = new Wire(lab.Service, "creating reader");
        await using var creator = await lab.Connect(ct, wire);
        await using var other = await lab.Connect(ct);
        if (phase == "writing")
            wire.AfterWriteToLink(line => line.Contains("\"result\"") && line.Contains(Session) ? Hold() : Task.CompletedTask);
        var opening = lab.Create(creator, ct);
        try
        {
            await pending.Task.WaitAsync(ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(other, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => other.Rpc.SendRequestAsync("session/prompt", Prompt("early"), ct));
            Assert.IsEmpty(other.Rows);
            Assert.IsEmpty(lab.Feed.Clients());
            Assert.IsEmpty(lab.Calls);
            Assert.AreEqual(0, lab.Resumes);
        }
        finally { release.TrySetResult(); }
        await opening;
        await lab.Active(1, ct);
        await FollowLab.Open(other, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(0, lab.Resumes);
        Assert.AreEqual(1, lab.New);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(true, "forget")]
    [DataRow(false, "forget")]
    [DataRow(true, "eviction")]
    [DataRow(false, "eviction")]
    [DataRow(true, "reopen")]
    [DataRow(false, "reopen")]
    [DataRow(true, "retained")]
    [DataRow(false, "retained")]
    [DataRow(true, "other")]
    [DataRow(false, "other")]
    public async Task NativeContinuationRechecksTheRangeAfterTheHostReply(bool resumed, string change)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(ring: 8, existing: resumed ? "codex-acp" : null);
        await using var a = await lab.Connect(ct);
        if (resumed) await FollowLab.Open(a, ct);
        else await lab.Create(a, ct);
        await lab.Active(1, ct);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "confirmed", "work");
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "confirmed" };
        };
        int crossed = 0;
        void Move()
        {
            if (Interlocked.Exchange(ref crossed, 1) != 0) return;
            switch (change)
            {
                case "forget": lab.Ingress.Forget(Session); break;
                case "reopen": lab.Ingress.BeginReplay(Session)(); break;
                case "eviction":
                    for (int i = 0; i < 9; i++) lab.Ingress.Append(new("elsewhere", null, new()));
                    break;
                case "other": lab.Ingress.Forget("elsewhere"); break;
                case "retained": lab.Ingress.Append(new(Session, null, new() { ["sessionUpdate"] = "usage_update" })); break;
            }
        }

        // For resume, change the stream after the last good page was
        // sampled. For creation, wait even longer, until the service sends
        // its prompt to the host. Delay only the notification of the gap.
        wire.HoldBackFromService(line =>
        {
            if (!line.Contains(NativeHostRead.Key)) return false;
            if (resumed && line.Contains("\"through\"") && line.Contains("\"gap\":false")) Move();
            return line.Contains("\"changed\"");
        });
        wire.HoldBackFromLink(line =>
        {
            if (!resumed && line.Contains("\"session/prompt\"")) Move();
            return false;
        });
        try
        {
            var input = a.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            if (change is "retained" or "other")
            {
                Assert.AreEqual("confirmed", (string?)(await input)?["messageId"]);
                Assert.AreEqual(1, lab.Calls.Count);
                Assert.IsTrue(JsonNode.DeepEquals(Prompt("work"), lab.Calls.Single()));
            }
            else
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => input);
                Assert.IsEmpty(lab.Calls);
                Assert.IsFalse(a.Rows.Any(row => (string?)row["messageId"] == "confirmed"));
            }
            Assert.AreEqual(1, Volatile.Read(ref crossed));
        }
        finally { await lab.Hosts.LetGoAsync(); }
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("false")]
    [DataRow("string")]
    public async Task NativeContinuationOldHostKeepsItsReaderWithoutAuthorizingInput(string flag)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        var sampled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"through\"") && sampled.TrySetResult(line));
        try
        {
            var pending = a.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            var message = JsonNode.Parse(await sampled.Task.WaitAsync(ct))!;
            var page = message["result"]!["_meta"]![NativeHostRead.Key]!.AsObject();
            Assert.IsTrue(page.Remove("guardPrompt"));
            if (flag == "false") page["guardPrompt"] = false;
            if (flag == "string") page["guardPrompt"] = "true";
            await wire.LinkEnd.Output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => pending);
            Assert.IsEmpty(lab.Calls);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await lab.Message("agent_message", "later", "still readable");
        await LinkHarness.Until(() => a.Rows.Any(row => (string?)row["messageId"] == "later"),
            "ordinary updates after refused prompt").WaitAsync(ct);
        await lab.Active(1, ct);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public void NativeContinuationGuardRequiresAnExactPrivateCursor()
    {
        var cursor = new NativeIngress.Cursor(Guid.NewGuid(), Session, 37);
        JsonObject Guard() => new() { [NativeHostRead.Key] = NativeHostRead.PromptCursor(cursor) };
        var valid = Guard();
        Assert.AreEqual(cursor, NativeHostRead.TakePromptCursor(valid, Session));
        Assert.IsEmpty(valid);
        Assert.IsNull(NativeHostRead.TakePromptCursor(new(), Session));
        foreach (var corrupt in new Action<JsonObject>[]
        {
            meta => meta[NativeHostRead.Key] = null,
            meta => meta[NativeHostRead.Key]!["root"] = WorkerId,
            meta => meta[NativeHostRead.Key]!["connection"] = Guid.Empty.ToString("D"),
            meta => meta[NativeHostRead.Key]!["position"] = -1L,
            meta => meta[NativeHostRead.Key]!["position"] = "37",
            meta => meta[NativeHostRead.Key]!["extra"] = true,
        })
        {
            var meta = Guard();
            corrupt(meta);
            Assert.ThrowsExactly<JsonRpcException>(() => NativeHostRead.TakePromptCursor(meta, Session));
            Assert.IsEmpty(meta);
        }
    }

    [TestMethod]
    public async Task NativeContinuationGuardDoesNotAdvanceOrConsumeAWakeup()
    {
        var ingress = new NativeIngress(3, 4096);
        var cursor = new NativeIngress.Cursor(ingress.Boundary().Connection, Session, 0);
        var watch = ingress.Follow(cursor).Changed!;
        Assert.IsTrue(ingress.Covers(cursor));
        Assert.IsFalse(ingress.Covers(cursor with { Connection = Guid.NewGuid() }));
        Assert.IsFalse(ingress.Covers(cursor with { Position = 1 }));
        Assert.IsFalse(ingress.Covers(cursor with { Position = -1 }));
        Assert.IsFalse(watch.IsCompleted);
        ingress.Forget("other");
        Assert.IsTrue(ingress.Covers(cursor));
        Assert.IsFalse(watch.IsCompleted);
        ingress.Append(new(WorkerId, Session, new() { ["sessionUpdate"] = "usage_update" }));
        Assert.IsTrue(await watch.WaitAsync(TimeSpan.FromSeconds(3)));
        ingress.Append(new(Session, null, new() { ["sessionUpdate"] = "notice" }));
        Assert.IsTrue(ingress.Covers(cursor)); // Exactly at the oldest readable boundary.
        var page = ingress.Follow(cursor);
        Assert.AreEqual(2, page.Batch.Updates.Count);
        ingress.Forget("other");
        Assert.IsFalse(ingress.Covers(cursor));
        Assert.IsTrue(ingress.Covers(page.Batch.Next));
        ingress.Forget(Session);
        Assert.IsFalse(ingress.Covers(page.Batch.Next));
    }
}
