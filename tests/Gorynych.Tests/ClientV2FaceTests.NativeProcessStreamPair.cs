using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One RPC carries both address spaces. The scripted source waits for
    // both requests, then interleaves their updates before either reply.
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessStreamsTwoCommandHistoriesIndependently()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        var sample = new DiscoveryCase();
        sample.Pages();
        var home = sample.Home;
        var roots = new[] { sample.First, sample.Second };
        var fixture = Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_PAIR");
        var paths = new[] { "left.jsonl", "right.jsonl" }.Select(file => Path.Combine(fixture ?? home, file)).ToArray();
        if (fixture is null)
            for (int i = 0; i < roots.Length; i++) File.WriteAllLines(paths[i], Commands(i));
        File.WriteAllText(Path.Combine(home, "root.txt"), sample.First);
        File.WriteAllText(Path.Combine(home, "overlap"), "");
        File.WriteAllText(Path.Combine(home, "recorded-writers"), sample.Second);
        await using var lab = new ProcessLab("codex-acp", home, sample.First)
        {
            OtherRoots = [sample.Second], Recording = paths[0], TreeRecording = paths[1], PilotWriters = roots,
        };
        var pid = await lab.StartAsync(PilotMode, ct);
        await using (var ordinary = await lab.ClientAsync(PilotMode, true, ct))
        await using (var direct = await lab.ClientAsync(PilotMode, false, ct))
        {
            var watches = new List<CommandCheck>();
            foreach (var reader in new[] { ordinary, direct })
            {
                var watch = Stopwatch.StartNew();
                using var first = new CommandCheck(paths[0], watch);
                using var second = new CommandCheck(paths[1], watch);
                watches.AddRange([first, second]);
                reader.Rpc.NotificationHandler = (method, p) =>
                {
                    if (method == "session/update" && p?["update"] is JsonObject row)
                    {
                        if ((string?)p["sessionId"] == sample.First) first.Observe(row);
                        else if ((string?)p["sessionId"] == sample.Second) second.Observe(row);
                        else first.Error ??= "Unknown route";
                    }
                    return Task.CompletedTask;
                };
                await Task.WhenAll(roots.Select(root => reader.Resume(root, ct)));
                first.Check();
                second.Check();
                using var owner = Process.GetProcessById(pid);
                Console.WriteLine($"PAIR bridge={reader == ordinary} rows={first.Rows}/{second.Rows} " +
                    $"firstMs={first.First}/{second.First} totalMs={watch.ElapsedMilliseconds} servicePeak={owner.PeakWorkingSet64}");
            }
            await lab.CheckHostAsync(direct, 1, ct);
            string[] ids = [await PilotSend(ordinary, sample.First, ct), await PilotSend(direct, sample.Second, ct)];
            Assert.AreNotEqual(ids[0], ids[1]);
            await Task.WhenAll(watches.Select(w => w.Turn.Task)).WaitAsync(ct);
            for (int i = 0; i < watches.Count; ++i)
            {
                Assert.IsNull(watches[i].Error);
                Assert.AreEqual(ids[i % 2], watches[i].User);
                Assert.AreEqual("reply-" + ids[i % 2], watches[i].Reply);
            }
        }
        await lab.StopAsync(false);
        lab.CheckDisk("fixture-shell", PilotText);
        var loads = lab.Calls("session/resume");
        CollectionAssert.AreEquivalent(roots.Concat(roots).ToArray(),
            loads.Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        CollectionAssert.AreEquivalent(roots,
            lab.Calls("session/prompt").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.IsEmpty(lab.Calls("session/cancel"));

        static IEnumerable<string> Commands(int side)
        {
            int count = int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_COMMANDS"), out int n)
                && n > 0 ? n : 300;
            // Deliberately reuse terminal and tool IDs on the two routes.
            var output = new string(side == 0 ? 'A' : 'B', 4096);
            for (int i = 0; i < count; i++)
            {
                string id = $"shell-{i}";
                yield return new JsonObject
                {
                    ["sessionUpdate"] = "terminal_update", ["terminalId"] = id, ["command"] = "fixture-shell",
                }.ToJsonString();
                yield return new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["status"] = "completed",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "terminal", ["terminalId"] = id }),
                }.ToJsonString();
                yield return new JsonObject
                {
                    ["sessionUpdate"] = "terminal_update", ["terminalId"] = id, ["exitStatus"] = new JsonObject { ["exitCode"] = 0 },
                    ["output"] = new JsonObject { ["data"] = output },
                }.ToJsonString();
            }
            yield return """{"sessionUpdate":"replay_complete"}""";
            yield return """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
        }
    }

    sealed class CommandCheck(string path, Stopwatch timer) : IDisposable
    {
        readonly IEnumerator<string> lines = File.ReadLines(path).GetEnumerator();
        internal int Rows;
        internal long First;
        internal string? Error, User, Reply;
        internal readonly TaskCompletionSource Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool read, marked;

        internal void Observe(JsonObject row)
        {
            var kind = (string?)row["sessionUpdate"];
            if (!read)
            {
                if (Rows == 0) First = timer.ElapsedMilliseconds;
                if (!lines.MoveNext() || !JsonNode.DeepEquals(JsonNode.Parse(lines.Current), row))
                    Error ??= $"Different recorded frame at {Rows}";
                Rows++;
                if (kind == "replay_complete") marked = true;
                return;
            }
            switch (kind)
            {
                case "user_message":
                    if (User is not null) Error ??= "Duplicate input";
                    User = (string?)row["messageId"];
                    break;
                case "agent_message":
                    if (Reply is not null) Error ??= "Duplicate answer";
                    Reply = (string?)row["content"]?[0]?["text"];
                    break;
                case "state_update":
                    if ((string?)row["stopReason"] == "end_turn") Turn.TrySetResult();
                    break;
                default: Error ??= $"Unexpected {kind}"; break;
            }
        }

        internal void Check()
        {
            read = true;
            Assert.IsNull(Error);
            Assert.IsTrue(marked);
            Assert.IsFalse(lines.MoveNext());
        }

        public void Dispose() => lines.Dispose();
    }
}
