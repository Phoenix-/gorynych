using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task NativeSessionKeysACursorCannotAuthorizeAWriteEvenWhileTheCreatorIsActive()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        var cursor = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!.InputCursor();
        await NativeKeyHostMustRefuse(lab, cursor, ct);
        Assert.AreEqual("received", await NativeKeySend(creator, "permitted", ct));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysReplayingAPrivateWriteCannotCreateAnAdapterRetry()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        var writes = new ConcurrentQueue<JsonObject>();
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).HoldBackFromLink(line =>
        {
            if (!string.IsNullOrWhiteSpace(line) && JsonNode.Parse(line) is JsonObject rpc && (string?)rpc["method"] == "session/prompt")
                writes.Enqueue(rpc["params"]!.DeepClone().AsObject());
            return false;
        });
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "same" });
        Assert.AreEqual("same", await NativeKeySend(creator, "same-key", ct));
        var stale = writes.Single();
        // Replaying the captured frame through the public ACP connection
        // must not strip its private envelope and issue a new permission.
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            creator.Rpc.SendRequestAsync("session/prompt", stale.DeepClone(), ct));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual(1, writes.Count);
        Assert.AreEqual(1, lab.Calls.Count);
        async Task Replay()
        {
            var n = lab.Calls.Count;
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                lab.Route.Rpc.SendRequestAsync("session/prompt", stale.DeepClone(), ct));
            Assert.AreEqual(n, lab.Calls.Count);
        }
        await Replay();
        Assert.AreEqual("same", await NativeKeySend(creator, "same-key", ct));
        await Replay();
        Assert.AreEqual(2, lab.Calls.Count);
        foreach (var call in lab.Calls)
            Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, "same-key", "the same"), call));
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysHostRequiresTheCreationAnswerBeforeIssuingPermissions()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = new NativeSessionLab(keys: true, answering: _ =>
        {
            ready.TrySetResult();
            return release.Task.WaitAsync(ct);
        });
        JsonObject? upstream = null;
        lab.Creating = (parameters, reply) =>
        {
            upstream = parameters;
            reply["_meta"] = new JsonObject { [NativeHostRead.Key] = "agent", ["example/keep"] = "output" };
            CaptureOpening(lab, observed);
        };
        await using var creator = await lab.Connect(ct);
        var creating = creator.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = lab.Dir, ["mcpServers"] = new JsonArray(),
            ["_meta"] = new JsonObject { [NativeHostRead.Key] = "client", ["example/keep"] = "input" },
        }, ct);
        Guid opening;
        try
        {
            await ready.Task.WaitAsync(ct);
            opening = await observed.Task.WaitAsync(ct);
            Assert.AreEqual("input", (string?)upstream?["_meta"]?["example/keep"]);
            Assert.IsFalse(upstream!["_meta"]!.AsObject().ContainsKey(NativeHostRead.Key));
            var (connection, position) = lab.Ingress.Boundary();
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                NativeHostRead.RequestKeyWriteAsync(lab.Route, opening, new(connection, Session, position), ct));
            Assert.IsEmpty(lab.Calls);
            Assert.IsFalse(creating.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var result = await creating;
        Assert.AreEqual("output", (string?)result?["_meta"]?["example/keep"]);
        Assert.IsFalse(result!["_meta"]!.AsObject().ContainsKey(NativeHostRead.Key));
        await lab.Active(1, ct);
        var reader = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!;
        Assert.AreEqual(opening, reader.KeyOpening);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "ok" });
        Assert.AreEqual("ok", await NativeKeySend(creator, "permitted", ct));
        Assert.IsFalse(await NativeHostRead.ActivateKeysAsync(lab.Route, Session, opening));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("detach")]
    [DataRow("link")]
    [DataRow("restart")]
    [DataRow("reopen")]
    [DataRow("route")]
    public async Task NativeSessionKeysUnusedPermissionExpiresWithItsOpening(string reason)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        var reader = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!;
        var link = reader.Link;
        var opening = reader.KeyOpening!.Value;
        var cursor = reader.InputCursor();
        var permit = await reader.RequestKeyWriteAsync(opening, ct);
        Assert.IsTrue(lab.Ingress.CanWriteKey(cursor));
        switch (reason)
        {
            case "link":
            case "restart":
                await lab.RestartKeyReaderAsync(reason == "link", ct);
                Assert.AreNotSame(link.Rpc, lab.Route.Rpc);
                Assert.AreEqual(link.HostId, lab.Route.HostId);
                Assert.AreEqual(1, lab.Hosts.Of(lab.Name).Length);
                break;
            case "detach":
                await creator.Rpc.DisposeAsync();
                await lab.Active(0, ct);
                break;
            case "route":
                lab.Host.MarkClosed(Session, link.Rpc);
                lab.Host.MarkLive(Session, link.Rpc);
                Assert.AreSame(link, lab.Route);
                break;
            case "reopen":
                lab.Ingress.BeginReplay(Session)();
                break;
        }
        await LinkHarness.Until(() => !lab.Ingress.CanWriteKey(cursor), "revoked at source").WaitAsync(ct);
        var (connection, position) = lab.Ingress.Boundary();
        var now = new NativeIngress.Cursor(connection, Session, position);
        Assert.IsTrue(lab.Ingress.Covers(now));
        Assert.IsFalse(await NativeHostRead.ActivateKeysAsync(lab.Route, Session, opening));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            NativeHostRead.RequestKeyWriteAsync(lab.Route, opening, now, ct));
        var attempt = Keyed(Session, "stale", "the same");
        attempt["_meta"] = new JsonObject { [NativeHostRead.Key] = permit };
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            lab.Route.Rpc.SendRequestAsync("session/prompt", attempt, ct));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysAReaderStillReplayingCannotKeepTheGrantAlive()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var creator = await lab.Connect(ct);
        await lab.Create(creator, ct);
        await lab.Active(1, ct);
        var initial = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!;
        var permit = await initial.RequestKeyWriteAsync(initial.KeyOpening!.Value, ct);
        var cursor = initial.InputCursor();
        var wire = new Wire(lab.Service, "delayed replay");
        await using var joining = await lab.Connect(ct, wire);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.AfterWriteToLink(line => line.Contains("replay_complete") && paused.TrySetResult()
            ? release.Task.WaitAsync(ct) : Task.CompletedTask);
        var open = FollowLab.Open(joining, ct);
        try
        {
            await paused.Task.WaitAsync(ct);
            await creator.Rpc.DisposeAsync();
            await lab.Active(0, ct);
            await LinkHarness.Until(() => !lab.Ingress.CanWriteKey(cursor), "revoked during replay").WaitAsync(ct);
        }
        finally { release.TrySetResult(); }
        await open.WaitAsync(ct);
        await lab.Active(1, ct);
        Assert.AreSame(initial.Link, lab.Route);
        Assert.AreEqual(0, lab.Resumes);
        Assert.IsTrue(lab.Ingress.Covers(cursor));
        var attempt = Keyed(Session, "stale", "the same");
        attempt["_meta"] = new JsonObject { [NativeHostRead.Key] = permit };
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            lab.Route.Rpc.SendRequestAsync("session/prompt", attempt, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(joining, "new", ct));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysAnExistingBackgroundStreamCannotGrantKeyOwnership()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", keys: true);
        await using var first = await lab.Connect(ct);
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        await lab.Emit(DeclareWorker());
        await lab.Emit(ChildMirror());
        await lab.Emit(BusyChild());
        await LinkHarness.Until(() => lab.Feed.HasBackgroundWork, "worker running").WaitAsync(ct);
        await first.Rpc.DisposeAsync();
        await lab.Active(0, ct);
        Assert.IsTrue(lab.Feed.HasBackgroundWork);
        await using var second = await lab.Connect(ct);
        await FollowLab.Open(second, ct);
        await lab.Active(1, ct);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsTrue(second.Rows.Any(r => JsonNode.DeepEquals(r, BusyChild())));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(second, "no-owner", ct));
        await NativeKeyHostMustRefuse(lab, lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!.InputCursor(), ct);
        Assert.IsEmpty(lab.Calls);
        await lab.State("idle");
        await LinkHarness.Until(() => !lab.Feed.HasBackgroundWork, "owner cleared list").WaitAsync(ct);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeSessionKeysCannotFallBackToAServiceReceiptAfterRestart(string adapter, bool selected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true);
        await using var first = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        lab.Answer = async (count, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "original", "the same");
            await lab.Message("agent_message", "reply", "first turn");
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "original" };
        };
        Assert.AreEqual("original", await NativeKeySend(first, "one", ct));
        await LinkHarness.Until(() => first.Rows.Count(r => (string?)r["state"] == "idle") == 2,
            "original ended").WaitAsync(ct);
        lab.NoJournal();
        var route = lab.Route;
        lab.History = async () =>
        {
            await lab.Message("user_message", "original", "the same");
            await lab.Message("agent_message", "reply", "first turn");
        };
        await lab.RestartKeyReaderAsync(false, ct, selected);
        await using var next = await lab.Connect(ct);
        await FollowLab.Open(next, ct);
        Assert.AreEqual(route.HostId, lab.Route.HostId);
        Assert.AreNotSame(route.Rpc, lab.Route.Rpc);
        Assert.AreEqual(selected, lab.Feed.NativeHistoryOnly);
        if (selected) await lab.Active(1, ct);
        foreach (var key in new[] { "one", "new" })
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(next, key, ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            Assert.IsNull(lab.Service.LookupPromptReceipt(Session, key));
        }
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.IsFalse(File.Exists(lab.Journal + ".prompt-receipts.json"));
        if (selected) lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionKeysRejectedCreationCannotBeActivatedLater()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        var observed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Creating = (_, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lab.Journal)!);
            File.WriteAllText(lab.Journal + ".trimmed", "orphan");
            CaptureOpening(lab, observed);
        };
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(first, ct));
        var opening = await observed.Task.WaitAsync(ct);
        Assert.IsFalse(await NativeHostRead.ActivateKeysAsync(lab.Host.Links.Single(), Session, opening));
        Assert.IsFalse(lab.Host.IsLive(Session));
        Assert.IsEmpty(lab.Calls);
        Assert.AreEqual("orphan", File.ReadAllText(lab.Journal + ".trimmed"));
    }

    [TestMethod]
    [DataRow("activate")]
    [DataRow("permit")]
    public async Task NativeSessionKeysDelayedHostAnswerCannotSubmitAWithdrawnRequest(string stage)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        lab.Creating = (_, _) =>
        {
            var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
            wire.HoldBackFromService(line =>
                line.Contains(stage == "permit" ? "\"keyPermit\"" : "\"activeKeys\"") && delayed.TrySetResult());
            wire.AfterWriteToLink(line =>
            {
                if (line.Contains("\"session/prompt\"")) Interlocked.Increment(ref writes);
                if (line.Contains("\"follow\":true") && lab.Feed.ForwardGate.CurrentCount == 0)
                    checkedSource.TrySetResult();
                return Task.CompletedTask;
            });
        };
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        using var withdraw = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = first.Rpc.ForwardRequestAsync("session/prompt", Keyed(Session, "held", "the same"),
            () => true, withdraw.Token);
        try
        {
            await Task.WhenAll(delayed.Task, checkedSource.Task).WaitAsync(ct);
            Assert.IsFalse(attempt.IsCompleted);
            withdraw.Cancel();
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => attempt.WaitAsync(ct));
            Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
            Assert.AreEqual(0, Volatile.Read(ref writes));
            Assert.IsEmpty(lab.Calls);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        Assert.AreEqual("received", await NativeKeySend(second, "held", ct));
        Assert.AreEqual(1, Volatile.Read(ref writes));
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, "held", "the same"), lab.Calls.Single()));
        lab.NoJournal();
    }

    static void CaptureOpening(NativeSessionLab lab, TaskCompletionSource<Guid> observed, bool delay = false)
    {
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).HoldBackFromService(line =>
            line.Contains(NativeHostRead.Key) && JsonNode.Parse(line)?["result"]?["_meta"] is JsonObject meta &&
            NativeHostRead.Id(meta[NativeHostRead.Key]) is { } id && observed.TrySetResult(id) && delay);
    }

    [TestMethod]
    public async Task NativeSessionKeysLostCreationAnswerCannotBeActivatedLater()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(keys: true);
        await using var first = await lab.Connect(ct);
        var observed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Creating = (_, _) => CaptureOpening(lab, observed, delay: true);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opening = first.Rpc.ForwardRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = lab.Dir, ["mcpServers"] = new JsonArray(),
        }, () => true, cancel.Token);
        Guid reserved;
        try
        {
            reserved = await observed.Task.WaitAsync(ct);
            cancel.Cancel();
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening.WaitAsync(ct));
            Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        var link = lab.Host.Links.Single();
        Assert.IsFalse(await NativeHostRead.ActivateKeysAsync(link, Session, reserved));
        Assert.IsFalse(lab.Host.IsLive(Session));
        Assert.IsNull(lab.Service.Store.Get(Session));
        Assert.IsEmpty(first.Rows);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }
}
