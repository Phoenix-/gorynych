using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use real pipe, host and stdio bridge. Neither the fixture nor the
    // receiving test accumulates the transcript. Only the harness owns it.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessStreamsFromStartThenContinues(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        int count = int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_ROWS"), out var n) &&
            n > 0 ? n : 1024;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "stream-rows"), count.ToString());
        var progress = Path.Combine(home, "stream-written");
        bool pause = Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_PAUSE") == "1";
        if (pause)
        {
            Assert.IsTrue(count >= 8192, "Use a long input to observe pipe backpressure.");
            File.WriteAllText(progress, "");
        }
        await using var lab = new ProcessLab(name, home, root) { PilotWriters = [root] };
        int service = await lab.StartAsync(PilotMode, ct);
        await using (var first = await lab.ClientAsync(PilotMode, bridge, ct))
        await using (var second = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            var a = new StreamCheck(root, count, slow:
                Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_SLOW") == "1");
            var b = new StreamCheck(root, count);
            first.Rpc.NotificationHandler = a.Receive;
            second.Rpc.NotificationHandler = b.Receive;
            await Open(first, a, bridge);
            await Open(second, b, !bridge);
            await lab.CheckHostAsync(first, 1, ct);
            var start = Stopwatch.GetTimestamp();
            var id = await PilotSend(second, root, ct);
            var done = Task.WhenAll(a.Turn.Task, b.Turn.Task);
            await Task.WhenAny(done, first.Rpc.Completion, second.Rpc.Completion).WaitAsync(ct);
            Assert.IsTrue(done.IsCompletedSuccessfully, $"Closed with live positions {a.Live}/{b.Live}: {a.Error} {b.Error}");
            var elapsed = Stopwatch.GetElapsedTime(start);
            var active = await second.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            var hostState = active!["agents"]!.AsArray().Single()!["hosts"]!.AsArray().Single()!;
            using var running = Process.GetProcessById(service);
            using var producer = Process.GetProcessById((int)hostState["processId"]!);
            Console.WriteLine($"LIVE {name} rows={count} readers=2 elapsedMs={elapsed.TotalMilliseconds:F0} " +
                $"servicePeak={running.PeakWorkingSet64} hostPeak={producer.PeakWorkingSet64} " +
                $"bridgePeak={Math.Max(first.BridgePeak, second.BridgePeak)}");
            foreach (var reader in new[] { a, b })
            {
                Assert.IsNull(reader.Error);
                Assert.AreEqual(count, reader.Rows);
                Assert.AreEqual(count, reader.Live);
                Assert.AreEqual(1, reader.Markers);
                Assert.AreEqual(id, reader.User);
                Assert.AreEqual("reply-" + id, reader.Reply);
            }

            async Task StallFirstRead()
            {
                var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                first.Rpc.NotificationHandler = async (method, args) =>
                {
                    await a.Receive(method, args);
                    if (a.Rows == 1 && paused.TrySetResult()) await release.Task.WaitAsync(ct);
                };
                var opening = first.Resume(root, ct);
                try
                {
                    await Task.WhenAny(paused.Task, opening).WaitAsync(ct);
                    Assert.IsTrue(paused.Task.IsCompletedSuccessfully);
                    // The client has consumed one row. Observe the producer
                    // directly, including any buffering by the OS or bridge.
                    long Produced() => new FileInfo(progress).Length * 128;
                    long sent = Produced();
                    for (int steady = 0; steady < 4;)
                    {
                        await Task.Delay(250, ct);
                        var current = Produced();
                        steady = current == sent ? steady + 1 : 0;
                        sent = current;
                    }
                    Console.WriteLine($"PAUSED {name} rows={count} produced={sent}..{sent + 127} received={a.Rows}");
                    Assert.AreEqual(1, a.Rows);
                    Assert.IsTrue(sent > 0 && sent + 127 < count, "Producer drained the entire history.");
                    Assert.IsFalse(opening.IsCompleted);
                }
                finally { release.TrySetResult(); }
                await opening;
                Assert.AreEqual(count / 128L, new FileInfo(progress).Length);
            }

            async Task Open(ProcessReader reader, StreamCheck check, bool viaBridge)
            {
                check.Timer.Start();
                if (pause && reader == first) await StallFirstRead();
                else await reader.Resume(root, ct);
                check.Timer.Stop();
                Assert.IsNull(check.Error);
                Assert.AreEqual(count, check.Rows);
                Assert.AreEqual(1, check.Markers);
                Assert.IsTrue(check.Idle);
                var status = await reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                var host = status!["agents"]!.AsArray().Single()!["hosts"]!.AsArray().Single()!;
                using var owner = Process.GetProcessById(service);
                using var adapter = Process.GetProcessById((int)host["processId"]!);
                Console.WriteLine($"STREAM {name} bridge={viaBridge} rows={count} textBytes={count * 1792L} " +
                    $"firstMs={check.First} totalMs={check.Timer.ElapsedMilliseconds} servicePeak={owner.PeakWorkingSet64} " +
                    $"hostPeak={adapter.PeakWorkingSet64} bridgePeak={reader.BridgePeak}");
            }
        }
        await lab.StopAsync(false);
        lab.CheckDisk("stream-line-", PilotText);
        var loads = lab.Calls("session/resume");
        Assert.HasCount(2, loads);
        Assert.IsTrue(loads.All(r => (string?)r["params"]?["replayFrom"]?["type"] == "start" &&
            r["params"]?["_meta"]?["gorynych/nativeRead"] is null));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    // Pause just one reader after joining the live feed. Under a small
    // backlog the reader can catch up. A gap must end its subscription
    // without interrupting the other reader or the accepted turn.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessStreamsPastAPausedLiveReader(string name) =>
        CheckLiveReadersAsync(name, progressing: false);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessStreamsAtDifferentReaderSpeeds(string name) =>
        CheckLiveReadersAsync(name, progressing: true);

    static async Task CheckLiveReadersAsync(string name, bool progressing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        bool large = Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_LIVE_LAG") == "1";
        bool overflow = large && !progressing;
        int count = progressing ? (large ? 65536 : 2048) : (large ? 40960 : 512);
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        await using var lab = new ProcessLab(name, home, root) { PilotWriters = [root] };
        await lab.StartAsync(PilotMode, ct);
        await using (var slow = await lab.ClientAsync(PilotMode, bridge: progressing, ct))
        await using (var editor = await lab.ClientAsync(PilotMode, bridge: !progressing, ct))
        {
            var a = new StreamCheck(root, 0);
            var b = new StreamCheck(root, 0);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            slow.Rpc.NotificationHandler = async (method, args) =>
            {
                var previous = a.Live;
                await a.Receive(method, args);
                if (progressing)
                {
                    if (a.Live > previous && a.Live % 64 == 0) await Task.Delay(35, ct);
                }
                else if (a.Live == 1 && paused.TrySetResult()) await release.Task.WaitAsync(ct);
            };
            editor.Rpc.NotificationHandler = b.Receive;
            await slow.Resume(root, ct);
            await editor.Resume(root, ct);
            await lab.CheckHostAsync(editor, 1, ct);
            File.WriteAllText(Path.Combine(home, "stream-rows"), count.ToString());
            var started = Stopwatch.GetTimestamp();
            string id;
            try
            {
                id = await PilotSend(editor, root, ct);
                if (!progressing) await paused.Task.WaitAsync(ct);
                await Task.WhenAny(b.Turn.Task, editor.Rpc.Completion).WaitAsync(ct);
                Assert.IsTrue(b.Turn.Task.IsCompletedSuccessfully, $"Writer closed after {b.Live} rows");
                if (!progressing) Assert.AreEqual(1, a.Live);
                Check(b);
            }
            finally { release.TrySetResult(); }
            // A bridge can reconnect with no active subscription. A missing
            // suffix on an open pipe still has to fail this test.
            var completed = Task.WhenAny(a.Turn.Task, slow.Rpc.Completion);
            while (!completed.IsCompleted)
            {
                var before = Volatile.Read(ref a.Live);
                try { await completed.WaitAsync(TimeSpan.FromSeconds(10), ct); }
                catch (TimeoutException)
                {
                    Assert.IsTrue(Volatile.Read(ref a.Live) > before,
                        $"Observer stopped at {a.Live}/{count} live rows");
                }
            }
            Console.WriteLine($"{(progressing ? "RATE" : "LAG")} {name} rows={count} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} " +
                $"observer={a.Live} editor={b.Live} disconnected={slow.Rpc.IsClosed}");
            if (overflow)
            {
                Assert.IsTrue(slow.Rpc.IsClosed);
                Assert.IsFalse(a.Turn.Task.IsCompleted);
                Assert.IsTrue(a.Live < count);
                Assert.IsNull(a.Error);
                Assert.AreEqual(1, a.Markers);
                Assert.AreEqual(id, a.User);
            }
            else Check(a);
            await lab.CheckHostAsync(editor, 1, ct);

            void Check(StreamCheck check)
            {
                Assert.IsTrue(check.Turn.Task.IsCompletedSuccessfully);
                Assert.IsNull(check.Error);
                Assert.AreEqual(1, check.Markers);
                Assert.AreEqual(id, check.User);
                Assert.AreEqual(count, check.Live);
                Assert.AreEqual("reply-" + id, check.Reply);
            }
        }
        await lab.StopAsync(false);
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk("live-line-", PilotText);
    }

    sealed class StreamCheck(string root, int count, bool slow = false)
    {
        internal readonly Stopwatch Timer = new();
        internal long First;
        internal int Rows, Live, Markers;
        internal bool Idle;
        internal string? Error, User, Reply;
        internal readonly TaskCompletionSource Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly string text = new('x', 1792);

        internal Task Receive(string method, JsonNode? parameters)
        {
            if (method != "session/update" || parameters?["update"] is not JsonObject row) return Task.CompletedTask;
            if ((string?)parameters["sessionId"] != root || row["_meta"]?["gorynych/nativeRead"] is not null)
                Error ??= "Address or private metadata";
            switch ((string?)row["sessionUpdate"])
            {
                case "agent_message" when Markers == 0:
                    if (Rows == 0) First = Timer.ElapsedMilliseconds;
                    if ((string?)row["messageId"] != $"stream-line-{Rows}" ||
                        (string?)row["content"]?[0]?["text"] != text) Error ??= $"Missing or changed row {Rows}";
                    Rows++;
                    // Keep individual writes flowing but take over 30 s
                    // per page. The opt-in run exceeds the handshake timer.
                    if (slow && Rows <= 768) return Task.Delay(150);
                    break;
                case "replay_complete":
                    if (Rows != count) Error ??= "Premature marker";
                    Markers++;
                    break;
                case "state_update" when (string?)row["state"] == "idle":
                    Idle = true;
                    if ((string?)row["stopReason"] == "end_turn") Turn.TrySetResult();
                    break;
                case "user_message":
                    if (User is not null) Error ??= "Duplicate input";
                    User = (string?)row["messageId"];
                    break;
                case "agent_message" when (string?)row["messageId"] is { } id && id.StartsWith("live-line-", StringComparison.Ordinal):
                    if (User is null || id != $"live-line-{Live}" || (string?)row["content"]?[0]?["text"] != text)
                        Error ??= $"Missing or changed live row {Live}";
                    Live++;
                    break;
                case "agent_message":
                    if (Reply is not null) Error ??= "Duplicate reply";
                    Reply = (string?)row["content"]?[0]?["text"];
                    break;
            }
            return Task.CompletedTask;
        }
    }
}
