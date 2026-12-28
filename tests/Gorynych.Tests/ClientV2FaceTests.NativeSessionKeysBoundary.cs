using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("forgotten")]
    [DataRow("overflow")]
    [DataRow("other")]
    [DataRow("live")]
    public async Task NativeSessionKeysCheckIngressAfterTheLastSuccessfulPull(string change)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true, ring: 2);
        await using var client = await lab.Connect(ct);
        await lab.Create(client, ct);
        await lab.Active(1, ct);
        await LinkHarness.Until(() => !client.Rows.IsEmpty, "live after opening").WaitAsync(ct);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        var changed = 0;
        var sent = 0;
        wire.AfterWriteToLink(line =>
        {
            if (line.Contains("session/prompt")) Interlocked.Increment(ref sent);
            return Task.CompletedTask;
        });
        wire.HoldBackFromService(line =>
        {
            // The complete page has already been encoded. Change the
            // source just before the conductor receives that older page.
            if (line.Contains("\"changed\"")) return true;
            if (!line.Contains("\"through\"") || !line.Contains("\"gap\":false") ||
                Interlocked.Exchange(ref changed, 1) != 0) return false;
            if (change == "forgotten") lab.Ingress.Forget(Session);
            if (change == "other") lab.Ingress.Forget("unrelated");
            if (change is "overflow" or "live")
                for (int i = 0; i < (change == "overflow" ? 3 : 1); ++i)
                    lab.Ingress.Append(new(Session, null, new JsonObject { ["sessionUpdate"] = "session_info_update" }));
            return false;
        });
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        var reply = NativeKeySend(client, "after-pull", ct);
        var allowed = change is "other" or "live";
        try
        {
            if (allowed) Assert.AreEqual("received", await reply);
            else await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        Assert.AreEqual(1, Volatile.Read(ref changed));
        Assert.AreEqual(allowed ? 1 : 0, Volatile.Read(ref sent));
        Assert.AreEqual(allowed ? 1 : 0, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeSessionKeysMixedWithOrdinaryInputKeepTheirOwnResponses(string adapter)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var client = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        await lab.Create(client, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        var plain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (count, _) =>
        {
            var id = count == 2 ? "ordinary" : "keyed";
            if (count < 3)
            {
                await lab.State("running");
                await lab.Message("user_message", id, "the same");
                if (count == 1) await lab.State("idle");
                else
                {
                    plain.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            }
            return new JsonObject { ["messageId"] = id };
        };
        Assert.AreEqual("keyed", await NativeKeySend(client, "K", ct));
        var input = watcher.Rpc.SendRequestAsync("session/prompt", Prompt("the same"), ct);
        try
        {
            await plain.Task.WaitAsync(ct);
            Assert.AreEqual("keyed", await NativeKeySend(client, "K", ct));
            Assert.IsFalse(input.IsCompleted);
            Assert.IsNotNull(lab.Feed.PendingAdapterPrompt);
        }
        finally { release.TrySetResult(); }
        Assert.AreEqual("ordinary", (string?)(await input)?["messageId"]);
        await lab.State("idle");
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null &&
            new[] { client, watcher }.All(c => c.Rows.Count(r => (string?)r["stopReason"] == "end_turn") == 2),
            "ordinary foreground released").WaitAsync(ct);
        Assert.AreEqual(3, lab.Calls.Count);
        Assert.IsTrue(JsonNode.DeepEquals(Prompt("the same"), lab.Calls.ElementAt(1)));
        Assert.IsTrue(JsonNode.DeepEquals(lab.Calls.First(), lab.Calls.Last()));
        foreach (var reader in new[] { client, watcher })
            CollectionAssert.AreEqual(new[] { "keyed", "ordinary" }, NativeMessages(reader.Rows).Select(m => m.Id).ToArray());
        await FollowLab.Close(watcher, ct);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("detach")]
    [DataRow("cancel")]
    public async Task NativeSessionKeysAfterDispatchUseTheSourceOutcome(string action)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var sender = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        await lab.Create(sender, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        var order = new ConcurrentQueue<string>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Source!.RequestArrived = req => order.Enqueue(req.Method);
        lab.Source.NotificationHandler = (method, _) =>
        {
            order.Enqueue(method);
            if (method == "session/cancel") cancelled.TrySetResult();
            return Task.CompletedTask;
        };
        lab.Answer = async (count, token) =>
        {
            if (count == 1)
            {
                using var observed = token.Register(() => withdrew.TrySetResult());
                entered.TrySetResult();
                await reply.Task.WaitAsync(ct);
                await lab.State("running");
                await lab.Message("user_message", "committed", "the same");
                await lab.State("idle");
            }
            return new JsonObject { ["messageId"] = "committed" };
        };
        var first = NativeKeySend(sender, "detached", ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            if (action == "detach")
            {
                await sender.Rpc.DisposeAsync();
                await lab.Active(1, ct);
            }
            else
            {
                await watcher.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await cancelled.Task.WaitAsync(ct);
                CollectionAssert.AreEqual(new[] { "session/prompt", "session/cancel" }, order.ToArray());
            }
        }
        finally { reply.TrySetResult(); }
        if (action == "detach") await Assert.ThrowsAsync<IOException>(() => first);
        else Assert.AreEqual("committed", await first);
        await LinkHarness.Until(() => watcher.Rows.Any(row => (string?)row["stopReason"] == "end_turn"),
            "late native turn").WaitAsync(ct);
        Assert.IsFalse(withdrew.Task.IsCompleted);
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.AreEqual("committed", await NativeKeySend(watcher, "detached", ct));
        Assert.AreEqual(2, lab.Calls.Count);
        Assert.AreEqual(1, watcher.Rows.Count(row => (string?)row["messageId"] == "committed"));
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysCannotRaceTheCreatorsResponse()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = new NativeSessionLab(keys: true,
            answering: _ => ready.TrySetResult() ? release.Task.WaitAsync(ct) : Task.CompletedTask);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        var pending = lab.Create(first, ct);
        try
        {
            await ready.Task.WaitAsync(ct);
            await FollowLab.Open(second, ct);
            await lab.Active(1, ct);
            Assert.IsFalse(pending.IsCompleted);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(second, "early", ct));
            Assert.IsEmpty(lab.Calls);
        }
        finally { release.TrySetResult(); }
        await pending;
        await lab.Active(2, ct);
        Assert.AreEqual("received", await NativeKeySend(second, "early", ct));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysDoNotSurviveTheLastReaderOnTheSameHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        var route = lab.Route;
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "original", "the same");
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "original" };
        };
        Assert.AreEqual("original", await NativeKeySend(first, "one", ct));
        await FollowLab.Close(first, ct);
        lab.History = () => lab.Message("user_message", "original", "the same");
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        Assert.AreSame(route, lab.Route);
        Assert.AreEqual(1, lab.Resumes);
        foreach (var key in new[] { "one", "two" })
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(first, key, ct));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }
}
