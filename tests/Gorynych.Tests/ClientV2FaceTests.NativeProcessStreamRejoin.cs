using System.Text.Json.Nodes;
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
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "after-reply"), "");
        var path = Path.Combine(home, "source.jsonl");
        const int rows = 640;
        File.WriteAllLines(path, Enumerable.Range(0, rows).Select(i => new JsonObject
        {
            ["sessionUpdate"] = i % 2 == 0 ? "user_message" : "agent_message",
            ["messageId"] = "prior-" + i,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "same text" }),
        }.ToJsonString()));

        await using var lab = new ProcessLab(name, home, root) { PilotWriters = [root] };
        await lab.StartAsync(PilotMode, ct);
        await using (var author = await lab.ClientAsync(PilotMode, bridge, ct))
        {
            await author.Resume(root, ct);
            await lab.CheckHostAsync(author, 1, ct);
            Check(author, rows);
            await using (var observer = await lab.ClientAsync(PilotMode, !bridge, ct))
            {
                await observer.Resume(root, ct);
                Check(observer, rows);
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
            Check(author, rows + 2);
            await back.Resume(root, ct);
            Check(back, rows + 2);
            Assert.AreEqual(id, NativeMessages(back.Rows)[rows].Id);

            var next = await PilotSend(back, root, ct);
            Assert.AreNotEqual(id, next);
            await LinkHarness.Until(() => author.Rows.Count(TurnEnd) == 2 && back.Rows.Any(TurnEnd),
                "one answer per explicit input", 20000).WaitAsync(ct);
            Check(author, rows + 4);
            Check(back, rows + 4);
            await lab.CheckHostAsync(back, 1, ct);
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk("prior-0", PilotText);
        Assert.HasCount(3, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));

        void Check(ProcessReader client, int count)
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
}
