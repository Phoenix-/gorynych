using System.Text.Json;
using System.Text.Json.Nodes;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Tests;

[TestClass]
public sealed class AcpV2TypesTests
{
    static void Same(string expected, string actual) => Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), actual);

    [TestMethod]
    public void PromptAndResumeRoundTrip()
    {
        var prompt = """{"messageId":"m1"}""";
        var response = JsonSerializer.Deserialize(prompt, V2.AcpV2JsonContext.Default.PromptResponse)!;
        Assert.AreEqual("m1", response.MessageId);
        Same(prompt, JsonSerializer.Serialize(response, V2.AcpV2JsonContext.Default.PromptResponse));
        var resume = """{"sessionId":"s","cwd":"/work","additionalDirectories":[],"mcpServers":[],"replayFrom":{"type":"start"}}""";
        var request = JsonSerializer.Deserialize(resume, V2.AcpV2JsonContext.Default.ResumeSessionRequest)!;
        Assert.IsInstanceOfType<V2.ReplayFromStart>(request.ReplayFrom);
        Same(resume, JsonSerializer.Serialize(request, V2.AcpV2JsonContext.Default.ResumeSessionRequest));
    }

    [TestMethod]
    public void StateReplayAndToolUpsertRoundTrip()
    {
        foreach (var json in new[] {
            """{"sessionUpdate":"state_update","state":"running","background":[{"type":"tool_call","toolCallId":"t"}]}""",
            """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""",
            """{"sessionUpdate":"state_update","state":"idle","stopReason":"error","error":{"code":-1,"message":"failed"}}""",
            """{"sessionUpdate":"replay_complete"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"Run","_meta":{"example":1}}"""
        })
        {
            var update = JsonSerializer.Deserialize(json, V2.AcpV2JsonContext.Default.SessionUpdate)!;
            if (update is V2.SessionUpdateStateUpdate state)
                Assert.IsTrue(state.State is V2.RunningStateUpdate or V2.StateUpdateIdle);
            else Assert.IsTrue(update is V2.ReplayComplete or V2.SessionUpdateToolCallUpdate);
            Same(json, JsonSerializer.Serialize(update, V2.AcpV2JsonContext.Default.SessionUpdate));
        }
    }

    [TestMethod]
    public void ConfigOptionV2KeepsUnknownTypes()
    {
        var id = JsonSerializer.Deserialize("""{"sessionId":"s","configId":"c","type":"id","value":"x"}""", V2.AcpV2JsonContext.Default.SetSessionConfigOptionRequest)!;
        Assert.IsInstanceOfType<V2.SetSessionConfigOptionRequestId>(id);
        var unknown = JsonSerializer.Deserialize("""{"sessionId":"s","configId":"c","type":"future","value":"x"}""", V2.AcpV2JsonContext.Default.SetSessionConfigOptionRequest)!;
        Assert.IsInstanceOfType<V2.SetSessionConfigOptionRequest.Unknown>(unknown);
    }
}
