using System.Text.Json.Nodes;
using Gorynych.Service;
using State = Gorynych.Service.SessionJournal.PromptReceiptState;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalColdRebuildTests
{
    const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const string Steer = "steer:" + Digest;
    const string Receipts = ".prompt-receipts.json";
    static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);

    static JsonObject Input(string id) => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same input" },
    };

    public enum History { Retained, ReceiptsOnly, Trimmed, ReplaceSameIds, ReplaceNewIds }

    [TestMethod]
    [DataRow(false, History.ReceiptsOnly)]
    [DataRow(true, History.ReceiptsOnly)]
    [DataRow(false, History.Retained)]
    [DataRow(true, History.Retained)]
    [DataRow(false, History.Trimmed)]
    [DataRow(true, History.Trimmed)]
    [DataRow(false, History.ReplaceSameIds)]
    [DataRow(true, History.ReplaceSameIds)]
    [DataRow(false, History.ReplaceNewIds)]
    [DataRow(true, History.ReplaceNewIds)]
    public void RetryDependsOnHistoryOnlyAfterTheWindow(bool versioned, History history)
    {
        // Both directions: a confirmed prompt must not confirm a pending steer or vice versa.
        foreach (var handed in new[] { Digest, Steer })
        {
            var path = Path.Combine(TestDirs.New(), "source.jsonl");
            var source = new SessionJournal(path, 16, versioned);
            var prompt = source.ReservePromptReceipt(Digest, Start);
            var steer = source.ReservePromptReceipt(Steer, Start);
            Assert.IsFalse(prompt.Existing);
            Assert.IsFalse(steer.Existing);
            Assert.AreNotEqual(prompt.MessageId, steer.MessageId);
            source.AppendMany([Input(prompt.MessageId), Input(steer.MessageId)]);
            source.UpdatePromptReceipt(handed, handed == Digest ? prompt.MessageId : steer.MessageId, Start, State.Handed);
            var receiptBytes = File.ReadAllBytes(path + Receipts);

            switch (history)
            {
                case History.Trimmed:
                    source.AppendMany(Enumerable.Range(0, 32).Select(i => Input($"later-{i}")).ToArray());
                    Assert.IsTrue(source.Trimmed);
                    break;
                case History.ReplaceSameIds:
                    source.Replace([Input(prompt.MessageId), Input(steer.MessageId)], Start, "new", false);
                    break;
                case History.ReplaceNewIds:
                    source.Replace([Input("other-1"), Input("other-2")], Start, "new", false);
                    break;
            }
            CollectionAssert.AreEqual(receiptBytes, File.ReadAllBytes(path + Receipts));

            // A retry refreshes updatedAt. Each observation needs its own cold copy.
            foreach (var offset in new[] { -1, 0, 1 })
            {
                var copy = Path.Combine(TestDirs.New(), "copy.jsonl");
                File.Copy(path + Receipts, copy + Receipts);
                if (history != History.ReceiptsOnly) File.Copy(path, copy);
                if (history == History.Trimmed) File.Copy(path + ".trimmed", copy + ".trimmed");
                var cold = new SessionJournal(copy, 16, versioned);
                var rows = cold.ReadAll();
                if (history == History.ReceiptsOnly) Assert.AreEqual(0, rows.Count);
                var retained = history is History.Retained or History.ReplaceSameIds;
                var retryAt = Start.AddHours(24).AddMilliseconds(offset);
                foreach (var (key, id) in new[] { (Digest, prompt.MessageId), (Steer, steer.MessageId) })
                {
                    Assert.AreEqual(retained, rows.Any(row => (string?)row["messageId"] == id));
                    var retry = cold.ReservePromptReceipt(key, retryAt);
                    var existing = offset <= 0 || retained;
                    Assert.AreEqual(existing, retry.Existing);
                    Assert.AreEqual(existing, retry.MessageId == id);
                    Assert.AreEqual(existing && key == handed ? State.Handed : State.Pending, retry.State);
                }
                Assert.AreEqual(rows.Count, cold.ReadAll().Count);
            }
        }
    }
}
