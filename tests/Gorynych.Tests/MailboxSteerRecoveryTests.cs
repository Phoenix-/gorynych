using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MailboxSteerRecoveryTests
{
    // One SQLite snapshot. Compare the same batch with and without its journal.
    // A user hold keeps any queued unread replay inspectable across two restarts.
    [TestMethod]
    [DataRow("awaiting", false)]
    [DataRow("awaiting", true)]
    [DataRow("confirmed", false)]
    [DataRow("confirmed", true)]
    [DataRow("replay", true)]
    [DataRow("replay", false)]
    [DataRow("beforeCommit", false)]
    [DataRow("beforeCommit", true)]
    [DataRow("afterCommit", false)]
    [DataRow("afterCommit", true)]
    [DataRow("settled", false)]
    [DataRow("settled", true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ReadDecisionAcrossCacheLoss(string phase, bool step)
    {
        const string recipient = "recipient", sender = "sender", batchId = "second";
        var data = TestDirs.New();
        var db = Path.Combine(data, "gorynych.db");
        var store = new SessionStore(db);
        foreach (var id in new[] { recipient, sender })
            store.Update(id, "probe", r =>
            {
                r.Draft = false;
                r.Hold = new SessionHold { Owner = "user", Since = DateTimeOffset.UtcNow, Sequence = 0, NoticesCaptured = true };
            }, durable: true);
        var mailbox = new MailboxStore(db);
        mailbox.Accept("first", sender, recipient, "same", delivery: "queue");
        mailbox.Accept(batchId, sender, recipient, "same", delivery: "steer");
        var batch = mailbox.SteerCandidates(recipient);
        Assert.HasCount(2, batch);
        Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
        mailbox.MarkSteerHandoff(recipient, batchId);

        var file = Path.Combine("journal", SessionJournal.FileNameFor(recipient));
        var journal = new SessionJournal(Path.Combine(data, file), 100);
        var insertion = new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "mailbox-" + batchId,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteered] = true, [GorynychProtocol.MetaHostSeq] = "host/2" }
        };
        var rows = new List<JsonObject>
        {
            new() { ["sessionUpdate"] = "user_message_chunk", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "turn" } },
            insertion
        };
        if (step) rows.Add(new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "done" },
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = "host/3" }
        });
        rows.Add(new JsonObject
        {
            ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaPromptId] = "turn", [GorynychProtocol.MetaAgentTurn] = "ended",
                [GorynychProtocol.MetaHostSeq] = step ? "host/4" : "host/3"
            }
        });
        journal.AppendMany(rows);
        mailbox.MarkSteerBatchDelivered(batch, recipient, new("turn", "host",
            SessionJournal.FormatPosition(SessionJournal.PositionOf(insertion)), AwaitingResponse: true, HostSeq: "host/2"));
        if (phase != "awaiting") mailbox.ConfirmSteerReadCheck(recipient, batchId);
        if (phase == "replay")
        {
            Assert.IsNotNull(mailbox.BeginSteerReplay("host"));
            mailbox.SettleSteerReadCheck(recipient, batchId, false);
            Assert.HasCount(2, mailbox.PendingSteerReadChecks());
        }
        var settled = phase is "settled" or "afterCommit";
        if (phase == "beforeCommit")
        {
            mailbox.SqliteForTests.BeforeCommitForTests = () => throw new IOException("rollback");
            Assert.ThrowsExactly<IOException>(() => mailbox.SettleSteerReadCheck(recipient, batchId, step));
        }
        if (settled)
        {
            var lost = false;
            if (phase == "afterCommit")
                mailbox.SqliteForTests.AfterCommitForTests = () =>
                {
                    lost = true;
                    throw new IOException("lost commit response");
                };
            mailbox.SettleSteerReadCheck(recipient, batchId, step);
            Assert.AreEqual(phase == "afterCommit", lost);
        }

        foreach (var keep in new[] { true, false })
        {
            var dir = TestDirs.New();
            using (var original = StorageDatabase.OpenReadOnly(db))
            using (var copy = StorageDatabase.Open(Path.Combine(dir, "gorynych.db"))) original.BackupDatabase(copy);
            if (keep)
            {
                Directory.CreateDirectory(Path.Combine(dir, "journal"));
                File.Copy(Path.Combine(data, file), Path.Combine(dir, file));
            }

            var expected = phase switch
            {
                "awaiting" => null,
                "replay" => "unknown",
                _ when !settled && !keep => "unknown",
                _ => step ? "step" : "noStep"
            };
            var adapter = new ScriptedAdapter("probe", (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
            for (int restart = 0; restart < 2; restart++)
            {
                await using var service = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "probe" }, [adapter]);
                var recovered = service.ReplyMailbox;
                Assert.IsEmpty(recovered.PendingSteerReadChecks());
                foreach (var item in batch)
                {
                    var id = (string)item["id"]!;
                    var row = recovered.Find(id)!;
                    Assert.AreEqual(expected, (string?)row["steerReadResult"]);
                    Assert.AreEqual(phase == "awaiting", row["error"] != null);
                    Assert.AreEqual(expected != "noStep", (bool?)row["delivered"] == true);
                    Assert.AreEqual(recipient, recovered.TryRetry(id, sender, recipient, "same", false));
                }
                var queued = recovered.UnreadSteerBatch(recipient, batchId);
                CollectionAssert.AreEqual(expected == "noStep" ? new[] { "first", batchId } : Array.Empty<string>(),
                    queued.Select(x => (string)x["id"]!).ToArray());
                Assert.AreEqual(phase == "awaiting" ? 1 : 0, recovered.Read(sender, 0, 10).Count);
            }
            Assert.AreEqual(0, adapter.Starts);
        }
    }

    [TestMethod]
    public void ReplayRestoresOnlyCoveredSessionsOnTheSameHandshake()
    {
        var mailbox = new MailboxStore(Path.Combine(TestDirs.New(), "gorynych.db"));
        foreach (var recipient in new[] { "kept", "trimmed", "other" })
        {
            mailbox.Accept(recipient, "sender", recipient, "body", delivery: "steer");
            var batch = mailbox.SteerCandidates(recipient);
            Assert.IsTrue(mailbox.ClaimSteerBatch(batch));
            var host = recipient == "other" ? "second" : "first";
            mailbox.MarkSteerBatchDelivered(batch, recipient, new("turn", host, "1", HostSeq: host + "/2"));
        }
        JsonNode Check(string id) => mailbox.Find(id)!["readCheck"]!;
        var replay = mailbox.BeginSteerReplay("first")!;
        Assert.HasCount(2, replay.Items);
        Assert.IsNull(Check("kept")["hostSeq"]);
        Assert.AreEqual("second/2", (string?)Check("other")["hostSeq"]);
        Assert.HasCount(2, mailbox.FinishSteerReplay(replay, ["trimmed"]));
        Assert.AreEqual("first/2", (string?)Check("kept")["hostSeq"]);
        Assert.IsNull(Check("trimmed")["hostSeq"]);
        var next = mailbox.BeginSteerReplay("first")!;
        Assert.IsEmpty(mailbox.FinishSteerReplay(replay, []));
        Assert.AreEqual(next.Token, (string?)Check("kept")["replayPending"]);
        Assert.IsNull(Check("kept")["hostSeq"]);
    }
}
