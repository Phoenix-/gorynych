using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Match the Zed pilot. The adapter has accepted the correction but
    // cannot finish this turn until the old editor sees its loss of coverage.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotSteerReloadsAfterLosingALongBusyTab(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        var root = sample.First;
        SeedPagedPilot(sample, root, LongOpeningRows);
        File.WriteAllText(Marker("steering"), "ack-first");
        File.WriteAllText(Marker("await-cancel"), root);
        File.WriteAllText(Marker("hold-steered-turn"), "");
        await lab.StartAsync(PilotMode, ct);
        async Task<string> LoseOpeningAsync()
        {
            await using var user = await lab.ClientAsync(PilotMode, true, ct);
            await user.Resume(root, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual("input-2", await PilotSend(user, root, ct, "start 207"));
            await LinkHarness.Until(() => PilotRunning(user, root), "initial prompt").WaitAsync(ct);
            var response = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(root, "update 207"), ct);
            Assert.AreEqual("injected", (string?)response?["outcome"]);
            Assert.IsNull(response?["_meta"]?[SteeringId]);
            await LinkHarness.Until(() => File.Exists(Marker("paused")), "paused after Steer").WaitAsync(ct);
            var inputs = NativeMessages(user.Rows, trim: false);
            Assert.AreEqual(LongOpeningRows + 4, inputs.Length);
            var id = inputs[^1].Id;
            Assert.IsTrue(Guid.TryParse(id, out _));
            Assert.AreEqual(("user_message", id, "update 207"), inputs[^1]);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual(1, await NativeHostTurns(user, ct));
            var rows = user.Routed.ToArray();
            Assert.IsTrue(rows.All(r => r.Address == root));
            Assert.AreEqual("read-only", (string?)rows[^2].Update["_meta"]?[GorynychProtocol.MetaInteractivity]);
            Assert.AreEqual("unknown", (string?)rows[^1].Update["state"]);
            Assert.IsFalse(rows.Any(r => TurnEnd(r.Update)));
            // Talking to the service again confers no right to send into
            // the unobserved turn, including via the steering extension.
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, root, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(user, root, ct));
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            Assert.AreEqual(1, await NativeHostTurns(user, ct));
            return id;
        }

        string id;
        try
        {
            id = await LoseOpeningAsync();
            // The editor can reload immediately, before the answer is ready.
            // A new connection cannot seize the busy turn or retry the Steer.
            await using var early = await lab.ClientAsync(PilotMode, true, ct);
            await lab.CheckHostAsync(early, 1, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                early.Resume(root, ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(early, root, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotInject(early, root, ct));
            await early.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            await DiscoveryClose(early, root, ct);
            Assert.IsEmpty(early.Routed);
            Assert.AreEqual(1, await NativeHostTurns(early, ct));
            Assert.HasCount(1, lab.Calls("session/resume"));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
            Assert.IsEmpty(lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        finally
        {
            File.WriteAllText(Marker("await-cancel"), "");
            File.WriteAllText(Marker("release"), "");
        }

        // Reload Agent starts a new bridge. The host must keep working even
        // when the tab that issued the Steer has gone away.
        await using (var fresh = await lab.ClientAsync(PilotMode, true, ct))
        {
            await lab.CheckHostAsync(fresh, 1, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (await NativeHostTurns(fresh, timeout.Token) != 0) await Task.Delay(50, timeout.Token);
            await fresh.Resume(root, ct);
            var replay = fresh.Routed.ToArray();
            Assert.IsTrue(replay.All(r => r.Address == root));
            Assert.AreEqual(1, replay.Count(r => (string?)r.Update["sessionUpdate"] == "replay_complete"));
            var messages = replay.Select(r => r.Update).TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete").ToArray();
            Assert.AreEqual(LongOpeningRows + 5, messages.Count(row => row["messageId"] is not null));
            var actual = NativeMessages(messages, trim: false);
            Assert.HasCount(LongOpeningRows + 5, actual);
            var expected = File.ReadLines(Marker("pilot-events.jsonl")).Select(line => JsonNode.Parse(line)!)
                .Where(r => (string?)r["sessionId"] == root).Select(r => r["update"]!.AsObject());
            CollectionAssert.AreEqual(NativeMessages(expected, trim: false), actual);
            Assert.AreEqual(("user_message", "input-2", "start 207"), actual[^3]);
            Assert.AreEqual(("user_message", id, "update 207"), actual[^2]);
            Assert.AreEqual(("agent_message", "answer-" + id, "received " + id), actual[^1]);
            Assert.AreEqual("input-4", await PilotSend(fresh, root, ct, "back 207"));
            await PilotWait(fresh, root, "Amber reply 4", ct);
            await fresh.WaitForTurn(ct);
            Assert.AreEqual(LongOpeningRows + 7, fresh.Rows.Count(r => r["messageId"] is not null));
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk("earlier-0", "start 207", "update 207", "back 207", "received " + id);
    }
}
