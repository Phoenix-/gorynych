using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ColdCursorReplaySeparatesNativeHistoryFromHostDelivery(bool versioned)
    {
        var dir = TestDirs.New();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string id = "cursor-test";
        var agent = new LifecycleAgent("codex", canDelete: true, existing: [id]) { KeepsHistory = true };
        var mark = agent.AddNativeTurn(id, "native question", "native answer");
        Conductor Start() => new(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "test-service", AcpV2 = true, WriteV2JournalRecords = versioned
        }, [agent.Adapter]);
        await using (var first = Start())
        {
            first.Store.Update(id, "codex", r => { r.Cwd = Path.GetTempPath(); r.HostSeen = "current/7"; r.OtherHostSeen = ["old/4"]; });
            var journal = first.Feed(id).Journal;
            journal.Append(new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "lost",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "old cache" }
            });
            journal.NativeMark = mark;
        }

        File.Delete(Path.Combine(dir, "journal", SessionJournal.FileNameFor(id)));
        await using var next = Start();
        var feed = next.Feed(id);
        Assert.IsFalse(feed.Journal.HasTurns);
        Assert.AreEqual(mark, feed.Journal.NativeMark);
        Assert.AreEqual(7L, (long)next.HostCursors("current", [id])[id]!);
        Assert.AreEqual(4L, (long)next.HostCursors("old", [id])[id]!);
        await using var client = await ConnectAsync(next, 2, ct);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        {
            ["sessionId"] = id, ["replayFrom"] = new JsonObject { ["type"] = "start" }
        }, ct);
        Assert.AreEqual("start", (string?)agent.Replays.Single().ReplayFrom["type"]);
        var rows = client.Rows.ToArray();
        Assert.HasCount(1, rows.Where(r => (string?)r["sessionUpdate"] == "replay_complete"));
        CollectionAssert.AreEqual(new[] { "native question", "native answer" },
            rows.Where(r => r["content"] is JsonObject).Select(r => (string?)r["content"]?["text"]).ToArray());
        CollectionAssert.DoesNotContain(agent.CallsFor(id), AcpMethods.Agent.SessionPrompt);
        Assert.IsFalse(feed.TakeFromHost("current/7"));
        Assert.IsFalse(feed.TakeFromHost("old/4"));
        Assert.IsTrue(feed.TakeFromHost("current/8"));
    }
}
