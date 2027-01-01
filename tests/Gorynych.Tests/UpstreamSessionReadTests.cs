using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamSessionReadTests
{
    const string Session = "external-writer";
    static readonly string Cwd = Path.GetTempPath();

    sealed class Preview(bool v2, ManualTime clock, bool v1Fallback, bool reopen, bool expireAtRelease, bool timeoutAtRelease) : IAgentAdapter
    {
        public string Name => v2 || v1Fallback ? "codex-acp" : "claude-acp";
        public string DisplayName => Name;
        public PromptCapabilities PromptCapabilities { get; } = new();
        public volatile bool Held = true;
        public bool OldCompactionOnReread;
        public int Opens, Reads, Probes, Prompts;
        public readonly TaskCompletionSource DeltaStaged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CommitDelta = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource StalledFinalRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource FinalStaged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CommitFinal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentInstance> StartAsync(CancellationToken ct)
        {
            var adapter = new ScriptedAdapter(Name, HandleAsync);
            return UpstreamV2Adapter.Project(await adapter.StartAsync(ct), Name, clock, preferV2: v2 || v1Fallback,
                holder: _ => { Interlocked.Increment(ref Probes); return Held; });
        }

        async Task<JsonNode?> HandleAsync(ScriptedAgent agent, JsonRpcRequest request, CancellationToken ct)
        {
            Task Update(JsonObject update) => agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                new JsonObject { ["sessionId"] = Session, ["update"] = update });

            Task Text(string id, string text, string kind = "agent_message_chunk") => Update(new JsonObject
            {
                ["sessionUpdate"] = kind, ["messageId"] = id, ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            });

            Task Cursor(string cursor) => Update(new JsonObject
            {
                ["sessionUpdate"] = "cursor_update", ["cursorId"] = cursor, ["capabilities"] = new JsonObject { ["read"] = new JsonObject() },
            });

            async Task Complete(string? title)
            {
                await Cursor("replay-cursor");
                if (v2) await Update(new JsonObject { ["sessionUpdate"] = "replay_complete" });
                await Update(new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = title });
            }

            async Task Initial(bool reread = false)
            {
                await Text("user", "original prompt", "user_message_chunk");
                if (reread && OldCompactionOnReread)
                    await Update(new JsonObject { ["sessionUpdate"] = "compaction_update", ["compactionId"] = "old-compaction", ["status"] = "completed" });
                await Text("initial", "original reply");
            }

            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    Assert.IsInstanceOfType<JsonObject>(request.Params?["clientCapabilities"]?["session"]?["cursors"]);
                    if (v1Fallback && (int?)request.Params?["protocolVersion"] == 2)
                        throw new JsonRpcException(-32022, "V2 is unavailable");
                    Assert.AreEqual(v2 ? 2 : 1, (int?)request.Params?["protocolVersion"]);
                    return JsonNode.Parse(v2
                        ? """{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{"prompt":{},"resume":{},"close":{}}},"_meta":{"sessionRead":{"supported":true}}}"""
                        : """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"close":{}}},"_meta":{"sessionRead":{"supported":true,"filters":{"subagents":{}}}}}""");
                case AcpMethods.Agent.SessionLoad:
                case AcpMethods.Agent.SessionResume:
                    Assert.AreEqual(v2 ? AcpMethods.Agent.SessionResume : AcpMethods.Agent.SessionLoad, request.Method);
                    Interlocked.Increment(ref Opens);
                    if (Held) throw new JsonRpcException(JsonRpcException.InvalidRequest, "active writer", new JsonObject
                    {
                        ["reason"] = "thread_active_writer", ["held"] = new JsonObject { ["entrypoint"] = "cli" },
                    });
                    await Initial();
                    await Cursor("inside-writable-replay");
                    await Text("delta", "new reply");
                    await Text("late", "latest reply");
                    await Text("final", "final reply");
                    await Complete("renamed elsewhere");
                    return new JsonObject();
                case "_session/read":
                    Assert.AreEqual(Cwd, (string?)request.Params?["cwd"]);
                    Assert.AreEqual(Name == "claude-acp" ? "status" : null, (string?)request.Params?["filters"]?["subagents"]);
                    var read = Interlocked.Increment(ref Reads);
                    var from = request.Params!["replayFrom"]!;
                    Assert.AreEqual(read is 1 or 5 || read == 7 && expireAtRelease ? "start" : "cursor", (string?)from["type"]);
                    if (read == 1)
                    {
                        await Initial();
                        await Complete("original name");
                        return new JsonObject { ["cursorId"] = "one" };
                    }
                    if (read == 2)
                    {
                        Assert.AreEqual("one", (string?)from["cursorId"]);
                        await Text("delta", "new reply");
                        DeltaStaged.TrySetResult();
                        await CommitDelta.Task.WaitAsync(ct);
                        await Complete("original name");
                        return new JsonObject { ["cursorId"] = "two" };
                    }
                    if (read == 3)
                    {
                        Assert.AreEqual("two", (string?)from["cursorId"]);
                        await Complete(null);
                        return new JsonObject { ["cursorId"] = "two" };
                    }
                    if (read == 4)
                    {
                        Assert.AreEqual("two", (string?)from["cursorId"]);
                        await Text("bad", "failed read");
                        throw new JsonRpcException(JsonRpcException.InvalidParams, "invalid", new JsonObject { ["reason"] = "invalid_cursor" });
                    }
                    if (read == 5 || read == 7 && expireAtRelease)
                    {
                        await Initial(reread: true);
                        await Text("delta", "new reply");
                        await Text("late", "latest reply");
                        if (read == 5 && reopen)
                        {
                            await Complete("renamed elsewhere");
                            return new JsonObject { ["cursorId"] = "three" };
                        }
                    }
                    if (read == 6)
                    {
                        Assert.AreEqual("three", (string?)from["cursorId"]);
                        if (expireAtRelease)
                        {
                            await Text("bad", "failed read");
                            throw new JsonRpcException(JsonRpcException.InvalidParams, "invalid", new JsonObject { ["reason"] = "invalid_cursor" });
                        }
                        if (timeoutAtRelease)
                        {
                            await Text("bad", "failed read");
                            StalledFinalRead.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                    }
                    if (timeoutAtRelease)
                        Assert.AreEqual("three", (string?)from["cursorId"], "retry uses the last committed cursor");
                    Assert.AreEqual(!reopen ? 5 : expireAtRelease || timeoutAtRelease ? 7 : 6, read, "release asks for a final batch");
                    await Text("final", "final reply");
                    FinalStaged.TrySetResult();
                    await CommitFinal.Task.WaitAsync(ct);
                    await Complete("renamed elsewhere");
                    return new JsonObject { ["cursorId"] = "four" };
                case AcpMethods.Agent.SessionPrompt:
                    Interlocked.Increment(ref Prompts);
                    if (v2)
                    {
                        request.AfterResult(async () =>
                        {
                            await Update(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" });
                            await Update(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn" });
                        });
                        return new JsonObject { ["messageId"] = "mine" };
                    }
                    await Cursor("live-before");
                    await Text("our-reply", "reply from the retaken writer");
                    await Cursor("live-after");
                    return new JsonObject { ["stopReason"] = "end_turn" };
                case AcpMethods.Agent.SessionClose:
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        }
    }

    static JsonRpcException HeldRefusal() => new(JsonRpcException.InvalidRequest, "active writer",
        new JsonObject { ["reason"] = "thread_active_writer", ["held"] = new JsonObject { ["entrypoint"] = "cli" } });

    static Task ReplyAsync(ScriptedAgent agent, string id, string text) =>
        agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
        {
            ["sessionId"] = id,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            },
        });

    sealed class ReadLink(AgentInstance instance, JsonRpcConnection rpc) : IAsyncDisposable
    {
        public ConcurrentQueue<string> Updates { get; } = new();
        public readonly TaskCompletionSource Writable = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<ReadLink> ConnectAsync(ScriptedAdapter adapter, ManualTime clock, CancellationToken ct,
            Func<string, bool?>? holder = null, bool preferV2 = false)
        {
            var instance = UpstreamV2Adapter.Project(await adapter.StartAsync(ct), adapter.Name, clock,
                preferV2: preferV2, holder: holder ?? (_ => true));
            var rpc = new JsonRpcConnection(instance.Input, instance.Output, "read-only test");
            var link = new ReadLink(instance, rpc);
            try
            {
                rpc.NotificationHandler = (_, args) =>
                {
                    if ((string?)args?["update"]?["content"]?["text"] is { } text) link.Updates.Enqueue(text);
                    if ((string?)args?["update"]?["_meta"]?[GorynychProtocol.MetaInteractivity] == GorynychProtocol.InteractivityFull)
                        link.Writable.TrySetResult();
                    return Task.CompletedTask;
                };
                rpc.Start();
                await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["clientInfo"] = new JsonObject { ["name"] = "read-only test", ["version"] = "1" },
                    ["clientCapabilities"] = new JsonObject(),
                }, ct);
                return link;
            }
            catch
            {
                await link.DisposeAsync();
                throw;
            }
        }

        public Task<JsonNode?> OpenAsync(string id, CancellationToken ct, string? cwd = null) =>
            rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = id, ["cwd"] = cwd ?? Cwd }, ct);

        public Task<JsonNode?> CloseAsync(string id, CancellationToken ct) =>
            rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id }, ct);

        public async ValueTask DisposeAsync()
        {
            await rpc.DisposeAsync();
            await instance.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RepeatedNativePreviewsUsePerChildReplayBoundariesEvenWhenAnObserverThrows()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var ingress = new NativeIngress(64, 65536);
        var observed = new ConcurrentQueue<NativeSessionUpdate>();
        var bindings = new ConcurrentQueue<NativePromptBinding>();
        var adapter = new ScriptedAdapter("codex-acp", async (agent, request, token) =>
        {
            Task Emit(string id, string json) => agent.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = id, ["update"] = JsonNode.Parse(json) });
            const string done = """{"sessionUpdate":"replay_complete"}""";
            switch (request.Method)
            {
                case "initialize": return ReadInitialization(true);
                case "_session/read":
                    await Emit(Session, """{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}""");
                    await Emit(Session, done);
                    await Emit("child", """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"old"}}""");
                    await Emit("child", done);
                    await Emit("child", """{"sessionUpdate":"state_update","state":"idle"}""");
                    return new JsonObject();
                case "session/resume":
                    await Emit(Session, done);
                    return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    await Emit(Session, """{"sessionUpdate":"user_message_chunk","messageId":"u","content":{"type":"text","text":"hello"}}""");
                    await Emit(Session, """{"sessionUpdate":"state_update","state":"running"}""");
                    await Emit(Session, """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""");
                    return new JsonObject { ["messageId"] = "u" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });
        await using var instance = UpstreamV2Adapter.Project(await adapter.StartAsync(ct), adapter.Name,
            holder: _ => false, ingress: ingress, observeNative: row =>
            {
                observed.Enqueue(row);
                if ((string?)row.Update["sessionUpdate"] == "replay_complete") throw new InvalidOperationException();
            }, observeBinding: binding => { bindings.Enqueue(binding); throw new InvalidOperationException(); });
        await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "preview observations");
        rpc.NotificationHandler = (_, _) => Task.CompletedTask;
        rpc.Start();
        await rpc.SendRequestAsync("initialize", JsonNode.Parse("""
            {"protocolVersion":1,"clientInfo":{"name":"preview","version":"1"},"clientCapabilities":{}}
            """), ct);
        for (int i = 0; i < 2; i++)
        {
            await rpc.SendRequestAsync(GorynychProtocol.MethodCatchUp, new JsonObject
            {
                ["sessionId"] = Session, ["cwd"] = Cwd,
                ["_meta"] = new JsonObject { [UpstreamV2Connection.PreviewHistory] = true },
            }, ct);
            var rows = observed.ToArray();
            Assert.HasCount(5, rows);
            Assert.IsNull(ingress.ReadReplay(Session));
            Assert.IsTrue(ingress.Read(Session).Gap);
            Assert.IsTrue(rows[0].History);
            Assert.IsFalse(rows[1].History);
            Assert.IsTrue(rows.Skip(2).All(r => r.OwnerSessionId == Session && r.SessionId == "child"));
            Assert.IsTrue(rows[2].History);
            Assert.IsFalse(rows[3].History);
            Assert.IsFalse(rows[4].History);
            observed.Clear();
        }
        await rpc.SendRequestAsync("session/load", new JsonObject
            { ["sessionId"] = Session, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() }, ct);
        var reply = await rpc.SendRequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = Session,
            ["prompt"] = JsonNode.Parse("""[{"type":"text","text":"hello"}]"""),
        }, ct);
        Assert.AreEqual("end_turn", (string?)reply?["stopReason"]);
        Assert.AreEqual("u", bindings.Single().NativeMessageId);
    }

    static JsonObject ReadInitialization(bool v2 = false)
    {
        var init = new JsonObject
        {
            ["protocolVersion"] = v2 ? 2 : 1,
            ["_meta"] = new JsonObject { ["sessionRead"] = new JsonObject { ["supported"] = true } },
        };
        if (v2) init["info"] = new JsonObject { ["name"] = "fake", ["version"] = "2" };
        return init;
    }

    [TestMethod]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    public async Task MissingDirectoryRequiresAnExplicitRefusalAndRecoversAfterRestore(string name, bool v2)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualTime();
        var cwd = Path.Combine(Cwd, Guid.NewGuid().ToString("N"));
        var reads = 0;
        var adapter = new ScriptedAdapter(name, async (agent, request, ct) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return ReadInitialization(v2);
            if (request.Method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
            {
                var id = (string?)request.Params?["sessionId"];
                if (id == "supported")
                {
                    if (v2)
                        await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                        {
                            ["sessionId"] = id,
                            ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                        });
                    return new JsonObject();
                }
                throw new JsonRpcException(JsonRpcException.InvalidParams, "rejected",
                    new JsonObject { ["cwd"] = id == "other" ? Cwd : cwd });
            }
            Assert.AreEqual("_session/read", request.Method);
            Assert.AreEqual(cwd, (string?)request.Params?["cwd"]);
            Interlocked.Increment(ref reads);
            await ReplyAsync(agent, Session, "stored reply");
            return new JsonObject { ["cursorId"] = "first" };
        });
        await using var link = await ReadLink.ConnectAsync(adapter, clock, limit.Token, _ => false, v2);
        await link.OpenAsync("supported", limit.Token, cwd);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => link.OpenAsync("other", limit.Token, cwd));
        var meta = (await link.OpenAsync(Session, limit.Token, cwd))!["_meta"]!.AsObject();
        Assert.AreEqual(GorynychProtocol.InteractivityReadOnly, (string?)meta[GorynychProtocol.MetaInteractivity]);
        Assert.Contains(cwd, (string)meta[GorynychProtocol.MetaInteractivityReason]!);
        Assert.IsFalse(meta.ContainsKey(GorynychProtocol.MetaOpenElsewhere));
        CollectionAssert.AreEqual(new[] { "stored reply" }, link.Updates.ToArray());
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsFalse(link.Writable.Task.IsCompleted);
        Directory.CreateDirectory(cwd);
        try
        {
            while (!link.Writable.Task.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(4));
                await Task.Delay(10, limit.Token);
            }
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => link.OpenAsync(Session, limit.Token, cwd));
            Assert.AreEqual(1, reads);
        }
        finally { Directory.Delete(cwd); }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public Task ReopenWaitsForTheCancelledReadBeforeAcceptingNativeReplay(bool v2, bool peerHangs) =>
        CheckCancelledReadAsync(v2, peerHangs, waitForPoll: false);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PollAfterTimedOutOpenUsesTheLastCommittedCursor(bool v2) =>
        CheckCancelledReadAsync(v2, peerHangs: true, waitForPoll: true);

    static async Task CheckCancelledReadAsync(bool v2, bool peerHangs, bool waitForPoll)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new ManualTime();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFrameWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0, reads = 0;
        string? retryCursor = null;
        var adapter = new ScriptedAdapter(v2 ? "codex-acp" : "claude-acp", async (agent, request, ct) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return ReadInitialization(v2);
            if (request.Method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
            {
                if (Interlocked.Increment(ref opens) == 1) throw HeldRefusal();
                // This host accepts an open immediately, even while the cancelled read is pending.
                await ReplyAsync(agent, Session, "native replay");
                if (v2)
                    await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = Session,
                        ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                    });
                return new JsonObject();
            }
            Assert.AreEqual("_session/read", request.Method);
            int read = Interlocked.Increment(ref reads);
            if (read == 1) return new JsonObject { ["cursorId"] = "first" };
            // A timed-out open leaves the reader active. Its next poll
            // can win the race with the next open. Only read 2 was cancelled
            // by the first reopen and may emit the frame under test.
            if (read > 2)
            {
                retryCursor = (string?)request.Params?["replayFrom"]?["cursorId"];
                await ReplyAsync(agent, Session, "fresh poll");
                return new JsonObject { ["cursorId"] = "next" };
            }
            using var registration = ct.Register(() => cancelled.TrySetResult());
            staged.TrySetResult();
            await settle.Task.WaitAsync(limit.Token);
            await ReplyAsync(agent, Session, "late cancelled replay");
            lateFrameWritten.TrySetResult();
            ct.ThrowIfCancellationRequested();
            return new JsonObject { ["cursorId"] = "late" };
        });
        await using var link = await ReadLink.ConnectAsync(adapter, clock, limit.Token, preferV2: v2);
        await link.OpenAsync(Session, limit.Token);
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(4)) > 0, "the reader is scheduled");
        clock.Advance(TimeSpan.FromSeconds(4));
        await staged.Task.WaitAsync(limit.Token);

        var opening = link.OpenAsync(Session, limit.Token);
        await cancelled.Task.WaitAsync(limit.Token);
        await LinkHarness.Until(() =>
            clock.WaitingFor(TimeSpan.FromSeconds(4)) > 0 && clock.WaitingFor(UpstreamV2Connection.ReadTimeout) > 0,
            "the poll gave up its deadline and the open is waiting for the wire response");
        var slowCancellation = TimeSpan.FromSeconds(2);
        clock.Advance(slowCancellation);
        Assert.IsFalse(opening.IsCompleted, "a slow cancellation leaves the original open waiting");
        Assert.AreEqual(1, opens, "the native open must not overtake the cancelled read");
        if (peerHangs)
        {
            clock.Advance(UpstreamV2Connection.ReadTimeout - slowCancellation);
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening);
            Assert.AreEqual(JsonRpcException.InternalError, error.Code);
            Assert.AreEqual(1, opens, "the deadline also preserves the replay boundary");
        }

        if (waitForPoll)
        {
            // Advancing to the open timeout also wakes the poll timer.
            // If control still held the gate, the loop scheduled a new tick.
            var tick = TimeSpan.FromSeconds(4);
            bool PollStarted() => clock.WaitingFor(UpstreamV2Connection.ReadTimeout) > 0;
            await LinkHarness.Until(() => PollStarted() || clock.WaitingFor(tick) > 0, "follow after timeout");
            if (!PollStarted()) clock.Advance(tick);
            await LinkHarness.Until(PollStarted, "the next poll is waiting for the cancelled read");
            Assert.AreEqual(2, Volatile.Read(ref reads));
        }
        settle.TrySetResult();
        await lateFrameWritten.Task.WaitAsync(limit.Token);
        if (waitForPoll)
        {
            await LinkHarness.Until(() => link.Updates.Contains("fresh poll"), "third read published");
            Assert.AreEqual(3, Volatile.Read(ref reads));
            Assert.AreEqual("first", retryCursor);
        }
        if (peerHangs) await link.OpenAsync(Session, limit.Token);
        else await opening;
        Assert.AreEqual(2, opens);
        Assert.IsTrue(link.Updates.Contains("native replay"));
        Assert.IsFalse(link.Updates.Contains("late cancelled replay"));
    }

    [TestMethod]
    [DataRow("close")]
    [DataRow("reopen")]
    [DataRow("deadline")]
    public async Task ABlockedPollDoesNotBlockOtherSessionsAndSendsCancel(string release)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new ManualTime();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLateFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFrameWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var adapter = new ScriptedAdapter("claude-acp", async (agent, request, ct) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return ReadInitialization();
            if (request.Method == AcpMethods.Agent.SessionLoad)
            {
                if (release == "reopen" && cancelled.Task.IsCompleted) return new JsonObject();
                throw HeldRefusal();
            }
            Assert.AreEqual("_session/read", request.Method);
            var id = (string)request.Params!["sessionId"]!;
            if (id == "independent")
            {
                await ReplyAsync(agent, id, "independent history");
                return new JsonObject { ["cursorId"] = "other" };
            }
            int read = Interlocked.Increment(ref reads);
            if (read == 2)
            {
                await ReplyAsync(agent, id, "abandoned read");
                using var registered = ct.Register(() => cancelled.TrySetResult());
                staged.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException)
                {
                    if (release == "close") await allowLateFrame.Task.WaitAsync(limit.Token);
                    await ReplyAsync(agent, id, "late abandoned read");
                    lateFrameWritten.TrySetResult();
                    throw;
                }
            }
            if (read == 3)
            {
                Assert.AreEqual("first", (string?)request.Params?["replayFrom"]?["cursorId"]);
                await ReplyAsync(agent, id, "retried from committed cursor");
            }
            return new JsonObject { ["cursorId"] = "first" };
        });
        await using var link = await ReadLink.ConnectAsync(adapter, clock, limit.Token);
        await link.OpenAsync(Session, limit.Token);
        await LinkHarness.Until(() => clock.Waiting > 0, "the first poll is scheduled");
        clock.Advance(TimeSpan.FromSeconds(4));
        await staged.Task.WaitAsync(limit.Token);

        await link.OpenAsync("independent", limit.Token);
        Assert.IsTrue(link.Updates.Contains("independent history"));
        Assert.IsFalse(cancelled.Task.IsCompleted, "the other session did not cancel this read");
        if (release == "close")
        {
            await link.CloseAsync(Session, limit.Token);
            allowLateFrame.TrySetResult();
        }
        else if (release == "reopen")
        {
            var opened = await link.OpenAsync(Session, limit.Token);
            Assert.IsNull(opened?["_meta"], "the new native open succeeded");
        }
        else
            clock.Advance(UpstreamV2Connection.ReadTimeout);

        await cancelled.Task.WaitAsync(limit.Token);
        await lateFrameWritten.Task.WaitAsync(limit.Token);
        Assert.IsFalse(link.Updates.Contains("abandoned read"));
        if (release == "deadline")
        {
            // The other session's timer fired with the deadline. Wait for both polls to rearm.
            await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(4)) >= 2, "both readers have scheduled their next poll");
            clock.Advance(TimeSpan.FromSeconds(4));
            await LinkHarness.Until(() => link.Updates.Contains("retried from committed cursor"), "the timed-out reader resumed");
        }
        else
        {
            // A second session's replay puts a response after the abandoned frames.
            await link.OpenAsync("independent", limit.Token);
        }
        Assert.IsFalse(link.Updates.Contains("late abandoned read"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedReopenKeepsTheOldReaderAndItsCursor(bool failsInRead)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new ManualTime();
        int opens = 0, reads = 0;
        var adapter = new ScriptedAdapter("claude-acp", async (agent, request, _) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return ReadInitialization();
            if (request.Method == AcpMethods.Agent.SessionLoad)
            {
                if (Interlocked.Increment(ref opens) == 2 && !failsInRead)
                    throw new JsonRpcException(JsonRpcException.InternalError, "native reopen failed");
                throw HeldRefusal();
            }
            Assert.AreEqual("_session/read", request.Method);
            int read = Interlocked.Increment(ref reads);
            if (read == 1) return new JsonObject { ["cursorId"] = "old" };
            if (failsInRead && read == 2)
            {
                Assert.AreEqual("start", (string?)request.Params?["replayFrom"]?["type"]);
                await ReplyAsync(agent, Session, "failed reopen replay");
                throw new JsonRpcException(JsonRpcException.InternalError, "fallback read failed");
            }
            Assert.AreEqual("old", (string?)request.Params?["replayFrom"]?["cursorId"]);
            await ReplyAsync(agent, Session, "the old reader followed");
            return new JsonObject { ["cursorId"] = "next" };
        });
        await using var link = await ReadLink.ConnectAsync(adapter, clock, limit.Token);
        await link.OpenAsync(Session, limit.Token);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => link.OpenAsync(Session, limit.Token));

        await LinkHarness.Until(() => clock.Waiting > 0, "old reader still scheduled");
        clock.Advance(TimeSpan.FromSeconds(4));
        await LinkHarness.Until(() => link.Updates.Contains("the old reader followed"), "the original cursor still follows");
        Assert.IsFalse(link.Updates.Contains("failed reopen replay"));
    }

    [TestMethod]
    public void ClaudeRegistryReadsOnlyLiveMatchingRecordsAndSkipsItsOwnProcess()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
            Assert.Inconclusive("Claude registry support is platform-specific");
        var directory = TestDirs.New();
        var now = DateTimeOffset.UtcNow;
        var pid = Environment.ProcessId;
        var file = Path.Combine(directory, $"{pid}.json");
        var record = new JsonObject
        {
            ["pid"] = pid, ["sessionId"] = Session, ["startedAt"] = now.ToUnixTimeMilliseconds(),
        };
        var probe = new ClaudeSessionWriters(directory, ownAdapter: null);

        File.WriteAllText(file, record.ToJsonString());
        Assert.AreEqual(true, probe.IsHeld(Session, now));
        Assert.AreEqual(false, new ClaudeSessionWriters(directory, pid).IsHeld(Session, now));
        Assert.AreEqual(false, probe.IsHeld("a different session", now));

        record["pidDomain"] = "a foreign domain";
        File.WriteAllText(file, record.ToJsonString());
        Assert.AreEqual(false, probe.IsHeld(Session, now));

        record.Remove("pidDomain");
        record["startedAt"] = now.AddDays(-2).ToUnixTimeMilliseconds();
        File.WriteAllText(file, record.ToJsonString());
        Assert.AreEqual(false, probe.IsHeld(Session, now));
        Assert.AreEqual(record.ToJsonString(), File.ReadAllText(file));

        File.WriteAllText(file, """{"pid":""");
        Assert.IsNull(probe.IsHeld(Session, now), "a partial registry record is unknown");
        File.WriteAllText(file, record.ToJsonString());
        Assert.AreEqual(false, probe.IsHeld(Session, now), "a later complete scan can confirm release");
        Assert.IsNull(new ClaudeSessionWriters(Path.Combine(directory, "absent"), null).IsHeld(Session, now));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Release during history alignment")]
    [DataRow(true, DisplayName = "Release before applying the open response")]
    public async Task ReleaseDuringFirstImportCatchesUpWhenTheRouteBecomesLive(bool beforeApply)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var clock = new ManualTime();
        var preview = new Preview(v2: false, clock, v1Fallback: false, reopen: false, expireAtRelease: false, timeoutAtRelease: false);
        var importing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var imports = 0;
        async Task HoldImportAsync()
        {
            importing.TrySetResult();
            await finishImport.Task.WaitAsync(ct);
        }

        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(),
            ServiceId = "test-service",
            Time = clock,
            CatchingUp = async _ =>
            {
                if (!beforeApply && Interlocked.Increment(ref imports) == 1) await HoldImportAsync();
            },
        }, [preview]);
        if (beforeApply) service.BeforeUpstreamConfigRestoreForTests = HoldImportAsync;
        service.Store.Update(Session, preview.Name, row => row.Cwd = Cwd);
        await using var client = await TestClient.ConnectAsync(service, agent: preview.Name);

        var opening = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = Cwd }, ct);
        await importing.Task.WaitAsync(ct);
        var feed = service.Feed(Session);
        Assert.AreEqual(!beforeApply, feed.OpenedReadOnly);
        Assert.IsNull(service.Agents[preview.Name].RouteOf(Session));

        preview.Held = false;
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(4)) > 0, "the reader is scheduled during import");
        clock.Advance(TimeSpan.FromSeconds(4));
        await LinkHarness.Until(() => feed.PendingReadOnlyRelease is not null, "release is recorded before the route is live");
        Assert.AreEqual(1, preview.Reads);
        Assert.IsNull(service.Agents[preview.Name].RouteOf(Session));

        finishImport.TrySetResult();
        var opened = await opening;
        Assert.AreEqual("read-only", (string?)opened?["_meta"]?[GorynychProtocol.MetaInteractivity]);
        await preview.DeltaStaged.Task.WaitAsync(ct);
        Assert.IsNotNull(feed.ReadOnly);
        preview.CommitDelta.TrySetResult();
        await LinkHarness.Until(() => client.Snapshot().Any(update =>
            (string?)update["_meta"]?[GorynychProtocol.MetaInteractivity] == "full"), "release is applied without another open");

        var updates = client.Snapshot();
        int reply = Array.FindIndex(updates, update => (string?)update["content"]?["text"] == "new reply");
        int full = Array.FindIndex(updates, update => (string?)update["_meta"]?[GorynychProtocol.MetaInteractivity] == "full");
        Assert.IsTrue(reply >= 0 && reply < full);
        Assert.AreEqual(1, preview.Opens);
        Assert.AreEqual(2, preview.Reads);
    }

    [TestMethod]
    [DataRow(false, true, false, true, false, false, DisplayName = "Claude v1")]
    [DataRow(true, false, false, true, false, false, DisplayName = "Codex v2 in process")]
    [DataRow(true, true, false, true, false, false, DisplayName = "Codex v2 hosted")]
    [DataRow(false, true, true, true, false, false, DisplayName = "Codex v1 negotiation fallback")]
    [DataRow(false, true, false, false, false, false, DisplayName = "Release after poll invalidates cursor")]
    [DataRow(true, true, false, true, true, false, DisplayName = "Release read invalidates cursor")]
    [DataRow(false, false, false, true, false, true, DisplayName = "Release read times out, then retries")]
    public async Task HeldSessionFollowsCommittedReadsAndRetakesAfterRelease(
        bool v2, bool hosted, bool v1Fallback, bool reopen, bool expireAtRelease, bool timeoutAtRelease)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        var clock = new ManualTime();
        var preview = new Preview(v2, clock, v1Fallback, reopen, expireAtRelease, timeoutAtRelease);
        preview.OldCompactionOnReread = v2 && reopen;
        var hosts = hosted ? new InProcessHosts(_ => preview) : null;
        var directory = TestDirs.New();
        await using var service = hosts?.Conductor(directory, preview) ??
            new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "test-service", Time = clock }, [preview]);
        if (hosts is not null) hosts.Service = service;

        service.Store.Update(Session, preview.Name, row => row.Cwd = Cwd);
        await using var client = await TestClient.ConnectAsync(service, agent: preview.Name);
        Task<JsonNode?> Open() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = Cwd }, ct);

        bool Received(string field, string expected)
        {
            lock (client.Updates)
                return client.Updates.Any(update => (string?)(field switch
                {
                    "text" => update["content"]?["text"],
                    GorynychProtocol.MetaInteractivity => update["_meta"]?[field],
                    _ => update[field],
                }) == expected);
        }

        async Task Poll()
        {
            await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(4)) > 0, "the reader is scheduled");
            clock.Advance(TimeSpan.FromSeconds(4));
        }

        var opened = await Open();
        Assert.IsTrue(service.Agents[preview.Name].CatchesUp);
        Assert.AreEqual("read-only", (string?)opened?["_meta"]?[GorynychProtocol.MetaInteractivity]);
        Assert.AreEqual(preview.Name == "codex-acp" ? "another Codex client" : "Claude Code in a terminal",
            (string?)opened?["_meta"]?[GorynychProtocol.MetaOpenElsewhere]);
        await LinkHarness.Until(() => Received("text", "original reply"), "history replay from a held session");
        Assert.IsFalse(Received("sessionUpdate", "cursor_update"));
        Assert.IsFalse(Received("sessionUpdate", "replay_complete"));
        Assert.AreEqual(0, preview.Prompts);

        await Poll();
        await preview.DeltaStaged.Task.WaitAsync(ct);
        Assert.IsFalse(Received("text", "new reply"), "a read is staged until it succeeds");
        preview.CommitDelta.TrySetResult();
        await LinkHarness.Until(() => Received("text", "new reply"), "the committed poll delta");
        await Poll();
        await LinkHarness.Until(() =>
        {
            lock (client.Updates)
                return client.Updates.Any(update => (string?)update["sessionUpdate"] == "session_info_update" &&
                    update.TryGetPropertyValue("title", out var title) && title is null);
        }, "title clear after an unchanged cursor");
        await LinkHarness.Until(() => service.Store.Get(Session)?.Title is null, "the native title cleared in the list");
        await Poll();
        await LinkHarness.Until(() => preview.Reads == 4 && clock.WaitingFor(TimeSpan.FromSeconds(4)) > 0,
            "the invalid cursor was observed");
        Assert.IsFalse(Received("text", "failed read"));
        await Poll();
        await LinkHarness.Until(() => preview.Probes == 5, "holder still monitored after an invalid cursor");
        Assert.AreEqual(4, preview.Reads);

        if (reopen)
        {
            Assert.AreEqual("read-only", (string?)(await Open())?["_meta"]?[GorynychProtocol.MetaInteractivity]);
            Assert.AreEqual(5, preview.Reads, "the same client can reopen and read from start");
            await LinkHarness.Until(() => Received("text", "latest reply"), "the fresh read catches up");
            Assert.IsFalse(Received("compactionId", "old-compaction"), "an old marker is not published after the journaled reply");
        }

        preview.Held = false;
        await Poll();
        if (timeoutAtRelease)
        {
            await preview.StalledFinalRead.Task.WaitAsync(ct);
            clock.Advance(UpstreamV2Connection.ReadTimeout);
            await LinkHarness.Until(() => clock.WaitingFor(Conductor.WritableCatchUpRetry) > 0, "catch-up retry scheduled");
            Assert.IsNotNull(service.Feed(Session).ReadOnly, "a failed catch-up leaves the session read-only");
            Assert.IsFalse(Received(GorynychProtocol.MetaInteractivity, "full"));
            Assert.IsFalse(Received("text", "failed read"));
            clock.Advance(Conductor.WritableCatchUpRetry);
        }
        await preview.FinalStaged.Task.WaitAsync(ct);
        Assert.IsFalse(Received("text", "final reply"), "the final read is staged until it succeeds");
        Assert.IsFalse(Received(GorynychProtocol.MetaInteractivity, "full"), "release waits for catch-up");
        preview.CommitFinal.TrySetResult();
        await LinkHarness.Until(() => Received(GorynychProtocol.MetaInteractivity, "full"), "release signaled after catch-up");
        Assert.IsFalse(Received("compactionId", "old-compaction"), "the read-only catch-up does not publish an old marker");
        lock (client.Updates)
        {
            var updates = client.Updates.ToList();
            int final = updates.FindIndex(update => (string?)update["content"]?["text"] == "final reply");
            int full = updates.FindIndex(update => (string?)update["_meta"]?[GorynychProtocol.MetaInteractivity] == "full");
            Assert.IsTrue(final >= 0 && final < full, "the last external output is published before writable state");
        }
        int opensBeforeRetake = reopen ? 2 : 1;
        Assert.AreEqual(opensBeforeRetake, preview.Opens, "release does not acquire the writer");
        var turn = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = Session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "my turn" }),
        }, ct);
        Assert.AreEqual("end_turn", (string?)turn?["stopReason"]);
        Assert.AreEqual(opensBeforeRetake + 1, preview.Opens);
        Assert.AreEqual(1, preview.Prompts);
        if (!v2) await LinkHarness.Until(() => Received("text", "reply from the retaken writer"), "the live v1 reply");
        Assert.IsFalse(Received("sessionUpdate", "cursor_update"), "native load and live cursors stay inside the proxy");
        var rows = service.Feed(Session).Journal.ReadAll().OfType<JsonObject>().ToList();
        Assert.HasCount(1, rows.Where(row => (string?)row["content"]?["text"] == "new reply"));
        Assert.HasCount(1, rows.Where(row => (string?)row["content"]?["text"] == "final reply"));
        Assert.IsFalse(rows.Any(row => (string?)row["content"]?["text"] == "failed read"));
        Assert.IsFalse(rows.Any(row => (string?)row["sessionUpdate"] == "cursor_update"), "cursor frames do not enter journal alignment");
    }
}
