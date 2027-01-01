using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class NativeCoordinatorTests
{
    [TestMethod]
    [DataRow("requires_action", 0)]
    [DataRow("idle", 1)]
    public async Task ABlockedInboxIsBoundedIndependentlyAndDrainsInDurableOrder(string state, int background)
    {
        const int limit = 32;
        var ids = Enumerable.Range(0, limit).Select(_ => Id()).ToArray();
        var db = Path.Combine(directory, "coordinator.db");
        await using (var c = NativeCoordinator.Start(Options))
        {
            using var one = Open(c);
            using var two = Open(c, root: "second-sender");
            using var held = Open(c, true);
            using var free = Open(c, true, root: "independent");
            held.Observe(State(state, background), false);
            var results = await Task.WhenAll(ids.Select((id, i) => Task.Run(() =>
                Send(c, Args(i % 2 == 0 ? one : two, "queue", id: id)))));
            CollectionAssert.AreEquivalent(ids, results.Select(r => (string)r["messageId"]!).ToArray());
            Assert.AreEqual(limit, c.Status().Pending);
            Assert.IsEmpty(writes);
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(one, "queue")));
            var repeated = await Send(c, Args(two, "queue", id: ids[1]));
            Assert.AreEqual(ids[1], (string?)repeated["messageId"]);
            await Send(c, Args(one, "queue", target: "independent", body: "other root"));
            await Until(() => c.Status() is { InFlight: 0, Pending: limit, Uncertain: 0 });
            Assert.AreEqual(1, writes.Count);
            StringAssert.Contains(writes.Single().Text, "other root");
        }

        var saved = new MailboxStore(db);
        var target = saved.PendingRecipients().Single();
        var ordered = saved.Read(target, 0, limit + 1, pendingOnly: true).Select(m => (string)m["id"]!).ToArray();
        CollectionAssert.AreEquivalent(ids, ordered);
        writes.Clear();
        await using (var next = NativeCoordinator.Start(Options))
        {
            using var one = Open(next);
            using var two = Open(next, root: "second-sender");
            using var reader = next.Offer(Claude, B)!;
            // A replayed idle is not fresh permission. Neither is unknown
            // background, including on a newly published route.
            reader.Observe(State(), true);
            reader.Observe(State(count: null), false);
            Assert.IsTrue(reader.Publish(B, b, null, supportsSteer: true, (input, _) =>
            {
                if (!input.TryCommit()) return Task.FromResult<string?>(null);
                writes.Enqueue(input);
                var ack = Id();
                reader.Observe(User(ack, input.Text, chunk: true), false);
                reader.Observe(State("running"), false);
                reader.Observe(State(), false);
                return Task.FromResult<string?>(ack);
            }));
            Assert.AreEqual(limit, next.Status().Pending);
            Assert.IsEmpty(writes);
            reader.Observe(State(), false);
            await Settled(next);
            var sent = writes.ToArray();
            Assert.HasCount(limit, sent);
            for (int i = 0; i < sent.Length; i++)
            {
                Assert.IsFalse(sent[i].Steer);
                StringAssert.Contains(sent[i].Text, "message_id " + ordered[i]);
                Assert.AreEqual(Array.IndexOf(ids, ordered[i]) % 2 == 0 ? A : "second-sender", sent[i].Sender.Root);
            }
        }
        var finished = new MailboxStore(db);
        Assert.IsEmpty(finished.PendingRecipients());
        foreach (var id in ids)
        {
            var row = finished.Find(id)!;
            Assert.IsTrue((bool)row["delivered"]!);
            Assert.IsNull(row["error"]);
            Assert.IsNotNull(row["acpSubmission"]?["messageId"]);
        }
    }

    [TestMethod]
    public async Task AnExplicitSelectionCannotWakeAQueuedSenderOutsideItsScope()
    {
        await using (var both = NativeCoordinator.Start(Options))
        {
            using var from = Open(both);
            using var to = Open(both, true, idle: false);
            await Send(both, Args(from, "queue"));
        }
        await using (var restricted = NativeCoordinator.Start(Options with { Allowed = [new(Claude, B)] }))
        {
            using var to = Open(restricted, true);
            Assert.AreEqual(1, restricted.Status().Pending);
            Assert.IsNull(restricted.Offer(Codex, A));
            Assert.IsEmpty(writes);
        }
        await using var resumed = NativeCoordinator.Start(Options);
        using var source = Open(resumed);
        using var receiver = Open(resumed, true);
        await Settled(resumed);
        Assert.AreEqual(1, writes.Count);
    }
}
