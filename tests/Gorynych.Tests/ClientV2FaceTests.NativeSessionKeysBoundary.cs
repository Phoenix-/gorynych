using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeSessionKeysLetTheAdapterForgetAndReinsertWithAnotherOpaqueId(string adapter)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        var prefix = new string('a', 300);
        var original = prefix + "-1";
        var fresh = prefix + "-2";
        lab.Answer = async (count, _) =>
        {
            // The scripted adapter forgets the first entry but retains the
            // second. The conductor has no authority to decide either case.
            var id = count == 1 ? original : fresh;
            if (count < 3)
            {
                await lab.State("running");
                await lab.Message("user_message", id, "the same");
                await lab.State("idle");
            }
            return new JsonObject { ["messageId"] = id };
        };
        Assert.AreEqual(original, await NativeKeySend(first, "one", ct));
        Assert.AreEqual(fresh, await NativeKeySend(second, "one", ct));
        Assert.AreEqual(fresh, await NativeKeySend(first, "one", ct));
        await FollowLab.Close(first, ct);
        await FollowLab.Close(second, ct);
        Assert.AreEqual(3, lab.Calls.Count);
        foreach (var reader in new[] { first, second })
            CollectionAssert.AreEqual(new[] { original, fresh }, NativeMessages(reader.Rows).Select(m => m.Id).ToArray());
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysRequireTheOpeningCursorAtTheHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var client = await lab.Connect(ct);
        await lab.Create(client, ct);
        await lab.Active(1, ct);
        var cursor = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!.InputCursor();
        var route = lab.Route;
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        // Send directly to the real host, on the private hop. Losing the
        // guard must not turn a keyed attempt into an ordinary submission.
        foreach (var invalid in new NativeIngress.Cursor?[]
        {
            null,
            cursor with { Root = "unrelated" },
            cursor with { Connection = Guid.NewGuid() },
            cursor with { Position = long.MaxValue },
        })
        {
            var args = Keyed(Session, "guarded", "the same");
            if (invalid is { } after)
                args["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(after) };
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => route.Rpc.SendRequestAsync("session/prompt", args, ct));
            Assert.IsEmpty(lab.Calls);
        }
        Assert.AreEqual("received", await NativeKeySend(client, "guarded", ct));
        Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, "guarded", "the same"), lab.Calls.Single()));
        lab.NoJournal();
    }

    [TestMethod]
    public void NativeSessionKeysBoundCloseEvidenceAndOnlyAcceptRootUserBeforeTerminal()
    {
        var writes = new SessionFeed.NativeKeyWrites();
        NativeTranscript.Frame User(string root, string kind) => new(root, kind, new() { ["messageId"] = "received" });
        var terminal = new NativeTranscript.Frame(Session, "state_update",
            new() { ["state"] = "idle", ["stopReason"] = "end_turn" });
        var user = User(Session, "user_message_chunk");
        Assert.IsTrue(writes.TryStart());
        Assert.IsFalse(writes.CanClose(Session, [user, terminal]));
        Assert.IsTrue(writes.Finish("received"));
        Assert.IsFalse(writes.CanClose(Session, [User("child", "user_message"), User(Session, "agent_message"), terminal, user]));
        Assert.IsTrue(writes.CanClose(Session, [user, terminal]));

        for (int i = 0; i < NativeIngress.FollowMaxRows; ++i) Assert.IsTrue(writes.TryStart());
        Assert.IsFalse(writes.TryStart());
        for (int i = 0; i < NativeIngress.FollowMaxRows; ++i) Assert.IsTrue(writes.Finish("received"));
        Assert.IsTrue(writes.TryStart(), "A retained retry shares the same evidence.");
        Assert.IsTrue(writes.Finish(null));
        Assert.IsTrue(writes.CanClose(Session, [user, terminal]));
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeSessionKeysWithdrawOnePendingAttemptWithoutGuessingTheSharedOutcome(string adapter, bool inserted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new ConcurrentQueue<int>();
        lab.Answer = async (count, token) =>
        {
            using var registration = token.Register(() =>
            {
                cancelled.Enqueue(count);
                withdrawn.TrySetResult();
            });
            if (count == 1) arrived.TrySetResult();
            await finish.Task.WaitAsync(ct);
            if (!inserted) throw new JsonRpcException(JsonRpcException.RequestCancelled, "withdrawn before insertion");
            return new JsonObject { ["messageId"] = "shared" };
        };
        // ForwardRequestAsync sends $/cancel_request on withdrawal and
        // still reads the actual response. Keep both client RPCs open.
        using var withdraw = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = first.Rpc.ForwardRequestAsync("session/prompt", Keyed(Session, "shared-key", "the same"),
            () => true, withdraw.Token);
        await arrived.Task.WaitAsync(ct);
        var retry = NativeKeySend(second, "shared-key", ct);
        try
        {
            await LinkHarness.Until(() => lab.Calls.Count == 2, "pending retry").WaitAsync(ct);
            if (inserted)
            {
                await lab.State("running");
                await lab.Message("user_message", "shared", "the same");
                await LinkHarness.Until(() => second.Rows.Any(r => (string?)r["messageId"] == "shared"),
                    "echo before withdrawal").WaitAsync(ct);
            }
            withdraw.Cancel();
            await withdrawn.Task.WaitAsync(ct);
            Assert.IsFalse(attempt.IsCompleted);
            Assert.IsFalse(retry.IsCompleted);
        }
        finally { finish.TrySetResult(); }

        if (inserted)
        {
            Assert.AreEqual("shared", (string?)(await attempt)?["messageId"]);
            Assert.AreEqual("shared", await retry);
            await lab.State("idle");
        }
        else
        {
            foreach (var task in new Task[] { attempt, retry })
                Assert.AreEqual(JsonRpcException.RequestCancelled, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => task)).Code);
        }
        await FollowLab.Close(first, ct);
        await FollowLab.Close(second, ct);
        CollectionAssert.AreEqual(new[] { 1 }, cancelled.ToArray());
        Assert.AreEqual(2, lab.Calls.Count);
        foreach (var client in new[] { first, second })
            Assert.AreEqual(inserted ? 1 : 0, client.Rows.Count(r => (string?)r["messageId"] == "shared"));
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("forgotten", false)]
    [DataRow("overflow", false)]
    [DataRow("other", false)]
    [DataRow("live", false)]
    [DataRow("forgotten", true)]
    [DataRow("reopened", true)]
    [DataRow("overflow", true)]
    [DataRow("other", true)]
    [DataRow("live", true)]
    public async Task NativeSessionKeysCheckIngressAfterTheLastSuccessfulPull(string change, bool atHost)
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
        void Change()
        {
            if (Interlocked.Exchange(ref changed, 1) != 0) return;
            if (change == "forgotten") lab.Ingress.Forget(Session);
            if (change == "reopened") lab.Ingress.BeginReplay(Session)();
            if (change == "other") lab.Ingress.Forget("unrelated");
            if (change is "overflow" or "live")
                for (int i = 0; i < (change == "overflow" ? 3 : 1); ++i)
                    lab.Ingress.Append(new(Session, null, new JsonObject { ["sessionUpdate"] = "session_info_update" }));
        }
        // In the first window the last complete page is on its way back.
        // In the second the conductor has already written the prompt.
        wire.HoldBackFromService(line =>
        {
            if (!atHost && line.Contains("\"through\"") && line.Contains("\"gap\":false")) Change();
            return line.Contains("\"changed\"");
        });
        wire.HoldBackFromLink(line =>
        {
            if (atHost && line.Contains("\"session/prompt\"")) Change();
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
        Assert.AreEqual(allowed || atHost ? 1 : 0, Volatile.Read(ref sent));
        Assert.AreEqual(allowed ? 1 : 0, lab.Calls.Count);
        if (allowed) Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, "after-pull", "the same"), lab.Calls.Single()));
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
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(second, ct));
            Assert.IsEmpty(second.Rows);
            Assert.IsFalse(pending.IsCompleted);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(second, "early", ct));
            var (connection, position) = lab.Ingress.Boundary();
            await NativeKeyHostMustRefuse(lab, new(connection, Session, position), ct);
            Assert.IsEmpty(lab.Calls);
        }
        finally { release.TrySetResult(); }
        await pending;
        await lab.Active(1, ct);
        await FollowLab.Open(second, ct);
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
        var cursor = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!.InputCursor();
        await NativeKeyHostMustRefuse(lab, cursor, ct);
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    // Exercise the private hop directly. A current, fully retained range
    // must not grant an old or provisional opening the right to submit.
    static async Task NativeKeyHostMustRefuse(NativeSessionLab lab, NativeIngress.Cursor cursor, CancellationToken ct)
    {
        Assert.IsTrue(lab.Ingress.Covers(cursor));
        var args = Keyed(Session, "probe", "the same");
        args["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(cursor) };
        var calls = lab.Calls.Count;
        var attempt = lab.Route.Rpc.SendRequestAsync("session/prompt", args, ct);
        await LinkHarness.Until(() => attempt.IsCompleted || lab.Calls.Count != calls,
            "private submission refused or dispatched").WaitAsync(ct);
        Assert.AreEqual(calls, lab.Calls.Count);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => attempt);
    }
}
