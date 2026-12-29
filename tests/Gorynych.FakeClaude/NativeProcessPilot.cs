using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    // One adapter process, several native roots. The fixture's source and
    // request log live outside the service directory. IDs intentionally
    // repeat across sessions, even when both users send the same text.
    sealed class Pilot(string home, string cwd)
    {
        readonly string catalog = Path.Combine(home, "pilot.json");
        readonly string history = Path.Combine(home, "pilot-events.jsonl");
        readonly JsonArray sessions = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "pilot.json")))!.AsArray();

        internal async Task HandleAsync(JsonObject frame, Action<JsonObject> reply, Action<JsonNode, string?> emit,
            Func<string, Task> pause)
        {
            var parameters = frame["params"]!;
            var root = (string?)parameters["sessionId"];
            var selected = sessions.FirstOrDefault(x => (string?)x!["sessionId"] == root);
            void Error(int code) => Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = "Invalid pilot request." },
            }.ToJsonString());

            void State(string state, string? stop = null)
            {
                var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() };
                if (stop is not null) update["stopReason"] = stop;
                emit(update, root);
            }

            IEnumerable<JsonNode> Messages() => File.ReadLines(history).Select(line => JsonNode.Parse(line)!)
                .Where(r => (string?)r["sessionId"] == root).Select(r => r["update"]!);

            void Message(JsonObject update)
            {
                File.AppendAllText(history, new JsonObject { ["sessionId"] = root, ["update"] = update.DeepClone() }.ToJsonString() + "\n");
                emit(update, root);
            }

            switch ((string)frame["method"]!)
            {
                case "session/list":
                    reply(new JsonObject { ["sessions"] = sessions.DeepClone() });
                    return;
                case "session/new":
                    root = Guid.NewGuid().ToString();
                    sessions.Add(new JsonObject { ["sessionId"] = root, ["cwd"] = (string?)parameters["cwd"] ?? cwd,
                        ["title"] = "New sample " + (sessions.Count + 1) });
                    File.WriteAllText(catalog, sessions.ToJsonString());
                    State("idle");
                    await pause("hold-new");
                    reply(new JsonObject { ["sessionId"] = root });
                    return;
                case "session/resume" when selected is not null:
                    foreach (var row in Messages()) emit(row.DeepClone(), root);
                    emit(new JsonObject { ["sessionUpdate"] = "replay_complete" }, root);
                    State("idle");
                    reply([]);
                    return;
                case "session/prompt" when selected is not null:
                    var number = Messages().Count(row => (string?)row["sessionUpdate"] == "user_message") + 1;
                    var id = "input-" + number;
                    Message(new JsonObject { ["sessionUpdate"] = "user_message", ["messageId"] = id,
                        ["content"] = parameters["prompt"]!.DeepClone() });
                    State("running");
                    reply(new JsonObject { ["messageId"] = id });
                    Message(new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-" + number,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text",
                            ["text"] = (string)selected["title"]! + " reply " + number }) });
                    State("idle", "end_turn");
                    return;
                case "session/close" when selected is not null:
                    reply([]);
                    return;
                default:
                    Error(-32002);
                    return;
            }
        }
    }
}
