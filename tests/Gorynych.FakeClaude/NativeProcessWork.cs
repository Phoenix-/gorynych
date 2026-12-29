using System.Text.Json.Nodes;

// One scripted turn. The tool, terminal, permission and output are ACP data.
// The fixture never launches a command or acts on a permission.
internal static partial class NativeProcessAgent
{
    static async Task WorkAsync(string directory, string root, JsonObject answer,
        Action<JsonNode, string?> emit, Func<string, Task> pause)
    {
        var scenario = File.ReadAllText(Path.Combine(directory, "work.txt"));
        var history = Path.Combine(directory, "source.jsonl");
        void Send(JsonObject row)
        {
            if ((string?)row["sessionUpdate"] != "state_update")
                File.AppendAllLines(history, [row.ToJsonString()]);
            emit(row, null);
        }
        void Row(string json) => Send(JsonNode.Parse(json)!.AsObject());
        if (scenario is "permission" or "running" or "interactive")
        {
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"review","title":"Review sample report","kind":"read","status":"pending"}""");
            if (scenario != "running")
                Row("""{"sessionUpdate":"state_update","state":"requires_action","background":[]}""");
            var request = JsonNode.Parse("""
                {"jsonrpc":"2.0","id":"review-once","method":"session/request_permission","params":{
                  "title":"Review sample report?","description":"The example contains no real data.",
                  "subject":{"type":"tool_call","toolCall":{"toolCallId":"review","title":"Review sample report"}},
                  "options":[{"optionId":"yes","name":"Allow once","kind":"allow_once"},
                             {"optionId":"no","name":"Reject once","kind":"reject_once"}]}}
                """)!.AsObject();
            request["params"]!["sessionId"] = root;
            Console.WriteLine(request.ToJsonString());
            var reply = JsonNode.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException())!;
            File.WriteAllText(Path.Combine(directory, "decision.json"), reply.ToJsonString());
            if ((string?)reply["id"] != "review-once") throw new InvalidDataException(reply.ToJsonString());
            if (scenario != "running")
                Row("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
            var decision = (string?)reply["result"]?["outcome"]?["optionId"];
            Send(new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "review",
                ["status"] = decision == "yes" ? "completed" : "failed",
            });
        }
        if (scenario is "background" or "interactive")
        {
            Row("""{"sessionUpdate":"terminal_update","terminalId":"report-term","output":{"data":"c3RhcnQK"}}""");
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"report-tool","title":"Monitor sample output","kind":"execute","status":"in_progress","content":[{"type":"terminal","terminalId":"report-term"}]}""");
            Send(answer);
            Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"terminal","terminalId":"report-term"},{"type":"tool_call","toolCallId":"report-tool"}]}""");
            await pause("hold-work");
            Row("""{"sessionUpdate":"terminal_output_chunk","terminalId":"report-term","data":"ZmluaXNoCg=="}""");
            Row("""{"sessionUpdate":"terminal_update","terminalId":"report-term","exitStatus":{"exitCode":0}}""");
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"report-tool","status":"completed"}""");
            Row("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        }
        else
        {
            Send(answer);
            Row("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
        }
    }
}
