using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHostCutTests
{
    static NativeSessionUpdate Row(string json, string id = "r") =>
        new(id, id == "r" ? null : "r", JsonNode.Parse(json)!.AsObject());

    static NativeSessionUpdate State(string state, string id = "r") => new(id, id == "r" ? null : "r",
        new() { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() });

    const string Message = """{"sessionUpdate":"agent_message","messageId":"m","content":[]}""";
    const string Chunk = """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"abc"}}""";
    const string Child = """{"sessionUpdate":"subagent_update","sessionId":"child"}""";

    [TestMethod]
    public void SnapshotAndTailMatchUninterruptedRootAndChildAfterEviction()
    {
        var stream = new NativeIngress(9, 4096);
        var source = new List<NativeSessionUpdate>();
        void Add(NativeSessionUpdate row) { source.Add(row); stream.Append(row); }
        var start = stream.BeforeNew();
        Add(State("running"));
        Add(Row(Message));
        stream.Created("r", start);
        Add(Row(Chunk));
        Add(Row(Child));
        Assert.IsNull(stream.Capture("r"));
        Add(State("idle", "child"));
        Add(Row(Message, "child"));
        Add(Row(Chunk, "child"));
        for (var i = 0; i < 12; i++) Add(State(i % 2 == 0 ? "idle" : "running"));
        stream.Forget("unrelated");
        Assert.IsTrue(stream.Read("r").Gap);
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Add(Row(Chunk, "child"));
        Add(State("idle"));
        var tail = stream.Read("r", cut.End);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(2, tail.Updates);
        static Dictionary<string, string> Fold(IEnumerable<NativeSessionUpdate> rows)
        {
            var result = new Dictionary<string, string>();
            foreach (var row in rows)
            {
                var id = row.SessionId;
                var patch = row.Update;
                switch ((string?)patch["sessionUpdate"])
                {
                    case "state_update": result[id] = (string)patch["state"]!; break;
                    case "subagent_update": result[(string)patch["sessionId"]! + "/parent"] = id; break;
                    case "agent_message": result[id + "/m"] = ""; break;
                    case "agent_message_chunk": result[id + "/m"] += (string)patch["content"]!["text"]!; break;
                    default: Assert.Fail(); break;
                }
            }
            return result;
        }
        CollectionAssert.AreEquivalent(Fold(source).ToArray(), Fold(cut.Rows.Concat(tail.Updates)).ToArray());
        cut.Rows[0].Update.Clear();
        Assert.AreEqual("agent_message", (string?)stream.Capture("r")!.Rows[0].Update["sessionUpdate"]);
        stream.Forget("r");
        Assert.IsNull(stream.Capture("r"));
    }

    [TestMethod]
    public void BackgroundTerminalBytesAndExitStraddleTheCut()
    {
        var stream = new NativeIngress(6, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","cwd":null}"""));
        stream.Append(Row("""{"sessionUpdate":"terminal_output_chunk","terminalId":"t","data":"//4A"}"""));
        for (var i = 0; i < 8; i++)
            stream.Append(Row("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}"""));
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Assert.HasCount(3, cut.Rows);
        Assert.AreEqual("//4A", (string?)cut.Rows[1].Update["data"]);
        Assert.AreEqual("t", (string?)cut.Rows[2].Update["background"]![0]!["terminalId"]);
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","exitStatus":{"exitCode":0}}"""));
        Assert.IsNull(stream.Capture("r"), "terminal still listed after exit");
        stream.Append(State("idle"));
        var tail = stream.Read("r", cut.End);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(2, tail.Updates);
        Assert.AreEqual(0, (int?)tail.Updates[0].Update["exitStatus"]!["exitCode"]);
        Assert.IsNotNull(stream.Capture("r"));
    }

    [TestMethod]
    public void LostStartInvalidDependenciesAndCapacityCannotProduceBase()
    {
        foreach (var invalid in new[] { Row(Chunk), Row(Message, "child"), Row(Message) with { History = true },
            Row("""{"sessionUpdate":"future"}"""), Row("""{"sessionUpdate":"state_update","state":"idle"}"""),
            Row("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}""") })
        {
            var stream = new NativeIngress(4, 4096);
            stream.Created("r", stream.BeforeNew());
            stream.Append(invalid);
            stream.Append(State("idle"));
            Assert.IsNull(stream.Capture("r"));
        }
        var lost = new NativeIngress(2, 1024);
        var start = lost.BeforeNew();
        for (var i = 0; i < 3; i++) lost.Append(State("idle"));
        lost.Created("r", start);
        Assert.IsNull(lost.Capture("r"));
        var bytes = new NativeIngress(10, 145);
        bytes.Created("r", bytes.BeforeNew());
        bytes.Append(State("idle"));
        Assert.IsNotNull(bytes.Capture("r"));
        bytes.Append(Row(Message));
        bytes.Append(Row(Chunk));
        Assert.IsNull(bytes.Capture("r"));
        var full = new NativeIngress(2, 1024);
        full.Created("r", full.BeforeNew());
        full.Append(State("idle"));
        full.Append(Row(Message));
        Assert.IsNotNull(full.Capture("r"));
        full.Append(Row(Chunk));
        Assert.IsNull(full.Capture("r"));
    }
}
