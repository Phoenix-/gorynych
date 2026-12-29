using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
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
                await using var viewer = await lab.ClientAsync(PilotMode, false, ct);
                Assert.AreEqual(1, await Turns(viewer));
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
            while (await Turns(direct) != 0) await Task.Delay(50, timeout.Token);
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

        async Task<int> Turns(ProcessReader reader)
        {
            var status = await reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            return (int)status!["agents"]![0]!["hosts"]![0]!["turns"]!;
        }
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
