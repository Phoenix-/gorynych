using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeMailboxTests
{
    const string Recipient = "recipient";
    const string Agent = "scripted";
    const string Letter = "first";
    const string Id = "actual-acp-user";
    static string Database() => TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
    static JsonObject Accept(MailboxStore store) => store.Accept(Letter, "sender", Recipient, "sample");
    static JsonObject Marker() => new() { ["sessionUpdate"] = "replay_complete" };
    static JsonObject User(JsonObject letter, string id = Id) => new()
    {
        ["sessionUpdate"] = "user_message", ["messageId"] = id,
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = MailboxLetter.Format(letter) }),
    };

    [TestMethod]
    public async Task OnlyTheAuthorizedHeadCanBeDispatchedOnce()
    {
        var path = Database();
        var store = new MailboxStore(path);
        var first = Accept(store);
        var second = store.Accept("second", "sender", Recipient, "sample");
        Assert.IsNull(store.ClaimAcpHeadForTests(Recipient, Agent, (long)second["sequence"]!));
        Assert.IsNull(await new NativeMailboxClient(store, Agent, Recipient).SubmitHeadAsync(default));
        var release = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var client = new NativeMailboxClient(store, Agent, Recipient, (method, request, ct) =>
        {
            Interlocked.Increment(ref calls);
            var durable = new MailboxStore(path).Find(Letter)!;
            var attempt = MailboxStore.AcpClaimOf(durable)!;
            Assert.AreEqual("session/prompt", method);
            Assert.AreEqual(Recipient, (string?)request!["sessionId"]);
            Assert.AreEqual(MailboxLetter.Format(first), (string?)request["prompt"]![0]!["text"]);
            Assert.AreEqual(attempt.Key, (string?)request["idempotencyKey"]);
            Assert.IsTrue(Guid.TryParse(attempt.Key, out _));
            return release.Task;
        });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => client.SubmitHeadAsync(cancelled.Token));
        Assert.IsNull(store.Find(Letter)!["started"]);

        var sending = client.SubmitHeadAsync(default);
        Assert.IsFalse(sending.IsCompleted);
        Assert.IsTrue(JsonNode.DeepEquals(Accept(store), store.Find(Letter)));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            Assert.IsNull(await client.SubmitHeadAsync(default))));
        Assert.IsFalse(client.Confirm(Letter, [(Recipient, User(first))], false));
        release.SetResult(new JsonObject { ["messageId"] = Id });
        var claim = (await sending)!;
        Assert.AreEqual(1, calls);
        Assert.IsNull(await client.SubmitHeadAsync(default));
        Assert.IsFalse(store.InterruptAcpClaimForTests(claim));
        Assert.IsTrue(store.RecordAcpReplyForTests(claim, Id));
        Assert.IsFalse(store.RecordAcpReplyForTests(claim, "different"));
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim with { Sequence = claim.Sequence + 1 }, Id));
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim with { Key = "other" }, Id));
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim with { Recipient = "other" }, Id));
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim with { Agent = "other" }, Id));
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim, "different"));
        Assert.IsFalse((bool)store.Find(Letter)!["delivered"]!);
        Assert.IsTrue(client.Confirm(Letter, [(Recipient, User(first))], false));
        Assert.IsTrue(new MailboxStore(path).ConfirmAcpInsertionForTests(claim, Id));
        Assert.AreEqual("second", (string?)store.Read(Recipient, 0, 1, true).Single()["id"]);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow("steer")]
    [DataRow("hold")]
    [DataRow("delegation")]
    [DataRow("notice")]
    [DataRow("legacy")]
    [DataRow("outside")]
    public async Task SeparateClientDoesNotTakeOtherWork(string kind)
    {
        var store = new MailboxStore(Database());
        var sender = kind switch { "notice" => "service", "outside" => "outside:test", _ => "sender" };
        store.Accept(Letter, sender, Recipient, "sample", delegation: kind == "delegation",
            delivery: kind == "steer" ? "steer" : "queue", queueReason: kind == "hold" ? "hold" : null);
        if (kind == "legacy") store.MarkStarted(Letter, Recipient);
        store.Accept("second", "sender", Recipient, "sample");
        var before = store.Find(Letter);
        var client = new NativeMailboxClient(store, Agent, Recipient, (_, _, _) => throw new AssertFailedException());
        Assert.IsNull(await client.SubmitHeadAsync(default));
        Assert.IsTrue(JsonNode.DeepEquals(before, store.Find(Letter)));
        Assert.IsNull(store.Find("second")!["started"]);
    }

    [TestMethod]
    public void AnIdCanBelongToOnlyOneRetainedPlainSubmissionOnThisRoute()
    {
        var path = Database();
        var store = new MailboxStore(path);
        var first = Accept(store);
        var a = store.ClaimAcpHeadForTests(Recipient, Agent, (long)first["sequence"]!)!;
        Assert.IsTrue(store.RecordAcpReplyForTests(a, Id));
        Assert.IsTrue(store.ConfirmAcpInsertionForTests(a, Id));

        store = new MailboxStore(path);
        var second = store.Accept("second", "sender", Recipient, "sample");
        var b = store.ClaimAcpHeadForTests(Recipient, Agent, (long)second["sequence"]!)!;
        Assert.IsFalse(store.RecordAcpReplyForTests(b, Id));
        Assert.IsNull(store.Find("second")!["acpSubmission"]!["messageId"]);
        var unrelated = store.Accept("other", "sender", "elsewhere", "sample");
        var c = store.ClaimAcpHeadForTests("elsewhere", Agent, (long)unrelated["sequence"]!)!;
        Assert.IsTrue(store.RecordAcpReplyForTests(c, Id));
    }

    [TestMethod]
    public void ReconcileUsesAnAddressedUserIdInACompleteReplay()
    {
        var path = Database();
        var store = new MailboxStore(path);
        var first = Accept(store);
        var claim = store.ClaimAcpHeadForTests(Recipient, Agent, (long)first["sequence"]!)!;
        Assert.IsFalse(store.ConfirmAcpInsertionForTests(claim, Id));
        Assert.IsTrue(store.RecordAcpReplyForTests(claim, Id));
        var after = new MailboxStore(path);
        var client = new NativeMailboxClient(after, Agent, Recipient);
        var user = (Recipient, User(first));
        var end = (Recipient, Marker());
        Assert.IsFalse(new NativeMailboxClient(after, "other", Recipient).Confirm(Letter, [user, end], true));
        Assert.IsFalse(new NativeMailboxClient(after, Agent, "other").Confirm(Letter, [user, end], true));
        Assert.IsFalse(client.Confirm(Letter, [user], true));
        Assert.IsFalse(client.Confirm(Letter, [user, ("child", Marker())], true));
        Assert.IsFalse(client.Confirm(Letter, [("child", User(first)), end], true));
        Assert.IsFalse(client.Confirm(Letter, [end, user], true));
        Assert.IsFalse(client.Confirm(Letter, [user, user, end], true));
        Assert.IsFalse(client.Confirm(Letter, [user, end, end], true));
        Assert.IsFalse(client.Confirm(Letter, [(Recipient, User(first, "different")), end], true));
        var other = User(first);
        other["sessionUpdate"] = "agent_message";
        Assert.IsFalse(client.Confirm(Letter, [(Recipient, other), end], true));
        other["sessionUpdate"] = "user_message";
        other["content"]![0]!["text"] = "different";
        Assert.IsFalse(client.Confirm(Letter, [(Recipient, other), end], true));
        Assert.IsFalse((bool)after.Find(Letter)!["delivered"]!);
        Assert.IsTrue(client.Confirm(Letter, [("child", User(first)), user, end], true));
        Assert.IsEmpty(new MailboxStore(path).PendingRecipients());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("wrong-type")]
    [DataRow("blank")]
    [DataRow("injected")]
    public async Task MissingReplyIdLeavesUncertainWorkEvenWithAnEcho(string kind)
    {
        var path = Database();
        var store = new MailboxStore(path);
        var first = Accept(store);
        JsonNode answer = kind switch
        {
            "injected" => new JsonObject { ["injected"] = true },
            "wrong-type" => new JsonObject { ["messageId"] = 42 },
            "blank" => new JsonObject { ["messageId"] = " " },
            _ => new JsonObject(),
        };
        var client = new NativeMailboxClient(store, Agent, Recipient, (_, _, _) => Task.FromResult<JsonNode?>(answer));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.SubmitHeadAsync(default));
        var after = new MailboxStore(path);
        var claim = MailboxStore.AcpClaimOf(after.Find(Letter)!)!;
        Assert.IsNull(after.ClaimAcpHeadForTests(Recipient, Agent, claim.Sequence));
        Assert.IsFalse(new NativeMailboxClient(after, Agent, Recipient).Confirm(Letter,
            [(Recipient, User(first)), (Recipient, Marker())], true));
        Assert.IsTrue(after.InterruptAcpClaimForTests(claim));
        Assert.IsFalse(after.InterruptAcpClaimForTests(claim));
        Assert.IsFalse(after.RecordAcpReplyForTests(claim, Id));
        Assert.IsTrue((bool)new MailboxStore(path).Find(Letter)!["handoffUncertain"]!);
        Assert.HasCount(1, after.Read("sender", 0, 5, true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InterruptionAndSenderNoticeCommitTogether(bool committed)
    {
        var path = Database();
        var store = new MailboxStore(path);
        var row = Accept(store);
        var claim = store.ClaimAcpHeadForTests(Recipient, Agent, (long)row["sequence"]!)!;
        static void Fault() => throw new IOException("lost disposition write");
        if (committed)
        {
            store.SqliteForTests.AfterCommitForTests = Fault;
            store.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("cannot verify");
        }
        else store.SqliteForTests.BeforeCommitForTests = Fault;
        Assert.ThrowsExactly<IOException>(() => store.InterruptAcpClaimForTests(claim));

        var after = new MailboxStore(path);
        var recovered = after.Find(Letter)!;
        Assert.AreEqual(claim, MailboxStore.AcpClaimOf(recovered));
        Assert.AreEqual(committed, (bool)recovered["delivered"]!);
        Assert.AreEqual(committed, (bool?)recovered["handoffUncertain"] == true);
        Assert.HasCount(committed ? 1 : 0, after.Read("sender", 0, 5, true));
        Assert.IsNull(after.ClaimAcpHeadForTests(Recipient, Agent, claim.Sequence));
        Assert.AreEqual(!committed, after.InterruptAcpClaimForTests(claim));
        Assert.IsFalse(after.InterruptAcpClaimForTests(claim));

        var settled = new MailboxStore(path);
        Assert.IsEmpty(settled.Read(Recipient, 0, 5, true));
        var notice = settled.Read("sender", 0, 5, true).Single();
        Assert.AreEqual("service", (string?)notice["sender"]);
        StringAssert.Contains((string)notice["text"]!, Letter);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    [DataRow(3, true)]
    public async Task UnverifiableCommitAndRollbackNeverResubmit(int write, bool committed)
    {
        var path = Database();
        var store = new MailboxStore(path);
        var first = Accept(store);
        var sent = 0;
        var writes = 0;
        void Fault()
        {
            if (++writes == write) throw new IOException("injected at commit");
        }
        if (committed)
        {
            store.SqliteForTests.AfterCommitForTests = Fault;
            store.SqliteForTests.ReadCommitIdentityForTests = () => throw new IOException("cannot verify");
        }
        else store.SqliteForTests.BeforeCommitForTests = Fault;
        Task<JsonNode?> Send(string method, JsonNode? request, CancellationToken ct)
        {
            sent++;
            return Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = Id });
        }
        var client = new NativeMailboxClient(store, Agent, Recipient, Send);
        await Assert.ThrowsExactlyAsync<IOException>(async () =>
        {
            await client.SubmitHeadAsync(default);
            client.Confirm(Letter, [(Recipient, User(first))], false);
        });

        var after = new MailboxStore(path);
        var completed = write - (committed ? 0 : 1);
        var row = after.Find(Letter)!;
        Assert.AreEqual(completed >= 1, (bool?)row["started"] == true);
        Assert.AreEqual(completed >= 2 ? Id : null, (string?)row["acpSubmission"]?["messageId"]);
        Assert.AreEqual(completed == 3, (bool)row["delivered"]!);
        Assert.AreEqual(write == 1 ? 0 : 1, sent);

        var reopened = new NativeMailboxClient(after, Agent, Recipient, Send);
        if (completed == 0) Assert.IsNotNull(await reopened.SubmitHeadAsync(default));
        else Assert.IsNull(await reopened.SubmitHeadAsync(default));
        Assert.AreEqual(completed != 1, reopened.Confirm(Letter, [(Recipient, User(first)), (Recipient, Marker())], true));
        Assert.AreEqual(write == 1 && committed ? 0 : 1, sent);
    }
}
