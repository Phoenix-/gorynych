using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // A user copies the exact visible letter. The adapter also assigns the
    // letter's user ID in a child. Only the addressed response can bind it.
    [TestMethod]
    [DataRow("codex-acp", false, "early")]
    [DataRow("codex-acp", true, "early")]
    [DataRow("codex-acp", false, "late")]
    [DataRow("codex-acp", true, "late")]
    [DataRow("codex-acp", false, "lost")]
    [DataRow("codex-acp", true, "lost")]
    [DataRow("claude-acp", false, "early")]
    [DataRow("claude-acp", true, "early")]
    [DataRow("claude-acp", false, "late")]
    [DataRow("claude-acp", true, "late")]
    [DataRow("claude-acp", false, "lost")]
    [DataRow("claude-acp", true, "lost")]
    [DataRow("codex-acp", false, "refused")]
    [DataRow("claude-acp", false, "refused")]
    public async Task NativeCoordinationInputWaitsForItsOwnResponse(string adapter, bool keyedFirst, string ack)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(adapter, keys: true, process: true);
        var link = new Wire(lab.Service, "keyed ACP client");
        await using var person = await lab.Connect(ct);
        await using var delivery = await lab.Connect(ct, link);
        await lab.Create(person, ct);
        await lab.Active(1, ct);
        await FollowLab.Open(delivery, ct);
        await lab.Active(2, ct);

        await LinkHarness.Until(() => delivery.RoutedRows.Any(r => (string?)r.Update["state"] == "idle"),
            "mailbox client attached").WaitAsync(ct);
        var offset = delivery.RoutedRows.Count;
        const string keyedId = "delivery-id", plainId = "person-id", letter = "local-letter";
        var path = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
        var store = new MailboxStore(path);
        var text = MailboxLetter.Format(store.Accept(letter, "sender", Session, "shared body"));
        var dispatch = Signal();
        var queue = new NativeMailboxClient(store, adapter, Session, async (method, request, token) =>
        {
            await dispatch.Task.WaitAsync(token);
            return await delivery.Rpc.SendRequestAsync(method, request, token);
        });
        bool ConfirmLive() => queue.Confirm(letter, delivery.RoutedRows.Skip(offset), replay: false);
        var first = Signal();
        var both = Signal();
        var plainReply = Signal();
        var keyedReply = Signal();
        var dropped = Signal();
        if (ack == "lost")
            link.HoldBackFromLink(line => line.Contains("\"result\":{\"messageId\":\"delivery-id\"",
                StringComparison.Ordinal) && dropped.TrySetResult());
        lab.Answer = async (count, _) =>
        {
            var keyed = lab.Calls.ElementAt(count - 1)["idempotencyKey"] is not null;
            (count == 1 ? first : both).TrySetResult();
            await (keyed ? keyedReply : plainReply).Task.WaitAsync(ct);
            if (keyed && ack == "refused")
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "Another prompt is running.");
            return new JsonObject { ["messageId"] = keyed ? keyedId : plainId };
        };

        // Both clients have observed idle. The user can reach the agent
        // between the sender's durable claim and the actual ACP write.
        var keyedCall = queue.SubmitHeadAsync(ct);
        var claim = MailboxStore.AcpClaimOf(new MailboxStore(path).Find(letter)!)!;
        Assert.IsNotNull(claim);
        Task<JsonNode?> SendPlain() => person.Rpc.SendRequestAsync("session/prompt", Prompt(text), ct);
        if (keyedFirst) dispatch.TrySetResult();
        var plainCall = keyedFirst ? null : SendPlain();
        try
        {
            await first.Task.WaitAsync(ct);
            await lab.State("running");
            plainCall ??= SendPlain();
            if (!keyedFirst) dispatch.TrySetResult();
            await both.Task.WaitAsync(ct);
            Assert.IsTrue(JsonNode.DeepEquals(Keyed(Session, claim.Key, text), lab.Calls.ElementAt(keyedFirst ? 0 : 1)));
            Assert.IsTrue(JsonNode.DeepEquals(Prompt(text), lab.Calls.ElementAt(keyedFirst ? 1 : 0)));

            // Same ID under a child, then the same text under another ID on
            // the root. Neither row may complete either pending call.
            await lab.Emit(DeclareWorker());
            await lab.Emit(new JsonObject
            {
                ["sessionUpdate"] = "user_message", ["messageId"] = keyedId,
                ["content"] = Prompt(text)["prompt"]!.DeepClone(),
            }, WorkerId);
            await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""), WorkerId);
            await lab.Message("user_message", plainId, text);
            var readers = new[] { person, delivery };
            await LinkHarness.Until(() => readers.All(r => r.RoutedRows.Any(m => (string?)m.Update["messageId"] == plainId)),
                "both readers saw the ordinary input").WaitAsync(ct);
            Assert.IsFalse(plainCall.IsCompleted);
            Assert.IsFalse(keyedCall.IsCompleted);
            if (ack == "early")
            {
                keyedReply.TrySetResult();
                Assert.AreEqual(claim, await keyedCall);
                Assert.AreEqual(keyedId, (string?)store.Find(letter)!["acpSubmission"]!["messageId"]);
                Assert.IsFalse(ConfirmLive(), "Neither the child's ID nor the manual copy proves insertion.");
                Assert.IsFalse(plainCall.IsCompleted);
            }
            plainReply.TrySetResult();
            Assert.AreEqual(plainId, (string?)(await plainCall)?["messageId"]);
            if (ack != "refused")
            {
                if (adapter == "codex-acp")
                    await lab.Emit(new JsonObject
                    {
                        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = keyedId,
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                    });
                else await lab.Message("user_message", keyedId, text);
            }
            await lab.State("idle");
            await LinkHarness.Until(() => readers.All(r => r.RoutedRows.Any(m => m.SessionId == Session && TurnEnd(m.Update))),
                "root terminal").WaitAsync(ct);
            var expected = new[] { (WorkerId, keyedId), (Session, plainId), (Session, keyedId) };
            if (ack == "refused") expected = expected[..^1];
            foreach (var reader in readers)
            {
                var inputs = reader.RoutedRows.Where(r => (string?)r.Update["sessionUpdate"] is "user_message" or "user_message_chunk")
                    .Select(r => (r.SessionId, (string)r.Update["messageId"]!)).ToArray();
                CollectionAssert.AreEqual(expected, inputs);
            }
            if (ack != "early")
            {
                Assert.IsFalse(keyedCall.IsCompleted);
                Assert.IsFalse(ConfirmLive(), "Even a complete transcript lacks this request's response.");
                keyedReply.TrySetResult();
                if (ack == "lost")
                {
                    await dropped.Task.WaitAsync(ct);
                    link.Break();
                    await Assert.ThrowsAsync<IOException>(() => keyedCall);
                    await lab.Active(1, ct);
                }
                else if (ack == "refused") await Assert.ThrowsExactlyAsync<JsonRpcException>(() => keyedCall);
                else Assert.AreEqual(claim, await keyedCall);
            }

            bool accepted = ack is "early" or "late";
            Assert.AreEqual(accepted, ConfirmLive());
            Assert.IsNull(await queue.SubmitHeadAsync(ct));
            await using var readerAfter = await lab.Connect(ct);
            await FollowLab.Open(readerAfter, ct);
            await lab.Active(ack == "lost" ? 2 : 3, ct);
            Assert.AreEqual(2, lab.Calls.Count);
            var rootRows = readerAfter.RoutedRows.Where(r => r.SessionId == Session).Select(r => r.Update);
            CollectionAssert.AreEqual(expected.Skip(1).Select(input => ("user_message", input.Item2, text)).ToArray(),
                NativeMessages(rootRows));
            var after = new MailboxStore(path);
            Assert.AreEqual(accepted, (bool?)after.Find(letter)!["delivered"]);
            Assert.AreEqual(accepted ? keyedId : null, (string?)after.Find(letter)!["acpSubmission"]!["messageId"]);
            Assert.AreEqual(accepted, new NativeMailboxClient(after, adapter, Session)
                .Confirm(letter, readerAfter.RoutedRows, replay: true));
            Assert.AreEqual(0, lab.Resumes);
            lab.NoJournal();
        }
        finally
        {
            dispatch.TrySetResult();
            plainReply.TrySetResult();
            keyedReply.TrySetResult();
        }
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessCoordinationInputAndBridgeStaySeparate(string name, bool keyedFirst)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        const string mode = "new-keys", letter = "local-letter";
        var root = Guid.NewGuid().ToString();
        var db = TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
        var store = new MailboxStore(db);
        var text = MailboxLetter.Format(store.Accept(letter, "sender", root, "identical manual and queued body"));
        string key;
        var home = TestDirs.New();
        var history = Path.Combine(home, "source.jsonl");
        File.WriteAllText(history, "");
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "before-reply"), "");
        Console.WriteLine($"{name} keyedFirst={keyedFirst} evidence={home}");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync(mode, ct);
        await using (var direct = await lab.ClientAsync(mode, false, ct))
        {
            var created = await direct.Rpc.SendRequestAsync("session/new", new JsonObject
            {
                ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(root, (string?)created?["sessionId"]);
            await LinkHarness.Until(() => direct.Rows.Any(r => (string?)r["state"] == "idle"),
                "creator attached", 15000).WaitAsync(ct);
            await lab.CheckHostAsync(direct, 1, ct);
            await using var bridge = await lab.ClientAsync(mode, true, ct);
            await using var bus = await lab.ClientAsync(mode, false, ct);
            await Task.WhenAll(bridge.Resume(root, ct), bus.Resume(root, ct));
            var readers = new[] { direct, bridge, bus };
            await LinkHarness.Until(() => readers.All(r => r.Rows.Any(m => (string?)m["state"] == "idle")),
                "three readers ready").WaitAsync(ct);
            int offset = bus.Routed.Count;

            // Both clients start at idle. A person pastes the exact letter
            // while its submission is in flight. Either write can win.
            var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = new NativeMailboxClient(store, name, root, async (method, request, token) =>
            {
                await dispatch.Task.WaitAsync(token);
                var answer = await bus.Rpc.StartRequestAsync(method, request, token);
                written.TrySetResult();
                return await answer;
            });
            var sending = queue.SubmitHeadAsync(ct);
            var claim = MailboxStore.AcpClaimOf(new MailboxStore(db).Find(letter)!)!;
            Assert.IsNotNull(claim);
            key = claim.Key;
            Task<Task<JsonNode?>> Manual() => bridge.Rpc.StartRequestAsync("session/prompt", Prompt(text, root), ct);
            if (keyedFirst) dispatch.TrySetResult();
            var manual = keyedFirst ? null : await Manual();
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(home, "paused")) &&
                    readers.All(r => r.Rows.Any(m => (string?)m["state"] == "running")),
                    "first insertion before reply", 15000).WaitAsync(ct);
                Assert.IsFalse(queue.Confirm(letter, bus.Routed.Skip(offset), replay: false));
                await RejectKey(bridge);
                dispatch.TrySetResult();
                manual ??= await Manual();
                await Task.WhenAny(written.Task, sending).WaitAsync(ct);
                Assert.IsTrue(written.Task.IsCompletedSuccessfully);
                Assert.IsFalse(sending.IsCompleted);
                Assert.IsFalse(manual.IsCompleted);
            }
            finally
            {
                dispatch.TrySetResult();
                File.WriteAllText(Path.Combine(home, "release"), "");
            }
            Assert.AreEqual(claim, await sending);
            var plain = (string?)(await manual)?["messageId"];
            await LinkHarness.Until(() => readers.All(r => r.Rows.Count(TurnEnd) == 2),
                "two native turns", 20000).WaitAsync(ct);
            var expected = Source();
            Assert.HasCount(4, expected);
            var keyed = (string)store.Find(letter)!["acpSubmission"]!["messageId"]!;
            Assert.AreNotEqual(plain, keyed);
            CollectionAssert.AreEqual(new[] { ("user_message", keyedFirst ? keyed : plain, text),
                ("user_message", keyedFirst ? plain : keyed, text) }, expected.Where(m => m.Kind == "user_message").ToArray());
            Assert.IsFalse(queue.Confirm(letter, bus.Routed.Skip(offset)
                .Where(r => (string?)r.Update["messageId"] != keyed), replay: false));
            if (keyedFirst) Assert.IsTrue(queue.Confirm(letter, bus.Routed.Skip(offset), replay: false));
            // In the other order leave settlement to the read-only replay.
            Assert.IsNull(await queue.SubmitHeadAsync(ct));

            // Probe the retained key explicitly, independently of the queue.
            await RejectKey(bridge);
            var retained = await bus.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct);
            Assert.AreEqual(keyed, (string?)retained?["messageId"]);
            foreach (var reader in readers)
            {
                Assert.AreEqual(2, reader.Rows.Count(TurnEnd));
                Assert.AreEqual(2, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "user_message"));
                CollectionAssert.AreEqual(expected, NativeMessages(reader.Rows));
            }
        }
        await lab.StopAsync(true);
        lab.CheckDisk(text, key);

        await lab.StartAsync("read", ct);
        await using (var direct = await lab.ClientAsync("read", false, ct))
        await using (var bridge = await lab.ClientAsync("read", true, ct))
        {
            await lab.CheckHostAsync(direct, 1, ct);
            await Task.WhenAll(direct.Resume(root, ct), bridge.Resume(root, ct));
            var source = Source();
            Assert.HasCount(4, source);
            var reopened = new MailboxStore(db);
            Assert.AreEqual(keyedFirst, (bool?)reopened.Find(letter)!["delivered"]);
            var observer = new NativeMailboxClient(reopened, name, root);
            Assert.IsTrue(observer.Confirm(letter, direct.Routed, replay: true));
            Assert.IsNull(await observer.SubmitHeadAsync(ct));
            Assert.IsTrue((bool)new MailboxStore(db).Find(letter)!["delivered"]!);
            foreach (var reader in new[] { bridge, direct })
            {
                await RejectKey(reader);
                CollectionAssert.AreEqual(source, NativeMessages(reader.Rows));
            }
        }
        await lab.StopAsync(false);
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("_session/steering"));
        var calls = lab.Calls("session/prompt").Select(c => c["params"]).ToArray();
        Assert.HasCount(3, calls);
        Assert.IsTrue(JsonNode.DeepEquals(Prompt(text, root), calls[keyedFirst ? 1 : 0]));
        Assert.IsTrue(JsonNode.DeepEquals(Keyed(root, key, text), calls[keyedFirst ? 0 : 1]));
        Assert.IsTrue(JsonNode.DeepEquals(Keyed(root, key, text), calls[2]));
        lab.CheckDisk(text, key);

        async Task RejectKey(ProcessReader reader)
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                reader.Rpc.SendRequestAsync("session/prompt", Keyed(root, key, text), ct));
            Assert.AreEqual(JsonRpcException.InvalidParams, error.Code, error.Message);
        }

        (string Kind, string Id, string Text)[] Source() =>
            NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
    }
}
