using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    sealed class NativeSessionLab : IAsyncDisposable
    {
        internal readonly string Dir = TestDirs.New();
        internal readonly NativeIngress Ingress;
        internal Conductor Service;
        readonly V2Upstream adapter;
        internal readonly string Name;
        internal readonly ConcurrentQueue<JsonObject> Calls = new();
        internal readonly ConcurrentQueue<JsonObject> Raw = new();
        internal readonly InProcessHosts Hosts;
        internal readonly string Journal;
        internal JsonRpcConnection? Source;
        internal Func<CancellationToken, Task>? BeforeNew;
        internal Action<JsonObject, JsonObject>? Creating;
        internal Func<Task>? History, AfterReplayAnswer;
        internal JsonObject? ResumeMeta;
        internal bool Steer;
        internal Func<int, CancellationToken, Task<JsonNode?>>? Answer;
        internal int New, Resumes;
        internal AgentHost Host => Service.Agent(Name);
        internal SessionFeed Feed => Service.Feed(Session);
        internal HostLink Route => Host.RouteOf(Session)!;

        internal NativeSessionLab(string name = "codex-acp", int ring = 128, Func<string, Task>? answering = null,
            string? existing = null, bool work = true, bool keys = false, NativeIngress? keySource = null,
            bool process = false, bool viewer = false, ManualTime? idleClock = null, TimeSpan? unloadAfter = null,
            bool pilot = false, NativePeerApprovals? peers = null, bool catalog = false)
        {
            Name = name;
            Ingress = new NativeIngress(ring, 128 * 1024, fullCatalog: catalog);
            var source = new ScriptedAdapter(name, async (peer, req, token) =>
            {
                Source = peer.Rpc;
                switch (req.Method)
                {
                    case "initialize":
                        var init = AdapterReceiptInit()!;
                        if (Steer && (bool?)req.Params?["capabilities"]?["_meta"]?[SteeringId] == true)
                            init["_meta"] = new JsonObject
                            {
                                ["steering"] = new JsonObject { ["supported"] = true }, [SteeringId] = true,
                            };
                        return init;
                    case "session/list" when pilot || catalog:
                        return new JsonObject { ["sessions"] = new JsonArray(new JsonObject
                        {
                            ["sessionId"] = Session, ["cwd"] = Dir, ["title"] = "One pilot root",
                        }) };
                    case "session/new":
                        Interlocked.Increment(ref New);
                        if (BeforeNew is { } before) await before(token);
                        else await State("idle");
                        var result = new JsonObject { ["sessionId"] = Session };
                        Creating?.Invoke(req.Params!.AsObject(), result);
                        return result;
                    case "session/close": return new JsonObject();
                    case "session/resume":
                        Interlocked.Increment(ref Resumes);
                        if (History is { } history) await history();
                        if (AfterReplayAnswer is { } done) req.AfterResult(done);
                        await Emit(new JsonObject { ["sessionUpdate"] = "replay_complete" });
                        await State("idle");
                        return ResumeMeta is null ? new JsonObject() : new JsonObject { ["_meta"] = ResumeMeta.DeepClone() };
                    case "session/prompt" or "_session/steering":
                        Calls.Enqueue(req.Params!.DeepClone().AsObject());
                        return await Answer!(Calls.Count, token);
                    default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                }
            });
            adapter = new V2Upstream(source, observe: item => Raw.Enqueue(item.Update.DeepClone().AsObject()),
                ingress: Ingress, nativePermissions: process);
            Hosts = new InProcessHosts(_ => catalog && Hosts!.Ingress != Ingress
                ? new V2Upstream(source, observe: item => Raw.Enqueue(item.Update.DeepClone().AsObject()),
                    ingress: Hosts.Ingress, nativePermissions: process)
                : adapter) { Ingress = keySource ?? Ingress, CaptureReports = !process };
            Journal = Path.Combine(Dir, "journal", SessionJournal.FileNameFor(Session));
            Service = new Conductor(new ConductorOptions
            {
                DataDirectory = Dir, ServiceId = "native-new", AcpV2 = true, Hosts = Hosts, HostToken = InProcessHosts.Token,
                NativeNewAdapterForTests = existing is null ? name : null, FollowNativeHistory = true, Answering = answering,
                NativeHistoryRootForTests = existing is null ? null : Session,
                NativeContinueAdapterForTests = pilot ? name : viewer ? null : existing,
                NativeSelection = catalog ? NativeDiscovery.Catalog(name) :
                    pilot ? new(name, [], existing is null ? [] : [Session]) { Peers = peers } : null,
                TakingHost = pilot ? id => Hosts.TakingHost?.Invoke(id) ?? Task.CompletedTask : null,
                NativeRuntime = process, ReplayNativeWork = (existing is not null || process) && work,
                NativePromptKeysForTests = keys,
                Time = idleClock ?? TimeProvider.System,
                HostGeneration = idleClock is null ? null : _ => new HostGeneration(Hosts.Build, []),
                UnloadAfter = unloadAfter ?? (idleClock is null ? ConductorOptions.DefaultUnloadAfter : TimeSpan.FromSeconds(2)),
                CleanupQuietPeriod = idleClock is null ? TimeSpan.FromMinutes(1) : TimeSpan.Zero,
            }, [idleClock is null ? adapter : new MutableGeneration(adapter)]);
            Hosts.Service = Service;
            if (existing is not null)
                Service.Store.Update(Session, name, r => { r.Draft = false; r.Cwd = Dir; }, durable: !process);
        }

        internal async Task RestartKeyReaderAsync(bool dropFirst, CancellationToken ct, bool selected = true)
        {
            // A conductor rejects a host it has seen disappear. A fresh
            // conductor can adopt that host on a new private connection.
            if (dropFirst)
            {
                Hosts.Service = null;
                Hosts.BreakAll();
                await LinkHarness.Until(() => Host.RouteOf(Session) is null, "lost original route").WaitAsync(ct);
            }
            await HostTests.RestartAsync(Service);
            await HostTests.GoneAsync(Service, null, Hosts);
            Service = new Conductor(new ConductorOptions
            {
                DataDirectory = Dir, ServiceId = "native-new", AcpV2 = true, Hosts = Hosts, HostToken = InProcessHosts.Token,
                NativeHistoryRootForTests = selected ? Session : null, FollowNativeHistory = true,
                NativeContinueAdapterForTests = selected ? Name : null, NativeNewAdapterForTests = selected ? null : Name,
                ReplayNativeWork = true, NativePromptKeysForTests = true, CleanupQuietPeriod = TimeSpan.Zero,
            }, [adapter]);
            Hosts.Service = Service;
            await LinkHarness.Until(() => Host.IsLive(Session), "session reattached").WaitAsync(ct);
        }

        internal Task Emit(JsonObject row, string target = Session) => Source!.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = target, ["update"] = row,
        });

        internal Task State(string state) => Emit(new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray(),
            ["stopReason"] = state == "idle" && !Calls.IsEmpty ? "end_turn" : null,
        });

        internal Task Message(string kind, string id, string text) => Emit(new JsonObject
        {
            ["sessionUpdate"] = kind, ["messageId"] = id,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        });

        internal Task<V2Wire> Connect(CancellationToken ct, Wire? wire = null) =>
            ConnectAsync(Service, 2, ct, agent: Name, wire: wire);

        internal Task<JsonNode?> Create(V2Wire client, CancellationToken ct) =>
            client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Dir, ["mcpServers"] = new JsonArray() }, ct);

        internal async Task Active(int count, CancellationToken ct) =>
            await LinkHarness.Until(() => Host.IsLive(Session) && Feed.Clients().Length == count &&
                Feed.Clients().All(c => Feed.HasNativeSubscription(c, Route)), "created native root").WaitAsync(ct);

        internal void NoJournal()
        {
            Assert.IsFalse(File.Exists(Journal), Journal);
            if (Directory.Exists(Path.GetDirectoryName(Journal)))
                Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(Journal)!));
        }

        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeSessionNewAndTwoSendersShareOnlyTheAdapterTranscript(string name, bool early)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name);
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        var opened = await lab.Create(first, ct);
        Assert.AreEqual(Session, (string?)opened?["sessionId"]);
        await lab.Active(1, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        await LinkHarness.Until(() => first.Rows.Count > 0, "early state").WaitAsync(ct);
        Assert.AreEqual("idle", (string?)first.Rows.Single()["state"]);
        CollectionAssert.AreEqual(new[] { "replay_complete", "state_update" },
            second.Rows.Select(row => (string)row["sessionUpdate"]!).ToArray());
        var body = "same user text twice";
        var clients = new[] { first, second };
        for (var i = 1; i <= 2; i++)
        {
            var id = "from-adapter-" + i;
            var sender = clients[i - 1];
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lab.Answer = async (n, _) =>
            {
                await lab.State("running");
                if (early) await lab.Message("user_message", id, "native body");
                received.SetResult();
                await release.Task.WaitAsync(ct);
                return new JsonObject { ["messageId"] = id };
            };
            var rpc = sender.Rpc.SendRequestAsync("session/prompt", Prompt(body), ct);
            try
            {
                await received.Task.WaitAsync(ct);
                if (early)
                    await LinkHarness.Until(() => clients.All(c => c.Rows.Any(r => (string?)r["messageId"] == id)),
                        "native echo before reply").WaitAsync(ct);
                Assert.IsFalse(rpc.IsCompleted, "An echo cannot acknowledge insertion.");
            }
            finally { release.TrySetResult(); }
            Assert.AreEqual(id, (string?)(await rpc)?["messageId"]);
            Assert.IsFalse(lab.Feed.TurnGate.Wait(0), "ACK must reach the client before idle.");
            var call = lab.Calls.Last();
            Assert.IsTrue(JsonNode.DeepEquals(Prompt(body), call), call.ToJsonString());
            if (!early) await lab.Message("user_message", id, "native body");
            await lab.Message("agent_message", "reply-" + i, "reply");
            await lab.State("idle");
            await LinkHarness.Until(() => clients.All(c => c.Rows.Count(r => (string?)r["state"] == "idle") == i + 1),
                "both readers reached idle").WaitAsync(ct);
            foreach (var reader in clients)
            {
                var message = reader.Rows.Single(r => (string?)r["messageId"] == id);
                Assert.AreEqual("native body", (string?)message["content"]![0]!["text"]);
                Assert.AreEqual(i * 2, reader.Rows.Count(r => r["messageId"] is not null));
            }
        }
        foreach (var input in new[] { Keyed(Session, "no-owner", "valid"), Prompt("/unsupported") })
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.Rpc.SendRequestAsync("session/prompt", input, ct));
        Assert.AreEqual(2, lab.Calls.Count);
        Assert.AreEqual(1, lab.New);
        Assert.AreEqual(0, lab.Resumes);
        Assert.AreEqual(1, lab.Hosts.Launches);
        Assert.IsFalse(lab.Service.Store.Get(Session)!.Draft);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("refused", false)]
    [DataRow("refused", true)]
    [DataRow("empty", false)]
    [DataRow("empty", true)]
    [DataRow("injected", false)]
    [DataRow("injected", true)]
    [DataRow("lost", false)]
    [DataRow("lost", true)]
    [DataRow("route", false)]
    [DataRow("route", true)]
    public async Task NativeSessionEchoWithoutAnAdapterReplyNeverAcknowledgesOrResends(string outcome, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: resumed ? "codex-acp" : null);
        await using var first = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        if (resumed) await FollowLab.Open(first, ct);
        else await lab.Create(first, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (_, _) =>
        {
            await lab.Message("user_message", "echo", "work");
            await release.Task.WaitAsync(ct);
            if (outcome == "lost") await lab.Source!.DisposeAsync();
            return outcome switch
            {
                "refused" => throw new JsonRpcException(-32001, "refused by agent"),
                "empty" => new JsonObject { ["messageId"] = " " },
                "injected" => new JsonObject { ["injected"] = true },
                _ => new JsonObject { ["messageId"] = "echo" },
            };
        };
        var rpc = first.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        try
        {
            await LinkHarness.Until(() => watcher.Rows.Any(row => (string?)row["messageId"] == "echo"),
                "watcher received the native update").WaitAsync(ct);
            Assert.IsFalse(rpc.IsCompleted);
            if (outcome == "route")
            {
                var old = lab.Route;
                lab.Host.MarkClosed(Session, old.Rpc);
                lab.Host.MarkLive(Session, old.Rpc);
                Assert.AreSame(old, lab.Route);
            }
        }
        finally { release.TrySetResult(); }
        Exception? error = null;
        try { await rpc; }
        catch (Exception e) when (e is IOException or JsonRpcException) { error = e; }
        Assert.IsNotNull(error);
        if (outcome == "refused") Assert.AreEqual(-32001, ((JsonRpcException)error).Code);
        if (outcome == "route") await lab.State("idle");
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.AreEqual(resumed ? 1 : 0, lab.Resumes);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("cancel", false)]
    [DataRow("cancel", true)]
    [DataRow("reopen", false)]
    [DataRow("reopen", true)]
    [DataRow("disconnect", false)]
    [DataRow("disconnect", true)]
    public async Task NativeSessionQueuedPromptRequiresTheSameReaderAndOpeningAtDispatch(string mode, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: resumed ? "codex-acp" : null);
        await using var first = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        if (resumed) await FollowLab.Open(first, ct);
        else await lab.Create(first, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        await lab.Feed.ForwardGate.WaitAsync(ct);
        Task<JsonNode?> rpc;
        try
        {
            rpc = first.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is not null,
                "queued native prompt").WaitAsync(ct);
            if (mode == "cancel")
            {
                var epoch = lab.Feed.PromptCancelEpoch;
                await watcher.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => lab.Feed.PromptCancelEpoch != epoch, "visible cancellation").WaitAsync(ct);
            }
            else if (mode == "disconnect")
            {
                await first.Rpc.DisposeAsync();
                await LinkHarness.Until(() => lab.Feed.Clients().Length == 1, "sender detached").WaitAsync(ct);
            }
            else
            {
                var route = lab.Route;
                lab.Host.MarkClosed(Session, route.Rpc);
                lab.Host.MarkLive(Session, route.Rpc);
                Assert.AreSame(route, lab.Route);
            }
        }
        finally { lab.Feed.ForwardGate.Release(); }
        Exception? error = null;
        try { await rpc; }
        catch (Exception e) when (e is IOException or JsonRpcException) { error = e; }
        Assert.IsNotNull(error);
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null, "submission released").WaitAsync(ct);
        Assert.IsEmpty(lab.Calls);
        Assert.IsFalse(watcher.Rows.Any(row => row["messageId"] is not null));
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionCreationDoesNotActivateAnUnansweredClient()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = new NativeSessionLab(answering: _ =>
        {
            pending.TrySetResult();
            return release.Task.WaitAsync(ct);
        });
        await using var first = await lab.Connect(ct);
        var creating = lab.Create(first, ct);
        try
        {
            await pending.Task.WaitAsync(ct);
            Assert.IsFalse(creating.IsCompleted);
            Assert.IsEmpty(lab.Feed.Clients());
            Assert.IsEmpty(first.Rows);
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                first.Rpc.SendRequestAsync("session/prompt", Prompt("early"), ct));
            Assert.AreEqual(-32002, error.Code);
            Assert.IsEmpty(lab.Calls);
        }
        finally { release.TrySetResult(); }
        await creating;
        await lab.Active(1, ct);
        await LinkHarness.Until(() => first.Rows.Count > 0, "delivered initial state").WaitAsync(ct);
        Assert.AreEqual("idle", (string?)first.Rows.Single()["state"]);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(first, ct));
        Assert.AreEqual(1, lab.New);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("disconnect", false)]
    [DataRow("disconnect", true)]
    [DataRow("cancel", false)]
    [DataRow("cancel", true)]
    public async Task NativeSessionDispatchOutlivesTheSenderAndKeepsTheActualResult(string outcome, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: resumed ? "codex-acp" : null);
        await using var first = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        if (resumed) await FollowLab.Open(first, ct);
        else await lab.Create(first, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            received.SetResult();
            await release.Task.WaitAsync(ct);
            return new JsonObject { ["messageId"] = "inserted" };
        };
        var rpc = first.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        try
        {
            await received.Task.WaitAsync(ct);
            if (outcome == "disconnect")
            {
                await first.Rpc.DisposeAsync();
                await LinkHarness.Until(() => lab.Feed.Clients().Length == 1, "disconnected sender").WaitAsync(ct);
            }
            else
            {
                var epoch = lab.Feed.PromptCancelEpoch;
                await watcher.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => lab.Feed.PromptCancelEpoch != epoch, "explicit cancellation").WaitAsync(ct);
            }
        }
        finally { release.TrySetResult(); }
        if (outcome == "disconnect") await Assert.ThrowsAsync<IOException>(() => rpc);
        else Assert.AreEqual("inserted", (string?)(await rpc)?["messageId"]);
        await lab.Message("user_message", "inserted", "actual");
        await lab.State("idle");
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null &&
            watcher.Rows.Count(row => (string?)row["state"] == "idle") == 2, "native completion").WaitAsync(ct);
        Assert.AreEqual(1, watcher.Rows.Count(row => (string?)row["messageId"] == "inserted"));
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeSessionCreationDoesNotAuthorizeALaterOpeningOnTheSameHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab();
        await using var first = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        var link = lab.Route;
        await first.Rpc.DisposeAsync();
        await lab.Active(0, ct);
        await using var next = await lab.Connect(ct);
        await FollowLab.Open(next, ct);
        await lab.Active(1, ct);
        Assert.AreSame(link, lab.Route);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => next.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct));
        Assert.IsEmpty(lab.Calls);
        Assert.AreEqual(1, lab.Resumes);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task NativeSessionCloseAfterAckCannotUseThePriorIdle(bool senderCloses, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: resumed ? "codex-acp" : null);
        await using var sender = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        if (resumed) await FollowLab.Open(sender, ct);
        else await lab.Create(sender, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        var closingReader = senderCloses ? sender : watcher;
        var other = senderCloses ? watcher : sender;
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Source!.NotificationHandler = (method, _) =>
        {
            if (method == "session/cancel") cancel.TrySetResult();
            return Task.CompletedTask;
        };
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "inserted" });
        var reply = await sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        Assert.AreEqual("inserted", (string?)reply?["messageId"]);
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).HoldBackFromService(line =>
        {
            if (!line.Contains(NativeHostRead.Key)) return false;
            if (line.Contains("\"changed\"")) wake.TrySetResult();
            return line.Contains("\"rows\"") && page.TrySetResult();
        });
        var closing = FollowLab.Close(closingReader, ct);
        try
        {
            await cancel.Task.WaitAsync(ct);
            await page.Task.WaitAsync(ct);
            // The page sampled by close still ends in the idle state that
            // preceded the insertion. The native source now starts the turn.
            await lab.State("running");
            await lab.Message("user_message", "inserted", "work");
            await wake.Task.WaitAsync(ct);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await LinkHarness.Until(() => other.Rows.Any(r => (string?)r["messageId"] == "inserted"),
            "other reader has the new foreground").WaitAsync(ct);
        await LinkHarness.Until(() => closing.IsCompleted ||
            closingReader.Rows.Any(r => (string?)r["messageId"] == "inserted"), "foreground or premature close").WaitAsync(ct);
        var premature = closing.IsCompleted;
        await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled","background":[]}"""));
        await closing.WaitAsync(ct);
        Assert.IsFalse(premature);
        Assert.AreEqual("cancelled", (string?)closingReader.Rows.Last()["stopReason"]);
        Assert.AreEqual(1, closingReader.Rows.Count(row => (string?)row["messageId"] == "inserted"));
        await lab.Active(1, ct);
        Assert.AreEqual(1, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("revoked")]
    [DataRow("cancelled")]
    [DataRow("current")]
    public async Task NativeSessionChecksTheReaderAtTheActualWrite(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var read = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var ct = limit.Token;
        await using var lab = new NativeSessionLab();
        var wire = new Wire(lab.Service, "queued output");
        await using var first = await lab.Connect(ct, wire);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        var client = lab.Feed.Clients().Single();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains("before-read") && writing.TrySetResult()) await release.Task.WaitAsync(ct);
            if (line.Contains("after-read")) Interlocked.Increment(ref sent);
        });
        var blocked = client.Rpc.SendNotificationAsync("_test/before-read", new JsonObject());
        var current = true;
        Task output;
        try
        {
            await writing.Task.WaitAsync(ct);
            var row = FollowRow("""{"sessionUpdate":"agent_message","messageId":"after-read","content":[]}""");
            output = lab.Feed.SendNativeHistoryAsync(client, [row], () => Volatile.Read(ref current), read.Token);
            Assert.IsFalse(output.IsCompleted);
            if (mode == "revoked") Volatile.Write(ref current, false);
            if (mode == "cancelled") read.Cancel();
        }
        finally { release.TrySetResult(); }
        await blocked.WaitAsync(ct);
        if (mode == "current") await output.WaitAsync(ct);
        else
        {
            try { await output.WaitAsync(ct); Assert.Fail("Unexpected delivery."); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
        }
        Assert.AreEqual(mode == "current" ? 1 : 0, Volatile.Read(ref sent));
        Assert.IsFalse(client.Rpc.IsClosed);
    }

    [TestMethod]
    [DataRow("close", true)]
    [DataRow("cancel", true)]
    [DataRow("close", false)]
    [DataRow("cancel", false)]
    public async Task NativeSessionCancellationCannotReachAReopenedRoute(string action, bool revoke)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab();
        await using var first = await lab.Connect(ct);
        await lab.Create(first, ct);
        await lab.Active(1, ct);
        var route = lab.Route;
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancels = 0;
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains("before-cancel") && writing.TrySetResult()) await release.Task.WaitAsync(ct);
            if (line.Contains("session/cancel")) Interlocked.Increment(ref cancels);
        });
        var blocked = route.Rpc.SendNotificationAsync("_test/before-cancel", new JsonObject());
        Task closing = Task.CompletedTask;
        try
        {
            await writing.Task.WaitAsync(ct);
            if (action == "close") closing = FollowLab.Close(first, ct);
            else await first.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
            await LinkHarness.Until(() => lab.Feed.ForwardGate.CurrentCount == 0, "cancel waiting to write").WaitAsync(ct);
            if (revoke)
            {
                lab.Host.MarkClosed(Session, route.Rpc);
                lab.Host.MarkLive(Session, route.Rpc);
                Assert.AreSame(route, lab.Route);
            }
        }
        finally { release.TrySetResult(); }
        await blocked.WaitAsync(ct);
        if (revoke && action == "close")
        {
            try { await closing.WaitAsync(ct); Assert.Fail("The previous route has gone."); }
            catch (Exception ex) when (ex is IOException or JsonRpcException) { }
        }
        else await closing.WaitAsync(ct);
        await lab.Feed.ForwardGate.WaitAsync(ct);
        lab.Feed.ForwardGate.Release();
        Assert.AreEqual(revoke ? 0 : 1, Volatile.Read(ref cancels));
        Assert.IsNull(lab.Service.Store.Get(Session)!.Hold, "Native control must not create a mailbox hold.");
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("collision")]
    [DataRow("overflow")]
    [DataRow("no-state")]
    public async Task NativeSessionNewRequiresACurrentOpeningAndResumableState(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(ring: 2);
        await using var first = await lab.Connect(ct);
        if (mode == "collision")
            lab.Service.Store.Update(Session, lab.Name, r => { r.Draft = false; r.Cwd = "previous"; }, durable: true);
        lab.BeforeNew = async _ =>
        {
            if (mode != "no-state")
                for (int i = 0; i < (mode == "overflow" ? 4 : 1); i++) await lab.State("idle");
        };
        if (mode == "no-state")
        {
            await lab.Create(first, ct);
            await lab.Active(1, ct);
            await using var watcher = await lab.Connect(ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(watcher, ct));
            Assert.IsEmpty(watcher.Rows);
            await lab.State("idle");
            await LinkHarness.Until(() => first.Rows.Count > 0, "initial idle").WaitAsync(ct);
            await FollowLab.Open(watcher, ct);
            await lab.Active(2, ct);
            Assert.AreEqual(0, lab.Resumes);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(first, ct));
            Assert.IsEmpty(first.Rows);
            Assert.IsEmpty(lab.Feed.Clients());
            if (mode == "collision") Assert.AreEqual("previous", lab.Service.Store.Get(Session)!.Cwd);
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }
}
