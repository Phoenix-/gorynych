using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One ordinary client creates the root. A second connection, owned by
    // coordination, attaches by ID. Only the test runner knows both homes.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "live")]
    [DataRow("claude-acp", "live")]
    [DataRow("codex-acp", "before-reply")]
    [DataRow("claude-acp", "before-reply")]
    [DataRow("codex-acp", "after-reply")]
    [DataRow("claude-acp", "after-reply")]
    public async Task NativeProcessMailboxSurvivesFreshRuntime(string name, string point)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const string mode = "new-keys";
        var root = Guid.NewGuid().ToString();
        var sender = Guid.NewGuid().ToString();
        var payload = "same mailbox sample " + Guid.NewGuid().ToString("N");
        var db = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
        var store = new MailboxStore(db);
        var home = TestDirs.New();
        var history = Path.Combine(home, "source.jsonl");
        File.WriteAllText(history, "");
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        if (point != "live") File.WriteAllText(Path.Combine(home, point), "");
        var ids = Enumerable.Range(0, point == "live" ? 2 : 1).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var letters = ids.Select(id => store.Accept(id, sender, root, payload)).ToArray();
        var keys = new List<string>();
        Console.WriteLine($"NATIVE_MAIL {name} point={point} source={home} db={db}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync(mode, ct);
        await using (var user = await lab.ClientAsync(mode, false, ct))
        await using (var bus = await lab.ClientAsync(mode, false, ct))
        {
            var created = await user.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(root, (string?)created?["sessionId"]);
            await LinkHarness.Until(() => user.Rows.Any(r => (string?)r["state"] == "idle"),
                "creator attached", 15000).WaitAsync(ct);
            await lab.CheckHostAsync(user, 1, ct);
            await bus.Resume(root, ct);
            await LinkHarness.Until(() => bus.Rows.Any(r => (string?)r["state"] == "idle"),
                "separate client attached", 15000).WaitAsync(ct);
            var queue = new NativeMailboxClient(store, name, root, bus.Rpc.SendRequestAsync);
            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i];
                var offset = bus.Routed.Count;
                var sending = queue.SubmitHeadAsync(ct);
                try
                {
                    if (point != "live")
                        await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")),
                            point, 20000).WaitAsync(ct);
                    var pending = new MailboxStore(db).Find(id)!;
                    var attempt = MailboxStore.AcpClaimOf(pending)!;
                    Assert.IsNotNull(attempt);
                    Assert.IsFalse((bool)pending["delivered"]!);
                    Assert.AreNotEqual(id, attempt.Key);
                    keys.Add(attempt.Key);
                    Assert.IsNull(await queue.SubmitHeadAsync(ct));
                    if (point == "before-reply")
                    {
                        Assert.IsFalse(sending.IsCompleted);
                        await lab.CrashServiceAsync();
                        await Assert.ThrowsExactlyAsync<IOException>(() => sending);
                        Assert.IsNull(new MailboxStore(db).Find(id)!["acpSubmission"]!["messageId"]);
                        break;
                    }
                    Assert.AreEqual(attempt, await sending);
                    var accepted = new MailboxStore(db).Find(id)!;
                    Assert.IsNotNull(accepted["acpSubmission"]!["messageId"]);
                    Assert.IsFalse((bool)accepted["delivered"]!);
                }
                finally
                {
                    if (point != "live") File.WriteAllText(Path.Combine(home, "release"), "");
                }
                await LinkHarness.Until(() => user.Rows.Count(TurnEnd) == i + 1 && bus.Rows.Count(TurnEnd) == i + 1,
                    "both clients see one more turn", 20000).WaitAsync(ct);
                if (point == "live") Assert.IsTrue(queue.Confirm(id, bus.Routed.Skip(offset), false));
            }
            if (point != "before-reply")
            {
                CollectionAssert.AreEqual(NativeMessages(user.Rows), NativeMessages(bus.Rows));
                Assert.IsNull(await queue.SubmitHeadAsync(ct));
            }
        }
        if (point == "before-reply")
        {
            await lab.StartAsync("read", ct);
            await using var control = await lab.ClientAsync("read", false, ct);
            await lab.CheckHostAsync(control, 1, ct);
        }
        await lab.StopAsync(false);
        var calls = lab.Calls("session/prompt");
        Assert.HasCount(ids.Length, calls);
        Assert.AreEqual(keys.Count, keys.Distinct().Count());
        var transcript = NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
        Assert.HasCount(ids.Length * 2, transcript);
        Assert.AreEqual(transcript.Length, transcript.Select(r => r.Id).Distinct().Count());
        for (var i = 0; i < calls.Length; i++)
        {
            var frame = calls[i]["params"]!;
            Assert.AreEqual(root, (string?)frame["sessionId"]);
            Assert.AreEqual(keys[i], (string?)frame["idempotencyKey"]);
            Assert.IsNull(frame["_meta"]);
            Assert.AreEqual(MailboxLetter.Format(letters[i]), (string?)frame["prompt"]![0]!["text"]);
            Assert.AreEqual(MailboxLetter.Format(letters[i]), transcript[i * 2].Text);
            if (point != "before-reply")
                Assert.AreEqual(transcript[i * 2].Id, (string?)store.Find(ids[i])!["acpSubmission"]!["messageId"]);
        }
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/resume"));
        lab.CheckDisk([payload, sender, .. ids, .. keys]);

        // A completely empty service and a fresh adapter. Only the scripted
        // native history and root are present in this second fixture.
        var cold = TestDirs.New();
        File.WriteAllText(Path.Combine(cold, "root.txt"), root);
        File.Copy(history, Path.Combine(cold, "source.jsonl"));
        await using var restart = new ProcessLab(name, cold, root);
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(restart.Data).Any());
        var reopened = new MailboxStore(db);
        var reader = new NativeMailboxClient(reopened, name, root);
        await restart.StartAsync("read", ct);
        await using (var agent = await restart.ClientAsync("read", false, ct))
        await using (var watcher = await restart.ClientAsync("read", true, ct))
        {
            await agent.Resume(root, ct);
            await watcher.Resume(root, ct);
            await restart.CheckHostAsync(agent, 1, ct);
            foreach (var client in new[] { agent, watcher })
            {
                await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"),
                    "cold marker", 15000).WaitAsync(ct);
                CollectionAssert.AreEqual(transcript, NativeMessages(client.Rows));
                Assert.IsTrue(client.Routed.All(r => r.Address == root));
            }
            foreach (var id in ids)
                Assert.AreEqual(point != "before-reply", reader.Confirm(id, agent.Routed, true));
            Assert.IsNull(await reader.SubmitHeadAsync(ct));
        }
        await restart.StopAsync(false);
        Assert.HasCount(1, restart.Calls("session/resume"));
        foreach (var method in new[] { "session/new", "session/prompt", "session/cancel" })
            Assert.IsEmpty(restart.Calls(method));
        restart.CheckDisk([payload, sender, .. ids, .. keys]);
        if (point == "before-reply")
        {
            var lost = MailboxStore.AcpClaimOf(reopened.Find(ids[0])!)!;
            Assert.IsNull(reopened.ClaimAcpHeadForTests(root, name, lost.Sequence));
            Assert.IsTrue(reopened.InterruptAcpClaimForTests(lost));
        }
        var settled = new MailboxStore(db);
        Assert.IsEmpty(settled.Read(root, 0, 10, true));
        Assert.HasCount(point == "before-reply" ? 1 : 0, settled.Read(sender, 0, 10, true));
        foreach (var id in ids)
        {
            var row = settled.Find(id)!;
            Assert.IsTrue((bool)row["delivered"]!);
            Assert.AreEqual(point == "before-reply", row["error"] is not null);
            Assert.AreEqual(point == "before-reply", (bool?)row["handoffUncertain"] == true);
            Assert.IsTrue(JsonNode.DeepEquals(row, settled.Accept(id, sender, root, payload)));
        }
        Console.WriteLine($"NATIVE_MAIL {name} point={point} prompts={calls.Length}/0 users={transcript.Length / 2} cold={cold}");
    }
}
