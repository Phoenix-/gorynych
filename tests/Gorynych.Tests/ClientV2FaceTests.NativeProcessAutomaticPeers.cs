using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use real peers processes and the real queue. Only the two Runtime
    // callbacks are scripted. This test never opens native harness sessions.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "claude-acp")]
    [DataRow("claude-acp", "codex-acp")]
    [DataRow("codex-acp", "codex-acp")]
    [DataRow("claude-acp", "claude-acp")]
    public async Task NativeProcessAutomaticPeersCanTalkAcrossWorkspaces(string from, string to)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var home = TestDirs.New();
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        await using var coordinator = NativeCoordinator.Start(new(exe, home));
        const string sender = "origin", receiver = "destination";
        using var a = coordinator.Offer(from, sender)!;
        using var b = coordinator.Offer(to, null)!;
        Assert.IsNotNull(a);
        Assert.IsNotNull(b);
        var transcript = new ConcurrentQueue<(string Owner, NativePeerInput Letter)>();
        static IsolatedTools Start(INativePeerOpening opening) => new(opening.Server.Args[2], opening.Server.Args[4]);
        await using var alice = Start(a);
        await using var bob = Start(b);
        await Task.WhenAll(alice.InitializeAsync(ct), bob.InitializeAsync(ct));
        await alice.CallAsync(false, receiver, "too early", false, ct, denied: true);

        void Publish(INativePeerOpening opening, string root, bool working)
        {
            if (working) opening.Observe(new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "task" },
            }, false);
            opening.Observe(new JsonObject
            {
                ["sessionUpdate"] = "state_update", ["state"] = working ? "running" : "idle", ["background"] = new JsonArray(),
            }, false);
            Assert.IsTrue(opening.Publish(root, TestDirs.New(), root, supportsSteer: true, (input, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!input.TryCommit() || input.TryCommit()) return Task.FromResult<string?>(null);
                transcript.Enqueue((root, input));
                var message = Guid.NewGuid().ToString("N");
                if (root == receiver)
                    opening.Observe(new JsonObject
                    {
                        ["sessionUpdate"] = "user_message", ["messageId"] = message, ["content"] = new JsonArray(),
                    }, false);
                foreach (var piece in new[] { input.Text[..3], input.Text[3..] })
                    opening.Observe(new JsonObject
                    {
                        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = message,
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = piece },
                    }, false);
                opening.Observe(new JsonObject
                {
                    ["sessionUpdate"] = "state_update", ["state"] = "running", ["background"] = new JsonArray(),
                }, false);
                return Task.FromResult<string?>(message);
            }));
        }
        Publish(a, sender, true);
        await alice.CallAsync(false, receiver, "not published", false, ct, denied: true);
        Publish(b, receiver, false);
        await Task.WhenAll(alice.ListPeerAsync(receiver, ct), bob.ListPeerAsync(sender, ct));
        await alice.CallAsync(false, receiver, "no turn", true, ct, denied: true);
        var question = (await alice.CallAsync(false, receiver, "question", false, ct))!;
        while (transcript.IsEmpty) await Task.Delay(10, ct);
        var answer = (await bob.CallAsync(true, question, "answer", true, ct))!;
        while (coordinator.Status() is { InFlight: > 0 } or { Pending: > 0 }) await Task.Delay(10, ct);
        Assert.AreEqual(0, coordinator.Status().Uncertain);
        var records = transcript.ToArray();
        Assert.AreEqual(2, records.Length);
        Assert.AreEqual(receiver, records[0].Owner);
        Assert.AreEqual(sender, records[1].Owner);
        Assert.IsFalse(records[0].Letter.Steer);
        Assert.IsTrue(records[1].Letter.Steer);
        StringAssert.Contains(records[0].Letter.Text, "message_id " + question);
        StringAssert.Contains(records[1].Letter.Text, "message_id " + answer);
        StringAssert.Contains(records[1].Letter.Text, "reply_to " + question);
        b.Dispose();
        await bob.CallAsync(true, question, "old token", true, ct, denied: true);
        await alice.CallAsync(false, receiver, "gone", false, ct, denied: true);
        Assert.AreEqual(2, transcript.Count);
        await coordinator.DisposeAsync();
        foreach (var file in Directory.GetFiles(home))
        {
            var bytes = File.ReadAllBytes(file);
            foreach (var opening in new[] { a, b })
                Assert.IsFalse(bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(opening.Server.Args[4])) >= 0);
        }
    }
}
