using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", true, true)]
    [DataRow("claude-acp", false, false)]
    public async Task AdapterPromptReceiptPrecedesPublicationAndDoesNotWaitForIdle(string name, bool early, bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var received = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var projected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string input = """{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""";
        const string running = """{"sessionUpdate":"state_update","state":"running","background":[]}""";
        const string answer = """{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"reply"}}""";
        const string idle = """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""";
        Task Emit(JsonRpcConnection rpc, string text) => rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(text) });
        async Task Updates(JsonRpcConnection rpc)
        {
            foreach (var text in new[] { input, running, answer, idle }) await Emit(rpc, text);
        }
        var agent = new ScriptedAdapter(name, async (transport, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize": return AdapterReceiptInit();
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    if (early) await Updates(transport.Rpc);
                    received.TrySetResult(req.Params);
                    await allow.Task.WaitAsync(ct);
                    return new JsonObject { ["messageId"] = "native-user" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent, observe: row =>
        {
            if ((string?)row.Update["state"] == "idle") projected.TrySetResult();
        });
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "acceptance", AcpV2 = true, WriteV2JournalRecords = versioned,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var ack = sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        try
        {
            var sent = await received.Task.WaitAsync(ct);
            if (early) await projected.Task.WaitAsync(ct);
            Assert.IsFalse(ack.IsCompleted, "Receiving the request and echoing its ID are insufficient.");
            Assert.IsNull(sent?["_meta"]?[GorynychProtocol.MetaMessageId]);
            Assert.IsFalse(sender.Rows.Concat(watcher.Rows).Any(row => row["messageId"] is not null));
            Assert.IsFalse(service.Feed(Session).Journal.ReadAll().Any(row => row["messageId"] is not null));
        }
        finally { allow.TrySetResult(); }
        var accepted = await ack.WaitAsync(ct);
        Assert.AreEqual("native-user", (string?)accepted?["messageId"]);
        if (!early) await Updates(agent.Current!.Rpc);
        foreach (var client in new[] { sender, watcher })
        {
            await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "idle").WaitAsync(ct);
            AssertReceiptTranscript(client.Rows);
        }
        await using var replay = await ConnectAsync(service, 2, ct);
        await replay.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        AssertReceiptTranscript(replay.Rows);
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
    }

    [TestMethod]
    [DataRow("refused")]
    [DataRow("cancelled")]
    [DataRow("empty")]
    [DataRow("injected")]
    [DataRow("lost")]
    public async Task AdapterPromptDoesNotInventAnInsertionOnRefusalOrMissingResponse(string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize": return AdapterReceiptInit();
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    // A matching native echo still does not establish a successful RPC.
                    await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                    {
                        ["sessionId"] = Session,
                        ["update"] = JsonNode.Parse("""{"sessionUpdate":"user_message","messageId":"orphan","content":[{"type":"text","text":"hold"}]}"""),
                    });
                    if (outcome == "lost") await transport.Rpc.DisposeAsync();
                    return outcome switch
                    {
                        "refused" => throw new JsonRpcException(-32001, "refused by agent", new JsonObject
                        {
                            [GorynychProtocol.MetaRestarting] = true, [GorynychProtocol.MetaRestart] = 7, ["detail"] = "native",
                        }),
                        "cancelled" => throw new JsonRpcException(JsonRpcException.RequestCancelled, "cancelled by agent"),
                        "empty" => new JsonObject { ["messageId"] = "  " },
                        _ => new JsonObject { ["injected"] = true },
                    };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "refusal", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            sender.Rpc.SendRequestAsync("session/prompt", Prompt("hold"), ct));
        if (outcome == "cancelled") Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
        else if (outcome == "refused")
        {
            Assert.AreEqual(-32001, error.Code);
            Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestarting]);
            Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestart]);
            Assert.AreEqual("native", (string?)error.ErrorData?["detail"]);
        }
        else Assert.AreEqual(JsonRpcException.InternalError, error.Code);
        Assert.IsFalse(sender.Rows.Concat(watcher.Rows).Any(row => row["messageId"] is not null || row["title"] is not null));
        Assert.IsFalse(service.Feed(Session).Journal.ReadAll().Any(row => row["messageId"] is not null || row["title"] is not null));
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
    }

    [TestMethod]
    [DataRow("withdraw")]
    [DataRow("insert")]
    [DataRow("leave")]
    [DataRow("queued")]
    public async Task AdapterPromptWithdrawalUsesTheInsertionOutcome(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var withdrawal = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var ct = limit.Token;
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("claude-acp", async (_, req, token) =>
        {
            switch (req.Method)
            {
                case "initialize": return AdapterReceiptInit();
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    using (token.Register(() => cancelled.TrySetResult()))
                    {
                        dispatched.TrySetResult();
                        await allow.Task.WaitAsync(ct);
                        if (mode == "withdraw") token.ThrowIfCancellationRequested();
                        return new JsonObject { ["messageId"] = "inserted" };
                    }
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = ReceiptService(agent);
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var feed = service.Feed(Session);
        if (mode == "queued") await feed.ForwardGate.WaitAsync(ct);
        var reply = sender.Rpc.ForwardRequestAsync("session/prompt", Prompt("work"), () => true, withdrawal.Token);
        try
        {
            if (mode == "queued")
            {
                await LinkHarness.Until(() => feed.ClientTurn, "awaiting dispatch").WaitAsync(ct);
                // session/cancel bumps the prompt epoch before it waits on ForwardGate.
                var epoch = service.PromptCancelEpoch(Session);
                await watcher.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => service.PromptCancelEpoch(Session) != epoch, "session cancellation").WaitAsync(ct);
            }
            else
            {
                await dispatched.Task.WaitAsync(ct);
                if (mode == "leave")
                {
                    await sender.Rpc.DisposeAsync();
                    await sender.Serving.WaitAsync(ct);
                }
                else
                {
                    withdrawal.Cancel();
                    await cancelled.Task.WaitAsync(ct);
                    Assert.IsFalse(reply.IsCompleted, "The agent still owns the outcome.");
                }
            }
        }
        finally
        {
            if (mode == "queued") feed.ForwardGate.Release();
            allow.TrySetResult();
        }
        if (mode is "queued" or "withdraw")
        {
            var refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply.WaitAsync(ct));
            Assert.AreEqual(JsonRpcException.RequestCancelled, refusal.Code);
            Assert.IsFalse(watcher.Rows.Any(row => row["messageId"] is not null));
        }
        else
        {
            if (mode == "leave")
                await Assert.ThrowsExactlyAsync<IOException>(() => reply.WaitAsync(ct));
            else Assert.AreEqual("inserted", (string?)(await reply.WaitAsync(ct))?["messageId"]);
            await LinkHarness.Until(() => watcher.Rows.Any(row => (string?)row["messageId"] == "inserted"), "accepted input").WaitAsync(ct);
            await ReceiptStateAsync(agent, "running");
            await ReceiptStateAsync(agent, "idle");
            await LinkHarness.Until(() => !feed.ClientTurn, "terminal").WaitAsync(ct);
            Assert.HasCount(1, watcher.Rows.Where(row => (string?)row["sessionUpdate"] == "user_message_chunk"));
            Assert.AreEqual(mode == "insert", cancelled.Task.IsCompleted);
        }
        Assert.AreEqual(mode == "queued" ? 0 : 1, agent.Methods.Count(m => m == "session/prompt"));
    }

    static Conductor ReceiptService(ScriptedAdapter agent, bool versioned = false, string? dir = null)
    {
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir ?? TestDirs.New(), ServiceId = "acceptance", AcpV2 = true, WriteV2JournalRecords = versioned,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        return service;
    }

    static Task ReceiptStateAsync(ScriptedAdapter agent, string state)
    {
        var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() };
        if (state == "idle") update["stopReason"] = "end_turn";
        return agent.Current!.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = Session, ["update"] = update });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AdapterPromptReceiptSurvivesCacheFailureWithoutFalseReplay(bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("codex-acp", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => AdapterReceiptInit(),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            "session/prompt" => new JsonObject { ["messageId"] = "received" },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        await using var service = ReceiptService(agent, versioned);
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var feed = service.Feed(Session);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        feed.Journal.BeforeWrite = updates =>
        {
            if (!updates.Any(row => (string?)row["messageId"] == "received")) return;
            writing.TrySetResult();
            release.Wait(ct);
            throw new IOException("injected local write failure");
        };
        try
        {
            var response = sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            await writing.Task.WaitAsync(ct);
            Assert.AreEqual("received", (string?)(await response.WaitAsync(ct))?["messageId"]);
        }
        finally { release.Set(); }
        await ReceiptStateAsync(agent, "running");
        await ReceiptStateAsync(agent, "idle");
        await LinkHarness.Until(() => !feed.ClientTurn, "live turn finished").WaitAsync(ct);
        Assert.IsTrue(feed.Journal.Trimmed);
        Assert.IsFalse(feed.Journal.ReadAll().Any(row => (string?)row["messageId"] == "received"));
        foreach (var reader in new[] { sender, watcher })
        {
            await LinkHarness.Until(() => reader.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "idle").WaitAsync(ct);
            Assert.HasCount(1, reader.Rows.Where(row => (string?)row["messageId"] == "received" && (string?)row["sessionUpdate"] == "user_message_chunk"));
        }
        await using var replay = await ConnectAsync(service, 2, ct);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => replay.Rpc.SendRequestAsync("session/resume",
            new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } }, ct));
        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
        Assert.IsEmpty(replay.Rows);
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AdapterPromptGapSurvivesReopenAndOrdinaryTrimmingUntilReplacement(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "cache.jsonl");
        SessionJournal Open() => new(path, 16, versioned);
        var journal = Open();
        journal.MarkTrimmed();
        Assert.IsTrue(Open().Trimmed);
        Assert.IsFalse(Open().ReplayGap, "Ordinary retention has no known hole inside the retained rows.");
        journal.MarkReplayGap();
        var cold = Open();
        Assert.IsTrue(cold.Trimmed);
        Assert.IsTrue(cold.ReplayGap);
        cold.MarkTrimmed();
        Assert.IsTrue(Open().ReplayGap);
        cold.Replace([new JsonObject { ["sessionUpdate"] = "plan" }], DateTimeOffset.UtcNow, null, trimmed: true);
        Assert.IsTrue(Open().Trimmed);
        Assert.IsFalse(Open().ReplayGap);
    }

    [TestMethod]
    public void AdapterPromptGapSurvivesMarkerWriteFailureInMemory()
    {
        var path = Path.Combine(TestDirs.New(), "cache.jsonl");
        Directory.CreateDirectory(path + ".trimmed");
        var journal = new SessionJournal(path, 16);
        try { journal.MarkReplayGap(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Assert.IsTrue(journal.ReplayGap);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AdapterPromptReopeningOnTheSameRpcCannotAdoptAnOldReceipt(bool beforeDispatch)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            switch (req.Method)
            {
                case "initialize": return AdapterReceiptInit();
                case "session/new": return new JsonObject { ["sessionId"] = Session };
                case "session/prompt":
                    received.TrySetResult();
                    await allow.Task.WaitAsync(ct);
                    foreach (var row in new[]
                    {
                        """{"sessionUpdate":"user_message","messageId":"old"}""",
                        """{"sessionUpdate":"state_update","state":"running","background":[]}""",
                        """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""",
                    })
                        await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                        {
                            ["sessionId"] = Session, ["update"] = JsonNode.Parse(row),
                        });
                    return new JsonObject { ["messageId"] = "old" };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "reopen", AcpV2 = true,
        }, [new V2Upstream(agent)]);
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var feed = service.Feed(Session);
        var host = service.Agent(agent.Name);
        var link = host.RouteOf(Session)!;
        if (beforeDispatch) await feed.ForwardGate.WaitAsync(ct);
        var reply = sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        try
        {
            if (beforeDispatch) await LinkHarness.Until(() => feed.PendingAdapterPrompt != null, "selected route").WaitAsync(ct);
            else await received.Task.WaitAsync(ct);
            host.MarkClosed(Session);
            host.MarkLive(Session, link.Rpc);
            Assert.AreSame(link, host.RouteOf(Session));
        }
        finally
        {
            if (beforeDispatch) feed.ForwardGate.Release();
            allow.TrySetResult();
        }
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply.WaitAsync(ct));
        Assert.AreEqual(beforeDispatch ? JsonRpcException.InvalidRequest : JsonRpcException.InternalError, error.Code);
        await LinkHarness.Until(() => !feed.ClientTurn, "detached turn finished").WaitAsync(ct);
        Assert.IsFalse(sender.Rows.Any(row => (string?)row["messageId"] == "old"));
        Assert.IsFalse(feed.Journal.ReadAll().Any(row => (string?)row["messageId"] == "old"));
        Assert.AreEqual(beforeDispatch ? 0 : 1, agent.Methods.Count(m => m == "session/prompt"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AdapterPromptAcrossV2BridgeKeepsExistingRetryOwnership(bool keyed, bool loseReply)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var received = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex-acp", (_, req, _) =>
        {
            if (req.Method == "initialize") return Task.FromResult(AdapterReceiptInit());
            if (req.Method == "session/new") return Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = Session });
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            received.TrySetResult(req.Params);
            return Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "native" });
        });
        await using var service = ReceiptService(agent);
        await using var link = new LinkHarness(service, agent: agent.Name);
        var init = await link.Zed.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"bridge","version":"1"}}"""), ct);
        Assert.AreEqual(2, (int?)init?["protocolVersion"]);
        Assert.AreEqual(Session, await link.NewSessionAsync());
        if (loseReply) link.Current.PauseLink();
        var input = keyed ? Keyed(Session, "owner", "work") : Prompt("work");
        input["_meta"] = new JsonObject
        {
            [GorynychProtocol.MetaMessageId] = "forged",
            [UpstreamV2Connection.PromptAcceptance] = true,
        };
        var reply = link.Zed.SendRequestAsync("session/prompt", input, ct);
        var native = await received.Task.WaitAsync(ct);
        Assert.IsNull(native?["idempotencyKey"]);
        Assert.IsNull(native?["_meta"]?[UpstreamV2Connection.PromptAcceptance]);
        var cached = (string?)native?["_meta"]?[GorynychProtocol.MetaMessageId];
        if (keyed) { Assert.IsNotNull(cached); Assert.AreNotEqual("native", cached); }
        else Assert.IsNull(cached);
        var expected = cached ?? "native";
        Assert.AreNotEqual("forged", expected);
        var feed = service.Feed(Session);
        await LinkHarness.Until(() => feed.Journal.ReadAll().Any(row => (string?)row["messageId"] == expected),
            "input is recorded before dropping the reply").WaitAsync(ct);
        if (loseReply) link.Break();
        if (loseReply && !keyed)
        {
            var lost = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply);
            StringAssert.Contains(lost.Message, "may or may not have been carried out");
        }
        else Assert.AreEqual(expected, (string?)(await reply)?["messageId"]);
        if (loseReply)
            await LinkHarness.Until(() => link.Log().Contains("connected again"), "bridge has reattached").WaitAsync(ct);
        await ReceiptStateAsync(agent, "running");
        await ReceiptStateAsync(agent, "idle");
        await LinkHarness.Until(() =>
        {
            lock (link.Updates) return link.Updates.Any(row => (string?)row["stopReason"] == "end_turn");
        }, "terminal after reattach").WaitAsync(ct);
        lock (link.Updates)
        {
            var message = link.Updates.Single(row => (string?)row["sessionUpdate"] == "user_message_chunk");
            Assert.AreEqual(expected, (string?)message["messageId"]);
        }
        Assert.AreEqual(loseReply ? 2 : 1, link.Connects);
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
        if (!keyed) Assert.AreEqual(1, link.Sent().Split("\"session/prompt\"").Length - 1);
    }

    [TestMethod]
    [DataRow("bytes")]
    [DataRow("count")]
    [DataRow("unbound")]
    public async Task AdapterPromptEarlyLossKeepsTheIdButEndsWithExplicitLoss(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            async Task Emit(JsonObject row) => await transport.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = Session, ["update"] = row });
            if (mode != "unbound") await Emit(new JsonObject
            {
                ["sessionUpdate"] = "user_message", ["messageId"] = "received",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
            });
            await Emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running", ["background"] = new JsonArray() });
            var text = mode == "bytes" ? new string('x', 1 << 20) : "x";
            for (var i = 0; i < (mode == "count" ? 513 : 1); i++)
                await Emit(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "answer",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                });
            await Emit(new JsonObject
            {
                ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn", ["background"] = new JsonArray(),
            });
            return new JsonObject { ["messageId"] = "received" };
        });
        await using var service = ReceiptService(agent, versioned: mode == "bytes");
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var accepted = await sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        Assert.AreEqual("received", (string?)accepted?["messageId"]);
        await LinkHarness.Until(() => sender.Rows.Any(r => r["stopReason"] != null), "terminal after overflow", 30000).WaitAsync(ct);
        Assert.AreEqual(mode != "unbound", service.Feed(Session).Journal.ReplayGap);
        var terminal = sender.Rows.First(r => r["stopReason"] != null);
        Assert.AreEqual("error", (string?)terminal["stopReason"]);
        StringAssert.Contains((string)terminal["error"]!["message"]!, mode == "unbound" ? "could not be identified" : "incomplete");
        Assert.AreEqual(1, sender.Rows.Count(r => (string?)r["messageId"] == "received"));
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, true)]
    [DataRow(false, true, true)]
    public async Task AdapterPromptReplaysOnlyTheReturningHostsNumberedAcceptance(bool versioned, bool beforeReturn, bool evict)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            foreach (var row in new[]
            {
                """{"sessionUpdate":"user_message","messageId":"native-user"}""",
                """{"sessionUpdate":"state_update","state":"running","background":[]}""",
                """{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"reply"}}""",
                """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""",
            })
                await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = Session, ["update"] = JsonNode.Parse(row),
                });
            return new JsonObject { ["messageId"] = "native-user" };
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter) { WriteV2JournalRecords = versioned };
        if (evict) hosts.BufferBytes = 1; // Only the terminal survives.
        var dir = TestDirs.New();
        Conductor Start()
        {
            var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "acceptance", AcpV2 = true, WriteV2JournalRecords = versioned,
                Hosts = hosts, HostToken = InProcessHosts.Token,
            }, [adapter]);
            hosts.Service = service;
            return service;
        }
        var first = Start();
        var gone = false;
        try
        {
            await using var sender = await ConnectAsync(first, 2, ct);
            await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            var prompt = sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            await started.Task.WaitAsync(ct);
            var original = first.Feed(Session);
            var route = first.Agent(agent.Name).RouteOf(Session)!;
            var attempt = original.PendingAdapterPrompt!;
            // Neither mismatched private metadata nor a stamp from a different host
            // may consume a position or record a gap for this turn.
            foreach (var (owner, id) in new[] { ("foreign", attempt.PromptId), (route.HostId, "foreign") })
                await first.OnAgentNotificationAsync(first.Agent(agent.Name), "session/update", new JsonObject
                {
                    ["sessionId"] = Session, ["_meta"] = new JsonObject { [UpstreamV2Connection.PromptAcceptance] = "gap" },
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject
                        {
                            [GorynychProtocol.MetaPromptId] = id, [GorynychProtocol.MetaHostSeq] = $"{owner}/9999",
                        },
                    },
                }, route.Rpc, route.HostId);
            Assert.IsFalse(original.Journal.ReplayGap);
            Assert.IsFalse(prompt.IsCompleted);
            if (beforeReturn)
            {
                // Wait for the host to number the frames, but keep the entire
                // suffix off the first service's wire, including its cursor.
                var buffered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hosts.LastWire.HoldBackFromService(line =>
                {
                    if (line.Contains(GorynychProtocol.MethodTurnEnded, StringComparison.Ordinal)) buffered.TrySetResult();
                    return true;
                });
                release.TrySetResult();
                await buffered.Task.WaitAsync(ct);
                Assert.IsFalse(original.Journal.ReadAll().Any(row => row["messageId"] is not null));
            }
            await HostTests.RestartAsync(first);
            await HostTests.GoneAsync(first, null, hosts);
            gone = true;
            // The test service's lifetime is separate from the client's pipe.
            await sender.Rpc.DisposeAsync();
            await Assert.ThrowsExactlyAsync<IOException>(() => prompt.WaitAsync(ct));
            await using var second = Start();
            await LinkHarness.Until(() => second.Agent(agent.Name).IsLive(Session), "returning host").WaitAsync(ct);
            release.TrySetResult();
            await LinkHarness.Until(() => HostTests.EndMarks(second, Session) == 1, "one numbered terminal").WaitAsync(ct);
            await using var reader = await ConnectAsync(second, 2, ct);
            var replay = reader.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            if (evict)
            {
                Assert.IsFalse(HostTests.Journal(second, Session).Any(row => row["messageId"] is not null));
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => replay);
                Assert.AreEqual(JsonRpcException.InternalError, error.Code);
                Assert.IsTrue(second.Feed(Session).Journal.ReplayGap);
                Assert.IsEmpty(reader.Rows);
            }
            else
            {
                await replay;
                AssertReceiptTranscript(HostTests.Journal(second, Session));
                AssertReceiptTranscript(reader.Rows);
            }
            Assert.AreEqual(1, hosts.Launches);
            Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
        }
        finally
        {
            release.TrySetResult();
            if (!gone) await first.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AdapterPromptProjectsTheAcknowledgedEarlyTextById(bool versioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("claude-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            foreach (var (id, text) in new[] { ("other", "work"), ("owner", "normalized"), ("last", "unrelated") })
                await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = Session,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "user_message", ["messageId"] = id,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    },
                });
            return new JsonObject { ["messageId"] = "owner" };
        });
        await using var service = ReceiptService(agent, versioned);
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var accepted = await sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        Assert.AreEqual("owner", (string?)accepted?["messageId"]);
        await ReceiptStateAsync(agent, "running");
        await ReceiptStateAsync(agent, "idle");
        await LinkHarness.Until(() => !service.Feed(Session).ClientTurn, "finished").WaitAsync(ct);
        await using var replay = await ConnectAsync(service, 2, ct);
        await replay.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        foreach (var reader in new[] { sender, watcher, replay })
        {
            await LinkHarness.Until(() => reader.Rows.Any(r => (string?)r["messageId"] == "owner"), "accepted ID").WaitAsync(ct);
            var rows = reader.Rows.Where(r => (string?)r["messageId"] == "owner").ToArray();
            var chunk = rows.Single(r => (string?)r["sessionUpdate"] == "user_message_chunk");
            Assert.AreEqual("normalized", (string?)chunk["content"]?["text"]);
            // A full replay clears any old content once before appending the block.
            foreach (var header in rows.Where(r => (string?)r["sessionUpdate"] == "user_message"))
                Assert.IsTrue(header["content"] is JsonArray { Count: 0 });
        }
    }

    [TestMethod]
    public async Task AdapterPromptFailedWriteAfterDeliveryIsNotAPreDispatchRestartRefusal()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            started.TrySetResult();
            await allowReply.Task.WaitAsync(ct);
            return new JsonObject { ["messageId"] = "received" };
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        var dir = TestDirs.New();
        var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "acceptance", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        var gone = false;
        try
        {
            await using var sender = await ConnectAsync(service, 2, ct);
            await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
            // The final LF has reached the host, including the complete request.
            // Simulate a delayed error before StartForwardRequestAsync can return.
            var writingPrompt = false;
            hosts.LastWire.AfterWriteToLink(async text =>
            {
                if (text.Contains("\"session/prompt\"", StringComparison.Ordinal)) writingPrompt = true;
                if (!writingPrompt || !text.EndsWith('\n')) return;
                writingPrompt = false;
                await failWrite.Task.WaitAsync(ct);
                throw new IOException("final write failed after delivery");
            });
            var prompt = sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
            await started.Task.WaitAsync(ct);
            await HostTests.RestartAsync(service);
            Assert.IsFalse(service.StopHostsOnExit);
            failWrite.TrySetResult();
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => prompt.WaitAsync(ct));
            Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestarting], "The bridge would repeat a submitted prompt.");
            StringAssert.Contains(error.Message, "may have been inserted");
            await HostTests.GoneAsync(service, null, hosts);
            gone = true;
            await using var next = HostTests.Next(dir, hosts, null, adapter);
            await LinkHarness.Until(() => next.Agent(agent.Name).IsLive(Session), "returning host").WaitAsync(ct);
            allowReply.TrySetResult();
            await ReceiptStateAsync(agent, "running");
            await ReceiptStateAsync(agent, "idle");
            await LinkHarness.Until(() => HostTests.EndMarks(next, Session) == 1, "original work completed").WaitAsync(ct);
            Assert.AreEqual(1, HostTests.Journal(next, Session).Count(row => (string?)row["messageId"] == "received"));
            Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
        }
        finally
        {
            failWrite.TrySetResult();
            allowReply.TrySetResult();
            if (!gone) await service.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task AdapterPromptKeepsAnEarlyChildBehindItsDeclaration(bool versioned, bool loseChild)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new") return new JsonObject { ["sessionId"] = Session };
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            foreach (var (session, row) in new[]
            {
                (Session, """{"sessionUpdate":"user_message","messageId":"parent-input"}"""),
                (Session, """{"sessionUpdate":"state_update","state":"running","background":[]}"""),
                (Session, """{"sessionUpdate":"subagent_update","sessionId":"worker","title":"Worker"}"""),
                ("worker", """{"sessionUpdate":"agent_message_chunk","messageId":"child-reply","content":{"type":"text","text":"done"}}"""),
                (Session, """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}"""),
            })
                await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = session, ["update"] = JsonNode.Parse(row),
                });
            return new JsonObject { ["messageId"] = "parent-input" };
        });
        await using var service = ReceiptService(agent, versioned);
        await using var sender = await ConnectAsync(service, 2, ct);
        await sender.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var watcher = await ConnectAsync(service, 2, ct);
        await watcher.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
        var feed = service.Feed(Session);
        if (loseChild) feed.Journal.BeforeWrite = updates =>
        {
            if (updates.Any(row => (string?)row["messageId"] == "child-reply")) throw new IOException("lost child reply");
        };
        var accepted = await sender.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        Assert.AreEqual("parent-input", (string?)accepted?["messageId"]);
        foreach (var client in new[] { sender, watcher })
        {
            await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "idle").WaitAsync(ct);
            var events = client.RoutedRows.Select(row => (row.SessionId, Id: (string?)row.Update["messageId"] ??
                ((string?)row.Update["sessionUpdate"] == "subagent_update" ? (string?)row.Update["sessionId"] : null)))
                .Where(e => e.Id is not null).ToArray();
            CollectionAssert.AreEqual(new[] { (Session, "parent-input"), (Session, "worker"), ("worker", "child-reply") }, events);
        }
        await using var reader = await ConnectAsync(service, 2, ct);
        var replay = reader.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        if (loseChild)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => replay);
            Assert.IsEmpty(reader.RoutedRows);
        }
        else
        {
            await replay;
            var childRows = reader.RoutedRows.Where(r => r.SessionId == "worker" && (string?)r.Update["messageId"] == "child-reply")
                .Select(r => r.Update).ToArray();
            CollectionAssert.AreEqual(new[] { "agent_message", "agent_message_chunk" },
                childRows.Select(row => (string?)row["sessionUpdate"]).ToArray());
            Assert.AreEqual("done", (string?)childRows[1]["content"]?["text"]);
        }
        Assert.AreEqual(1, agent.Methods.Count(m => m == "session/prompt"));
    }

    static JsonNode? AdapterReceiptInit() => JsonNode.Parse("""
        {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}
        """);

    static void AssertReceiptTranscript(IEnumerable<JsonObject> rows)
    {
        var messages = rows.Where(row => row["content"] is JsonObject block && block["text"] != null).ToArray();
        CollectionAssert.AreEqual(new[] { "native-user", "answer" }, messages.Select(r => (string?)r["messageId"]).ToArray());
        CollectionAssert.AreEqual(new[] { "work", "reply" }, messages.Select(r => (string?)r["content"]?["text"]).ToArray());
    }
}
