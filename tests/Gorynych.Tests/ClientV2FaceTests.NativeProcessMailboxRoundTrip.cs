using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One coordinator, two independent, explicitly authorized local pipes.
    // The test supplies the decision to reply. No model or peer tool runs.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessMailboxRoutesAReplyAcrossRuntimes(string from, bool sentBeforeRestart)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const string mode = "new-keys";
        var to = from == "codex-acp" ? "claude-acp" : "codex-acp";
        var db = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
        var question = Guid.NewGuid().ToString("N");
        var reply = Guid.NewGuid().ToString("N");
        var text = "identical body in both directions " + Guid.NewGuid().ToString("N");
        var secrets = new List<string> { text, question, reply };
        await using var a = Endpoint(from);
        await using var b = Endpoint(to);
        await Task.WhenAll(a.StartAsync(mode, ct), b.StartAsync(mode, ct));
        await using (var userA = await a.ClientAsync(mode, false, ct))
        await using (var busA = await a.ClientAsync(mode, false, ct))
        await using (var userB = await b.ClientAsync(mode, false, ct))
        await using (var busB = await b.ClientAsync(mode, false, ct))
        {
            await Task.WhenAll(Open(a, userA, busA), Open(b, userB, busB));
            var store = new MailboxStore(db);
            var first = store.Accept(question, a.Root, b.Root, text);
            var outbound = new NativeMailboxClient(store, to, b.Root, busB.Rpc.SendRequestAsync);
            var offset = busB.Routed.Count;
            var submitted = await outbound.SubmitHeadAsync(ct);
            Assert.IsNotNull(submitted);
            Assert.AreEqual(question, submitted.Id);
            secrets.Add(submitted.Key);
            await Task.WhenAll(userB.WaitForTurn(ct), busB.WaitForTurn(ct));
            CheckInput(b, userB, busB, first, submitted.Key);
            Assert.IsTrue(outbound.Confirm(question, busB.Routed.Skip(offset), replay: false));
            Assert.IsEmpty(a.Calls("session/prompt"));

            // Reopen the queue. Resolve the return address from the original
            // mailbox letter, never the adapter ID, content or last speaker.
            var reopened = new MailboxStore(db);
            var original = reopened.FindAddress(question);
            Assert.AreEqual(b.Root, original?.Recipient);
            Assert.AreEqual(a.Root, original?.Sender);
            var nativeId = (string)reopened.Find(question)!["acpSubmission"]!["messageId"]!;
            Assert.IsNull(reopened.FindAddress(nativeId));
            Assert.IsNull(reopened.FindAddress(submitted.Key));
            var second = reopened.Accept(reply, b.Root, original!.Value.Sender, text, replyTo: question);
            Assert.AreEqual(a.Root, reopened.TryRetry(reply, b.Root, question, text, reply: true));
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                reopened.TryRetry(reply, b.Root, nativeId, text, reply: true));
            Assert.IsNull(await new NativeMailboxClient(reopened, to, b.Root, busB.Rpc.SendRequestAsync).SubmitHeadAsync(ct));
            if (sentBeforeRestart)
            {
                var returning = new NativeMailboxClient(reopened, from, a.Root, busA.Rpc.SendRequestAsync);
                var accepted = await returning.SubmitHeadAsync(ct);
                Assert.IsNotNull(accepted);
                Assert.AreEqual(reply, accepted.Id);
                Assert.AreNotEqual(submitted.Key, accepted.Key);
                secrets.Add(accepted.Key);
                await Task.WhenAll(userA.WaitForTurn(ct), busA.WaitForTurn(ct));
                CheckInput(a, userA, busA, second, accepted.Key);
                Assert.IsFalse(returning.Confirm(reply, busB.Routed.Skip(offset), replay: false));
                // Leave the reply unconfirmed until a complete cold replay.
            }
        }
        await Task.WhenAll(a.StopAsync(false), b.StopAsync(false));
        Assert.HasCount(1, b.Calls("session/prompt"));
        Assert.HasCount(sentBeforeRestart ? 1 : 0, a.Calls("session/prompt"));
        b.CheckDisk([.. secrets]);

        var after = new MailboxStore(db);
        var pending = after.Read(a.Root, 0, 10, pendingOnly: true).Single();
        Assert.AreEqual(question, (string?)pending["replyTo"]);
        Assert.AreEqual(sentBeforeRestart, MailboxStore.AcpClaimOf(pending) is not null);
        var reader = new NativeMailboxClient(after, from, a.Root);
        await a.StartAsync("read", ct);
        await using (var observer = await a.ClientAsync("read", true, ct))
        await using (var bus = await a.ClientAsync("read", false, ct))
        {
            await Task.WhenAll(observer.Resume(a.Root, ct), bus.Resume(a.Root, ct));
            await a.CheckHostAsync(bus, 2, ct);
            foreach (var client in new[] { observer, bus })
            {
                Assert.AreEqual(1, client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                Assert.IsTrue(client.Routed.All(r => r.Address == a.Root));
            }
            CollectionAssert.AreEqual(NativeMessages(observer.Rows), NativeMessages(bus.Rows));
            Assert.AreEqual(sentBeforeRestart ? 2 : 0, NativeMessages(bus.Rows).Length);
            Assert.IsNull(await reader.SubmitHeadAsync(ct));
            Assert.AreEqual(sentBeforeRestart, reader.Confirm(reply, bus.Routed, replay: true));
        }
        await a.StopAsync(false);
        var final = new MailboxStore(db);
        Assert.IsEmpty(final.Read(b.Root, 0, 10, pendingOnly: true));
        Assert.HasCount(sentBeforeRestart ? 0 : 1, final.Read(a.Root, 0, 10, pendingOnly: true));
        var saved = final.Find(reply)!;
        Assert.AreEqual(sentBeforeRestart, (bool)saved["delivered"]!);
        Assert.AreEqual(sentBeforeRestart, saved["acpSubmission"] is not null);
        Assert.IsNull(saved["error"]);
        Assert.HasCount(1, a.Calls("session/resume"));
        Assert.HasCount(sentBeforeRestart ? 1 : 0, a.Calls("session/prompt"));
        a.CheckDisk([.. secrets]);

        ProcessLab Endpoint(string adapter)
        {
            var home = TestDirs.New();
            var root = Guid.NewGuid().ToString();
            File.WriteAllText(Path.Combine(home, "root.txt"), root);
            File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
            Console.WriteLine($"ROUND_TRIP {adapter} source={home} db={db}");
            return new ProcessLab(adapter, home, root);
        }

        async Task Open(ProcessLab lab, ProcessReader user, ProcessReader bus)
        {
            var result = await user.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(lab.Root, (string?)result?["sessionId"]);
            await lab.CheckHostAsync(user, 1, ct);
            await bus.Resume(lab.Root, ct);
            await LinkHarness.Until(() => bus.Rows.Any(r => (string?)r["state"] == "idle") &&
                user.Rows.Any(r => (string?)r["state"] == "idle"), "both clients idle", 15000).WaitAsync(ct);
        }

        static void CheckInput(ProcessLab lab, ProcessReader user, ProcessReader bus, JsonObject letter, string key)
        {
            var call = lab.Calls("session/prompt").Single()["params"];
            var envelope = MailboxLetter.Format(letter);
            Assert.IsTrue(JsonNode.DeepEquals(Keyed(lab.Root, key, envelope), call));
            var messages = NativeMessages(bus.Rows, trim: false);
            CollectionAssert.AreEqual(messages, NativeMessages(user.Rows, trim: false));
            Assert.HasCount(2, messages);
            Assert.AreEqual(("user_message", envelope), (messages[0].Kind, messages[0].Text));
            var reference = letter["replyTo"] is { } id ? $" · reply_to {id}" : "";
            StringAssert.StartsWith(messages[0].Text,
                $"[Message · from session_id {letter["sender"]} · message_id {letter["id"]}{reference}]\n{letter["text"]}\n\n");
            Assert.IsFalse(messages[0].Text.Contains(key, StringComparison.Ordinal));
        }
    }
}
