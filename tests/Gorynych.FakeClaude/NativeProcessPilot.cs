using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    // One adapter process, several native roots. The fixture's source and
    // request log live outside the service directory. IDs intentionally
    // repeat across sessions, even when both users send the same text.
    sealed partial class Pilot(string home, string cwd)
    {
        Action? late;
        readonly HashSet<string> awaiting = new(StringComparer.Ordinal);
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

            async Task ObserveToolsAsync()
            {
                if (parameters["mcpServers"] is JsonArray { Count: 1 } servers &&
                    File.Exists(Path.Combine(home, "pair-observer")))
                {
                    // Only the synthetic adapter uses this local handoff.
                    // Never put a server declaration or token on disk.
                    var channel = Guid.ParseExact(File.ReadAllText(Path.Combine(home, "pair-observer")), "N");
                    await using var port = new System.IO.Pipes.NamedPipeClientStream(".", "pair-" + channel.ToString("N"),
                        System.IO.Pipes.PipeDirection.Out, System.IO.Pipes.PipeOptions.Asynchronous |
                        System.IO.Pipes.PipeOptions.CurrentUserOnly);
                    await port.ConnectAsync(10000);
                    await using var writer = new StreamWriter(port);
                    await writer.WriteLineAsync(new JsonObject
                    {
                        ["root"] = root, ["server"] = servers[0]!.DeepClone(),
                    }.ToJsonString());
                }
            }

            void State(string state, string? stop = null)
            {
                var update = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() };
                if (state == "running" && File.Exists(Path.Combine(home, "work-during-upgrade")))
                {
                    emit(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"build","title":"Build","kind":"execute","status":"in_progress"}""")!.AsObject(), root);
                    update["background"] = new JsonArray(new JsonObject { ["type"] = "tool_call", ["toolCallId"] = "build" });
                }
                if (stop == "end_turn" && File.Exists(Path.Combine(home, "work-during-upgrade")))
                {
                    var after = File.ReadAllText(Path.Combine(home, "work-during-upgrade"));
                    if (after == "active")
                        update["background"] = new JsonArray(new JsonObject { ["type"] = "tool_call", ["toolCallId"] = "build" });
                    else if (after == "unknown") update["background"] = null;
                    else emit(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"build","status":"completed"}""")!.AsObject(), root);
                }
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

            void NewChild(string at)
            {
                var path = Path.Combine(home, at);
                if (!File.Exists(path)) return;
                var child = File.ReadAllText(path);
                emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child }, root);
                emit(new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-1",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Live child" }) }, child);
                emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray() }, child);
            }

            switch ((string)frame["method"]!)
            {
                case "session/set_config_option" when selected is not null:
                    if (parameters["value"]?.ToString() == "refused") { Error(-32602); return; }
                    var key = (string)parameters["configId"]!;
                    var option = new JsonObject
                    {
                        ["configId"] = key, ["name"] = key, ["type"] = "select",
                        ["category"] = key == "mode" ? "mode" : "model",
                        ["currentValue"] = parameters["value"]!.DeepClone(),
                        ["options"] = new JsonArray(new JsonObject { ["value"] = parameters["value"]!.DeepClone(), ["name"] = "selected" }),
                    };
                    if ((string?)parameters["type"] == "boolean")
                    {
                        option["type"] = "boolean";
                        option.Remove("options");
                        option.Remove("category");
                    }
                    reply(new JsonObject { ["configOptions"] = new JsonArray(option) });
                    return;
                case "session/set_title" when selected is not null:
                    var title = ((string)parameters["title"]!).Trim();
                    selected["title"] = title;
                    File.WriteAllText(catalog, sessions.ToJsonString());
                    reply(new JsonObject { ["title"] = title });
                    return;
                case "session/list":
                    reply(new JsonObject { ["sessions"] = sessions.DeepClone() });
                    return;
                case "session/new":
                    var duplicate = Path.Combine(home, "repeat-id");
                    if (File.Exists(duplicate))
                    {
                        reply(new JsonObject { ["sessionId"] = File.ReadAllText(duplicate) });
                        return;
                    }
                    root = Guid.NewGuid().ToString();
                    await ObserveToolsAsync();
                    sessions.Add(new JsonObject { ["sessionId"] = root, ["cwd"] = (string?)parameters["cwd"] ?? cwd,
                        ["title"] = "New sample " + (sessions.Count + 1) });
                    File.WriteAllText(catalog, sessions.ToJsonString());
                    State("idle");
                    late?.Invoke();
                    late = null;
                    await pause("hold-new");
                    NewChild("before-child");
                    var created = new JsonObject { ["sessionId"] = root };
                    if (File.Exists(Path.Combine(home, "rich-input")))
                        created["availableCommands"] = JsonNode.Parse("""[{"name":"help","description":"Help"}]""");
                    reply(created);
                    NewChild("after-child");
                    return;
                case "session/resume" when selected is not null:
                    await ObserveToolsAsync();
                    if (parameters["mcpServers"] is JsonArray { Count: > 0 }) await pause("hold-peer");
                    var opening = Path.Combine(home, "peer-opening.jsonl");
                    if (File.Exists(opening))
                    {
                        // This capture includes its own marker and the live
                        // status updates before the original adapter reply.
                        foreach (var line in File.ReadLines(opening)) emit(JsonNode.Parse(line)!.AsObject(), root);
                        reply([]);
                        return;
                    }
                    var headers = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var row in Messages())
                    {
                        // Replay requires one explicit header even if the
                        // live user message opened implicitly with a chunk.
                        var kind = (string?)row["sessionUpdate"];
                        if (kind is "user_message" or "user_message_chunk" &&
                            headers.Add((string)row["messageId"]!) && kind == "user_message_chunk")
                            emit(new JsonObject { ["sessionUpdate"] = "user_message", ["content"] = new JsonArray(),
                                ["messageId"] = row["messageId"]!.DeepClone() }, root);
                        emit(row.DeepClone(), root);
                    }
                    var previous = Path.Combine(home, "past-child");
                    if (File.Exists(previous) && File.ReadAllLines(previous) is [var owner, var childState] && owner == root)
                    {
                        // A completed child used the same ID as the next
                        // user input in the parent. IDs are session-local.
                        var child = root + "-child";
                        emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child }, root);
                        emit(new JsonObject { ["sessionUpdate"] = "user_message", ["messageId"] = "input-2",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "earlier child input" }) }, child);
                        emit(new JsonObject { ["sessionUpdate"] = "replay_complete" }, child);
                        emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = childState,
                            ["background"] = new JsonArray() }, child);
                    }
                    var announced = Path.Combine(home, "announce-child");
                    if (File.Exists(announced))
                    {
                        var child = File.ReadAllText(announced);
                        emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child }, root);
                        emit(new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-1",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Child answer" }) }, child);
                        emit(new JsonObject { ["sessionUpdate"] = "replay_complete" }, child);
                    }
                    emit(new JsonObject { ["sessionUpdate"] = "replay_complete" }, root);
                    var background = Path.Combine(home, "peer-background");
                    if (File.Exists(background))
                    {
                        var stage = File.ReadAllText(background);
                        if ((stage == "opening") == (parameters["mcpServers"] is not JsonArray { Count: > 0 }))
                        {
                            if (stage == "overwritten") State("idle");
                            emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = null }, root);
                            reply([]);
                            if (stage == "late-idle") State("idle");
                            return;
                        }
                    }
                    var refresh = Path.Combine(home, "peer-refresh");
                    if (File.Exists(refresh) && parameters["mcpServers"] is JsonArray { Count: > 0 })
                    {
                        var result = File.ReadAllText(refresh);
                        // Codex can reset its projection while replacing the MCP set.
                        // The first idle alone does not establish a quiet background.
                        emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "unknown", ["background"] = null }, root);
                        emit(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = null }, root);
                        await pause("hold-peer-reset");
                        if (result != "complete")
                        {
                            reply([]);
                            if (result == "late") State("idle");
                            return;
                        }
                    }
                    if (Scenario == "resume-running" && !Messages().Any(r => (string?)r["messageId"] == "middle-0"))
                    {
                        awaiting.Add(root!);
                        State("running");
                    }
                    else State("idle");
                    if (File.Exists(Path.Combine(home, "rich-input")))
                    {
                        reply(JsonNode.Parse("""{"availableCommands":[{"name":"help","description":"Help"}]}""")!.AsObject());
                        return;
                    }
                    var replyMode = Path.Combine(home, "peer-mode");
                    if (File.Exists(replyMode) && File.ReadAllLines(replyMode) is [var who, var mode, var source] && who == root)
                    {
                        var configuration = new JsonObject
                        {
                            ["configOptions"] = new JsonArray(new JsonObject
                            {
                                ["type"] = "select", ["configId"] = "mode", ["category"] = "mode", ["name"] = "Mode",
                                ["currentValue"] = mode,
                                ["options"] = new JsonArray(new JsonObject { ["value"] = mode, ["name"] = "Elevated" }),
                            }),
                        };
                        if (source == "reply") { reply(configuration); return; }
                        configuration["sessionUpdate"] = "config_option_update";
                        emit(configuration, root);
                    }
                    reply([]);
                    return;
                case "session/prompt" when selected is not null:
                    var number = Messages().Count(row => (string?)row["sessionUpdate"] == "user_message") + 1;
                    var id = "input-" + number;
                    Message(new JsonObject { ["sessionUpdate"] = "user_message", ["messageId"] = id,
                        ["content"] = parameters["prompt"]!.DeepClone() });
                    State("running");
                    var childPath = Path.Combine(home, "announce-child");
                    if (File.Exists(childPath))
                    {
                        var knownChild = File.ReadAllText(childPath);
                        emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = knownChild }, root);
                        emit(new JsonObject { ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-" + number,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Child continues" }) },
                            knownChild);
                    }
                    JsonObject Answer() => new()
                    {
                        ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-" + number,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text",
                            ["text"] = (string)selected["title"]! + " reply " + number }),
                    };
                    if (File.Exists(Path.Combine(home, "plan-sample")))
                    {
                        Message(JsonNode.Parse("""{"sessionUpdate":"plan_update","plan":{"type":"items","planId":"p","entries":[]}}""")!.AsObject());
                        Message(JsonNode.Parse("""{"sessionUpdate":"plan_update","plan":{"type":"markdown","planId":"p","content":"# Plan"}}""")!.AsObject());
                        Message(JsonNode.Parse("""{"sessionUpdate":"plan_removed","planId":"p"}""")!.AsObject());
                        emit(JsonNode.Parse("""{"sessionUpdate":"prompt_suggestions_update","suggestions":[]}""")!.AsObject(), root);
                    }
                    if (File.Exists(Path.Combine(home, "usage-sample")))
                    {
                        emit(JsonNode.Parse("""{"sessionUpdate":"token_usage","usage":{"inputTokens":1234,"outputTokens":123,"totalTokens":1357}}""")!.AsObject(), root);
                        emit(JsonNode.Parse("""{"sessionUpdate":"usage_update","used":1357,"size":200000}""")!.AsObject(), root);
                    }
                    if (File.Exists(Path.Combine(home, "break-reader")))
                    {
                        reply(new JsonObject { ["messageId"] = id });
                        var until = DateTime.UtcNow.AddSeconds(25);
                        while (!File.Exists(Path.Combine(home, "break-now")) && DateTime.UtcNow < until)
                            await Task.Delay(20);
                        // Invalid live update, never included in the durable history.
                        emit(new JsonObject { ["sessionUpdate"] = "tool_call_update" }, root);
                        while (!File.Exists(Path.Combine(home, "finish-now")) && DateTime.UtcNow < until)
                            await Task.Delay(20);
                        Message(Answer());
                        State("idle", "end_turn");
                        return;
                    }
                    var waiting = Path.Combine(home, "await-cancel");
                    if (File.Exists(Path.Combine(home, "targeted")))
                    {
                        awaiting.Add(root!);
                        void Work(string? address)
                        {
                            emit(JsonNode.Parse("""{"sessionUpdate":"terminal_update","terminalId":"same","command":"echo","capabilities":{"cancel":{}}}""")!.AsObject(), address);
                            emit(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"same","title":"Build","status":"in_progress","capabilities":{"cancel":{}}}""")!.AsObject(), address);
                        }
                        Work(root);
                        if (File.Exists(Path.Combine(home, "target-child")))
                        {
                            emit(new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = root + "-child" }, root);
                            Work(root + "-child");
                        }
                        reply(new JsonObject { ["messageId"] = id });
                        return;
                    }
                    if (File.Exists(waiting) && File.ReadAllText(waiting) == root)
                    {
                        awaiting.Add(root!);
                        reply(new JsonObject { ["messageId"] = id });
                        return;
                    }
                    if (File.Exists(Path.Combine(home, "work.txt")))
                    {
                        reply(new JsonObject { ["messageId"] = id });
                        await WorkAsync(home, root!, Answer(), (row, _) =>
                        {
                            if ((string?)row["sessionUpdate"] == "state_update") emit(row, root);
                            else Message(row.AsObject());
                        }, pause);
                        return;
                    }
                    var form = Path.Combine(home, "form-on-prompt");
                    if (File.Exists(form))
                    {
                        var style = File.ReadAllText(form);
                        if (style != "blocking") Ask("async");
                        if (style is "blocking" or "mixed") Ask("blocking");
                        void Ask(string kind)
                        {
                            var args = new JsonObject
                            {
                                ["sessionId"] = root, ["mode"] = "form", ["message"] = kind,
                                ["requestedSchema"] = JsonNode.Parse("""{"type":"object","properties":{"answer":{"type":"string"}}}"""),
                            };
                            if (style == "tool") args["toolCallId"] = "active-tool";
                            if (style == "request") args["requestId"] = frame["id"]!.DeepClone();
                            if (kind == "async")
                                args["_meta"] = JsonNode.Parse("""{"codex":{"delivery":"async"}}""");
                            Console.WriteLine(new JsonObject
                            {
                                ["jsonrpc"] = "2.0", ["id"] = "form-" + kind, ["method"] = "elicitation/create", ["params"] = args,
                            }.ToJsonString());
                        }
                    }
                    void Finish()
                    {
                        reply(new JsonObject { ["messageId"] = id });
                        Message(Answer());
                        State("idle", "end_turn");
                    }
                    if (File.Exists(Path.Combine(home, "answer-during-new")) && !File.Exists(Path.Combine(home, "ack-held")))
                    {
                        late = Finish;
                        File.WriteAllText(Path.Combine(home, "ack-held"), "");
                    }
                    else Finish();
                    return;
                case "_session/steering" when selected is not null && Scenario is not null:
                    if (Scenario == "child-only")
                        await SteerAsync(root!, parameters, reply, row => emit(row, root + "-child"), State, pause);
                    else
                        await SteerAsync(root!, parameters, reply, Message, State, pause);
                    return;
                case "terminal/cancel":
                    emit(JsonNode.Parse("""{"sessionUpdate":"terminal_update","terminalId":"same","exitStatus":{"exitCode":1}}""")!.AsObject(), root);
                    reply(new JsonObject());
                    return;
                case "tool_call/cancel":
                    emit(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"same","status":"cancelled"}""")!.AsObject(), root);
                    reply(new JsonObject());
                    return;
                case "session/cancel":
                    if (awaiting.Remove(root!)) State("idle", "cancelled");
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
