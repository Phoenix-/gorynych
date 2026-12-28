using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task<string> NativeKeySend(V2Wire wire, string key, CancellationToken ct,
        string text = "the same", string root = Session)
    {
        var reply = await wire.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct);
        Assert.IsTrue(reply is JsonObject { Count: 1 });
        return (string)reply!["messageId"]!;
    }

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeSessionKeysPassThroughAndOnlyNativeEventsReachReaders(string adapter, bool early)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);

        // Different keys with identical content are distinct submissions.
        // The adapter is free to normalize the actual message body.
        var keys = new[] { " k😀" + new string('a', 252), " K😀" + new string('a', 252) };
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        var hostFrames = new ConcurrentQueue<string>();
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).AfterWriteToService(line =>
        {
            hostFrames.Enqueue(line);
            return Task.CompletedTask;
        });
        foreach (var i in new[] { 0, 1 })
        {
            var id = "adapter-" + i;
            var text = "body-" + i;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Echo()
            {
                await lab.State("running");
                await lab.Message("user_message", id, text);
            }
            lab.Answer = async (count, _) =>
            {
                var call = lab.Calls.ElementAt(count - 1);
                var key = (string)call["idempotencyKey"]!;
                if (!accepted.TryGetValue(key, out var value))
                {
                    accepted.Add(key, value = id);
                    if (early) await Echo();
                    observed.SetResult();
                    await gate.Task.WaitAsync(ct);
                }
                return new JsonObject { ["messageId"] = value, ["_meta"] = new JsonObject { ["private"] = true } };
            };

            var sender = i == 0 ? first : second;
            var other = i == 0 ? second : first;
            var reply = NativeKeySend(sender, keys[i], ct);
            try
            {
                if (await Task.WhenAny(reply, observed.Task).WaitAsync(ct) == reply) await reply;
                if (early)
                    await LinkHarness.Until(() => new[] { first, second }.All(c => c.Rows.Any(r => (string?)r["messageId"] == id)),
                        "native user message arrived before acknowledgment").WaitAsync(ct);
                Assert.IsFalse(reply.IsCompleted, "Only the adapter response can acknowledge the call.");
            }
            finally { gate.TrySetResult(); }
            Assert.AreEqual(id, await reply.WaitAsync(ct));
            if (!early) await Echo();
            // The retry must complete during the first turn and needs no second idle.
            Assert.AreEqual(id, await NativeKeySend(other, keys[i], ct));
            await lab.Message("agent_message", "reply-" + i, "reply");
            await lab.State("idle");
            await LinkHarness.Until(() => new[] { first, second }.All(c => c.Rows.Count(r =>
                (string?)r["stopReason"] == "end_turn") == i + 1), "native idle for both clients").WaitAsync(ct);
            Assert.AreEqual(id, await NativeKeySend(sender, keys[i], ct));
        }

        Assert.AreEqual(2, accepted.Count);
        Assert.AreEqual(6, lab.Calls.Count);
        for (int i = 0; i < lab.Calls.Count; i++)
            Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, keys[i / 3], "the same"), lab.Calls.ElementAt(i)));
        foreach (var client in new[] { first, second })
        {
            var rows = client.Rows.Where(r => (string?)r["sessionUpdate"] == "user_message").ToArray();
            CollectionAssert.AreEqual(new[] { "adapter-0", "adapter-1" }, rows.Select(r => (string)r["messageId"]!).ToArray());
            CollectionAssert.AreEqual(new[] { "body-0", "body-1" }, rows.Select(r => (string)r["content"]![0]!["text"]!).ToArray());
            Assert.AreEqual(4, client.Rows.Count(r => r["messageId"] is not null));
            Assert.IsFalse(client.Rows.Any(r => r.ToJsonString().Contains("idempotencyKey", StringComparison.Ordinal)));
        }
        Assert.IsFalse(hostFrames.Any(s => s.Contains("_gorynych/turn_ended", StringComparison.Ordinal)));
        await FollowLab.Close(second, ct);
        await lab.Active(1, ct);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeSessionKeysLostClientReplyOnlyAnExplicitRetryCrossesTheHost(string adapter)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        var wire = new Wire(lab.Service, "lose first acknowledgment");
        await using var first = await lab.Connect(ct, wire);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromLink(line => line.Contains("\"result\":{\"messageId\":\"real\"") && dropped.TrySetResult());
        lab.Answer = async (count, _) =>
        {
            if (count == 1)
            {
                await lab.State("running");
                await lab.Message("user_message", "real", "canonical");
                await lab.State("idle");
            }
            return new JsonObject { ["messageId"] = "real" };
        };
        var firstReply = NativeKeySend(first, "one", ct);
        await dropped.Task.WaitAsync(ct);
        Assert.IsFalse(firstReply.IsCompleted);
        wire.Break();
        await Assert.ThrowsAsync<IOException>(() => firstReply);
        await lab.Active(1, ct);
        await LinkHarness.Until(() => second.Rows.Any(r => (string?)r["stopReason"] == "end_turn"),
            "other reader observed the native turn").WaitAsync(ct);
        await using var next = await lab.Connect(ct);
        await FollowLab.Open(next, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.AreEqual("real", await NativeKeySend(next, "one", ct));
        Assert.AreEqual(2, lab.Calls.Count);
        Assert.IsTrue(JsonNode.DeepEquals(lab.Calls.First(), lab.Calls.Last()));
        Assert.AreEqual(0, lab.Resumes);
        foreach (var reader in new[] { second, next })
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["messageId"] == "real"));
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeSessionKeysConcurrentAttemptsReachTheSamePendingInsertion(string adapter, bool cancel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (_, _) =>
        {
            await release.Task.WaitAsync(ct);
            if (cancel) throw new JsonRpcException(JsonRpcException.RequestCancelled, "cancelled at the source");
            return new JsonObject { ["messageId"] = "once" };
        };
        var firstReply = NativeKeySend(first, "pending", ct);
        var secondReply = NativeKeySend(second, "pending", ct);
        try
        {
            await LinkHarness.Until(() => lab.Calls.Count == 2, "both requests reached the adapter").WaitAsync(ct);
            Assert.IsFalse(firstReply.IsCompleted);
            Assert.IsFalse(secondReply.IsCompleted);
            Assert.IsTrue(JsonNode.DeepEquals(lab.Calls.First(), lab.Calls.Last()));
            if (cancel)
            {
                var epoch = lab.Feed.PromptCancelEpoch;
                await second.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => lab.Feed.PromptCancelEpoch != epoch, "accepted cancel").WaitAsync(ct);
            }
            else
            {
                await lab.State("running");
                await lab.Message("user_message", "once", "once");
                await lab.State("idle");
            }
        }
        finally { release.TrySetResult(); }
        foreach (var task in new[] { firstReply, secondReply })
            if (cancel)
                Assert.AreEqual(JsonRpcException.RequestCancelled, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => task)).Code);
            else Assert.AreEqual("once", await task);
        await FollowLab.Close(first, ct);
        Assert.AreEqual(cancel ? 0 : 1, first.Rows.Count(r => (string?)r["messageId"] == "once"));
        Assert.AreEqual(2, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeSessionKeysCloseIncludesTheTurnWhenTheAckLeadsRunning(string adapter, bool afterAck)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        var client = lab.Feed.Clients().Single();
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (_, _) =>
        {
            await allow.Task.WaitAsync(ct);
            return new JsonObject { ["messageId"] = "late" };
        };
        var response = NativeKeySend(first, "closing", ct);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task close;
        try
        {
            await LinkHarness.Until(() => lab.Calls.Count == 1, "request dispatched").WaitAsync(ct);
            if (afterAck)
            {
                allow.TrySetResult();
                Assert.AreEqual("late", await response);
            }
            var cancel = false;
            lab.Hosts.WireOf(lab.Hosts[lab.Name]).AfterWriteToLink(line =>
            {
                if (line.Contains("session/cancel")) cancel = true;
                if (cancel && line.Contains("_gorynych/host_state")) refreshed.TrySetResult();
                return Task.CompletedTask;
            });
            close = FollowLab.Close(first, ct);
            await refreshed.Task.WaitAsync(ct);
            Assert.IsTrue(client.IsClosingV2(Session));
            Assert.IsFalse(close.IsCompleted);
        }
        finally { allow.TrySetResult(); }
        Assert.AreEqual("late", await response);
        await lab.State("running");
        await lab.Message("user_message", "late", "committed");
        await LinkHarness.Until(() => close.IsCompleted || first.Rows.Any(r => (string?)r["messageId"] == "late"),
            "initially idle client sees the late echo").WaitAsync(ct);
        Assert.IsFalse(close.IsCompleted);
        await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled","background":[]}"""));
        await close.WaitAsync(ct);
        Assert.AreEqual("cancelled", (string?)first.Rows.Last()["stopReason"]);
        Assert.AreEqual("late", await NativeKeySend(second, "closing", ct));
        await FollowLab.Close(second, ct);
        Assert.AreEqual(2, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("disconnect")]
    [DataRow("cancel")]
    [DataRow("replace")]
    [DataRow("gap")]
    public async Task NativeSessionKeysCheckPermissionAtTheActualWrite(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        await using var other = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(other, ct);
        await lab.Active(2, ct);
        var route = lab.Route;
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains("session/prompt")) Interlocked.Increment(ref sent);
            if (line.Contains("_gorynych/host_state") && barrier.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        if (mode == "gap")
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.HoldBackFromService(line => line.Contains("\"changed\"") && changed.TrySetResult());
            lab.Ingress.Forget(Session);
            await changed.Task.WaitAsync(ct);
        }
        var task = NativeKeySend(first, "queued", ct);
        try
        {
            await barrier.Task.WaitAsync(ct);
            if (mode == "cancel")
            {
                var old = lab.Feed.PromptCancelEpoch;
                await other.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => old != lab.Feed.PromptCancelEpoch, "cancel before prompt write").WaitAsync(ct);
            }
            if (mode == "disconnect")
            {
                await first.Rpc.DisposeAsync();
                await lab.Active(1, ct);
            }
            if (mode == "replace")
            {
                lab.Host.MarkClosed(Session, route.Rpc);
                lab.Host.MarkLive(Session, route.Rpc);
                Assert.AreSame(route, lab.Route);
            }
        }
        finally { release.TrySetResult(); }
        try { await task.WaitAsync(ct); Assert.Fail("Unexpected acknowledgment."); }
        catch (Exception e) when (e is IOException or JsonRpcException) { }
        await lab.Feed.ForwardGate.WaitAsync(ct);
        lab.Feed.ForwardGate.Release();
        if (mode == "gap") await lab.Hosts.LetGoAsync();
        Assert.AreEqual(0, Volatile.Read(ref sent));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("lost")]
    [DataRow("replace")]
    [DataRow("malformed")]
    [DataRow("refused")]
    [DataRow("missing")]
    public async Task NativeSessionKeysDoNotTurnEchoOrLostResponseIntoSuccess(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await lab.Create(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "echo", "the same");
            await lab.State("idle");
            await release.Task.WaitAsync(ct);
            if (mode == "lost") await lab.Source!.DisposeAsync();
            return mode switch
            {
                "refused" => throw new JsonRpcException(-32001, "native refusal"),
                "missing" => new JsonObject { ["injected"] = true },
                "malformed" => new JsonObject { ["messageId"] = " " },
                _ => new JsonObject { ["messageId"] = "echo" },
            };
        };
        var task = NativeKeySend(first, "at-risk", ct);
        try
        {
            await LinkHarness.Until(() => second.Rows.Any(r => (string?)r["stopReason"] == "end_turn"),
                "full native turn before the response").WaitAsync(ct);
            Assert.IsFalse(task.IsCompleted);
            if (mode == "replace")
            {
                var link = lab.Route;
                lab.Host.MarkClosed(Session, link.Rpc);
                lab.Host.MarkLive(Session, link.Rpc);
                Assert.AreSame(link, lab.Route);
            }
        }
        finally { release.TrySetResult(); }
        try { await task.WaitAsync(ct); Assert.Fail("Unexpected acknowledgment."); }
        catch (Exception e) when (e is IOException or JsonRpcException)
        {
            if (mode == "refused") Assert.AreEqual(-32001, ((JsonRpcException)e).Code);
        }
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.AreEqual(0, lab.Resumes);
        Assert.AreEqual(1, second.Rows.Count(r => (string?)r["messageId"] == "echo"));
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeSessionKeysNeverInferOwnershipOnAResume(string adapter, bool retained)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, existing: adapter, keys: true);
        const string key = "older";
        var sidecar = lab.Journal + ".prompt-receipts.json";
        byte[]? before = null;
        string? known = null;
        if (retained)
        {
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            var prior = new SessionJournal(lab.Journal, 5000);
            var then = DateTimeOffset.UtcNow.AddMinutes(-3);
            known = prior.ReservePromptReceipt(digest, then).MessageId;
            prior.UpdatePromptReceipt(digest, known, then, SessionJournal.PromptReceiptState.Handed);
            before = File.ReadAllBytes(sidecar);
        }
        // Even a matching external ID in a complete replay cannot grant ownership.
        lab.History = () => lab.Message("user_message", known ?? "older", "the same");
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await FollowLab.Open(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        foreach (var reader in new[] { first, second })
        {
            Assert.IsTrue(reader.Rows.Any(r => (string?)r["messageId"] == (known ?? "older")));
            foreach (var k in new[] { key, "new" })
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(reader, k, ct));
                Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            }
        }
        Assert.IsEmpty(lab.Calls);
        Assert.AreEqual(known, lab.Service.LookupPromptReceipt(Session, key));
        Assert.IsNull(lab.Service.LookupPromptReceipt(Session, "new"));
        Assert.IsFalse(File.Exists(lab.Journal));
        if (before is null) Assert.IsFalse(File.Exists(sidecar));
        else CollectionAssert.AreEqual(before, File.ReadAllBytes(sidecar));
    }

    [TestMethod]
    [DataRow("foreign-source")]
    [DataRow(".prompt-receipts.json")]
    [DataRow(".trimmed")]
    [DataRow("")]
    public async Task NativeSessionKeysNewRejectsAnotherSourceOrOrphanedFiles(string suffix)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        bool foreign = suffix == "foreign-source";
        await using var lab = new NativeSessionLab(keys: true, keySource: foreign ? new NativeIngress(2, 1024) : null);
        await using var wire = await lab.Connect(ct);
        var path = lab.Journal + suffix;
        if (!foreign)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "old service evidence");
        }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(wire, ct));
        Assert.AreEqual(foreign ? 0 : 1, lab.New);
        Assert.IsEmpty(wire.Rows);
        Assert.IsFalse(lab.Host.IsLive(Session));
        Assert.IsNull(lab.Service.Store.Get(Session));
        Assert.AreEqual(-32002, (await Assert.ThrowsExactlyAsync<JsonRpcException>(
            () => NativeKeySend(wire, "orphan", ct))).Code);
        Assert.IsEmpty(lab.Calls);
        if (!foreign) Assert.AreEqual("old service evidence", File.ReadAllText(path));
    }

    [TestMethod]
    public async Task NativeSessionKeysRejectTheBridgeAndUnsupportedInputsBeforeDispatch()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        await using var link = new LinkHarness(lab.Service, agent: lab.Name);
        await link.Zed.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"bridge","version":"1"}}"""), ct);
        await link.Zed.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);
        await lab.Active(2, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            link.Zed.SendRequestAsync("session/prompt", Keyed(Session, "bridge", "the same"), ct));
        var wrongType = Keyed(Session, "k", "work");
        wrongType["idempotencyKey"] = 1;
        var extra = Keyed(Session, "k", "work");
        extra["prompt"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "extra" });
        var meta = Keyed(Session, "k", "work");
        meta["prompt"]![0]!["_meta"] = new JsonObject { ["foreign"] = true };
        foreach (var request in new[] { Keyed(Session, "", "work"), Keyed(Session, new string('a', 256), "work"),
            Keyed(Session, "k", "  /command"), Keyed(Session, "k", " "), wrongType, extra, meta })
        {
            var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                first.Rpc.SendRequestAsync("session/prompt", request, ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, failure.Code);
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }
}
