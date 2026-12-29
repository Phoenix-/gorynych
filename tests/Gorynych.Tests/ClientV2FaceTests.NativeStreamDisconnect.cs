using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NativeStreamingOnlyAnOutstandingReadOnThisOpeningCanFenceTheWriter(bool replace)
    {
        var ingress = new NativeIngress(12, 4096);
        using var owner = new CancellationTokenSource();
        var token = owner.Token;
        var first = Guid.NewGuid();
        Assert.AreEqual(first, ingress.ReserveRelay(Session, first, token, false));
        var request = ingress.StartRelay(Session, first, false);
        ingress.EndRelay(request, true);
        ingress.ReleaseRelay(Session, token, first);
        var cursor = request.End!.Value;
        var other = cursor with { Root = "other" };
        Assert.IsTrue(ingress.CoversInput(cursor));

        var id = Guid.NewGuid();
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, token, true));
        var replay = ingress.StartRelay(Session, id, true);
        owner.Cancel();
        Assert.IsFalse(ingress.CoversInput(cursor));
        Assert.IsFalse(ingress.Unchanged(cursor));
        Assert.IsTrue(ingress.CoversInput(other));
        Assert.IsTrue(ingress.Unchanged(other));
        if (replace)
        {
            ingress.Forget(Session);
            ingress.BeginReplay(Session, out var next, follow: true)();
            cursor = next!.Value;
        }
        ingress.EndRelay(replay, true, new("view only", null));
        Assert.AreEqual(replace, ingress.CoversInput(cursor));
        Assert.AreEqual(replace, ingress.Unchanged(cursor));
        Assert.IsTrue(ingress.CoversInput(other));
        var updates = ingress.Read(Session, cursor);
        Assert.IsFalse(updates.Gap);
        if (replace) Assert.IsEmpty(updates.Updates);
        else Assert.AreEqual("read-only", (string?)updates.Updates.Single().Update["_meta"]?["gorynych/interactivity"]);
    }

    [TestMethod]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", false, true)]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", false, false)]
    public async Task NativeStreamingCancellingSecondReaderPreservesTheFirst(string name, bool beforeReply, bool deny)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.History = async () =>
        {
            for (int i = 0; i < 350; ++i) await lab.Message("agent_message", "id-" + i, "same");
            if (lab.Resumes == 2)
            {
                await release.Task.WaitAsync(ct);
                for (int i = 350; i < 700; ++i) await lab.Message("agent_message", "id-" + i, "suffix");
            }
        };
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "accepted" };
        };
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lab.AfterReplayAnswer = () => lab.Message("agent_message", "live", "after the reply");
        if (deny) lab.ResumeMeta = new JsonObject { ["gorynych/interactivity"] = "read-only" };
        var later = FollowLab.Open(second, cancel.Token);
        try
        {
            await LinkHarness.Until(() => second.Rows.Count > 10, "new reader's prefix").WaitAsync(ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => later);
            await LinkHarness.Until(() => !lab.Feed.Relaying, "release the cancelled reader").WaitAsync(ct);
            if (beforeReply)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send("pending"));
                Assert.IsEmpty(lab.Calls);
            }
        }
        finally { release.TrySetResult(); }

        await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["messageId"] == "live"), "live suffix").WaitAsync(ct);
        await lab.Active(1, ct);
        Assert.AreEqual(2, lab.Resumes);
        CollectionAssert.AreEqual(Enumerable.Range(0, 350).Select(i => "id-" + i).Append("live").ToArray(),
            first.Rows.Where(r => r["messageId"] is not null).Select(r => (string)r["messageId"]!).ToArray());
        Assert.IsFalse(second.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"));
        if (deny)
        {
            Assert.AreEqual(1, first.Rows.Count(r => (string?)r["_meta"]?["gorynych/interactivity"] == "read-only"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send("read-only"));
            Assert.IsEmpty(lab.Calls);
            await lab.Emit(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { ["gorynych/interactivity"] = "full" },
            });
            await LinkHarness.Until(() => !lab.Feed.NativeViewOnly, "adapter allows input again").WaitAsync(ct);
        }
        Assert.AreEqual("accepted", (string?)(await Send("permitted"))?["messageId"]);
        Assert.HasCount(1, lab.Calls);
        lab.NoJournal();

        Task<JsonNode?> Send(string text) => first.Rpc.SendRequestAsync("session/prompt", Prompt(text), ct);
    }
}
