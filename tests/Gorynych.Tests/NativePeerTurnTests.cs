using System.Text.Json.Nodes;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativePeerTurnTests
{
    static JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow("complete")]
    [DataRow("chunks")]
    [DataRow("extra input")]
    [DataRow("different root")]
    [DataRow("later edit")]
    [DataRow("wrong echo")]
    [DataRow("wrong ack")]
    [DataRow("unbound output")]
    [DataRow("unfinished")]
    [DataRow("cancel")]
    [DataRow("pending background")]
    [DataRow("mixed answer")]
    [DataRow("interleaved")]
    [DataRow("binary")]
    [DataRow("over budget")]
    [DataRow("replay")]
    public void OneBoundTurnRequired(string scenario)
    {
        const string answer = "  five\nдва ";
        var user = Row("""{"sessionUpdate":"user_message","messageId":"in","content":[{"type":"text","text":"mail"}]}""");
        var agent = Row("""{"sessionUpdate":"agent_message","messageId":"out","content":[{"type":"text","text":"  five\nдва "}]}""");
        var start = Row("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        var end = Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
        var addition = Row("""{"sessionUpdate":"agent_message_chunk","messageId":"out","content":{"type":"text","text":"more"}}""");
        var ack = "in";
        var stream = new List<(string, JsonObject)> { ("root", user), ("root", start), ("root", agent), ("root", end) };
        switch (scenario)
        {
            case "complete": break;
            case "chunks":
                agent["content"] = new JsonArray();
                addition["content"]!["text"] = answer;
                stream.Insert(3, ("root", addition));
                break;
            case "extra input":
                var other = user.DeepClone().AsObject();
                other["messageId"] = "stranger";
                stream.Insert(2, ("root", other));
                break;
            case "different root": stream[2] = ("child", agent); break;
            case "later edit": stream.Add(("root", addition)); break;
            case "wrong echo": user["content"]![0]!["text"] = "other"; break;
            case "wrong ack": ack = "old"; break;
            case "unbound output": stream.Insert(0, ("root", agent)); break;
            case "unfinished": stream.RemoveAt(3); break;
            case "cancel": end["stopReason"] = "cancelled"; break;
            case "pending background": end["background"] = new JsonArray("still active"); break;
            case "mixed answer": stream.Insert(2, ("root", agent)); break;
            case "interleaved":
                var second = agent.DeepClone().AsObject();
                second["messageId"] = "other";
                stream.Insert(3, ("root", second));
                stream.Insert(4, ("root", addition));
                break;
            case "binary": agent["content"]![0]!["type"] = "image"; break;
            case "over budget": agent["content"]![0]!["text"] = new string('ё', 8193); break;
            case "replay": stream.Add(("root", Row("""{"sessionUpdate":"replay_complete"}"""))); break;
            default: Assert.Fail(); break;
        }
        if (scenario is "complete" or "chunks")
            Assert.AreEqual(answer, NativePeerTurn.Read(stream, "root", ack, "mail"));
        else
            Assert.ThrowsExactly<InvalidDataException>(() => NativePeerTurn.Read(stream, "root", ack, "mail"));
    }
}
