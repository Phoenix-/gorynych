using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // The byte window can move on a newly created tab long before the row
    // window fills. Another tab with the same IDs and input still fits.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessStreamsCreatedTabAfterByteEviction(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const int turns = 6;
        const string sentinel = "created-tab-byte-window";
        string text = sentinel + new string('x', 96 * 1024);
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.PilotViewers = lab.PilotWriters = [];
        await lab.StartAsync(PilotMode, ct);
        string large;
        await using (var first = await lab.ClientAsync(PilotMode, bridge, ct))
        await using (var second = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            large = await PilotNew(first, lab.Workspace, ct);
            var small = await PilotNew(first, lab.Workspace, ct);
            Assert.AreNotEqual(large, small);
            for (int i = 1; i <= turns; i++)
            {
                Assert.AreEqual($"input-{i}", await PilotSend(first, large, ct, text));
                await Wait(first, large, i);
            }
            Assert.AreEqual("input-1", await PilotSend(first, small, ct, text));
            await Wait(first, small, 1);
            await second.Resume(small, ct);
            Assert.IsEmpty(lab.Calls("session/resume"));
            await second.Resume(large, ct);
            Check(second, small, 1, 6);
            Check(second, large, turns, 5);
            Assert.AreEqual($"input-{turns + 1}", await PilotSend(second, large, ct, text));
            await Wait(first, large, turns + 1);
            await Wait(second, large, 1);
            foreach (var reader in new[] { first, second })
            {
                Check(reader, small, 1, 6);
                Check(reader, large, turns + 1, 5);
            }

            Task Wait(ProcessReader reader, string root, int count) =>
                LinkHarness.Until(() => reader.Routed.Count(r => r.Address == root && TurnEnd(r.Update)) == count,
                    "live turn on created tab", 20000).WaitAsync(ct);

            void Check(ProcessReader reader, string root, int count, int tab)
            {
                var rows = reader.Routed.Where(r => r.Address == root).Select(r => r.Update).ToArray();
                Assert.AreEqual(reader == first ? 0 : 1, rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                Assert.AreEqual(2 * count, rows.Count(r => r["messageId"] is not null));
                var messages = NativeMessages(rows, trim: false);
                Assert.HasCount(count * 2, messages);
                for (int i = 1; i <= count; i++)
                {
                    Assert.IsTrue(messages[2 * i - 2] == ("user_message", $"input-{i}", text));
                    Assert.AreEqual(("agent_message", $"answer-{i}", $"New sample {tab} reply {i}"), messages[2 * i - 1]);
                }
            }
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(2, lab.Calls("session/new"));
        Assert.AreEqual(large, (string?)lab.Calls("session/resume").Single()["params"]!["sessionId"]);
        Assert.HasCount(turns + 2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(sentinel, "New sample");
    }

    // A disconnected observer cannot use an old opening or restart the
    // writer's busy session. It can ask for fresh history on the same RPC
    // once the adapter answers. Count rows as well as reconstructed IDs.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessStreamsToReturningReaderAfterTheBusyTurn(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        var path = PrepareLongOpening(home, root);
        const int rows = LongOpeningRows;
        await using var lab = new ProcessLab(name, home, root) { PilotWriters = [root] };
        await lab.StartAsync(PilotMode, ct);
        await using (var author = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            await author.Resume(root, ct);
            await lab.CheckHostAsync(author, 1, ct);
            CheckLongOpening(author, root, path, rows);
            await using (var observer = await lab.ClientAsync(PilotMode, !bridge, ct))
            {
                await observer.Resume(root, ct);
                CheckLongOpening(observer, root, path, rows);
            }
            await using var back = await lab.ClientAsync(PilotMode, !bridge, ct);
            string id;
            try
            {
                id = await PilotSend(author, root, ct);
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")) &&
                    author.Rows.Any(row => (string?)row["state"] == "running"), "active turn", 20000).WaitAsync(ct);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => back.Resume(root, ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(back, root, ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.IsEmpty(back.Routed);
                Assert.HasCount(2, lab.Calls("session/resume"));
                Assert.HasCount(1, lab.Calls("session/prompt"));
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
            await author.WaitForTurn(ct);
            CheckLongOpening(author, root, path, rows + 2);
            await back.Resume(root, ct);
            CheckLongOpening(back, root, path, rows + 2);
            Assert.AreEqual(id, NativeMessages(back.Rows)[rows].Id);

            var next = await PilotSend(back, root, ct);
            Assert.AreNotEqual(id, next);
            await LinkHarness.Until(() => author.Rows.Count(TurnEnd) == 2 && back.Rows.Any(TurnEnd),
                "one answer per explicit input", 20000).WaitAsync(ct);
            CheckLongOpening(author, root, path, rows + 4);
            CheckLongOpening(back, root, path, rows + 4);
            await lab.CheckHostAsync(back, 1, ct);
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("prior-0", PilotText);
        Assert.HasCount(3, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    // Exercise the same loss of the opening across service replacement.
    // The host can finish a pending turn but cannot replay its missing
    // prefix. Only an explicit fresh resume after idle may restore input.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessStreamsAfterFinishingAnUnretainedTurn(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        var path = PrepareLongOpening(home, root);
        await using var lab = new ProcessLab(name, home, root) { PilotWriters = [root] };
        await lab.StartAsync(PilotMode, ct);
        var bridge = await lab.ClientAsync(PilotMode, true, ct);
        await using (bridge)
        {
            await bridge.Resume(root, ct);
            await lab.CheckHostAsync(bridge, 1, ct);
            CheckLongOpening(bridge, root, path, LongOpeningRows);
            string id;
            try
            {
                id = await PilotSend(bridge, root, ct);
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")) &&
                    bridge.Rows.Any(row => (string?)row["state"] == "running"), "active turn", 20000).WaitAsync(ct);
                if (crash) await lab.CrashServiceAsync();
                else await lab.StopAsync(restart: true);
                await lab.CheckHostAsync(bridge, 1, ct);
                // The stdio connection itself survived. Its editor needs an
                // explicit activity change when just this tab lost its feed.
                var lost = bridge.Routed.Where(r => r.Address == root).Select(r => r.Update).ToArray();
                var last = lost.Last(row => (string?)row["sessionUpdate"] == "state_update");
                Assert.AreEqual("unknown", (string?)last["state"]);
                Assert.IsFalse(last.ContainsKey("stopReason") || last.ContainsKey("background"));
                var info = lost.Last(row => (string?)row["sessionUpdate"] == "session_info_update");
                Assert.AreEqual("read-only", (string?)info["_meta"]?[GorynychProtocol.MetaInteractivity]);
                StringAssert.Contains((string?)info["_meta"]?[GorynychProtocol.MetaInteractivityReason] ?? "", "… → Reload Agent");
                await using var viewer = await lab.ClientAsync(PilotMode, false, ct);
                Assert.AreEqual(1, await NativeHostTurns(viewer, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => viewer.Resume(root, ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(viewer, root, ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.IsEmpty(viewer.Routed);
                Assert.HasCount(1, lab.Calls("session/resume"));
                Assert.HasCount(1, lab.Calls("session/prompt"));
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }

            await using var direct = await lab.ClientAsync(PilotMode, false, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (await NativeHostTurns(direct, timeout.Token) != 0) await Task.Delay(50, timeout.Token);
            // The old pipe has reconnected, but its rejected subscription
            // still gives no right to send, even after the host became idle.
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(bridge, root, ct));
            Assert.AreEqual(1, bridge.Rows.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
            Assert.AreEqual(LongOpeningRows + 1, bridge.Rows.Count(row => row["messageId"] is not null));
            Assert.HasCount(1, lab.Calls("session/resume"));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            var back = crash ? direct : bridge;
            back.Routed.Clear(); // compare just the explicit fresh replay
            await back.Resume(root, ct);
            CheckLongOpening(back, root, path, LongOpeningRows + 2);
            Assert.AreEqual(id, NativeMessages(back.Rows)[LongOpeningRows].Id);
            var next = await PilotSend(back, root, ct);
            Assert.AreNotEqual(id, next);
            await back.WaitForTurn(ct);
            CheckLongOpening(back, root, path, LongOpeningRows + 4);
            await lab.CheckHostAsync(back, 1, ct);
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk("prior-0", PilotText);
        StringAssert.Contains(await bridge.BridgeErrors!, "could not be resumed");
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    static async Task<int> NativeHostTurns(ProcessReader reader, CancellationToken ct)
    {
        var status = await reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
        return (int)status!["agents"]![0]!["hosts"]![0]!["turns"]!;
    }

    const int LongOpeningRows = 640;

    static string PrepareLongOpening(string home, string root)
    {
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "after-reply"), "");
        var path = Path.Combine(home, "source.jsonl");
        File.WriteAllLines(path, Enumerable.Range(0, LongOpeningRows).Select(i => new JsonObject
        {
            ["sessionUpdate"] = i % 2 == 0 ? "user_message" : "agent_message",
            ["messageId"] = "prior-" + i,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "same text" }),
        }.ToJsonString()));
        return path;
    }

    static void CheckLongOpening(ProcessReader client, string root, string path, int count)
    {
        var received = client.Routed.ToArray();
        Assert.IsTrue(received.All(x => x.Address == root));
        Assert.AreEqual(1, received.Count(x => (string?)x.Update["sessionUpdate"] == "replay_complete"));
        var messages = received.Select(x => x.Update).Where(x => x["messageId"] is not null).ToArray();
        Assert.HasCount(count, messages);
        var expected = File.ReadLines(path).Select(line => JsonNode.Parse(line)!.AsObject());
        CollectionAssert.AreEqual(NativeMessages(expected), NativeMessages(messages));
    }
}
