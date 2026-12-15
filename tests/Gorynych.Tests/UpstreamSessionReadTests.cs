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

    sealed class Preview(bool v2, ManualTime clock, bool v1Fallback = false) : IAgentAdapter
    {
        public string Name => v2 || v1Fallback ? "codex-acp" : "claude-acp";
        public string DisplayName => Name;
        public PromptCapabilities PromptCapabilities { get; } = new();
        public volatile bool Held = true;
        public int Opens, Reads, Probes, Prompts;
        public readonly TaskCompletionSource DeltaStaged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CommitDelta = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

            async Task Initial()
            {
                await Text("user", "original prompt", "user_message_chunk");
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
                    Assert.AreEqual(read is 1 or 5 ? "start" : "cursor", (string?)from["type"]);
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
                    if (read == 5)
                    {
                        await Initial();
                        await Text("delta", "new reply");
                        await Text("late", "latest reply");
                        await Complete("renamed elsewhere");
                        return new JsonObject { ["cursorId"] = "three" };
                    }
                    Assert.AreEqual(6, read, "release asks for one final batch");
                    Assert.AreEqual("three", (string?)from["cursorId"]);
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
        Assert.IsNull(new ClaudeSessionWriters(Path.Combine(directory, "absent"), null).IsHeld(Session, now));
    }

    [TestMethod]
    [DataRow(false, true, false, DisplayName = "Claude v1")]
    [DataRow(true, false, false, DisplayName = "Codex v2 in process")]
    [DataRow(true, true, false, DisplayName = "Codex v2 hosted")]
    [DataRow(false, true, true, DisplayName = "Codex v1 negotiation fallback")]
    public async Task HeldSessionFollowsCommittedReadsAndRetakesAfterRelease(bool v2, bool hosted, bool v1Fallback)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        var clock = new ManualTime();
        var preview = new Preview(v2, clock, v1Fallback);
        var hosts = hosted ? new InProcessHosts(_ => preview) : null;
        var directory = TestDirs.New();
        await using var service = hosts?.Conductor(directory, preview) ?? TestDirs.Conductor(directory, preview);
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
            await LinkHarness.Until(() => clock.Waiting > 0, "the reader is scheduled");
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
        await LinkHarness.Until(() => preview.Reads == 4 && clock.Waiting > 0, "the invalid cursor was observed");
        Assert.IsFalse(Received("text", "failed read"));
        await Poll();
        await LinkHarness.Until(() => preview.Probes == 5, "holder still monitored after an invalid cursor");
        Assert.AreEqual(4, preview.Reads);

        Assert.AreEqual("read-only", (string?)(await Open())?["_meta"]?[GorynychProtocol.MetaInteractivity]);
        Assert.AreEqual(5, preview.Reads, "the same client can reopen and read from start");
        await LinkHarness.Until(() => Received("text", "latest reply"), "the fresh read catches up");

        preview.Held = false;
        await Poll();
        await preview.FinalStaged.Task.WaitAsync(ct);
        Assert.IsFalse(Received("text", "final reply"), "the final read is staged until it succeeds");
        Assert.IsFalse(Received(GorynychProtocol.MetaInteractivity, "full"), "release waits for catch-up");
        preview.CommitFinal.TrySetResult();
        await LinkHarness.Until(() => Received(GorynychProtocol.MetaInteractivity, "full"), "release signaled after catch-up");
        lock (client.Updates)
        {
            var updates = client.Updates.ToList();
            int final = updates.FindIndex(update => (string?)update["content"]?["text"] == "final reply");
            int full = updates.FindIndex(update => (string?)update["_meta"]?[GorynychProtocol.MetaInteractivity] == "full");
            Assert.IsTrue(final >= 0 && final < full, "the last external output is published before writable state");
        }
        Assert.AreEqual(2, preview.Opens, "release does not acquire the writer");
        var turn = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = Session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "my turn" }),
        }, ct);
        Assert.AreEqual("end_turn", (string?)turn?["stopReason"]);
        Assert.AreEqual(3, preview.Opens);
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
