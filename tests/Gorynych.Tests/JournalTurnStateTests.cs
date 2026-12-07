using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalTurnStateTests
{
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow(false, "end_turn")]
    [DataRow(true, "cancelled")]
    [DataRow(false, "error")]
    [DataRow(true, "error")]
    public void TurnModelRoundTripsTheLegacyWireAndPosition(bool writeV2Records, string reason)
    {
        var path = Path.Combine(TestDirs.New(), "turn.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records);
        var prompt = Row("""{"sessionUpdate":"user_message_chunk","messageId":"m","content":{"type":"text","text":"prompt"},"_meta":{"gorynych/promptId":"p"}}""");
        var steer = Row("""{"sessionUpdate":"user_message_chunk","messageId":"s","content":{"type":"text","text":"steer"},"_meta":{"gorynych/promptId":"steer","gorynych/steered":true,"gorynych/hostSeq":"host/5"}}""");
        var started = Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"started","gorynych/promptId":"p"}}""");
        var step = Row("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"Read","_meta":{"gorynych/hostSeq":"host/6"}}""");
        var end = Row("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"ended","gorynych/promptId":"p","gorynych/hostSeq":"host/7"}}""");
        var endMeta = end["_meta"]!.AsObject();
        if (reason == "error") endMeta[GorynychProtocol.MetaError] = Row("""{"code":-32603,"message":"failed"}""");
        else endMeta[GorynychProtocol.MetaStopReason] = reason;
        JsonObject[] input = [started, prompt, steer, step, end];
        journal.AppendMany(input);

        var stored = File.ReadLines(path).Select(Row).ToArray();
        Assert.AreEqual(writeV2Records ? "state_update" : "session_info_update", (string?)stored[4]["sessionUpdate"]);
        Assert.AreEqual(writeV2Records, stored[4].ContainsKey(JournalUpdateFormat.Marker));
        var reopened = new SessionJournal(path, 100);
        var model = reopened.ReadModel();
        Assert.AreEqual("running", (string?)model[0]["state"]);
        Assert.AreEqual("user_message_chunk", (string?)model[1]["sessionUpdate"]);
        Assert.AreEqual("running", (string?)JournalUpdateFormat.TurnState(model[1])?["state"]);
        Assert.IsNull(JournalUpdateFormat.TurnState(model[2]), "a steer is not a turn start");
        Assert.AreEqual("state_update", (string?)model[4]["sessionUpdate"]);
        Assert.AreEqual("idle", (string?)model[4]["state"]);
        Assert.AreEqual(reason, (string?)model[4]["stopReason"]);
        Assert.IsFalse(model[4]["_meta"]!.AsObject().ContainsKey(GorynychProtocol.MetaAgentTurn));
        if (reason == "error") Assert.IsTrue(JsonNode.DeepEquals(endMeta[GorynychProtocol.MetaError], model[4]["error"]));

        var replay = reopened.ReadAll();
        Assert.AreEqual(input.Length, replay.Count);
        for (var i = 0; i < input.Length; i++)
            Assert.IsTrue(JsonNode.DeepEquals(input[i], replay[i]), $"row {i}: {replay[i]}");
        var feed = new SessionFeed("session", reopened);
        Assert.AreEqual(true, feed.AgentStepAfter("3", new("p", "host", true)));
    }

    [TestMethod]
    public void Stage2aV2MarkersStillDelimitTheTurn()
    {
        var path = Path.Combine(TestDirs.New(), "turn.jsonl");
        File.WriteAllText(path, """
            {"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"started","gorynych/promptId":"p","gorynych/position":"1"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"user_message_chunk","messageId":"steer","_meta":{"gorynych/steered":true,"gorynych/hostSeq":"host/5","gorynych/position":"2"},"_gorynychJournal":{"version":2}}
            {"sessionUpdate":"session_info_update","_meta":{"gorynych/agentTurn":"ended","gorynych/promptId":"p","gorynych/hostSeq":"host/7","gorynych/position":"3"},"_gorynychJournal":{"version":2}}
            """.ReplaceLineEndings("\n") + "\n");
        var journal = new SessionJournal(path, 100);
        var feed = new SessionFeed("session", journal);
        Assert.AreEqual(false, feed.AgentStepAfter("2", new("p", "host", true)));
        Assert.AreEqual("ended", (string?)journal.ReadAll()[2]["_meta"]?[GorynychProtocol.MetaAgentTurn]);
    }
}
