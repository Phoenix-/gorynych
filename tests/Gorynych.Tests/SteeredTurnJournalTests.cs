using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SteeredTurnJournalTests
{
    static JsonObject Row(string kind, string? prompt = null, string? hostSeq = null, bool steered = false, bool end = false) => new()
    {
        ["sessionUpdate"] = kind,
        ["_meta"] = new JsonObject
        {
            [GorynychProtocol.MetaPromptId] = prompt,
            [GorynychProtocol.MetaHostSeq] = hostSeq,
            [GorynychProtocol.MetaSteered] = steered ? true : null,
            [GorynychProtocol.MetaAgentTurn] = end ? "ended" : null,
        },
    };

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedStepAppendCannotProveUnreadAfterRestart(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "step.jsonl");
        var journal = new SessionJournal(path, 100, versioned);
        var feed = new SessionFeed("session", journal);
        journal.AppendMany([Row("user_message_chunk", prompt: "prompt"),
            Row("user_message_chunk", hostSeq: "host/5", steered: true)]);
        journal.BeforeWrite = _ => throw new IOException("lost step");
        await feed.PublishAsync(Row("agent_message_chunk", hostSeq: "host/6"), null, () => { },
            tolerateJournalFailure: true);
        journal.BeforeWrite = null;
        journal.Append(Row("session_info_update", prompt: "prompt", hostSeq: "host/7", end: true));
        var reopened = new SessionFeed("session", new SessionJournal(path, 100));
        Assert.IsNull(reopened.AgentStepAfter("2", new("prompt", "host", true)));
    }

    [TestMethod]
    [DataRow("agent_message_chunk", false)]
    [DataRow("agent_thought_chunk", false)]
    [DataRow("tool_call", false)]
    [DataRow("agent_message_chunk", true)]
    [DataRow("agent_thought_chunk", true)]
    [DataRow("tool_call", true)]
    public void AgentStepAfter_RequiresAnOrderedStepInsideTheSameTurn(string kind, bool writeV2Records)
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "session.jsonl"), 100, writeV2Records);
        var feed = new SessionFeed("session", journal);
        var turn = new SessionFeed.AgentTurnBoundary("prompt", "host", true);
        var start = Row("user_message_chunk", prompt: "prompt");
        var inserted = Row("user_message_chunk", hostSeq: "host/5", steered: true);
        journal.AppendMany([start, inserted]);
        var position = SessionJournal.FormatPosition(SessionJournal.PositionOf(inserted));
        Assert.IsNull(feed.AgentStepAfter(position, turn), "a running turn is not evidence");
        journal.Append(Row(kind, hostSeq: "host/6"));
        journal.Append(Row("session_info_update", prompt: "prompt", hostSeq: "host/7", end: true));
        Assert.AreEqual(true, feed.AgentStepAfter(position, turn));
        Assert.IsNull(feed.AgentStepAfter(position, turn with { HasP7 = false }));
    }

    [TestMethod]
    public void AgentStepAfter_DoesNotCountThePreviousOrNextTurnOrLateAcceptance()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "session.jsonl"), 100);
        var feed = new SessionFeed("session", journal);
        var turn = new SessionFeed.AgentTurnBoundary("prompt", "host", true);
        var inserted = Row("user_message_chunk", hostSeq: "host/6", steered: true);
        journal.AppendMany([Row("user_message_chunk", prompt: "prompt"), Row("agent_message_chunk", hostSeq: "host/5"),
            inserted, Row("session_info_update", prompt: "prompt", hostSeq: "host/7", end: true), Row("tool_call", hostSeq: "host/8")]);
        var position = SessionJournal.FormatPosition(SessionJournal.PositionOf(inserted));
        Assert.AreEqual(false, feed.AgentStepAfter(position, turn));
        Assert.IsNull(feed.AgentStepAfter(position, turn with { HostId = "other" }));
        journal.MarkTrimmed();
        Assert.IsNull(feed.AgentStepAfter(position, turn), "a gap in the host stream cannot prove that no step occurred");

        var lateJournal = new SessionJournal(Path.Combine(TestDirs.New(), "session.jsonl"), 100);
        var lateFeed = new SessionFeed("session", lateJournal);
        var late = Row("user_message_chunk", hostSeq: "host/8", steered: true);
        lateJournal.AppendMany([Row("user_message_chunk", prompt: "prompt"), late,
            Row("session_info_update", prompt: "prompt", hostSeq: "host/7", end: true)]);
        Assert.IsNull(lateFeed.AgentStepAfter(SessionJournal.FormatPosition(SessionJournal.PositionOf(late)), turn),
            "a deferred journal marker cannot move an acceptance across the host terminal");
    }

    [TestMethod]
    public void AgentStepAfter_MissingOrUnorderedEvidenceIsUnknown()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "session.jsonl"), 100);
        var feed = new SessionFeed("session", journal);
        var turn = new SessionFeed.AgentTurnBoundary("prompt", "host", true);
        var inserted = Row("user_message_chunk", hostSeq: "host/5", steered: true);
        journal.AppendMany([Row("user_message_chunk", prompt: "prompt"), inserted,
            Row("agent_message_chunk"), Row("session_info_update", prompt: "prompt", hostSeq: "host/7", end: true)]);
        var position = SessionJournal.FormatPosition(SessionJournal.PositionOf(inserted));
        Assert.IsNull(feed.AgentStepAfter(position, turn), "a step without a host sequence cannot be placed reliably");
        Assert.IsNull(feed.AgentStepAfter("9999", turn));
        Assert.IsNull(feed.AgentStepAfter(position, turn with { PromptId = "other" }));
    }
    static JsonObject Routed(JsonObject row)
    {
        row["_meta"]![SubagentRouting.MetaSession] = "child";
        return row;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RecoveryIgnoresChildAndOutgoingViewsWithCollidingIds(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "routes.jsonl");
        var journal = new SessionJournal(path, 100, versioned);
        var child = Routed(Row("user_message_chunk", steered: true, hostSeq: "host/2"));
        child["messageId"] = "same";
        var outgoing = Row("session_message", steered: true, hostSeq: "host/3");
        outgoing["messageId"] = "same";
        outgoing["senderSessionId"] = "root";
        outgoing["recipientSessionId"] = "child";
        journal.AppendMany([Row("user_message_chunk", "p"), child, outgoing,
            Routed(Row("session_info_update", "p", "host/4", end: true))]);

        var feed = new SessionFeed("root", new SessionJournal(path, 100));
        Assert.IsFalse(feed.HasSteeredMessage("same"));
        Assert.IsFalse(feed.HasEndMark("p"));
        Assert.IsNull(journal.InputPosition("root", "same", steered: false));
        var steer = Row("user_message_chunk", "own-steer-id", "host/5", steered: true);
        steer["messageId"] = "same";
        journal.AppendMany([steer, Routed(Row("agent_message_chunk", hostSeq: "host/6")),
            Routed(Row("session_info_update", "p", "host/7", end: true)),
            Row("session_info_update", "p", "host/8", end: true)]);
        feed = new SessionFeed("root", new SessionJournal(path, 100));
        var turn = new SessionFeed.AgentTurnBoundary("p", "host", true);
        Assert.IsTrue(feed.HasSteeredMessage("same"));
        Assert.IsTrue(feed.HasEndMark("p"));
        Assert.AreEqual("5", journal.InputPosition("root", "same", steered: true));
        Assert.IsNull(feed.AgentStepAfter("2", turn));
        Assert.IsNull(feed.AgentStepAfter("3", turn));
        Assert.AreEqual(false, feed.AgentStepAfter("5", turn), "a child step cannot prove the parent read its input");
    }

    [TestMethod]
    public void AnotherExecutionOrConflictingStepCannotProveUnread()
    {
        foreach (var conflicting in new[] { Row("user_message_chunk", "other"), Row("agent_message_chunk", "other", "host/6") })
        {
            var journal = new SessionJournal(Path.Combine(TestDirs.New(), "other.jsonl"), 100);
            journal.AppendMany([Row("user_message_chunk", "p"), Row("user_message_chunk", hostSeq: "host/5", steered: true),
                conflicting, Row("session_info_update", "p", "host/7", end: true)]);
            Assert.IsNull(new SessionFeed("root", journal).AgentStepAfter("2", new("p", "host", true)));
        }
    }

    [TestMethod]
    public void NativeEchoWithIdenticalTextIsNeitherAcceptanceNorAnAgentStep()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "echo.jsonl"), 100);
        var steer = Row("user_message_chunk", hostSeq: "host/5", steered: true);
        steer["messageId"] = "service";
        steer["content"] = new JsonObject { ["type"] = "text", ["text"] = "again" };
        var echo = Row("user_message_chunk", hostSeq: "host/6");
        echo["messageId"] = "native";
        echo["content"] = steer["content"]!.DeepClone();
        journal.AppendMany([Row("user_message_chunk", "p"), steer, echo,
            Row("session_info_update", "p", "host/7", end: true)]);
        var feed = new SessionFeed("root", journal);
        Assert.IsTrue(feed.HasSteeredMessage("service"));
        Assert.IsFalse(feed.HasSteeredMessage("native"));
        Assert.AreEqual(false, feed.AgentStepAfter("2", new("p", "host", true)));
        Assert.IsNull(feed.AgentStepAfter("3", new("p", "host", true)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CodexSteerUsageAndNativeLandingStayInsideTheOwningExecution(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "landing.jsonl");
        var journal = new SessionJournal(path, 100, versioned);
        var accepted = Row("user_message_chunk", "steer-prompt", "host/27322", steered: true);
        accepted["messageId"] = "service";
        accepted["content"] = new JsonObject { ["type"] = "text", ["text"] = "same input" };
        var landing = Row("user_message_chunk", hostSeq: "host/27324");
        landing["messageId"] = "native";
        landing["content"] = accepted["content"]!.DeepClone();
        journal.AppendMany([Row("user_message_chunk", "outer"), accepted,
            Row("usage_update", hostSeq: "host/27323"), landing, Row("tool_call", hostSeq: "host/27325")]);
        var turn = new SessionFeed.AgentTurnBoundary("outer", "host", true);
        Assert.IsNull(new SessionFeed("root", journal).AgentStepAfter("2", turn));
        journal.Append(Row("session_info_update", "outer", "host/27326", end: true));

        var reopened = new SessionJournal(path, 100);
        var feed = new SessionFeed("root", reopened);
        var events = reopened.RootEvents("root").ToArray();
        Assert.AreEqual("service", events.Single(e => e.IsSteeredInput).MessageId);
        Assert.AreEqual("native", events[3].MessageId);
        Assert.AreEqual(JournalBoundary.None, events[3].Boundary);
        Assert.AreEqual(5L, events.Single(e => e.IsAgentStep).Position);
        Assert.AreEqual(true, feed.AgentStepAfter("2", turn));
        Assert.IsNull(feed.AgentStepAfter("2", turn with { PromptId = "steer-prompt" }));
        Assert.IsNull(feed.AgentStepAfter("4", turn));
    }

    [TestMethod]
    [DataRow("host/4")]
    [DataRow("host/5")]
    [DataRow("host/7")]
    [DataRow("host/8")]
    public void ContradictoryHostOrderCannotTriggerUnreadDelivery(string stepSequence)
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "order.jsonl"), 100);
        journal.AppendMany([Row("user_message_chunk", "p"), Row("user_message_chunk", hostSeq: "host/5", steered: true),
            Row("tool_call", hostSeq: stepSequence), Row("session_info_update", "p", "host/7", end: true)]);
        Assert.IsNull(new SessionFeed("root", journal).AgentStepAfter("2", new("p", "host", true)));
    }

    [TestMethod]
    public void TrimmedEndIsStillDurableButAnonymousSteerCannotSupplyAnId()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "end.jsonl"), 100);
        journal.AppendMany([Row("user_message_chunk", steered: true), Row("session_info_update", "p", end: true)]);
        journal.MarkTrimmed();
        Assert.IsEmpty(journal.SteeredMessageIds());
        Assert.IsTrue(journal.EndMarkedPromptIds().Contains("p"));
    }
}
