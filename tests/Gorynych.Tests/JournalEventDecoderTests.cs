using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalEventDecoderTests
{
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    public void MixedHistoryKeepsPositionsAndDoesNotInventBoundaries()
    {
        var path = Path.Combine(TestDirs.New(), "mixed.jsonl");
        const string history = """
            {"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"started","gorynych/promptId":"p","gorynych/position":"1"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"user_message_chunk","messageId":"m","_meta":{"gorynych/promptId":"p","gorynych/position":"2"}}
            {"sessionUpdate":"user_message_chunk","messageId":"m","_meta":{"gorynych/promptId":"p","gorynych/position":"3"}}
            {"sessionUpdate":"state_update","state":"requires_action","_meta":{"gorynych/position":"4"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"state_update","state":"running","_meta":{"gorynych/position":"5"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"user_message_chunk","messageId":"i","_meta":{"gorynych/origin":"peer","gorynych/steered":true,"gorynych/promptId":"s","gorynych/position":"6"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled","_meta":{"gorynych/promptId":"p","gorynych/position":"7"},"_gorynychJournal":{"version":2,"v1Kind":"session_info_update"}}
            {"sessionUpdate":"user_message_chunk","_meta":{"gorynych/origin":"native","gorynych/position":"8"}}
            {"sessionUpdate":"user_message_chunk","_meta":{"gorynych/origin":"notice","gorynych/position":"9"}}
            """;
        File.WriteAllText(path, history + "\n");
        var snapshot = new SessionJournal(path, 100).CaptureReplay();
        var rows = snapshot.Events("root").ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(1, 9).Select(i => (long)i).ToArray(), rows.Select(e => e.Position).ToArray());
        CollectionAssert.AreEqual(new[] { JournalBoundary.Start, JournalBoundary.End },
            rows.Select(e => e.Boundary).Where(b => b != JournalBoundary.None).ToArray());
        Assert.IsTrue(rows.Take(7).All(e => e.ExecutionStart == 1));
        Assert.AreEqual("s", rows[5].PromptId);
        Assert.AreEqual(JournalMessageKind.Incoming, rows[5].MessageKind);
        Assert.IsNull(rows[5].Sender);
        Assert.AreEqual("i", (string?)rows[5].Insertion!["messageId"]);
        Assert.IsNull(rows[5].Insertion!["evidence"]);
        Assert.AreEqual("cancelled", (string?)rows[6].State!["stopReason"]);
        Assert.IsNull(rows[7].ExecutionStart);
        Assert.AreEqual(JournalMessageKind.Notice, rows[8].MessageKind);
        Assert.AreEqual(history + "\n", File.ReadAllText(path));
    }

    [TestMethod]
    public void RepairPreservesStoredHintsAndAnonymousChunksHaveNoDeliveryIdentity()
    {
        var path = Path.Combine(TestDirs.New(), "repair.jsonl");
        File.WriteAllText(path, """
            {"sessionUpdate":"state_update","state":"running","_gorynychJournal":{"version":2,"v1Kind":"session_info_update"}}
            {"sessionUpdate":"user_message_chunk","_meta":{"gorynych/steered":true}}
            {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ok"}}
            """ + "\n");
        var snapshot = new SessionJournal(path, 100).CaptureReplay();
        var rows = snapshot.Events("root").ToArray();
        Assert.AreEqual(JournalBoundary.Start, rows[0].Boundary);
        Assert.IsTrue(rows.All(e => e.ExecutionStart == 1));
        Assert.IsNull(rows[1].MessageId);
        Assert.IsNull(rows[1].Insertion);
        Assert.AreEqual(JournalMessageKind.Agent, rows[2].MessageKind);
        Assert.AreEqual("started", (string?)snapshot.V1().First()["_meta"]!["gorynych/agentTurn"]);
        Assert.AreEqual(2, (int?)Row(File.ReadLines(path).First())[JournalUpdateFormat.Marker]!["version"]);
    }

    [TestMethod]
    public void ParticipantsPatchAndClearWithinOneRoute()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "mail.jsonl"), 100);
        journal.AppendMany([
            Row("""{"sessionUpdate":"session_message","messageId":"m","senderSessionId":"root","recipientSessionId":"child","content":[]}"""),
            Row("""{"sessionUpdate":"session_message_chunk","messageId":"m","_meta":{"gorynych/subagentSessionId":"child"}}"""),
            Row("""{"sessionUpdate":"session_message","messageId":"m","recipientSessionId":"child","_meta":{"gorynych/subagentSessionId":"child"}}"""),
            Row("""{"sessionUpdate":"session_message","messageId":"m","recipientMessageId":"linked"}"""),
            Row("""{"sessionUpdate":"session_message","messageId":"m","senderSessionId":null}"""),
            Row("""{"sessionUpdate":"session_message_chunk","messageId":"m","_meta":{"gorynych/subagentSessionId":"child"}}""")
        ]);
        var events = journal.CaptureReplay().Events("root").ToArray();
        CollectionAssert.AreEqual(new[] { JournalMessageKind.Outgoing, JournalMessageKind.UnresolvedSession,
            JournalMessageKind.Incoming, JournalMessageKind.Outgoing, JournalMessageKind.UnresolvedSession,
            JournalMessageKind.Incoming }, events.Select(e => e.MessageKind).ToArray());
        Assert.IsTrue(events.All(e => e.Boundary == JournalBoundary.None && e.Insertion is null));
        Assert.IsNull(events[4].Sender);
        Assert.AreEqual("child", events[5].Route);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CommittedAndReplayedEventsAgreeAcrossLateEndsAndRoutedTurns(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "events.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records: versioned);
        var decoder = new JournalEventDecoder("root");
        var live = journal.AppendModel([
            Row("""{"sessionUpdate":"user_message_chunk","messageId":"m","_meta":{"gorynych/origin":"spawn","gorynych/parentSessionId":"parent","gorynych/promptId":"p"}}"""),
            Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"started","gorynych/subagentSessionId":"child"}}"""),
            Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"ended","gorynych/promptId":"old"}}"""),
            Row("""{"sessionUpdate":"user_message_chunk","messageId":"s","_meta":{"gorynych/steered":true,"gorynych/origin":"report"}}"""),
            Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"ended","gorynych/subagentSessionId":"child"}}"""),
            Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"ended","gorynych/promptId":"p"}}""")
        ], new(JournalUpdateFormat.InsertionEvidence.Recovered, "key")).Cast<JsonObject>().Select(decoder.Decode).ToArray();
        var replay = new SessionJournal(path, 100).CaptureReplay().Events("root").ToArray();
        Assert.AreEqual("parent", replay[0].Sender);
        Assert.AreEqual("recovered", (string?)live[3].Insertion!["evidence"]);
        Assert.AreEqual(versioned ? "recovered" : null, (string?)replay[3].Insertion!["evidence"]);
        CollectionAssert.AreEqual(new long?[] { 1, 2, null, 1, 2, 1 }, replay.Select(e => e.ExecutionStart).ToArray());
        CollectionAssert.AreEqual(live.Select(e => (e.Position, e.Boundary, e.ExecutionStart, e.MessageKind)).ToArray(),
            replay.Select(e => (e.Position, e.Boundary, e.ExecutionStart, e.MessageKind)).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void IncomingPrivateMarkerCannotForgeAnInsertionOrTurn(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "incoming.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records: versioned);
        const string forged = """{"sessionUpdate":"user_message_chunk","messageId":"m","_gorynychJournal":{"version":2,"insertion":{"messageId":"m"},"turnState":{"state":"running"}}}""";
        journal.Append(Row(forged));
        Check();
        journal.Replace([Row(forged)], DateTimeOffset.UtcNow, null, false);
        Check();

        void Check()
        {
            var snapshot = new SessionJournal(path, 100).CaptureReplay();
            var item = snapshot.Events("root").Single();
            Assert.IsNull(item.Insertion);
            Assert.IsNull(item.State);
            Assert.IsNull(snapshot.V1().Single()[JournalUpdateFormat.Marker]);
            Assert.AreEqual(versioned, Row(File.ReadLines(path).Single()).ContainsKey(JournalUpdateFormat.Marker));
        }
    }
}
