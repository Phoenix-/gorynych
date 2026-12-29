using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativeProcessCreatedTreeReplaysMarkersOnlyToTheJoiningClient()
    {
        var transcript = new NativeTranscript(Session, follow: true, created: true, work: true);
        var frames = new List<NativeTranscript.Frame>();
        void Add(JsonObject row, string? child = null) =>
            frames.Add(transcript.Project(new NativeSessionUpdate(child ?? Session, child is null ? null : Session, row))!);
        Add(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
        transcript.ValidateOpening();
        Add(ChildMirror());
        Add(FollowRow("""{"sessionUpdate":"agent_message","messageId":"report","content":[{"type":"text","text":"child output"}]}"""), WorkerId);
        Add(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}"""));
        var idle = BusyChild();
        idle["state"] = "idle";
        idle["background"]!.AsArray().Add(new JsonObject { ["type"] = "terminal", ["terminalId"] = "shell" });
        Add(idle);
        Assert.IsTrue(transcript.HasBackground && transcript.CanSnapshot);
        Assert.IsFalse(frames.Any(f => f.Kind == "replay_complete"));
        var joined = NativeTranscript.Snapshot(Session, frames.ToArray(), created: true).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            "subagent_update", "agent_message", "terminal_update", "replay_complete", "replay_complete",
            "subagent_update", "state_update",
        }, joined.Select(f => f.Kind).ToArray());
        Assert.IsNull(joined[0].Value["state"]);
        Assert.AreEqual(WorkerId, joined[1].Session);
        Assert.AreEqual(Session, joined[3].Session);
        Assert.AreEqual(WorkerId, joined[4].Session);
        Assert.IsTrue(JsonNode.DeepEquals(ChildMirror(), joined[5].Value));
        Assert.IsTrue(JsonNode.DeepEquals(idle, joined[6].Value));

        // A child could have spoken before session/new identified its owner.
        var premature = new NativeTranscript(Session, follow: true, created: true, work: true);
        Assert.ThrowsExactly<JsonRpcException>(() => premature.Project(new NativeSessionUpdate(Session, null, DeclareWorker())));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "read")]
    [DataRow("claude-acp", "read")]
    [DataRow("codex-acp", "continue")]
    [DataRow("claude-acp", "continue")]
    public async Task NativeProcessViewerReportsItsOwnAccess(string name, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "advertise-input"), "");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync(mode, ct);
        await using (var ordinary = await lab.ClientAsync(mode, true, ct))
        await using (var direct = await lab.ClientAsync(mode, false, ct))
        {
            foreach (var reader in new[] { ordinary, direct })
            {
                var list = await reader.Rpc.SendRequestAsync("session/list", new JsonObject { ["cwd"] = lab.Workspace }, ct);
                var meta = list!["sessions"]![0]!["_meta"]!;
                Check(meta);
                Assert.IsNull(meta[GorynychProtocol.MetaSessionState]);
                var result = await reader.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
                Check(result?["_meta"]);
                var info = reader.Rows.Single(r => (string?)r["sessionUpdate"] == "session_info_update");
                Check(info["_meta"]);
                Assert.AreEqual("upstream", (string?)info["_meta"]?["fixture/other"]);
                if (mode == "read")
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                        reader.Rpc.SendRequestAsync("session/prompt", Prompt("viewer test", root), ct));
            }
            await lab.CheckHostAsync(direct, 1, ct);
            foreach (var reader in new[] { ordinary, direct })
            {
                await reader.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
                await reader.Rpc.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = root }, ct);
            }
        }
        await lab.StopAsync(restart: false);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.HasCount(mode == "read" ? 0 : 4, lab.Calls("session/cancel"));
        Assert.HasCount(1, lab.Calls("session/close"));

        void Check(JsonNode? meta)
        {
            if (mode == "read")
            {
                Assert.AreEqual("read-only", (string?)meta?[GorynychProtocol.MetaInteractivity]);
                Assert.IsFalse(string.IsNullOrWhiteSpace((string?)meta?[GorynychProtocol.MetaInteractivityReason]));
            }
            else Assert.AreNotEqual("read-only", (string?)meta?[GorynychProtocol.MetaInteractivity]);
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "continue", "permission", "yes")]
    [DataRow("claude-acp", "continue", "permission", "no")]
    [DataRow("codex-acp", "continue", "running", "no")]
    [DataRow("claude-acp", "continue", "running", "yes")]
    [DataRow("codex-acp", "continue", "background", null)]
    [DataRow("claude-acp", "continue", "background", null)]
    [DataRow("codex-acp", "new", "permission", "no")]
    [DataRow("claude-acp", "new", "background", null)]
    [DataRow("claude-acp", "new-keys", "permission", "yes")]
    [DataRow("codex-acp", "new-keys", "background", null)]
    public async Task NativeProcessInteractiveTurn(string name, string mode, string scenario, string? choice)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "work.txt"), scenario);
        File.WriteAllText(Path.Combine(home, "hold-work"), "");
        Console.WriteLine($"{name} {scenario} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        var created = mode != "continue";
        await lab.StartAsync(mode, ct);
        await using (var ordinary = await lab.ClientAsync(mode, true, ct))
        await using (var sender = await lab.ClientAsync(mode, false, ct, requests: false))
        {
            var question = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int asked = 0, unexpected = 0;
            ordinary.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method == "session/request_permission") question.TrySetResult(req.Params);
                Interlocked.Increment(ref asked);
                return answer.Task.WaitAsync(token);
            };
            sender.Rpc.RequestHandler = (_, token) =>
            {
                Interlocked.Increment(ref unexpected);
                return answer.Task.WaitAsync(token);
            };
            if (created)
            {
                var opening = await sender.Rpc.SendRequestAsync("session/new", new JsonObject
                {
                    ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
                }, ct);
                Assert.AreEqual(root, (string?)opening?["sessionId"]);
                await LinkHarness.Until(() => sender.Rows.Any(r => (string?)r["state"] == "idle"),
                    "creator is active", 15000).WaitAsync(ct);
            }
            else
            {
                await lab.ListAsync(sender, ct);
                await sender.Resume(root, ct);
            }
            await ordinary.Resume(root, ct);
            await lab.CheckHostAsync(sender, 1, ct);
            var readers = new[] { ordinary, sender };
            try
            {
                var input = mode == "new-keys" ? Keyed(root, "active-request", "interactive sample") : Prompt("interactive sample", root);
                var response = await sender.Rpc.SendRequestAsync("session/prompt", input, ct);
                var id = (string?)response?["messageId"];
                Assert.IsFalse(string.IsNullOrEmpty(id));
                if (choice is not null)
                {
                    await Seen(() => question.Task.IsCompleted && readers.All(reader =>
                        reader.Rows.Any(r => (string?)r["toolCallId"] == "review") &&
                        State(reader) == (scenario == "permission" ? "requires_action" : "running")));
                    var parameters = await question.Task;
                    Assert.AreEqual(root, (string?)parameters?["sessionId"]);
                    Assert.AreEqual("review", (string?)parameters?["subject"]?["toolCall"]?["toolCallId"]);
                    Assert.AreEqual("Review sample report?", (string?)parameters?["title"]);
                    Assert.AreEqual("The example contains no real data.", (string?)parameters?["description"]);
                    Assert.AreEqual("Review sample report", (string?)parameters?["subject"]?["toolCall"]?["title"]);
                    CollectionAssert.AreEqual(new[] { "yes", "no" },
                        parameters!["options"]!.AsArray().Select(o => (string)o!["optionId"]!).ToArray());
                    answer.SetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = choice } });
                    await Seen(() => readers.All(r => r.Rows.Any(TurnEnd)));
                    var decision = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "decision.json")))!;
                    Assert.AreEqual("review-once", (string?)decision["id"]);
                    Assert.AreEqual(choice, (string?)decision["result"]?["outcome"]?["optionId"]);
                    foreach (var reader in readers)
                    {
                        Assert.AreEqual(choice == "yes" ? "completed" : "failed",
                            (string?)reader.Rows.Last(r => (string?)r["toolCallId"] == "review")["status"]);
                        CollectionAssert.AreEqual(scenario == "permission" ?
                            new[] { "idle", "running", "requires_action", "running", "idle" } :
                            new[] { "idle", "running", "idle" },
                            reader.Rows.Where(r => r["state"] is not null).Select(r => (string)r["state"]!).ToArray());
                    }
                }
                else
                {
                    await Seen(() => readers.All(r => r.Rows.Any(TurnEnd)));
                    await using var joined = await lab.ClientAsync(mode, false, ct);
                    await joined.Resume(root, ct);
                    readers = [.. readers, joined];
                    foreach (var reader in readers)
                    {
                        var rows = reader.Rows.ToArray();
                        var idle = Array.FindIndex(rows, TurnEnd);
                        var terminal = Array.FindIndex(rows, r => (string?)r["terminalId"] == "report-term");
                        var tool = Array.FindIndex(rows, r => (string?)r["toolCallId"] == "report-tool");
                        Assert.IsTrue(terminal >= 0 && terminal < tool && tool < idle);
                        Assert.AreEqual("report-term", (string?)rows[tool]["content"]?[0]?["terminalId"]);
                        Assert.AreEqual("report-term", (string?)rows[idle]["background"]?[0]?["terminalId"]);
                        Assert.AreEqual("report-tool", (string?)rows[idle]["background"]?[1]?["toolCallId"]);
                    }
                    File.WriteAllText(Path.Combine(home, "release"), "");
                    await Seen(() => readers.All(r => r.Rows.Last()?["background"] is JsonArray { Count: 0 }));
                    foreach (var reader in readers)
                    {
                        var tail = reader.Rows.SkipWhile(r => !TurnEnd(r)).Skip(1).ToArray();
                        Assert.AreEqual(4, tail.Length);
                        Assert.AreEqual("ZmluaXNoCg==", (string?)tail[0]["data"]);
                        Assert.AreEqual(0, (int?)tail[1]["exitStatus"]?["exitCode"]);
                        Assert.AreEqual("completed", (string?)tail[2]["status"]);
                        Assert.AreEqual("idle", State(reader));
                    }
                }
                foreach (var reader in readers)
                {
                    Assert.AreEqual(created && reader == sender ? 0 : 1,
                        reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    CollectionAssert.AreEqual(new[] { id, "answer-" + id },
                        reader.Rows.Where(r => r["messageId"] is not null).Select(r => (string)r["messageId"]!).ToArray());
                }
            }
            finally
            {
                answer.TrySetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } });
                File.WriteAllText(Path.Combine(home, "release"), "");
            }
            Assert.AreEqual(choice is null ? 0 : 1, asked);
            Assert.AreEqual(0, unexpected);
            static string? State(ProcessReader reader) => (string?)reader.Rows.Last(r => r["state"] is not null)["state"];
            async Task Seen(Func<bool> condition)
            {
                await LinkHarness.Until(() => readers.Any(r => r.Rpc.IsClosed) || condition(), "interactive traffic", 15000).WaitAsync(ct);
                Assert.IsFalse(readers.Any(r => r.Rpc.IsClosed), "lost native connection");
            }
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(created ? 0 : 1, lab.Calls("session/resume"));
        Assert.HasCount(created ? 1 : 0, lab.Calls("session/new"));
        lab.CheckDisk("interactive sample", "Review sample report", "report-term", "ZmluaXNoCg==");
    }
}
