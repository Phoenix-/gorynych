using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string SteeringId = "gorynych/steeringMessageId";
    static JsonObject PilotSteer(string root, string text = PilotText)
    {
        var request = Prompt(text, root);
        request["_meta"] = new JsonObject
        {
            ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
            [GorynychProtocol.MetaPromptId] = "client-attempt",
            [GorynychProtocol.MetaMessageId] = "untrusted",
            [SteeringId] = "untrusted",
        };
        return request;
    }

    static Task<JsonNode?> PilotInject(ProcessReader client, string root, CancellationToken ct) =>
        client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(root), ct);

    static bool PilotRunning(ProcessReader client, string root) => client.Routed.Any(row =>
        row.Address == root && (string?)row.Update["state"] == "running");

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", true, true)]
    public async Task NativeProcessPilotSteerJoinsOnlyThisTurn(string name, bool bridge, bool created)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        var codex = name == "codex-acp";
        await using var lab = sample.Prepare(name);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), codex ? "chunk" : "ack-first");
        var pause = codex ? "hold-steer-reply" : "hold-echo";
        File.WriteAllText(Path.Combine(sample.Home, pause), "");
        await lab.StartAsync(PilotMode, ct);
        string root;
        string id;
        await using (var user = await lab.ClientAsync(PilotMode, bridge, ct, steeringIds: true))
        await using (var watcher = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            var watch = await user.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(sample.Watch), ct);
            Assert.AreEqual(false, (bool?)watch?["_meta"]?[GorynychProtocol.MetaSessionSteering]);
            var opened = created
                ? await user.Rpc.SendRequestAsync("session/new", new JsonObject
                    { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() }, ct)
                : await user.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(sample.First), ct);
            root = created ? (string)opened!["sessionId"]! : sample.First;
            Assert.AreEqual(true, (bool?)opened?["_meta"]?[GorynychProtocol.MetaSessionSteering]);
            await lab.CheckHostAsync(user, 1, ct);
            if (!created) await watcher.Resume(root, ct);
            await user.Resume(sample.Second, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(user, sample.Watch, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(watcher, sample.Second, ct));
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
            var original = await PilotSend(created ? user : watcher, root, ct);
            if (created)
            {
                await LinkHarness.Until(() => PilotRunning(user, root), "published creator turn").WaitAsync(ct);
                await watcher.Resume(root, ct);
            }
            await LinkHarness.Until(() => PilotRunning(user, root) && PilotRunning(watcher, root),
                "active pilot readers").WaitAsync(ct);
            Assert.AreEqual("promptRequired", (string?)(await PilotInject(user, sample.Second, ct))?["outcome"]);
            var attempt = PilotInject(user, root, ct);
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")) || attempt.IsCompleted,
                    "separate injection and echo").WaitAsync(ct);
                if (attempt.IsCompleted) await attempt;
                Assert.IsFalse(attempt.IsCompleted);
                if (codex) await user.WaitForTurn(ct);
                else Assert.IsEmpty(PilotAnswers(user, root).Where(a => a.StartsWith("received ", StringComparison.Ordinal)));
            }
            finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }

            var response = await attempt;
            Assert.AreEqual("injected", (string?)response?["outcome"]);
            id = (string)response!["_meta"]![SteeringId]!;
            Assert.IsTrue(Guid.TryParse(id, out _));
            Assert.AreNotEqual(original, id);
            foreach (var reader in new[] { user, watcher })
            {
                await PilotWait(reader, root, "received " + id, ct);
                await reader.WaitForTurn(ct);
                CheckInput(reader);
            }
            Assert.AreEqual("promptRequired", (string?)(await PilotInject(user, root, ct))?["outcome"]);
            await DiscoveryClose(watcher, root, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(watcher, root, ct));
            await DiscoveryClose(user, root, ct);
        }
        await lab.StopAsync(restart: false);
        if (created) lab.PilotWriters = [root];
        await lab.StartAsync(PilotMode, ct);
        await using (var cold = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            await cold.Resume(root, ct);
            await lab.CheckHostAsync(cold, 2, ct);
            CheckInput(cold);
            Assert.IsTrue(PilotAnswers(cold, root).Contains("received " + id));
        }
        await lab.StopAsync(restart: false);
        var input = lab.Calls(GorynychProtocol.MethodSteering).Single()["params"]!.AsObject();
        Assert.AreEqual(root, (string?)input["sessionId"]);
        Assert.IsTrue(JsonNode.DeepEquals(input["_meta"], JsonNode.Parse(
            """{"steering":{"idleBehavior":"promptRequired"}}""")));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "untrusted");

        void CheckInput(ProcessReader reader)
        {
            var row = reader.Routed.Single(r => (string?)r.Update["messageId"] == id &&
                r.Update["content"] is not JsonArray { Count: 0 });
            Assert.AreEqual(root, row.Address);
            var content = row.Update["content"];
            Assert.AreEqual(PilotText, (string?)(content is JsonArray ? content[0] : content)?["text"]);
            Assert.IsFalse(row.Update.ToJsonString().Contains("untrusted", StringComparison.Ordinal));
            Assert.IsNull(row.Update["_meta"]?[GorynychProtocol.MetaSteered]);
        }
    }

    // The adapter and active turn support steering. Requesting the ID
    // extension still cannot grant it through a bridge joining 'new', on
    // 'new-keys' or on 'continue'. The creator in 'new' did not opt in.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "new")]
    [DataRow("claude-acp", "new")]
    [DataRow("codex-acp", "new-keys")]
    [DataRow("claude-acp", "new-keys")]
    [DataRow("codex-acp", "continue")]
    [DataRow("claude-acp", "continue")]
    public async Task NativeProcessPilotSteerCannotBorrowThePilotGrant(string name, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        await lab.StartAsync(mode, ct);
        await using (var user = await lab.ClientAsync(mode, false, ct, steeringIds: mode != "new"))
        await using (var bridge = await lab.ClientAsync(mode, true, ct, steeringIds: true))
        {
            var root = mode == "continue" ? sample.First : await PilotNew(user, lab.Workspace, ct);
            if (mode == "continue") await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await LinkHarness.Until(() => user.Rows.Any(r => (string?)r["state"] == "idle"), "writable tab").WaitAsync(ct);
            await bridge.Resume(root, ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root) && PilotRunning(bridge, root), "same running turn").WaitAsync(ct);
            foreach (var reader in new[] { user, bridge })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(reader, root, ct));
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            Assert.IsFalse(user.Rows.Any(TurnEnd));
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            await Task.WhenAll(user.WaitForTurn(ct), bridge.WaitForTurn(ct));
        }
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "untrusted");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "child-only", true)]
    [DataRow("claude-acp", "conflicting-reply", true)]
    [DataRow("codex-acp", "wrong-text", true)]
    [DataRow("claude-acp", "truncated", false)]
    [DataRow("codex-acp", "extra", false)]
    [DataRow("claude-acp", "reused", true)]
    [DataRow("codex-acp", "dropped", false)]
    [DataRow("claude-acp", "no-id", true)]
    [DataRow("codex-acp", "wrong-id", true)]
    [DataRow("claude-acp", "other-turn", false)]
    [DataRow("codex-acp", "late", true)]
    [DataRow("claude-acp", "unidentified", false)]
    public async Task NativeProcessPilotSteerNeverInfersAnInsertion(string name, string scenario, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var root = sample.First;
        if (scenario == "child-only") File.WriteAllLines(Path.Combine(sample.Home, "past-child"), [root, "unknown"]);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), scenario);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            var opened = await user.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            Assert.AreEqual(scenario != "unidentified", (bool?)opened?["_meta"]?[GorynychProtocol.MetaSessionSteering]);
            // StopAsync needs the host slot to wait for its final log write before CheckDisk.
            await lab.CheckHostAsync(user, 1, ct);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "initial prompt").WaitAsync(ct);
            var keyed = PilotSteer(root);
            keyed["idempotencyKey"] = "not-a-steer";
            foreach (var request in new[] { keyed, Prompt(PilotText, root), PilotSteer(root, "/exit"), PilotSteer(root, "  ") })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, request, ct));
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            if (scenario == "late")
                Assert.AreEqual("promptRequired", (string?)(await PilotInject(user, root, ct))?["outcome"]);
            else
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(user, root, ct));
                if (scenario == "child-only")
                    await LinkHarness.Until(() => user.Routed.Any(row => row.Address == root + "-child" &&
                        Guid.TryParse((string?)row.Update["messageId"], out _)), "actual input only on child").WaitAsync(ct);
                if (scenario == "unidentified")
                {
                    Assert.AreEqual("notSupported", (string?)error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
                    await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
                }
                else
                {
                    Assert.AreEqual(JsonRpcException.InternalError, error.Code);
                    Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
                }
            }
            await user.WaitForTurn(ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(scenario == "unidentified" ? 0 : 1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(scenario == "unidentified" ? 1 : 0, lab.Calls("session/cancel"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        lab.CheckDisk(PilotText);
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPilotSteerWaitsForEveryTextChunk()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var root = sample.First;
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "split");
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), root);
        File.WriteAllText(Path.Combine(sample.Home, "hold-last"), "");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct, steeringIds: true))
        {
            await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "initial prompt").WaitAsync(ct);
            var attempt = PilotInject(user, root, ct);
            try
            {
                await LinkHarness.Until(() => user.Rows.Any(u => (string?)u["sessionUpdate"] == "user_message_chunk"),
                    "first chunk").WaitAsync(ct);
                await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                Assert.IsFalse(attempt.IsCompleted, "A prefix is not a complete user message.");
            }
            finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
            var result = await attempt;
            Assert.AreEqual("injected", (string?)result?["outcome"]);
            var id = (string)result!["_meta"]![SteeringId]!;
            await PilotWait(user, root, "received " + id, ct);
            Assert.AreEqual(PilotText, string.Concat(user.Rows.Where(u => (string?)u["messageId"] == id)
                .Select(u => (string?)u["content"]!["text"])));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        lab.CheckDisk(PilotText);
    }

    static void SeedPagedPilot(PilotCase sample, string root, int rows = 520, string? body = null)
    {
        using var history = File.AppendText(Path.Combine(sample.Home, "pilot-events.jsonl"));
        for (int i = 0; i < rows; i++)
            history.WriteLine(new JsonObject
            {
                ["sessionId"] = root,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message", ["messageId"] = "earlier-" + i,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body ?? "earlier " + i }),
                },
            }.ToJsonString());
    }

    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, true)]
    public async Task NativeProcessPilotSteerSpansDiscardedPages(string name, bool bridge, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        var root = sample.First;
        SeedPagedPilot(sample, root);
        File.WriteAllText(Marker("steering"), resumed ? "resume-running" : "paged");
        File.WriteAllText(Marker("await-cancel"), root);
        File.WriteAllText(Marker("hold-last"), "");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, bridge, ct, steeringIds: true))
        await using (var joining = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            if (!resumed) await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "a steerable turn").WaitAsync(ct);
            var attempt = PilotInject(user, root, ct);
            try
            {
                await PilotWait(user, root, "middle 519", ct);
                Assert.IsFalse(attempt.IsCompleted);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => joining.Resume(root, ct));
                Assert.HasCount(1, lab.Calls("session/resume"));
            }
            finally { File.WriteAllText(Marker("release"), ""); }
            var answer = await attempt;
            var id = (string)answer!["_meta"]![SteeringId]!;
            await PilotWait(user, root, "received " + id, ct);
            await user.WaitForTurn(ct);
            await joining.Resume(root, ct);
            foreach (var reader in new[] { user, joining })
            {
                var messages = NativeMessages(reader.Rows);
                Assert.HasCount(520, messages.Where(m => m.Id.StartsWith("earlier-", StringComparison.Ordinal)));
                Assert.HasCount(520, messages.Where(m => m.Id.StartsWith("middle-", StringComparison.Ordinal)));
                Assert.AreEqual(("user_message", id, PilotText), messages.Single(m => m.Id == id));
                Assert.AreEqual("received " + id, messages.Last().Text);
            }
        }
        await lab.StopAsync(false);
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(resumed ? 0 : 1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "middle 519");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "echo-first")]
    [DataRow("claude-acp", "ack-first")]
    [DataRow("codex-acp", "complete")]
    [DataRow("claude-acp", "complete")]
    public async Task NativeProcessPilotSteerDoesNotReplayAfterServiceLoss(string name, string point)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        var root = sample.First;
        File.WriteAllText(Marker("steering"), point);
        File.WriteAllText(Marker("await-cancel"), root);
        if (point != "complete") File.WriteAllText(Marker(point == "ack-first" ? "hold-echo" : "hold-steer-reply"), "");
        var service = await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await PilotSend(user, root, ct);
            await LinkHarness.Until(() => PilotRunning(user, root), "first prompt running").WaitAsync(ct);
            int Idles() => user.Routed.Count(r => r.Address == root && (string?)r.Update["state"] == "idle");
            var attempt = PilotInject(user, root, ct);
            int prior;
            try
            {
                if (point == "complete")
                {
                    Assert.IsTrue(JsonNode.DeepEquals(new JsonObject { ["outcome"] = "injected" }, await attempt));
                    await user.WaitForTurn(ct);
                }
                else
                {
                    await LinkHarness.Until(() => File.Exists(Marker("paused")), "adapter pause").WaitAsync(ct);
                    if (point == "echo-first") await user.WaitForTurn(ct);
                    Assert.IsFalse(attempt.IsCompleted);
                }
                prior = Idles();
                await lab.CrashServiceAsync();
            }
            finally { File.WriteAllText(Marker("release"), ""); }
            if (point != "complete")
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => attempt);
                Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
            }
            await LinkHarness.Until(() => Idles() > prior, "reattached idle", 25000).WaitAsync(ct);
            var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreNotEqual(service, (int)status!["processId"]!);
            await lab.CheckHostAsync(user, 1, ct);
            await using var observer = await lab.ClientAsync(PilotMode, false, ct);
            await observer.Resume(root, ct);
            var input = observer.Rows.Single(r => (string?)r["sessionUpdate"] == "user_message" &&
                Guid.TryParse((string?)r["messageId"], out _));
            var id = (string)input["messageId"]!;
            Assert.AreEqual(PilotText, (string?)input["content"]![0]!["text"]);
            foreach (var reader in new[] { user, observer })
            {
                Assert.IsTrue(reader.Rows.Any(r => (string?)r["messageId"] == id));
                Assert.IsTrue(PilotAnswers(reader, root).Contains("received " + id));
            }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText);
    }
}
