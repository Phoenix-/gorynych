using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeStreamingSendsPagesBeforeTheAnswerAndRefetchesForAnotherReader(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8);
        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int rows = 800;
        lab.History = async () =>
        {
            for (int i = 0; i < rows; ++i)
                await lab.Message("agent_message", $"answer-{i}", new string('x', 1024));
            await released.Task.WaitAsync(ct);
        };
        var first = FollowLab.Open(a, ct);
        try
        {
            await LinkHarness.Until(() => a.Rows.Count >= 256 || first.IsCompleted, "first streamed page").WaitAsync(ct);
            if (first.IsCompleted) await first;
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(a.Rows.Any(row => (string?)row["sessionUpdate"] == "replay_complete"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Rpc.SendRequestAsync("session/prompt", Prompt("early"), ct));
            Assert.IsEmpty(lab.Calls);
        }
        finally { released.TrySetResult(); }
        await first;
        await lab.Active(1, ct);
        await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(2, lab.Resumes);
        await lab.Message("agent_message", "now-live", "live");
        foreach (var reader in new[] { a, b })
        {
            await LinkHarness.Until(() => reader.Rows.Any(r => (string?)r["messageId"] == "now-live"), "live").WaitAsync(ct);
            CollectionAssert.AreEqual(Enumerable.Range(0, rows).Select(i => $"answer-{i}").Append("now-live").ToArray(),
                reader.Rows.Where(r => r["messageId"] is not null).Select(r => (string)r["messageId"]!).ToArray());
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeStreamingRelaysAResourceInALongToolHistory(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8, work: true);
        await using var client = await lab.Connect(ct);
        var tool = JsonNode.Parse("""
            {"sessionUpdate":"tool_call_update","toolCallId":"file","status":"completed","content":[
              {"type":"content","content":{"type":"resource_link","name":"file","uri":"file:///test/no-open","_meta":{"test":1}}}
            ]}
            """)!.AsObject();
        var blocks = JsonNode.Parse("""
            [{"type":"resource","resource":{"uri":"test:one","text":"body"}},
             {"type":"resource","resource":{"uri":"test:two","blob":"AQI="}},
             {"type":"audio","data":"AA==","mimeType":"audio/wav"},
             {"type":"_test.ext","arbitrary":{"terminalId":"not-a-reference"}}]
            """)!.AsArray();
        lab.History = async () =>
        {
            for (int i = 0; i < 300; ++i) await lab.Message("agent_message", $"answer-{i}", "before reference");
            await lab.Emit(tool.DeepClone().AsObject());
            await lab.Emit(new() { ["sessionUpdate"] = "agent_message", ["messageId"] = "details", ["content"] = blocks.DeepClone() });
        };
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var received = client.Rows.Single(r => (string?)r["toolCallId"] == "file");
        Assert.IsTrue(JsonNode.DeepEquals(tool["content"], received["content"]));
        Assert.IsTrue(JsonNode.DeepEquals(blocks, client.Rows.Single(r => (string?)r["messageId"] == "details")["content"]));
        Assert.AreEqual(1, client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("""{"type":"resource_link","uri":"test:one"}""")]
    [DataRow("""{"type":"resource","resource":{"uri":"test:two"}}""")]
    [DataRow("""{"type":"audio","mimeType":"audio/wav"}""")]
    [DataRow("""{"type":null}""")]
    public async Task NativeStreamingMalformedBlocksCannotAuthorizeTheReader(string bad)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        const string name = "codex-acp";
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, work: true);
        await using var client = await lab.Connect(ct);
        lab.History = () => lab.Emit(new()
        {
            ["sessionUpdate"] = "agent_message", ["messageId"] = "bad",
            ["content"] = new JsonArray(JsonNode.Parse(bad)),
        });
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(client, ct));
        Assert.IsFalse(client.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync("session/prompt", Prompt("early"), ct));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeStreamingAnInvalidSuffixCannotAuthorizeThePrefix(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8);
        await using var client = await lab.Connect(ct);
        lab.History = async () =>
        {
            for (int i = 0; i < 300; i++) await lab.Message("user_message", $"m{i}", "some text");
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = "missing-end" });
        };
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(client, ct));
        Assert.IsTrue(client.Rows.Count >= 256);
        Assert.IsFalse(client.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync("session/prompt", Prompt("early"), ct));
        Assert.IsEmpty(lab.Calls);
        lab.History = () => lab.Message("user_message", "fresh", "new start");
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        Assert.AreEqual(2, lab.Resumes);
        Assert.AreEqual(1, client.Rows.Count(r => (string?)r["messageId"] == "fresh"));
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeStreamingAJoinWithAnEvictedPrefixWaitsForSafeResume(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8);
        await using var writer = await lab.Connect(ct);
        await using var other = await lab.Connect(ct);
        lab.History = async () =>
        {
            for (int i = 0; i < 300; ++i) await lab.Message("agent_message", $"answer-{i}", "same");
        };
        await FollowLab.Open(writer, ct);
        await lab.Active(1, ct);
        await lab.State("running");
        await LinkHarness.Until(() => lab.Feed.HasNativeWork, "active turn").WaitAsync(ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(other, ct));
        Assert.IsEmpty(other.Rows);
        Assert.AreEqual(1, lab.Resumes);
        await lab.Active(1, ct);
        await lab.State("idle");
        await LinkHarness.Until(() => !lab.Feed.HasNativeWork, "resume is safe").WaitAsync(ct);
        await FollowLab.Open(other, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(2, lab.Resumes);
        foreach (var reader in new[] { writer, other })
        {
            Assert.AreEqual(300, reader.Rows.Count(r => r["messageId"] is not null));
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeStreamingAFrameLargerThanTheLiveRingStillReachesTheReader()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", pilot: true, process: true, ring: 8);
        await using var client = await lab.Connect(ct);
        var body = new string('x', 800 << 10);
        lab.History = () => lab.Message("agent_message", "oversize", body);
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        Assert.AreEqual(body, (string?)client.Rows.Single(r => (string?)r["messageId"] == "oversize")["content"]?[0]?["text"]);
        await lab.Message("agent_message", "late", "next");
        await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["messageId"] == "late"), "live").WaitAsync(ct);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeStreamingLateReaderCannotCrossAnOpeningBoundary(bool revoked)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", pilot: true, process: true, ring: 8);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.History = async () =>
        {
            for (int i = 0; i < 350; ++i) await lab.Message("agent_message", "id-" + i, "same");
            if (lab.Resumes == 2) await release.Task.WaitAsync(ct);
        };
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        var later = FollowLab.Open(second, ct);
        try
        {
            await LinkHarness.Until(() => second.Rows.Count > 10, "new reader's prefix").WaitAsync(ct);
            Assert.AreEqual(350, first.Rows.Count(r => r["messageId"] is not null));
            if (revoked)
            {
                var on = lab.Route;
                lab.Host.MarkClosed(Session, on.Rpc);
                lab.Host.MarkLive(Session, on.Rpc);
                Assert.AreSame(on, lab.Route);
            }
            else
                lab.ResumeMeta = new JsonObject { ["gorynych/interactivity"] = "read-only" };
        }
        finally { release.TrySetResult(); }
        if (revoked)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => later);
            Assert.IsFalse(second.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"));
        }
        else
        {
            await later;
            await lab.Active(2, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.Rpc.SendRequestAsync("session/prompt", Prompt("first"), ct));
        }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Rpc.SendRequestAsync("session/prompt", Prompt("second"), ct));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeStreamingCannotFinishAReadAfterAResetOnTheSameConnection(bool resetAll)
    {
        using var owner = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ingress = new NativeIngress(4, 1024);
        var id = Guid.NewGuid();
        var token = owner.Token;
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, token, false));
        var relay = ingress.StartRelay(Session, id, false);
        var page = ingress.NextRelayPageAsync(Session, token, id, 0);
        ingress.Forget("unrelated");
        Assert.IsFalse(page.IsCompleted);
        if (resetAll)
            ingress.Append(new("unrelated", null, new JsonObject { ["x"] = new string('y', 2048) }));
        else ingress.Forget(Session);
        ingress.BeginReplay(Session, out _, follow: true)();
        ingress.EndRelay(relay, true);
        Assert.IsNull(await page.WaitAsync(token));
        Assert.IsTrue(relay.Failed);
        ingress.ReleaseRelay(Session, token, id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeStreamingBoundsOutstandingPagesAndReleasesAStalledProducer(bool loseOwner)
    {
        using var owner = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var other = new CancellationTokenSource();
        var ingress = new NativeIngress(4, 1024);
        var id = Guid.NewGuid();
        var token = owner.Token;
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, token, false));
        var relay = ingress.StartRelay(Session, id, false);
        var block = new string('a', NativeIngress.PageBytes);
        ValueTask<bool> Send(string key) => ingress.AppendAsync(new NativeSessionUpdate(Session, null, new JsonObject
        {
            ["sessionUpdate"] = "agent_message", ["messageId"] = key, ["content"] = block,
        }) { History = true });
        Assert.IsTrue(await Send("a"));
        Assert.IsTrue(await Send("b"));
        var held = Send("c").AsTask();
        Assert.IsFalse(held.IsCompleted);
        Assert.IsNull(await ingress.NextRelayPageAsync(Session, other.Token, id, 0));
        Assert.IsNull(await ingress.NextRelayPageAsync(Session, token, id, 1));
        ingress.ReleaseRelay(Session, other.Token, id);
        Assert.IsFalse(held.IsCompleted);
        var page = await ingress.NextRelayPageAsync(Session, token, id, 0);
        Assert.AreEqual("a", (string?)page?.Rows.Single().Update["messageId"]);
        Assert.IsNull(await ingress.NextRelayPageAsync(Session, token, id, 0));
        Assert.IsTrue(await held.WaitAsync(token));
        var blocked = Send("d").AsTask();
        Assert.IsFalse(blocked.IsCompleted);
        if (loseOwner) await owner.CancelAsync();
        else ingress.ReleaseRelay(Session, token, id);
        Assert.IsTrue(await blocked.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.IsTrue(relay.Failed);
        Assert.IsNull(await ingress.NextRelayPageAsync(Session, token, id, 1));
        ingress.EndRelay(relay, true);
        var second = Guid.NewGuid();
        Assert.AreEqual(second, ingress.ReserveRelay(Session, second, other.Token, false));
        ingress.ReleaseRelay(Session, other.Token, second);
    }
}
