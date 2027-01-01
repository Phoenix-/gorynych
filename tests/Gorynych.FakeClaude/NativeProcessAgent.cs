using System.Text;
using System.Text.Json.Nodes;

// An ACP v2 process on the far side of the real adapter host. All evidence is
// outside the service directory. Nothing here runs in the conductor process.
internal static partial class NativeProcessAgent
{
    internal static async Task<int> RunAsync(string directory, string[] args)
    {
        if (args is ["--version"]) { Console.WriteLine("0.0.1-test"); return 0; }
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_SECOND") is { Length: > 0 } second &&
            Path.GetFileName(Environment.CurrentDirectory) == "claude-acp") directory = second;
        var root = File.ReadAllText(Path.Combine(directory, "root.txt"));
        var cwd = Path.Combine(directory, "workspace");
        // On cold open a pair shares its editor workspace, without a live MCP peer.
        var pair = Path.Combine(directory, "pair.json");
        if (File.Exists(pair)) cwd = (string?)JsonNode.Parse(File.ReadAllText(pair))?["cwd"] ?? cwd;
        var history = Path.Combine(directory, "source.jsonl");
        var calls = Path.Combine(directory, "calls.jsonl");
        var recording = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_RECORDING");
        var discovery = File.Exists(Path.Combine(directory, "pages.jsonl")) ? new Discovery(directory, root, recording) : null;
        using var peers = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_PEERS_EXE") is { Length: > 0 } exe
            ? new PeerScript(directory, exe) : null;
        var pilot = File.Exists(Path.Combine(directory, "pilot.json")) ? new Pilot(directory, cwd) : null;
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        async Task Pause(string point)
        {
            if (!File.Exists(Path.Combine(directory, point))) return;
            File.WriteAllText(Path.Combine(directory, "paused"), point);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(point == "compacting" ? 300 : 60));
            while (!File.Exists(Path.Combine(directory, "release"))) await Task.Delay(20, timeout.Token);
        }
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var frame = JsonNode.Parse(line)!.AsObject();
            if ((string?)frame["method"] is not { } method)
            {
                if (frame["id"]?.ToString() is "form-async" or "form-blocking")
                {
                    var replies = Path.Combine(directory, "form-replies.jsonl");
                    File.AppendAllText(replies, line + "\n");
                    // File creation precedes closing the append handle on Windows.
                    File.WriteAllText(replies + ".ready", "");
                }
                continue;
            }
            var parameters = frame["params"];
            var target = root;
            if (method == "session/prompt" && discovery is not null &&
                File.Exists(Path.Combine(directory, "recorded-writers")) &&
                (string?)parameters?["sessionId"] == File.ReadAllText(Path.Combine(directory, "recorded-writers")))
                target = (string)parameters!["sessionId"]!;
            var logged = peers is not null && method == "session/new" ? null : parameters?.DeepClone();
            if (method is "session/resume" or "session/new" && logged?["mcpServers"] is JsonArray { Count: > 0 } tools)
                foreach (var server in tools.OfType<JsonObject>()) server.Remove("args");
            File.AppendAllText(calls, new JsonObject
            {
                ["pid"] = Environment.ProcessId, ["method"] = method, ["params"] = logged,
            }.ToJsonString() + "\n");
            if (frame["id"] is null && (pilot is null || method != "session/cancel")) continue;
            void Reply(JsonObject result) => Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["result"] = result,
            }.ToJsonString());
            void Emit(JsonNode update, string? address = null) => Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = address ?? target, ["update"] = update },
            }.ToJsonString());
            void StreamRows(string prefix)
            {
                var stream = Path.Combine(directory, "stream-rows");
                if (!File.Exists(stream)) return;
                var count = int.Parse(File.ReadAllText(stream));
                var text = new string('x', 1792);
                var progress = Path.Combine(directory, "stream-written");
                bool trace = prefix == "stream-line-" && File.Exists(progress);
                for (int i = 0; i < count; ++i)
                {
                    Emit(new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message", ["messageId"] = prefix + i,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    });
                    // Count only completed writes on the adapter's own stdout.
                    if (trace && (i + 1) % 128 == 0) File.AppendAllText(progress, ".");
                }
            }
            void State(string state, string? stop = null)
            {
                var row = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() };
                if (stop is not null) row["stopReason"] = stop;
                Emit(row);
            }
            if (pilot is not null && method != "initialize")
            {
                await pilot.HandleAsync(frame, Reply, Emit, Pause);
                continue;
            }
            switch (method)
            {
                case "initialize":
                    var welcome = JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""")!.AsObject();
                    if (File.Exists(Path.Combine(directory, "rich-input")))
                        welcome["capabilities"]!["session"]!["prompt"] = JsonNode.Parse("""{"image":{},"embeddedContext":{}}""");
                    pilot?.AdvertiseSteering(parameters, welcome);
                    if (File.Exists(Path.Combine(directory, "settings-enabled")))
                        welcome["capabilities"]!["session"]!["title"] = new JsonObject();
                    Reply(welcome);
                    break;
                case "session/list" when discovery is not null:
                    discovery.List(frame);
                    break;
                case "session/resume" when discovery is not null:
                    discovery.Resume(frame);
                    break;
                case "session/list":
                    Reply(new JsonObject
                    {
                        ["sessions"] = new JsonArray(new JsonObject { ["sessionId"] = "unselected", ["cwd"] = cwd },
                            new JsonObject { ["sessionId"] = root, ["cwd"] = cwd, ["title"] = "same question" }),
                        ["nextCursor"] = "unused",
                    });
                    break;
                case "session/new":
                    if (peers is not null)
                    {
                        await peers.StartAsync(parameters?["mcpServers"]);
                        Emit(JsonNode.Parse("""{"sessionUpdate":"available_commands_update","availableCommands":[]}""")!);
                    }
                    State("idle");
                    Reply(new JsonObject { ["sessionId"] = root });
                    if (File.Exists(Path.Combine(directory, "later-commands")))
                    {
                        await Pause("later-commands");
                        Emit(JsonNode.Parse("""{"sessionUpdate":"available_commands_update","availableCommands":[]}""")!);
                    }
                    break;
                case "session/resume" when ((string?)parameters?["sessionId"] == root):
                    if (!string.IsNullOrEmpty(recording))
                    {
                        foreach (var item in RecordedFrames(directory, recording, root))
                            if (item is null) Reply([]);
                            else Emit(item["update"]!.DeepClone(), (string)item["sessionId"]!);
                        break;
                    }
                    StreamRows("stream-line-");
                    foreach (var row in File.ReadLines(history)) Emit(JsonNode.Parse(row)!);
                    if (!File.Exists(Path.Combine(directory, "omit-marker"))) Emit(new JsonObject { ["sessionUpdate"] = "replay_complete" });
                    if (File.Exists(Path.Combine(directory, "advertise-input")))
                        Emit(JsonNode.Parse("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"full","fixture/other":"upstream"}}""")!);
                    State("idle");
                    Reply(File.Exists(Path.Combine(directory, "large-response"))
                        ? new JsonObject { ["_meta"] = new JsonObject { ["fixture/padding"] = new string('a', 512 << 10) } }
                        : []);
                    break;
                case "session/prompt" when ((string?)parameters?["sessionId"] == target):
                    var key = (string?)parameters!["idempotencyKey"];
                    if (key is not null && receipts.TryGetValue(key, out var retained))
                    {
                        Reply(new JsonObject { ["messageId"] = retained });
                        break;
                    }
                    var id = Guid.NewGuid().ToString("N");
                    if (key is not null) receipts[key] = id;
                    var input = new JsonObject
                    {
                        ["sessionUpdate"] = "user_message", ["messageId"] = id, ["content"] = parameters!["prompt"]!.DeepClone(),
                    };
                    var answer = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message", ["messageId"] = "answer-" + id,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "reply-" + id }),
                    };
                    File.AppendAllLines(history, [input.ToJsonString()]);
                    Emit(input);
                    State("running");
                    var early = peers is not null && File.Exists(Path.Combine(directory, "before-reply"))
                        ? peers.AnswerAsync((string)parameters["prompt"]![0]!["text"]!) : null;
                    await Pause("before-reply");
                    Reply(new JsonObject { ["messageId"] = id });
                    await Pause("after-reply");
                    if (peers is not null)
                        answer["content"]![0]!["text"] = await (early ?? peers.AnswerAsync((string)parameters["prompt"]![0]!["text"]!));
                    if (File.Exists(Path.Combine(directory, "work.txt")))
                    {
                        await WorkAsync(directory, root, answer, Emit, Pause);
                        break;
                    }
                    StreamRows("live-line-");
                    File.AppendAllLines(history, [answer.ToJsonString()]);
                    Emit(answer);
                    State("idle", "end_turn");
                    break;
                case "session/close":
                    Reply([]);
                    break;
                default:
                    Console.WriteLine(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32601, ["message"] = method },
                    }.ToJsonString());
                    break;
            }
        }
        return 0;
    }
}
