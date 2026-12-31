using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Link;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeStreamingReconnectTimesOnlySilenceOnTheRecoveringRoot(bool stall)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", pilot: true, process: true);
        var clock = new ManualTime();
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new LinkHarness(lab.Service, new ResumableLinkOptions
        {
            Time = clock, HandshakeTimeout = TimeSpan.FromSeconds(60), RetryDelays = [TimeSpan.FromMilliseconds(20)],
            InitializeMeta = new JsonObject { [GorynychProtocol.MetaAgent] = lab.Name },
            CountV2ReplayProgress = true,
            Log = message =>
            {
                if (message.StartsWith("connected again; 1 session", StringComparison.Ordinal)) restored.TrySetResult();
            },
        });
        Assert.IsTrue(AcpBridge.LinkOptions(lab.Name, nativePilot: true).CountV2ReplayProgress);
        Assert.IsFalse(AcpBridge.LinkOptions(lab.Name).CountV2ReplayProgress);
        await client.Zed.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"stream-reader","version":"1"}}"""), ct);
        await client.Zed.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct);
        await lab.Active(1, ct);
        var gate = client.ConnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Break();
        await LinkHarness.Until(() => lab.Feed.Clients().Length == 0, "original reader detached").WaitAsync(ct);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.History = async () =>
        {
            await start.Task.WaitAsync(ct);
            if (!stall)
                for (int i = 0; i < NativeIngress.PageRows; ++i)
                    await lab.Message("agent_message", "restart-" + i, "text");
            await finish.Task.WaitAsync(ct);
        };
        gate.TrySetResult();
        try
        {
            await LinkHarness.Until(() => lab.Resumes == 2 && clock.Waiting == 1, "internal resume").WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(40));
            start.TrySetResult();
            if (stall)
            {
                // A missing producer must still break the handshake.
                clock.Advance(TimeSpan.FromSeconds(40));
                await LinkHarness.Until(() => client.Connects > 2, "stalled connection replaced").WaitAsync(ct);
                Assert.IsFalse(restored.Task.IsCompleted);
                return;
            }
            await LinkHarness.Until(() =>
            {
                lock (client.Updates) return client.Updates.Any(row => (string?)row["messageId"] == "restart-255");
            }, "page arrived before the original deadline").WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(40));
            await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(20)) == 1,
                "same root advanced the idle deadline").WaitAsync(ct);
            finish.TrySetResult();
            await restored.Task.WaitAsync(ct);
            await lab.Active(1, ct);
            Assert.AreEqual(2, client.Connects);
            Assert.AreEqual(2, lab.Resumes);
            lock (client.Updates)
            {
                Assert.AreEqual(NativeIngress.PageRows, client.Updates.Count(row => row["messageId"] is not null));
                Assert.AreEqual(1, client.Updates.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
            }
            Assert.IsEmpty(lab.Calls);
            lab.NoJournal();
        }
        finally
        {
            start.TrySetResult();
            finish.TrySetResult();
        }
    }

    // One rejected internal resume does not end the editor connection.
    // The error for an explicit open has its own caller.
    [TestMethod]
    [DataRow(false, "generic")]
    [DataRow(true, "generic")]
    [DataRow(true, "transient")]
    [DataRow(true, "incomplete")]
    [DataRow(true, "partial")]
    [DataRow(true, "persistent")]
    public async Task NativeStreamingResumeLossTargetsOnlyTheMissingPilotTab(bool pilot, string failure)
    {
        int attempts = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var editor = new DuplexLink();
        var original = new DuplexLink();
        var returning = new DuplexLink();
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonRpcConnection Serve(DuplexLink wire)
        {
            var service = new JsonRpcConnection(wire.AgentEnd.Input, wire.AgentEnd.Output, "two tab test");
            service.RequestHandler = async (request, _) =>
            {
                if (request.Method == "initialize") return JsonNode.Parse(
                    """{"protocolVersion":2,"capabilities":{"session":{}}}""");
                if (request.Method != "session/resume") throw new InvalidOperationException();
                var root = (string)request.Params!["sessionId"]!;
                if (wire == returning && root == "lost" && failure != "generic")
                {
                    if (Interlocked.Increment(ref attempts) == 1 || failure is not ("transient" or "incomplete"))
                    {
                        if (failure == "partial")
                            await service.SendNotificationAsync("session/update", new JsonObject
                            {
                                ["sessionId"] = root, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                            });
                        if (failure == "incomplete") throw Gorynych.Service.Hosts.NativeHostRead.Unavailable();
                        throw Conductor.NativeHistoryUnavailable();
                    }
                }
                else if (wire == returning && root != "kept")
                    throw new JsonRpcException(JsonRpcException.InternalError, "private failure detail");
                await service.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = root, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                });
                await service.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = root, ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "state_update", ["state"] = root == "kept" ? "idle" : "running",
                    },
                });
                return new JsonObject();
            };
            service.Start();
            return service;
        }

        await using var old = Serve(original);
        await using var next = Serve(returning);
        var link = new ResumableLink(editor.AgentEnd.Input, editor.AgentEnd.Output, _ =>
        {
            reconnected.TrySetResult();
            return Task.FromResult(returning.ClientEnd);
        }, AcpBridge.LinkOptions("codex-acp", nativePilot: pilot));
        var running = link.RunAsync(original.ClientEnd);
        var updates = new System.Collections.Concurrent.ConcurrentQueue<JsonNode>();
        await using var client = new JsonRpcConnection(editor.ClientEnd.Input, editor.ClientEnd.Output, "editor")
        {
            NotificationHandler = (method, p) =>
            {
                if (method == "session/update") updates.Enqueue(p!);
                return Task.CompletedTask;
            },
        };
        client.Start();
        Task Open(string root) => client.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        try
        {
            await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 2 }, ct);
            await Open("lost");
            await Open("kept");
            await old.DisposeAsync();
            await reconnected.Task.WaitAsync(ct);
            // Requests from the editor flush only after both internal resumes.
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Open("other"));
            JsonNode[] Rows(string root) => updates.Where(u => (string?)u["sessionId"] == root)
                .Select(u => u["update"]!).ToArray();
            Assert.IsEmpty(Rows("other"));
            var kept = Rows("kept");
            Assert.HasCount(3, kept);
            Assert.AreEqual("idle", (string?)kept[^1]["state"]);
            var lost = Rows("lost");
            if (failure is "transient" or "incomplete")
            {
                Assert.AreEqual(2, attempts);
                Assert.HasCount(3, lost);
                Assert.AreEqual("running", (string?)lost[^1]["state"]);
                return;
            }
            if (failure == "partial") Assert.AreEqual(1, attempts);
            if (failure == "persistent") Assert.AreEqual(4, attempts);
            Assert.HasCount(pilot ? 4 : 2, lost);
            Assert.AreEqual("running", (string?)lost[1]["state"]);
            if (pilot)
            {
                Assert.AreEqual("read-only", (string?)lost[2]["_meta"]?[GorynychProtocol.MetaInteractivity]);
                Assert.IsFalse(lost[2].ToJsonString().Contains("private failure detail", StringComparison.Ordinal));
                Assert.AreEqual("unknown", (string?)lost[3]["state"]);
            }
        }
        finally
        {
            await client.DisposeAsync();
            await running.WaitAsync(ct);
        }
    }

    [TestMethod]
    [DataRow("first", true)]
    [DataRow("child", true)]
    [DataRow("after-marker", false)]
    [DataRow("unrelated", false)]
    public async Task NativeStreamingReattachesTwoTabsOnOneOrderedConnection(string source, bool restores)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        var original = new DuplexLink();
        var returning = new DuplexLink();
        var editor = new DuplexLink();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int resumes = 0, connections = 0;
        JsonRpcConnection Serve(DuplexLink link)
        {
            var service = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "two tab test");
            service.RequestHandler = async (request, token) =>
            {
                if (request.Method == "initialize") return JsonNode.Parse(
                    """{"protocolVersion":2,"capabilities":{"session":{}}}""");
                if (request.Method != "session/resume") throw new InvalidOperationException();
                var root = (string)request.Params!["sessionId"]!;
                if (link == returning)
                {
                    Interlocked.Increment(ref resumes);
                    await finish.Task.WaitAsync(token);
                }
                if (link == original || root != "first" || source != "child")
                    await End(service, root);
                await Send(service, root, new JsonObject
                {
                    ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray(),
                });
                return new JsonObject();
            };
            service.Start();
            return service;
        }

        Task Send(JsonRpcConnection service, string root, JsonObject row) =>
            service.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = root, ["update"] = row });
        Task End(JsonRpcConnection service, string root) =>
            Send(service, root, new JsonObject { ["sessionUpdate"] = "replay_complete" });

        await using var old = Serve(original);
        await using var next = Serve(returning);
        var link = new ResumableLink(editor.AgentEnd.Input, editor.AgentEnd.Output, _ =>
        {
            if (Interlocked.Increment(ref connections) == 1) return Task.FromResult(returning.ClientEnd);
            connected.TrySetResult(false);
            throw new IOException("unexpected additional connection");
        }, new ResumableLinkOptions
        {
            Time = clock, HandshakeTimeout = TimeSpan.FromSeconds(60), CountV2ReplayProgress = true,
            RetryDelays = [TimeSpan.FromMilliseconds(10)],
            Log = text =>
            {
                if (text.StartsWith("connected again; 2 sessions", StringComparison.Ordinal))
                    connected.TrySetResult(true);
            },
        });
        var running = link.RunAsync(original.ClientEnd);
        await using var client = new JsonRpcConnection(editor.ClientEnd.Input, editor.ClientEnd.Output, "editor")
        {
            NotificationHandler = (_, p) =>
            {
                if ((string?)p?["update"]?["title"] == "marked") marked.TrySetResult();
                if ((string?)p?["update"]?["messageId"] == "progress") update.TrySetResult();
                return Task.CompletedTask;
            },
        };
        client.Start();
        try
        {
            await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 2 }, ct);
            foreach (var root in new[] { "first", "second" })
                await client.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            await old.DisposeAsync();
            await LinkHarness.Until(() => Volatile.Read(ref resumes) == 2 && clock.Waiting == 2,
                "both tabs are waiting for one ordered source").WaitAsync(ct);

            if (source == "child")
                await Send(next, "first", new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = "child" });
            if (source is "child" or "after-marker")
            {
                await End(next, "first");
                await Send(next, "first", new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = "marked" });
                await marked.Task.WaitAsync(ct);
            }
            clock.Advance(TimeSpan.FromSeconds(40));
            await Send(next, source == "after-marker" ? "first" : source, new JsonObject
            {
                ["sessionUpdate"] = "agent_message", ["messageId"] = "progress", ["content"] = new JsonArray(),
            });
            await update.Task.WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(40));
            if (restores)
            {
                await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(20)) != 0,
                    "progress while the second tab is queued").WaitAsync(ct);
                if (source == "child") await End(next, "child");
                finish.TrySetResult();
            }
            Assert.AreEqual(restores, await connected.Task.WaitAsync(ct));
            Assert.AreEqual(2, resumes);
        }
        finally
        {
            finish.TrySetResult();
            await client.DisposeAsync();
            await running.WaitAsync(ct);
        }
    }
}
