using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    sealed partial class Pilot
    {
        const string SteerId = "gorynych/steeringMessageId";
        string? Scenario => File.Exists(Path.Combine(home, "steering")) ?
            File.ReadAllText(Path.Combine(home, "steering")) : null;

        internal void AdvertiseSteering(JsonNode? initialize, JsonObject result)
        {
            if (Scenario is not { } scenario) return;
            var flags = new JsonObject { ["steering"] = new JsonObject { ["supported"] = true } };
            if (scenario != "unidentified" && (bool?)initialize?["capabilities"]?["_meta"]?[SteerId] == true)
                flags[SteerId] = true;
            result["_meta"] = flags;
        }

        // Test the receipt and actual insertion independently. The fake
        // records only input received in the selected native root.
        async Task SteerAsync(string root, JsonNode parameters, Action<JsonObject> reply,
            Action<JsonObject> message, Action<string, string?> state, Func<string, Task> pause)
        {
            var scenario = Scenario!;
            if (!awaiting.Remove(root) || scenario == "late")
            {
                if (scenario == "late") state("idle", "end_turn");
                reply(new JsonObject { ["outcome"] = "promptRequired", ["reason"] = "noRunningTurn" });
                return;
            }
            // The input has crossed the write gate. During compaction the
            // harness can delay both the receipt and the matching update.
            await pause("compacting");
            var id = scenario == "reused" ? "input-2" : Guid.NewGuid().ToString();
            var response = new JsonObject { ["outcome"] = "injected" };
            if (scenario != "no-id")
                response["_meta"] = new JsonObject { [SteerId] = scenario == "wrong-id" ? "input-1" : id };

            if (scenario == "conflicting-reply")
            {
                response["outcome"] = "promptRequired";
                response["reason"] = "noRunningTurn";
            }

            if (scenario is "ack-first" or "split" or "truncated")
            {
                reply(response);
                await pause("hold-echo");
            }
            if (scenario == "other-turn")
            {
                state("idle", "end_turn");
                state("running", null);
            }
            if (scenario != "dropped")
            {
                var chunk = scenario == "chunk";
                var text = (string)parameters["prompt"]![0]!["text"]!;
                void Part(string part) => message(new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = part },
                });
                if (scenario is "paged" or "resume-running")
                {
                    Part(text[..2]);
                    // Let two pages pass the original reader while its claim
                    // is still in flight. Its first chunk leaves the window.
                    for (int i = 0; i < 520; i++)
                        message(new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message", ["messageId"] = "middle-" + i,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "middle " + i }),
                        });
                    await pause("hold-last");
                    Part(text[2..]);
                }
                else if (scenario is "split" or "truncated" or "extra")
                {
                    Part(text[..2]);
                    if (scenario == "split") await pause("hold-last");
                    if (scenario != "truncated") Part(text[2..]);
                    if (scenario == "extra") Part("?");
                }
                else if (scenario == "wrong-text") Part("another letter");
                else
                    message(new JsonObject
                    {
                        ["sessionUpdate"] = chunk ? "user_message_chunk" : "user_message",
                        ["messageId"] = id,
                        // The native projection must never use these to settle a held bridge request.
                        ["_meta"] = new JsonObject
                        {
                            ["gorynych/promptId"] = "untrusted", ["gorynych/steered"] = true, [SteerId] = "untrusted",
                        },
                        ["content"] = chunk ? parameters["prompt"]![0]!.DeepClone() : parameters["prompt"]!.DeepClone(),
                    });
                // The correction is already visible. A service restart here
                // must leave this turn running on its original host.
                if (scenario == "ack-first") await pause("hold-steered-turn");
                message(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-" + id,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "received " + id }),
                });
            }
            state("idle", "end_turn");
            if (scenario is not ("ack-first" or "split" or "truncated"))
            {
                await pause("hold-steer-reply");
                reply(response);
            }
        }
    }
}
