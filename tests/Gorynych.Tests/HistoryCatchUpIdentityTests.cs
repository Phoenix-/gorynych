using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class HistoryCatchUpIdentityTests
{
    static JsonObject Input(string text, string? id = null) => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
    };

    static JsonObject Mail(string text, string id)
    {
        var row = Input(text, id);
        row["_meta"] = new JsonObject
        {
            [GorynychProtocol.MetaOrigin] = "peer",
            [GorynychProtocol.MetaFromSessionId] = "sender",
            [GorynychProtocol.MetaSender] = "agent",
            [GorynychProtocol.MetaMailboxMessage] = "mail",
            [GorynychProtocol.MetaSteered] = true,
            [GorynychProtocol.MetaPromptId] = "old-prompt",
            [GorynychProtocol.MetaHostSeq] = "old/12",
            [GorynychProtocol.MetaPosition] = "12",
        };
        return row;
    }

    static List<JsonObject> Rewrite(JsonNode[] journal, params JsonObject[] replay)
    {
        var plan = HistoryCatchUp.Make([.. journal, Input("removed", "gone")], replay,
            HistoryCatchUp.Replayed.All, "Test");
        Assert.AreEqual(HistoryCatchUp.Kind.Replace, plan.Kind);
        Assert.AreEqual("historyRewritten", (string?)plan.Updates[0]["_meta"]![GorynychProtocol.MetaNotice]);
        return plan.Updates;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RechunkedMailSurvivesReplacementWithoutReplayingOldHostEvidence(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "history.jsonl");
        var journal = new SessionJournal(path, 100, versioned);
        var original = Mail("one two", "m");
        var replay = Input("one ", "m");
        replay["_meta"] = new JsonObject { ["other/info"] = 42 };
        var rows = Rewrite([original], replay, Input("two", "m"));
        Assert.IsNull(replay["_meta"]![GorynychProtocol.MetaOrigin]);
        Assert.AreEqual("old/12", (string?)original["_meta"]![GorynychProtocol.MetaHostSeq]);
        Assert.AreEqual(42, (int?)rows[1]["_meta"]!["other/info"]);
        journal.Replace(rows, DateTimeOffset.UtcNow, null, false);
        var reopened = new SessionJournal(path, 100);
        var events = reopened.RootEvents("root").Skip(1).ToArray();
        Assert.AreEqual(2, events.Length);
        Assert.IsTrue(events.All(e => e.MessageKind == JournalMessageKind.Incoming && e.Sender == "sender" &&
            e.IsSteeredInput && e.Boundary == JournalBoundary.None && e.PromptId is null));
        Assert.IsTrue(reopened.SteeredMessageIds().SetEquals(["m"]));
        Assert.AreEqual(0L, reopened.LastHostSeq("old"));
        Assert.AreEqual("2", reopened.InputPosition("root", "m", steered: true));
        var again = Rewrite(reopened.ReadAll().ToArray(), Input("one two", "m"));
        Assert.AreEqual("mail", (string?)again[1]["_meta"]![GorynychProtocol.MetaMailboxMessage]);
    }

    [TestMethod]
    public void TextFallbackCannotBorrowMailOrAnExplicitlyReplayedId()
    {
        var rows = Rewrite([Mail("again", "mail-id"), Input("again", "local"), Input("again", "other")],
            Input("again"), Input("again", "local"), Input("again", "different"));
        Assert.AreEqual("other", (string?)rows[1]["messageId"]);
        Assert.IsTrue(rows.Skip(1).All(r => (string?)r["_meta"]![GorynychProtocol.MetaOrigin] == "native"));
        var only = Rewrite([Mail("again", "mail-id")], Input("again"));
        Assert.AreNotEqual("mail-id", (string?)only[1]["messageId"]);
    }

    [TestMethod]
    public void ReportCorrelationSurvivesOnlyWithTheSameContentBlocks()
    {
        var report = Mail("first", "r");
        var meta = report["_meta"]!.AsObject();
        meta[GorynychProtocol.MetaOrigin] = "report";
        meta[GorynychProtocol.MetaReportDelivery] = new JsonObject { ["reportId"] = "report", ["attemptId"] = "one" };
        var second = report.DeepClone().AsObject();
        second["content"]!["text"] = "second";
        var rows = Rewrite([report, second], Input("firstsecond", "r"));
        var delivery = rows[1]["_meta"]![GorynychProtocol.MetaReportDelivery]!;
        Assert.AreEqual("one", (string?)delivery["attemptId"]);
        delivery["attemptId"] = "another";
        Assert.AreEqual("one", (string?)meta[GorynychProtocol.MetaReportDelivery]!["attemptId"]);

        var changed = Input("second", "r");
        changed["content"]!["_meta"] = new JsonObject { ["extra"] = true };
        rows = Rewrite([report, second], Input("first", "r"), changed);
        Assert.IsTrue(rows.Skip(1).All(r => r["_meta"]?[GorynychProtocol.MetaReportDelivery] is null));
    }

    [TestMethod]
    public void ConflictsAndReusedIdsDoNotTransferAcceptance()
    {
        var mail = Mail("one two", "m");
        var conflicting = Input("one two", "m");
        conflicting["_meta"] = new JsonObject { [GorynychProtocol.MetaFromSessionId] = "different" };
        foreach (var rows in new[]
        {
            Rewrite([mail], Input("onetwo", "m")),
            Rewrite([mail], conflicting),
            Rewrite([mail, Input("separator", "x"), mail], Input("one two", "m")),
            Rewrite([mail], Input("one two", "m"), Input("separator", "x"), Input("one two", "m"))
        })
            Assert.IsTrue(rows.Skip(1).All(r => r["_meta"]?[GorynychProtocol.MetaSteered] is null));
    }
}
