using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionReplayTests
{
    const string Session = "replay";
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    public TestContext TestContext { get; set; } = null!;

    static JsonObject Update(string text, string id) => new()
    {
        ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    static Conductor Service(int entries = 5000, Action<JsonRpcRequest>? onRequest = null, TimeProvider? time = null, string? directory = null) => new(new ConductorOptions
    {
        DataDirectory = directory ?? TestDirs.New(), ServiceId = "replay-test", AcpV2 = true, JournalMaxEntries = entries, Time = time ?? TimeProvider.System,
    }, [new ScriptedAdapter("fake", (_, request, _) =>
    {
        onRequest?.Invoke(request);
        return Task.FromResult<JsonNode?>(request.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(load: true),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = "new" },
            _ => new JsonObject(),
        });
    })]);

    [TestMethod]
    public async Task UnsupportedJournalDoesNotBlockPeerListingOrOtherHostCursors()
    {
        var directory = TestDirs.New();
        await using var conductor = Service(directory: directory);
        foreach (var id in new[] { "future", Session })
            conductor.Store.Update(id, "fake", row => row.Cwd = Path.GetTempPath());
        var update = Update("healthy", "m");
        update["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = "host/7" };
        conductor.Feed(Session).Journal.Append(update);
        var path = Path.Combine(directory, "journal", SessionJournal.FileNameFor("future"));
        const string future = """{"sessionUpdate":"plan","_gorynychJournal":{"version":3}}""";
        File.WriteAllText(path, future);

        var peers = conductor.PeerSessions(null)["sessions"]!.AsArray();
        CollectionAssert.AreEquivalent(new[] { "future", Session },
            peers.Select(row => (string?)row!["session_id"]).ToArray());
        var cursors = conductor.HostCursors("host", ["future", Session]);
        Assert.AreEqual(0L, (long)cursors["future"]!);
        Assert.AreEqual(7L, (long)cursors[Session]!);
        Assert.ThrowsExactly<InvalidDataException>(() => conductor.Feed("future").Journal.ReadAll());
        Assert.AreEqual(future, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task LivePublishesDoNotWaitForReplayAndJoinItInOrder(bool v2, bool delta)
    {
        await using var conductor = Service(entries: 16);
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        await using var warm = await Client.ConnectAsync(conductor);
        var liveWatcher = Frames(warm);
        await warm.OpenAsync().WaitAsync(Wait);
        string[] history = ["old-1", "old-2", "old-3", "old-4"];
        feed.Journal.AppendMany(history.Select(text => (JsonNode)Update(text, text)).ToArray());

        await using var joining = await Client.ConnectAsync(conductor, v2);
        var received = Frames(joining);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        joining.Output.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        joining.Output.Release = release.Task;
        var open = joining.OpenAsync(delta);
        string[] during = Enumerable.Range(1, 20).Select(i => $"during-{i}").ToArray();
        try
        {
            await joining.Output.Started.Task.WaitAsync(Wait);
            foreach (var text in during)
                await feed.PublishAsync(Update(text, text), null, () => { }).WaitAsync(TimeSpan.FromSeconds(3));
            await feed.PublishCommandsAsync(new JsonObject
            {
                ["sessionUpdate"] = "available_commands_update",
                ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = "status", ["description"] = "status" }),
            }).WaitAsync(Wait);
            await LinkHarness.Until(() => liveWatcher.Contains(during[^1]), "existing watcher gets live updates while replay is blocked");
            Assert.IsFalse(open.IsCompleted);
            Assert.AreEqual(0, received.Count, "the joining client is still blocked at its first write");
            Assert.IsFalse(feed.Journal.ReadAll().Any(row => (string?)row["content"]?["text"] == during[0]),
                "the first concurrent update has already fallen off the journal");
        }
        finally { release.TrySetResult(); }

        var answer = await open.WaitAsync(Wait);
        var position = feed.Journal.LastPosition;
        if (!v2)
            Assert.AreEqual(SessionJournal.FormatPosition(position), (string?)answer?["_meta"]?[GorynychProtocol.MetaPosition]);
        await feed.PublishAsync(Update("after", "after"), null, () => { }).WaitAsync(Wait);
        await LinkHarness.Until(() => received.Contains("after"), "joining client gets the live update after attachment");

        var expected = (delta ? history.Skip(1) : history).ToList();
        if (v2) expected.Add("replay_complete");
        expected.AddRange(during);
        expected.Add("available_commands_update");
        expected.Add("after");
        CollectionAssert.AreEqual(expected.ToArray(), received.ToArray());
    }

    static JsonObject Commands(string name) => new()
    {
        ["sessionUpdate"] = "available_commands_update",
        ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = name, ["description"] = "test" }),
    };

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TheLatestCommandsFrameEndsReplayBeforeLiveDelivery(bool v2)
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        feed.Journal.Append(Update("history", "history"));
        await using var client = await Client.ConnectAsync(conductor, v2);
        var received = Frames(client);
        var lists = new ConcurrentQueue<string>();
        client.Rpc.Trace = (direction, text) =>
        {
            if (direction == "<" && JsonNode.Parse(text)?["params"]?["update"] is JsonObject update &&
                (string?)update["sessionUpdate"] == "available_commands_update")
                lists.Enqueue((string)update["availableCommands"]![0]!["name"]!);
        };
        var history = new WriteBlock(client.Output, "history");
        var commands = new WriteBlock(client.Output, "latest-commands");
        var open = client.OpenAsync();
        Task? live = null;
        try
        {
            await history.Started.Task.WaitAsync(Wait);
            await feed.PublishCommandsAsync(Commands("old-commands")).WaitAsync(Wait);
            await feed.PublishAsync(Update("tail", "tail"), null, () => { }).WaitAsync(Wait);
            await feed.PublishCommandsAsync(Commands("latest-commands")).WaitAsync(Wait);
            history.Release.TrySetResult();

            await commands.Started.Task.WaitAsync(Wait);
            live = feed.PublishAsync(Update("live-after-handoff", "live"), null, () => { });
            Assert.IsFalse(live.IsCompleted, "no live publisher can enter between the last commands frame and attachment");
        }
        finally
        {
            history.Release.TrySetResult();
            commands.Release.TrySetResult();
        }
        await open.WaitAsync(Wait);
        await live!.WaitAsync(Wait);
        await LinkHarness.Until(() => received.Contains("live-after-handoff"), "live update after the commands handoff");
        CollectionAssert.AreEqual(new[] { "latest-commands" }, lists.ToArray());
        var expected = new List<string> { "history" };
        if (v2) expected.Add("replay_complete");
        expected.AddRange(["tail", "available_commands_update", "live-after-handoff"]);
        CollectionAssert.AreEqual(expected.ToArray(), received.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ABlockedHandoffTimesOutEvenWithoutTailRows(bool v2)
    {
        var time = new ManualTime();
        await using var conductor = Service(time: time);
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        await feed.PublishCommandsAsync(Commands("initial-commands"));
        await using var client = await Client.ConnectAsync(conductor, v2);
        var output = new WriteBlock(client.Output, v2 ? "state_update" : "initial-commands");
        var open = client.OpenAsync();
        try
        {
            await output.Started.Task.WaitAsync(Wait);
            if (v2) await feed.PublishCommandsAsync(Commands("changed-during-state")).WaitAsync(Wait);
            time.Advance(TimeSpan.FromSeconds(15)); // the overall drain deadline with no pending rows

            await Assert.ThrowsExactlyAsync<IOException>(() => open.WaitAsync(Wait));
            Assert.AreEqual(0, feed.Clients().Length);
            await using var another = await Client.ConnectAsync(conductor);
            await another.OpenAsync().WaitAsync(Wait);
            Assert.AreEqual(1, feed.Clients().Length);
        }
        finally { output.Release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ALargeCommandsListIsReplayedAsOneFrameAndAttaches()
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        var list = new JsonArray(Enumerable.Range(0, 1000).Select(index => (JsonNode)new JsonObject
        {
            ["name"] = $"command-{index}", ["description"] = new string('x', 64),
        }).ToArray());
        var commands = new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = list };
        await feed.PublishCommandsAsync(commands);

        await using var client = await Client.ConnectAsync(conductor);
        var frames = new ConcurrentQueue<string>();
        client.Rpc.Trace = (direction, frame) =>
        {
            if (direction == "<" && JsonNode.Parse(frame)?["params"]?["update"] is JsonObject update &&
                (string?)update["sessionUpdate"] == "available_commands_update")
                frames.Enqueue(frame);
        };

        await client.OpenAsync().WaitAsync(Wait);
        Assert.AreEqual(1, frames.Count);
        var frame = frames.Single();
        Assert.IsGreaterThan(64 * 1024, Encoding.UTF8.GetByteCount(frame));
        Assert.IsTrue(JsonNode.DeepEquals(list, JsonNode.Parse(frame)?["params"]?["update"]?["availableCommands"]));
        Assert.AreEqual(1, feed.Clients().Length);
    }

    [TestMethod]
    public async Task AReplayTimedOutBehindAnotherSessionsWriteKeepsTheConnection()
    {
        const string watched = "watched";
        var time = new ManualTime();
        await using var conductor = Service(time: time);
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        conductor.Store.Update(watched, "fake", row => row.Cwd = Path.GetTempPath());
        var replay = conductor.Feed(Session);
        var live = conductor.Feed(watched);
        await replay.PublishCommandsAsync(Commands("pending-commands"));

        await using var client = await Client.ConnectAsync(conductor);
        var received = Frames(client);
        await client.OpenAsync(sessionId: watched).WaitAsync(Wait);
        var blocked = new WriteBlock(client.Output, "blocked-live");
        var writing = live.PublishAsync(Update("blocked-live", "live"), null, () => { });
        try
        {
            await blocked.Started.Task.WaitAsync(Wait);
            var opening = client.OpenAsync();
            await LinkHarness.Until(() => time.WaitingFor(TimeSpan.FromSeconds(15)) > 0, "the replay deadline is running");

            // This no-op waits on the opening feed while its final write queues behind
            // the other session's held RPC write gate.
            Task? gateProbe = null;
            await LinkHarness.Until(() =>
            {
                if (gateProbe is null || gateProbe.IsCompleted)
                    gateProbe = replay.PublishCommandsAsync(Commands("pending-commands"));
                return !gateProbe.IsCompleted;
            }, "the replay reaches its final handoff");

            time.Advance(TimeSpan.FromSeconds(2));
            Assert.IsFalse(client.Rpc.IsClosed);
            time.Advance(TimeSpan.FromSeconds(13));
            await gateProbe!.WaitAsync(Wait);
            Assert.IsFalse(client.Rpc.IsClosed);
            Assert.AreEqual(0, replay.Clients().Length);
            Assert.AreEqual(1, live.Clients().Length);
            Assert.IsFalse(opening.IsCompleted, "the error reply still waits for the busy write gate");

            blocked.Release.TrySetResult();
            await writing.WaitAsync(Wait);
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening.WaitAsync(Wait));
            StringAssert.Contains(error.Message, "replay handoff timed out");
            await live.PublishAsync(Update("still-live", "live"), null, () => { }).WaitAsync(Wait);
            await LinkHarness.Until(() => received.Contains("still-live"), "the old watcher receives its next live update");
            CollectionAssert.AreEqual(new[] { "blocked-live", "still-live" }, received.ToArray());

            await client.OpenAsync().WaitAsync(Wait);
            Assert.AreEqual(1, replay.Clients().Length);
        }
        finally { blocked.Release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeMessageHandoffSendsOnlyTheSelectedProjection(bool v2)
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        feed.Journal.Append(Update("history", "history"));
        await using var client = await Client.ConnectAsync(conductor, v2: v2);
        var received = new ConcurrentQueue<string>();
        client.Rpc.NotificationHandler = (_, parameters) =>
        {
            if (parameters?["update"] is JsonObject row)
            {
                if ((string?)row["sessionUpdate"] == "replay_complete") received.Enqueue("marker");
                if ((string?)row["messageId"] == "reply")
                    received.Enqueue(row["content"] is JsonArray ? "whole" : (string)row["content"]!["text"]!);
            }
            return Task.CompletedTask;
        };
        var history = new WriteBlock(client.Output, "history");
        var opening = client.OpenAsync();
        try
        {
            await history.Started.Task.WaitAsync(Wait);
            await feed.PublishNativeEntityAsync(Session, JsonNode.Parse("""
                {"sessionUpdate":"agent_message","messageId":"reply","content":[{"type":"text","text":"block"}]}
                """)!.AsObject()).WaitAsync(Wait);
            await feed.PublishAsync(Update("block", "reply"), null, () => { }, legacyOnly: true).WaitAsync(Wait);
            await feed.PublishAsync(Update("delta", "reply"), null, () => { },
                nativeEntity: Update("delta", "reply")).WaitAsync(Wait);
        }
        finally { history.Release.TrySetResult(); }
        await opening.WaitAsync(Wait);
        CollectionAssert.AreEqual(v2 ? new[] { "marker", "whole", "delta" } : new[] { "block", "delta" },
            received.ToArray());
    }

    [TestMethod]
    public async Task ABlockedTailDoesNotStallPublishesOrAnotherOpen()
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        feed.Journal.Append(Update("history", "history"));
        await using var joining = await Client.ConnectAsync(conductor);
        var received = Frames(joining);
        var history = new WriteBlock(joining.Output, "history");
        var tail = new WriteBlock(joining.Output, "first-tail");
        var opening = joining.OpenAsync();
        try
        {
            await history.Started.Task.WaitAsync(Wait);
            await feed.PublishAsync(Update("first-tail", "first-tail"), null, () => { }).WaitAsync(Wait);
            history.Release.TrySetResult();
            await tail.Started.Task.WaitAsync(Wait);

            await feed.PublishAsync(Update("second-tail", "second-tail"), null, () => { }).WaitAsync(TimeSpan.FromSeconds(3));
            await using var other = await Client.ConnectAsync(conductor);
            var otherReceived = Frames(other);
            await other.OpenAsync().WaitAsync(TimeSpan.FromSeconds(3));
            CollectionAssert.AreEqual(new[] { "history", "first-tail", "second-tail" }, otherReceived.ToArray());
            Assert.IsFalse(opening.IsCompleted);
        }
        finally
        {
            history.Release.TrySetResult();
            tail.Release.TrySetResult();
        }
        await opening.WaitAsync(Wait);
        CollectionAssert.AreEqual(new[] { "history", "first-tail", "second-tail" }, received.ToArray());
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task CancellingAbortsANewLoadAndFinishesAnExistingV2Replay(bool reopening, bool inTail)
    {
        var requestAfterCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var conductor = Service(onRequest: request =>
        {
            if (request.Method == AcpMethods.Agent.SessionNew) requestAfterCancel.TrySetResult();
        });
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        await using var client = await Client.ConnectAsync(conductor, v2: reopening);
        if (reopening) await client.OpenAsync().WaitAsync(Wait);
        feed.Journal.Append(Update("history", "history"));
        var received = Frames(client);
        var history = new WriteBlock(client.Output, "history");
        var tail = new WriteBlock(client.Output, "first-tail");
        long requestId = 0;
        client.Rpc.Trace = (direction, frame) =>
        {
            if (direction == ">" && JsonNode.Parse(frame) is JsonObject message &&
                (string?)message["method"] is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
                Interlocked.Exchange(ref requestId, (long)message["id"]!);
        };
        var opening = client.OpenAsync();
        Task<JsonNode?>? barrier = null;
        try
        {
            await history.Started.Task.WaitAsync(Wait);
            await feed.PublishAsync(Update("first-tail", "first-tail"), null, () => { }).WaitAsync(Wait);
            if (inTail)
            {
                history.Release.TrySetResult();
                await tail.Started.Task.WaitAsync(Wait);
            }
            await feed.PublishAsync(Update("second-tail", "second-tail"), null, () => { }).WaitAsync(Wait);

            await client.Rpc.SendNotificationAsync(AcpMethods.Protocol.CancelRequest, new JsonObject { ["requestId"] = Interlocked.Read(ref requestId) });
            barrier = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
            {
                ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = "fake" },
            });
            // The read loop has dispatched the cancellation before this following request can run.
            await requestAfterCancel.Task.WaitAsync(Wait);
        }
        finally
        {
            history.Release.TrySetResult();
            tail.Release.TrySetResult();
        }

        if (reopening) await opening.WaitAsync(Wait);
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening.WaitAsync(Wait));
            Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
        }
        await barrier!.WaitAsync(Wait);
        await feed.PublishAsync(Update("after", "after"), null, () => { }).WaitAsync(Wait);

        if (reopening)
        {
            await LinkHarness.Until(() => received.Contains("after"), "the reopened watcher still receives live frames");
            CollectionAssert.AreEqual(new[] { "history", "replay_complete", "first-tail", "second-tail", "after" }, received.ToArray());
        }
        else
        {
            Assert.AreEqual(0, feed.Clients().Length);
            CollectionAssert.AreEqual(new[] { "history", "first-tail" }, received.ToArray());
        }
    }

    [TestMethod]
    public async Task AnOversizedTailFailsOnlyThatOpen()
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        feed.Journal.Append(Update("history", "history"));
        await using var client = await Client.ConnectAsync(conductor);
        var blocked = new WriteBlock(client.Output, "history");
        var opening = client.OpenAsync();
        try
        {
            await blocked.Started.Task.WaitAsync(Wait);
            var text = new string('x', SessionFeed.ReplayTailMaxBytes / sizeof(char));
            await feed.PublishAsync(Update(text, "oversized"), null, () => { }, journal: false).WaitAsync(Wait);
        }
        finally { blocked.Release.TrySetResult(); }

        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening.WaitAsync(Wait));
        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
        StringAssert.Contains(error.Message, "Updates arrived too quickly");
        Assert.AreEqual(0, feed.Clients().Length);
        await client.OpenAsync().WaitAsync(Wait);
        Assert.AreEqual(1, feed.Clients().Length, "the same connection can reopen cleanly");
    }

    sealed class WriteBlock
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WriteBlock(MeasuredOutput output, string text)
        {
            var previous = output.BeforeWrite;
            var bytes = Encoding.UTF8.GetBytes(text);
            output.BeforeWrite = async data =>
            {
                if (previous is not null) await previous(data);
                if (data.Span.IndexOf(bytes) < 0) return;
                Started.TrySetResult();
                await Release.Task;
            };
        }
    }

    [TestMethod]
    public async Task ASessionRetiredDuringReplayIsNotAttached()
    {
        await using var conductor = Service();
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        feed.Journal.AppendMany(Enumerable.Range(0, 100)
            .Select(i => (JsonNode)Update(new string('x', 2048), i.ToString())).ToArray());
        await using var client = await Client.ConnectAsync(conductor);
        var received = Frames(client);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Output.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Output.Release = release.Task;
        var opening = client.OpenAsync();
        try
        {
            await client.Output.Started.Task.WaitAsync(Wait);
            feed.Retire();
        }
        finally { release.TrySetResult(); }
        await opening.WaitAsync(Wait);
        Assert.IsTrue(received.Count < 100, "at most the in-flight chunk was sent");
        Assert.AreEqual(0, feed.Clients().Length);
    }

    static ConcurrentQueue<string> Frames(Client client)
    {
        var received = new ConcurrentQueue<string>();
        client.Rpc.NotificationHandler = (method, parameters) =>
        {
            if (method == AcpMethods.Client.SessionUpdate && parameters?["update"] is JsonObject update)
            {
                var kind = (string?)update["sessionUpdate"];
                if (kind == "agent_message_chunk" && update["content"]?["text"] is JsonValue text)
                    received.Enqueue(text.GetValue<string>());
                else if (kind is "replay_complete" or "available_commands_update")
                    received.Enqueue(kind);
            }
            return Task.CompletedTask;
        };
        return received;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MeasureReplay(bool slow)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_REPLAY_BENCH") != "1")
            Assert.Inconclusive("Set GORYNYCH_REPLAY_BENCH=1 to run the replay benchmark.");
        await using var conductor = Service(entries: 6000);
        conductor.Store.Update(Session, "fake", row => row.Cwd = Path.GetTempPath());
        var feed = conductor.Feed(Session);
        await using var warm = await Client.ConnectAsync(conductor);
        await warm.OpenAsync();
        feed.Journal.AppendMany(Enumerable.Range(0, 5000).Select(i => (JsonNode)Update(new string('x', 240), i.ToString())).ToArray());

        var start = Stopwatch.GetTimestamp();
        var rows = feed.Journal.ReadAll();
        var read = Stopwatch.GetElapsedTime(start);
        start = Stopwatch.GetTimestamp();
        foreach (var row in rows)
            _ = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["method"] = AcpMethods.Client.SessionUpdate,
                ["params"] = new JsonObject { ["sessionId"] = Session, ["update"] = row.DeepClone() },
            }.ToJsonString(AcpJson.TextOptions));
        var serialize = Stopwatch.GetElapsedTime(start);

        await using var reader = await Client.ConnectAsync(conductor, slow: slow, namedPipe: true);
        reader.Output.Reset();
        reader.Output.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        start = Stopwatch.GetTimestamp();
        var open = reader.OpenAsync();
        await reader.Output.Started.Task.WaitAsync(Wait);
        var liveStart = Stopwatch.GetTimestamp();
        await feed.PublishAsync(Update("live", "live"), null, () => { }).WaitAsync(Wait);
        var live = Stopwatch.GetElapsedTime(liveStart);
        await open.WaitAsync(Wait);
        TestContext.WriteLine($"slow={slow}: total={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, " +
            $"journal read/projection={read.TotalMilliseconds:F1} ms, standalone frame serialization={serialize.TotalMilliseconds:F1} ms, " +
            $"writes={reader.Output.Writes} ({reader.Output.WriteTime.TotalMilliseconds:F1} ms), " +
            $"flushes={reader.Output.Flushes} ({reader.Output.FlushTime.TotalMilliseconds:F1} ms), live publish={live.TotalMilliseconds:F1} ms");
    }

    sealed class Client(JsonRpcConnection rpc, Task serving, MeasuredOutput output, bool v2) : IAsyncDisposable
    {
        public JsonRpcConnection Rpc => rpc;
        public MeasuredOutput Output => output;

        public Task<JsonNode?> OpenAsync(bool delta = false, string sessionId = Session)
        {
            var parameters = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = Path.GetTempPath() };
            if (v2) parameters["replayFrom"] = new JsonObject { ["type"] = "start" };
            if (delta) parameters["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaReplayFrom] = new JsonObject { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = "1" },
            };
            return rpc.SendRequestAsync(v2 || delta ? AcpMethods.Agent.SessionResume : AcpMethods.Agent.SessionLoad, parameters);
        }

        public static async Task<Client> ConnectAsync(Conductor conductor, bool v2 = false, bool slow = false, bool namedPipe = false)
        {
            var link = new DuplexLink();
            var agent = link.AgentEnd;
            var client = link.ClientEnd;
            if (namedPipe)
            {
                var name = $"gorynych-replay-bench-{Guid.NewGuid():N}";
                var server = PipeListener.Create(name);
                var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try { await Task.WhenAll(server.WaitForConnectionAsync(), peer.ConnectAsync(5000)).WaitAsync(Wait); }
                catch
                {
                    await server.DisposeAsync();
                    await peer.DisposeAsync();
                    throw;
                }
                (agent, client) = ((server, server), (peer, peer));
            }
            var output = new MeasuredOutput(agent.Output);
            var serving = conductor.ServeClientAsync(agent.Input, output, "replay");
            var rpc = new JsonRpcConnection(slow ? new SlowInput(client.Input) : client.Input, client.Output, "replay");
            var result = new Client(rpc, serving, output, v2);
            try
            {
                rpc.Start();
                await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject
                {
                    ["protocolVersion"] = v2 ? 2 : 1,
                    [v2 ? "info" : "clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
                }).WaitAsync(Wait);
                return result;
            }
            catch
            {
                await result.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await rpc.DisposeAsync();
            await serving.WaitAsync(Wait);
        }
    }

    sealed class MeasuredOutput(Stream inner) : Stream
    {
        public TaskCompletionSource? Started { get; set; }
        public Task? Release { get; set; }
        public Func<ReadOnlyMemory<byte>, Task>? BeforeWrite { get; set; }
        public int Writes { get; private set; }
        public int Flushes { get; private set; }
        public TimeSpan WriteTime { get; private set; }
        public TimeSpan FlushTime { get; private set; }
        public void Reset() { Writes = Flushes = 0; WriteTime = FlushTime = default; }
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Started?.TrySetResult();
            if (Release is { } release) await release.WaitAsync(ct);
            if (BeforeWrite is { } before) await before(buffer).WaitAsync(ct);
            var start = Stopwatch.GetTimestamp();
            await inner.WriteAsync(buffer, ct);
            WriteTime += Stopwatch.GetElapsedTime(start);
            Writes++;
        }
        public override async Task FlushAsync(CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            await inner.FlushAsync(ct);
            FlushTime += Stopwatch.GetElapsedTime(start);
            Flushes++;
        }
    }

    sealed class SlowInput(Stream inner) : Stream
    {
        const int BytesPerDelay = 16 * 1024;
        int sinceDelay;

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            // Rate-limit bytes rather than reads. A reader must not become faster just
            // because the service happened to send the same bytes in fewer write calls.
            var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, BytesPerDelay - sinceDelay)], ct);
            sinceDelay += read;
            if (sinceDelay == BytesPerDelay)
            {
                sinceDelay = 0;
                await Task.Delay(2, ct);
            }
            return read;
        }
    }
}
