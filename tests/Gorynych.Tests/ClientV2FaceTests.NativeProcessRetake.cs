using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, "permission", "no")]
    [DataRow("claude-acp", false, "running", "yes")]
    [DataRow("codex-acp", true, "running", "no")]
    [DataRow("claude-acp", true, "permission", "yes")]
    public async Task NativeProcessRetakesThePendingQuestion(string name, bool crash, string scenario, string choice)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "work.txt"), scenario);
        var decision = Path.Combine(home, "decision.json");
        Console.WriteLine($"{name} crash={crash} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        await using (var ordinary = await lab.ClientAsync("continue", true, ct))
        {
            var question = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int asked = 0;
            ordinary.Rpc.RequestHandler = (req, token) =>
            {
                Interlocked.Increment(ref asked);
                if (req.Method == "session/request_permission") question.TrySetResult(req.Params);
                return answer.Task.WaitAsync(token);
            };
            await lab.ListAsync(ordinary, ct);
            await ordinary.Resume(root, ct);
            await lab.CheckHostAsync(ordinary, 1, ct);
            try
            {
                string id;
                await using (var sender = await lab.ClientAsync("continue", false, ct, requests: false))
                {
                    await sender.Resume(root, ct);
                    var reply = await sender.Rpc.SendRequestAsync("session/prompt", Prompt("first sample", root), ct);
                    id = (string)reply!["messageId"]!;
                    var request = await question.Task.WaitAsync(ct);
                    Assert.AreEqual("review", (string?)request?["subject"]?["toolCall"]?["toolCallId"]);
                    await LinkHarness.Until(() => ordinary.Rows.Any(r => (string?)r["messageId"] == id),
                        "original input", 15000).WaitAsync(ct);
                    await AssertBusyListAsync(lab, sender, ct);
                    if (crash) await lab.CrashServiceAsync();
                    else await lab.StopAsync(restart: true);
                }

                // Only the bridge starts a new service. The adapter is
                // still waiting for the answer to its original RPC.
                await LinkHarness.Until(() => File.Exists(decision) ||
                    ordinary.Rows.Count(r => (string?)r["messageId"] == id) == 2,
                    "same live turn after service loss", 35000).WaitAsync(ct);
                await lab.CheckHostAsync(ordinary, 1, ct);
                Assert.IsFalse(File.Exists(decision), "No one answered the question yet.");
                Assert.AreEqual(1, asked);
                await using var other = await lab.ClientAsync("continue", false, ct, requests: false);
                await AssertBusyListAsync(lab, other, ct);
                await other.Resume(root, ct);
                Assert.AreEqual(scenario == "permission" ? "requires_action" : "running",
                    (string?)other.Rows.Last(r => r["state"] is not null)["state"]);
                Assert.AreEqual("pending", (string?)other.Rows.Single(r => (string?)r["toolCallId"] == "review")["status"]);
                Assert.HasCount(1, lab.Calls("session/list"));
                Assert.HasCount(1, lab.Calls("session/resume"));
                Assert.HasCount(1, lab.Calls("session/prompt"));

                answer.SetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = choice } });
                await Task.WhenAll(ordinary.WaitForTurn(ct), other.WaitForTurn(ct));
                var delivered = JsonNode.Parse(File.ReadAllText(decision))!;
                Assert.AreEqual("review-once", (string?)delivered["id"]);
                Assert.AreEqual(choice, (string?)delivered["result"]?["outcome"]?["optionId"]);
                Assert.AreEqual(1, asked);

                // Releasing the adopted turn must allow a new, explicit input.
                File.WriteAllText(Path.Combine(home, "work.txt"), "plain");
                var next = await ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("next sample", root), ct);
                var second = (string)next!["messageId"]!;
                Assert.AreNotEqual(id, second);
                foreach (var reader in new[] { ordinary, other })
                {
                    await LinkHarness.Until(() => reader.Rows.Count(TurnEnd) == 2,
                        "second turn finished", 15000).WaitAsync(ct);
                    Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    CollectionAssert.AreEqual(new[] { id, "answer-" + id, second, "answer-" + second },
                        reader.Rows.Where(r => r["messageId"] is not null).Select(r => (string)r["messageId"]!)
                            .Skip(reader == ordinary ? 1 : 0).ToArray());
                }
            }
            finally
            {
                answer.TrySetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } });
            }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("session/list"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        lab.CheckDisk("first sample", "next sample", "Review sample report");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", false, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", false, true)]
    public async Task NativeProcessRetakesLiveBackground(string name, bool crash, bool afterQuestion)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "work.txt"), afterQuestion ? "interactive" : "background");
        File.WriteAllText(Path.Combine(home, "hold-work"), "");
        Console.WriteLine($"{name} crash={crash} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        await using (var bridge = await lab.ClientAsync("continue", true, ct))
        {
            await lab.ListAsync(bridge, ct);
            await bridge.Resume(root, ct);
            await lab.CheckHostAsync(bridge, 1, ct);
            static bool Held(JsonObject row) => (string?)row["state"] == "idle" && row["background"] is JsonArray { Count: 2 };
            var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int asked = 0;
            bridge.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method == "session/request_permission") Interlocked.Increment(ref asked);
                return answer.Task.WaitAsync(token);
            };
            try
            {
                var response = await bridge.Rpc.SendRequestAsync("session/prompt", Prompt("watch this job", root), ct);
                var id = (string)response!["messageId"]!;
                if (afterQuestion)
                {
                    await LinkHarness.Until(() => Volatile.Read(ref asked) > 0, "question", 15000).WaitAsync(ct);
                    await lab.StopAsync(restart: true);
                    await LinkHarness.Until(() => bridge.Rows.Count(r => (string?)r["messageId"] == id) == 2,
                        "question after restart", 20000).WaitAsync(ct);
                    await lab.CheckHostAsync(bridge, 1, ct);
                    answer.SetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "no" } });
                }
                await LinkHarness.Until(() => bridge.Rows.Any(Held) && File.Exists(Path.Combine(home, "paused")),
                    "active background work", 15000).WaitAsync(ct);
                if (crash) await lab.CrashServiceAsync();
                else if (afterQuestion) Assert.AreEqual(0, await AcpBridge.RestartAsync(lab.Pipe, true, TimeSpan.FromSeconds(10), false));
                else await lab.StopAsync(restart: true);
                await LinkHarness.Until(() => bridge.Rows.Count(Held) == 2, "background after restart", 20000).WaitAsync(ct);
                await lab.CheckHostAsync(bridge, 1, ct);
                await using var peer = await lab.ClientAsync("continue", false, ct);
                await AssertBusyListAsync(lab, peer, ct);
                await peer.Resume(root, ct);
                Assert.IsTrue(Held(peer.Rows.Last()));
                Assert.AreEqual("start\n", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
                    (string)peer.Rows.Single(r => (string?)r["terminalId"] == "report-term")["output"]!["data"]!)));
                File.WriteAllText(Path.Combine(home, "release"), "");
                foreach (var reader in new[] { bridge, peer })
                {
                    await LinkHarness.Until(() => reader.Rows.LastOrDefault() is { } last &&
                        (string?)last["state"] == "idle" && last["background"] is JsonArray { Count: 0 },
                        "last background update", 10000).WaitAsync(ct);
                    var tail = reader.Rows.TakeLast(4).ToArray();
                    Assert.AreEqual("ZmluaXNoCg==", (string?)tail[0]["data"]);
                    Assert.AreEqual(0, (int?)tail[1]["exitStatus"]?["exitCode"]);
                    Assert.AreEqual("completed", (string?)tail[2]["status"]);
                    Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    CollectionAssert.AreEqual(new[] { id, "answer-" + id },
                        reader.Rows.Where(r => r["messageId"] is not null).TakeLast(2).Select(r => (string)r["messageId"]!).ToArray());
                }
            }
            finally
            {
                answer.TrySetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } });
                File.WriteAllText(Path.Combine(home, "release"), "");
            }
            Assert.AreEqual(afterQuestion ? 1 : 0, asked);
            if (afterQuestion)
            {
                var decision = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "decision.json")))!;
                Assert.AreEqual("no", (string?)decision["result"]?["outcome"]?["optionId"]);
            }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("session/list"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        lab.CheckDisk("watch this job", "Monitor sample output", "report-term", "ZmluaXNoCg==");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessMissingOpeningDoesNotResumeBehindAJob(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "work.txt"), "background");
        File.WriteAllText(Path.Combine(home, "hold-work"), "");
        File.WriteAllText(Path.Combine(home, "large-response"), "");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("continue", ct);
        var bridge = await lab.ClientAsync("continue", true, ct);
        await using (bridge)
        {
            await lab.ListAsync(bridge, ct);
            await bridge.Resume(root, ct);
            await lab.CheckHostAsync(bridge, 1, ct);
            try
            {
                await bridge.Rpc.SendRequestAsync("session/prompt", Prompt("watch this job", root), ct);
                await LinkHarness.Until(() => bridge.Rows.Any(r => r["background"] is JsonArray { Count: 2 }) &&
                    File.Exists(Path.Combine(home, "paused")), "job after large open", 15000).WaitAsync(ct);
                var count = bridge.Rows.Count();
                await lab.StopAsync(restart: true);
                await lab.CheckHostAsync(bridge, 1, ct);
                await using var other = await lab.ClientAsync("continue", false, ct);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => other.Resume(root, ct));
                Assert.IsEmpty(other.Rows);
                Assert.AreEqual(count, bridge.Rows.Count());
                Assert.HasCount(1, lab.Calls("session/list"));
                Assert.HasCount(1, lab.Calls("session/resume"));
                Assert.HasCount(1, lab.Calls("session/prompt"));
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
        }
        await lab.StopReattachedAsync();
        var log = await bridge.BridgeErrors!;
        StringAssert.Contains(log, "could not be resumed");
        StringAssert.Contains(log, "connected again; 0 sessions resumed");
        lab.CheckDisk("watch this job", "Monitor sample output", "report-term", "fixture/padding");
    }
}
