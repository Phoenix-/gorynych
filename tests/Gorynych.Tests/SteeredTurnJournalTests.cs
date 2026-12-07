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
}
