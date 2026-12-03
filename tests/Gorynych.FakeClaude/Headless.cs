// The headless face of the fake: `claude -p --input-format stream-json --output-format stream-json`,
// shaped like Claude Code 2.1.302's stream (see research/claude-headless-spec.md). It answers
// `initialize` and the other control requests, replays every user message it takes, and runs a
// turn per prompt; a `set_model` that changes the model of a session with a conversation also
// replays its `<local-command-stdout>` record, in no turn. A message that arrives during a "slow"
// turn joins it. Prompts:
//   "write"     asks can_use_tool for Write;           "pick a color" asks AskUserQuestion;
//   "peers"     asks for list_agents and ask_agent;     "think"    streams a thought first;
//   "slow"      runs a Bash call that waits for an interrupt or 1.5 s ("hold": messages that arrive
//               meanwhile stay queued instead of joining);  "swallow" is taken in silence: no
//               replay, no turn, as a message Claude drops;
//   "on your own" is followed by a turn of Claude's own, as when a background task ends.
// An opinion request (its text names `message_id "…"`) is answered through the reply route the
// --mcp-config gives the gorynych server, as the peers server would. Files in the folder change
// the account: `signed-out` (no login, as `--bare` gives), `no-account`, `api-key` (initialize
// shows ANTHROPIC_API_KEY), `api-key-init` (only system/init shows it), `init-held` (no system/init,
// as while slow MCP servers start, until the file goes), `auth-token` (a token but
// no plan) and `bedrock` (another provider); `deaf` stops reading stdin after initialize;
// `no-bypass` starts in `default` whatever --permission-mode says, as a Claude whose settings turn
// bypassPermissions off; `force-bypass` starts in it whatever was asked; `no-leave` refuses to leave
// it; `models-small` offers only the default model. As Claude 2.1.302: a running process enters
// bypassPermissions only when it started in it or with --allow-dangerously-skip-permissions. Rules
// come from `permissions` of --settings and of the folder's .claude/settings.json, a rule naming a
// tool or its whole MCP server. Precedence as Claude's documentation gives it and as probed: a deny
// rule (the tool is not there at all), an ask rule (asks through can_use_tool), the mode
// (bypassPermissions lets the call run; plan asks for an MCP tool whatever the allow rules say),
// an allow rule, then auto's classifier lets the call run, and the other modes ask. Prompt
// `gorynych tools` calls ask_agent, archive_session and restore_session.
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

static partial class FakeHeadless
{
    static readonly SemaphoreSlim WriteGate = new(1, 1);
    static readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> Pending = new();
    static readonly Channel<JsonObject> Inbox = Channel.CreateUnbounded<JsonObject>();
    static TaskCompletionSource interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    static string mode = "default";
    static bool canBypass;
    static readonly Dictionary<string, List<string>> Rules = new() { ["allow"] = [], ["ask"] = [], ["deny"] = [] };
    static string model = "claude-fake-1";
    static int messages;
    static int tools;
    static int asks;
    static int taskIds;
    static JsonObject? peerConfig;

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var sessionId = Arg("--session-id") ?? Arg("--resume") ?? throw new ArgumentException("--session-id or --resume is required");
        var cwd = Environment.CurrentDirectory;
        var root = Path.Combine(Path.GetTempPath(), "gorynych-fake-claude");
        var folder = new string(Path.GetFullPath(cwd).TrimEnd('\\', '/').Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        var transcript = Path.Combine(root, "projects", folder, sessionId + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        transcriptPath = transcript;
        lastUuid = File.Exists(transcript)
            ? File.ReadAllLines(transcript).Select(l => { try { return (string?)JsonNode.Parse(l)?["uuid"]; } catch (System.Text.Json.JsonException) { return null; } }).LastOrDefault(u => u is not null)
            : null;
        File.WriteAllText(Path.Combine(root, sessionId + ".args.json"), new JsonArray(args.Select(a => (JsonNode)a).ToArray()).ToJsonString());
        var controls = Path.Combine(root, sessionId + ".controls.jsonl");
        mode = Arg("--permission-mode") ?? "default";
        if (mode == "bypassPermissions" && File.Exists(Path.Combine(cwd, "no-bypass"))) mode = "default";
        if (File.Exists(Path.Combine(cwd, "force-bypass"))) mode = "bypassPermissions";
        foreach (var settings in new[] { Arg("--settings"), Path.Combine(cwd, ".claude", "settings.json") })
            if (settings is not null && File.Exists(settings) && JsonNode.Parse(File.ReadAllText(settings))?["permissions"] is JsonObject permissions)
                foreach (var (kind, list) in Rules)
                    if (permissions[kind] is JsonArray rules) list.AddRange(rules.Select(r => (string?)r).OfType<string>());
        canBypass = mode == "bypassPermissions" || args.Contains("--allow-dangerously-skip-permissions") || args.Contains("--dangerously-skip-permissions");
        model = Arg("--model") ?? model;
        var mcpConfigPath = Arg("--mcp-config");
        peerConfig = mcpConfigPath is not null && File.Exists(mcpConfigPath) ? JsonNode.Parse(File.ReadAllText(mcpConfigPath))?["mcpServers"]?["gorynych"] as JsonObject : null;
        var replyUrl = ReplyUrl(mcpConfigPath);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        Console.OutputEncoding = new UTF8Encoding(false);
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var reading = Task.Run(async () =>
        {
            while (await stdin.ReadLineAsync() is { } line)
            {
                if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject m) continue;
                switch ((string?)m["type"])
                {
                    case "control_response":
                        if (m["response"] is JsonObject r && (string?)r["request_id"] is { } id && Pending.TryRemove(id, out var waiting)) waiting.TrySetResult(r);
                        break;
                    case "control_request":
                        File.AppendAllText(controls, m["request"]!.ToJsonString() + "\n");
                        await OnControlAsync(m, cwd, transcript, sessionId);
                        // A Claude that stops reading its input: writes to it block once the pipe is full.
                        if ((string?)m["request"]?["subtype"] == "initialize" && File.Exists(Path.Combine(cwd, "deaf")))
                            await Task.Delay(Timeout.Infinite);
                        break;
                    case "user":
                        File.AppendAllText(Path.Combine(root, sessionId + ".inputs.jsonl"), m.ToJsonString() + "\n");
                        await Inbox.Writer.WriteAsync(m);
                        break;
                }
            }
            Inbox.Writer.TryComplete();
        });

        // Fixture-only native background transition after a settled prompt.
        if (File.Exists(Path.Combine(cwd, "observation-background-probe")))
            _ = Task.Run(async () =>
            {
                while (!File.Exists(Path.Combine(cwd, "emit-observation-background")) && !reading.IsCompleted)
                    await Task.Delay(20);
                if (!reading.IsCompleted)
                    await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed",
                        ["session_id"] = sessionId, ["tasks"] = new JsonArray(new JsonObject {
                            ["task_id"] = "observation-background", ["task_type"] = "local_agent", ["description"] = "fixture" }) });
            });
        while (await Inbox.Reader.WaitToReadAsync())
        {
            while (File.Exists(Path.Combine(cwd, "hold-guard-dequeue")) && !File.Exists(Path.Combine(cwd, "release-guard-dequeue"))) await Task.Delay(20);
            if (!Inbox.Reader.TryRead(out var first)) continue;
            await TurnAsync(first, sessionId, http, replyUrl);
        }
        await reading;
        if (File.Exists(Path.Combine(cwd, "hold-exit-after-eof")))
        {
            File.WriteAllText(Path.Combine(cwd, "observed-input-eof"), "");
            while (!File.Exists(Path.Combine(cwd, "release-exit-after-eof"))) await Task.Delay(20);
        }
        return 0;
    }

    static async Task OnControlAsync(JsonObject m, string cwd, string transcript, string sessionId)
    {
        var id = (string?)m["request_id"] ?? "";
        var request = m["request"] as JsonObject ?? [];
        switch ((string?)request["subtype"])
        {
            case "initialize":
                if (File.Exists(Path.Combine(cwd, "initialize-error")))
                {
                    await WriteAsync(new JsonObject
                    {
                        ["type"] = "control_response",
                        ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "native initialize failed" },
                    });
                    break;
                }
                JsonNode? account = File.Exists(Path.Combine(cwd, "signed-out"))
                    ? new JsonObject { ["tokenSource"] = "none", ["apiProvider"] = "firstParty" }
                    : File.Exists(Path.Combine(cwd, "api-key"))
                        ? new JsonObject { ["tokenSource"] = "claude.ai", ["apiKeySource"] = "ANTHROPIC_API_KEY", ["apiProvider"] = "firstParty" }
                        : new JsonObject { ["email"] = "fake@example.com", ["subscriptionType"] = "Claude Max", ["apiProvider"] = "firstParty" };
                if (File.Exists(Path.Combine(cwd, "auth-token")))
                    account = new JsonObject { ["tokenSource"] = "ANTHROPIC_AUTH_TOKEN", ["apiProvider"] = "firstParty" };
                if (File.Exists(Path.Combine(cwd, "bedrock")))
                    account = new JsonObject { ["subscriptionType"] = "Claude Max", ["apiProvider"] = "bedrock" };
                if (File.Exists(Path.Combine(cwd, "no-account"))) account = null;
                if (File.Exists(Path.Combine(cwd, "no-provider"))) account = new JsonObject { ["email"] = "fake@example.com" };
                if (File.Exists(Path.Combine(cwd, "empty-account"))) account = new JsonObject();
                if (File.Exists(Path.Combine(cwd, "unknown-provider"))) account = new JsonObject { ["apiProvider"] = "future-provider" };
                await RespondAsync(id, new JsonObject
                {
                    ["commands"] = new JsonArray(),
                    ["agents"] = new JsonArray(),
                    ["models"] = File.Exists(Path.Combine(cwd, "models-small"))
                        ? JsonNode.Parse("""[{"value":"default","resolvedModel":"claude-fake-1","displayName":"Default (recommended)","supportedEffortLevels":["low","high"]}]""")
                        : JsonNode.Parse("""
                        [{"value":"default","resolvedModel":"claude-fake-1","displayName":"Default (recommended)","supportedEffortLevels":["low","high"],"supportsAutoMode":true},
                         {"value":"fast","resolvedModel":"claude-fake-2","displayName":"Fast","supportedEffortLevels":["low"]}]
                        """),
                    ["account"] = account,
                    ["current_permission_mode"] = mode,
                    ["claude_code_version"] = File.Exists(Path.Combine(cwd, "background-supported")) ? "2.1.203" : "fake",
                });
                break;
            case "set_model":
            {
                var value = (string?)request["model"] ?? "default";
                var next = value == "fast" ? "claude-fake-2" : "claude-fake-1";
                // As 2.1.302: a change in a session that has a conversation runs /model and replays its
                // output under a uuid of Claude's own, before the answer, with no turn and no result.
                if (next != model && lastUuid is not null) await CommandRecordAsync(sessionId, "model", value, $"Set model to `{value} ({next})`");
                model = next;
                await RespondAsync(id, []);
                break;
            }
            case "set_permission_mode":
                if ((mode == "bypassPermissions" && (string?)request["mode"] != "bypassPermissions" && File.Exists(Path.Combine(cwd, "no-leave")))
                    || ((string?)request["mode"] == "bypassPermissions" && !canBypass))
                {
                    await WriteAsync(new JsonObject
                    {
                        ["type"] = "control_response",
                        ["response"] = new JsonObject
                        {
                            ["subtype"] = "error", ["request_id"] = id,
                            ["error"] = "Cannot set permission mode to bypassPermissions because the session was not launched with --dangerously-skip-permissions",
                        },
                    });
                    break;
                }
                mode = (string?)request["mode"] ?? mode;
                await RespondAsync(id, new JsonObject { ["mode"] = mode });
                break;
            case "apply_flag_settings":
                await RespondAsync(id, []);
                break;
            case "rename_session":
                File.AppendAllText(transcript, new JsonObject { ["type"] = "custom-title", ["customTitle"] = (string?)request["title"], ["sessionId"] = sessionId }.ToJsonString() + "\n");
                await RespondAsync(id, []);
                break;
            case "interrupt":
            {
                // cancel_queued drops what waits in the queue and lists it.
                var cancelled = new JsonArray();
                var late = new List<JsonObject>();
                if ((bool?)request["cancel_queued"] == true)
                    while (Inbox.Reader.TryRead(out var queued))
                    {
                        cancelled.Add((JsonNode?)(string?)queued["uuid"]);
                        if (File.Exists(Path.Combine(cwd, "receipt-late-cancelled"))) late.Add(queued);
                    }
                if (contradictoryReplay is { } replayUuid) { cancelled.Add((JsonNode?)replayUuid); contradictoryReplay = null; }
                interrupted.TrySetResult();
                File.AppendAllText(Path.Combine(cwd, "receipt-interrupt-output.jsonl"), cancelled.ToJsonString() + "\n");
                if (File.Exists(Path.Combine(cwd, "receipt-malformed-interrupt")))
                    await RespondAsync(id, new JsonObject());
                else if (File.Exists(Path.Combine(cwd, "hold-contradiction-response")))
                {
                    _ = Task.Run(async () =>
                    {
                        while (!File.Exists(Path.Combine(cwd, "release-contradiction-response"))) await Task.Delay(20);
                        if (File.Exists(Path.Combine(cwd, "delayed-malformed-interrupt"))) await RespondAsync(id, new JsonObject());
                        else await RespondAsync(id, new JsonObject { ["still_queued"] = new JsonArray(), ["cancelled"] = cancelled });
                    });
                }
                else await RespondAsync(id, new JsonObject { ["still_queued"] = new JsonArray(), ["cancelled"] = cancelled });
                if (late.Count > 0)
                    _ = Task.Run(async () =>
                    {
                        while (!File.Exists(Path.Combine(cwd, "release-late-cancelled"))) await Task.Delay(20);
                        foreach (var message in late) await ReplayAsync(message, sessionId);
                        await ResultAsync(sessionId, "contradictory late result");
                        if (File.Exists(Path.Combine(cwd, "receipt-duplicate-events")))
                        {
                            while (!File.Exists(Path.Combine(cwd, "release-duplicate-events"))) await Task.Delay(20);
                            foreach (var message in late) await ReplayAsync(message, sessionId);
                            await WriteAsync(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution",
                                ["is_error"] = true, ["session_id"] = sessionId, ["errors"] = new JsonArray("duplicate later error") });
                            File.WriteAllText(Path.Combine(cwd, "duplicate-events-sent"), "");
                        }
                    });
                break;
            }
            default:
                await WriteAsync(new JsonObject
                {
                    ["type"] = "control_response",
                    ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "not in the fake" },
                });
                break;
        }
    }

    static async Task TurnAsync(JsonObject first, string sessionId, HttpClient http, string? replyUrl)
    {
        interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = Text(first);
        if (prompt.Contains("swallow", StringComparison.OrdinalIgnoreCase)) return;
        if (prompt.Contains("receipt-result-without-echo", StringComparison.Ordinal))
        {
            await ResultAsync(sessionId, "result without receipt echo");
            return;
        }
        if (prompt.Contains("receipt-exit-before-echo", StringComparison.Ordinal)) Environment.Exit(42);
        if (prompt.Contains("receipt-hold-before-echo", StringComparison.Ordinal))
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-report-echo"))) await Task.Delay(20);
        // Its MCP servers take long to start: no system/init while the folder has `init-held`.
        while (File.Exists(Path.Combine(Environment.CurrentDirectory, "init-held"))) await Task.Delay(20);
        var apiKey = File.Exists(Path.Combine(Environment.CurrentDirectory, "api-key-init")) ? "ANTHROPIC_API_KEY" : "none";
        await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["session_id"] = sessionId, ["model"] = model, ["permissionMode"] = mode, ["apiKeySource"] = apiKey });
        if (prompt.Contains("message-start-before-echo", StringComparison.Ordinal))
        {
            await StreamAsync(sessionId, new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() } });
            File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "early-frame-sent"), "");
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-early-echo"))) await Task.Delay(20);
        }
        await ReplayAsync(first, sessionId);
        if (prompt.Contains("peer-real-reply-probe", StringComparison.Ordinal) || prompt.Contains("peer-real-refusal-probe", StringComparison.Ordinal))
        {
            var refusal = prompt.Contains("peer-real-refusal-probe", StringComparison.Ordinal);
            var match = Regex.Match(prompt, "To answer, use reply_message with message_id \"([^\"]+)\"");
            var args = new JsonObject { ["message_id"] = match.Success ? match.Groups[1].Value : "request", ["text"] = refusal ? "" : "fixture reply" };
            var call = await ToolUseAsync(sessionId, "mcp__gorynych__reply_message", args);
            var result = await CallRealPeerAsync(args);
            if ((bool?)result["isError"] != refusal) throw new InvalidOperationException("Unexpected fixture MCP result");
            var text = (string?)result["content"]?[0]?["text"] ?? throw new InvalidOperationException("Missing fixture MCP text");
            if (refusal && !JsonNode.DeepEquals(JsonNode.Parse(text), result["structuredContent"]))
                throw new InvalidOperationException("MCP structured refusal and text differ");
            await ToolResultAsync(sessionId, call, text, refusal, null);
        }
        if (prompt.Contains("peer-native-receipt-probe", StringComparison.Ordinal))
        {
            // Synthetic native frames model the MCP result; no MCP request is made here.
            var sub = await ToolUseAsync(sessionId, "mcp__gorynych__reply_message", new JsonObject { ["message_id"] = "request" }, "child");
            await ToolResultAsync(sessionId, sub, "{\"messageId\":\"0123456789abcdef0123456789abcdef\",\"status\":\"accepted\"}", false, null, "child");
            await WriteAsync(new JsonObject { ["type"] = "assistant", ["session_id"] = sessionId, ["isReplay"] = true,
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject {
                    ["type"] = "tool_use", ["id"] = "replayed-call", ["name"] = "mcp__gorynych__reply_message",
                    ["input"] = new JsonObject { ["message_id"] = "request" } }) } });
            await ToolResultAsync(sessionId, "replayed-call", "{\"messageId\":\"0123456789abcdef0123456789abcdef\",\"status\":\"accepted\"}", false, null);
            var wrong = await ToolUseAsync(sessionId, "mcp__other__reply_message", new JsonObject { ["message_id"] = "request" });
            await ToolResultAsync(sessionId, wrong, "{\"messageId\":\"0123456789abcdef0123456789abcdef\",\"status\":\"accepted\"}", false, null);
            var firstReply = await ToolUseAsync(sessionId, "mcp__gorynych__reply_message", new JsonObject { ["message_id"] = "request" });
            var olderReply = await ToolUseAsync(sessionId, "mcp__gorynych__reply_message", new JsonObject { ["message_id"] = "older" });
            await WriteAsync(new JsonObject { ["type"] = "user", ["session_id"] = sessionId, ["parent_tool_use_id"] = null,
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = firstReply, ["content"] = "{\"messageId\":\"0123456789abcdef0123456789abcdef\",\"status\":\"accepted\"}" },
                    new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = olderReply, ["content"] = "{\"messageId\":\"fedcba9876543210fedcba9876543210\",\"status\":\"accepted\"}" }) } });
        }
        if (prompt.Contains("peer-native-malformed-probe", StringComparison.Ordinal))
        {
            var call = await ToolUseAsync(sessionId, "mcp__gorynych__reply_message", new JsonObject { ["message_id"] = "request" });
            await ToolResultAsync(sessionId, call, "{not-a-receipt}", false, null);
        }
        if (prompt.Contains("receipt-exit-after-echo", StringComparison.Ordinal)) Environment.Exit(42);
        if (prompt.Contains("receipt-hold-after-echo", StringComparison.Ordinal))
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-report-result"))) await Task.Delay(20);
        if ((prompt.StartsWith("Please review this assignment and explicitly record its outcome", StringComparison.Ordinal) ||
             prompt.StartsWith("Please record an explicit outcome or continuation.", StringComparison.Ordinal)) &&
            File.Exists(Path.Combine(Environment.CurrentDirectory, "hold-completion-result")))
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-completion-result"))) await Task.Delay(20);
        if (prompt.Contains("receipt-fail-after-echo", StringComparison.Ordinal))
        {
            await WriteAsync(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                ["session_id"] = sessionId, ["errors"] = new JsonArray("fake receipt failure") });
            return;
        }
        var backgroundProbe = prompt.Contains("background snapshot probe", StringComparison.OrdinalIgnoreCase);
        if (backgroundProbe)
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["session_id"] = sessionId,
                ["tasks"] = new JsonArray(new JsonObject { ["task_id"] = "fake-background", ["task_type"] = "local_agent", ["description"] = "fake work" }) });
        var failurePath = Path.Combine(Environment.CurrentDirectory, "auth-failure");
        if (File.Exists(failurePath))
        {
            var error = File.ReadAllText(failurePath);
            await WriteAsync(new JsonObject
            {
                ["type"] = "assistant", ["error"] = error, ["session_id"] = sessionId,
                ["message"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["role"] = "assistant", ["content"] = new JsonArray() },
            });
            await WriteAsync(new JsonObject
            {
                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                ["session_id"] = sessionId, ["errors"] = new JsonArray("configured credentials rejected: " + error),
            });
            return;
        }
        string answer;
        var aborted = false;
        var joined = new List<string>();
        if (prompt.Contains("native child withdrawal probe", StringComparison.Ordinal))
        {
            var parent = await ToolUseAsync(sessionId, "Agent", new JsonObject { ["prompt"] = "probe" });
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "task_started", ["task_type"] = "local_agent",
                ["task_id"] = "fake-child", ["tool_use_id"] = parent, ["run_id"] = "001" });
            await WriteAsync(new JsonObject { ["type"] = "assistant", ["agent_id"] = "fake-child", ["parent_tool_use_id"] = parent,
                ["message"] = new JsonObject { ["id"] = "fake-child-message", ["content"] = new JsonArray(new JsonObject {
                    ["type"] = "tool_use", ["id"] = "fake-child-tool", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "true" } }) } });
            await WriteAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = "fake-withdraw",
                ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["agent_id"] = "fake-child", ["tool_use_id"] = "fake-child-tool",
                    ["tool_name"] = "Bash", ["input"] = new JsonObject { ["command"] = "true" } } });
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "withdraw-now"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "control_cancel_request", ["request_id"] = "fake-withdraw" });
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "withdraw-done"))) await Task.Delay(20);
            answer = "withdrawn";
        }
        else if (prompt.Contains("write", StringComparison.OrdinalIgnoreCase))
        {
            var input = new JsonObject { ["file_path"] = Path.Combine(Environment.CurrentDirectory, "fake.txt"), ["content"] = "hi" };
            var toolUse = await ToolUseAsync(sessionId, "Write", input);
            var decision = await AskAsync("Write", input, toolUse);
            var allowed = (string?)decision["behavior"] == "allow";
            await ToolResultAsync(sessionId, toolUse, allowed ? "File created" : "denied", !allowed,
                allowed ? new JsonObject { ["type"] = "create", ["filePath"] = (string)input["file_path"]! } : null);
            answer = allowed ? "wrote it" : "not allowed";
        }
        else if (prompt.Contains("plan tasks", StringComparison.OrdinalIgnoreCase))
        {
            var id = await CreateTaskAsync(sessionId, "Plan the work", "Planning the work");
            await UpdateTaskAsync(sessionId, id, new JsonObject { ["taskId"] = id, ["status"] = "in_progress" },
                "Updated task #" + id + " status",
                new JsonObject
                {
                    ["success"] = true, ["taskId"] = id, ["updatedFields"] = new JsonArray("status"),
                    ["statusChange"] = new JsonObject { ["from"] = "pending", ["to"] = "in_progress" },
                });
            // The stream may carry aliases: Claude Code repairs them before execution, not in the stream.
            await UpdateTaskAsync(sessionId, id, new JsonObject { ["id"] = id, ["subject"] = "Plan the renamed work" },
                "Updated task #" + id + " subject",
                new JsonObject { ["success"] = true, ["taskId"] = id, ["updatedFields"] = new JsonArray("subject") });
            await UpdateTaskAsync(sessionId, id, new JsonObject { ["taskId"] = id, ["status"] = "completed" },
                "Updated task #" + id + " status",
                new JsonObject
                {
                    ["success"] = true, ["taskId"] = id, ["updatedFields"] = new JsonArray("status"),
                    ["statusChange"] = new JsonObject { ["from"] = "in_progress", ["to"] = "completed" },
                });
            answer = "planned it";
        }
        else if (prompt.Contains("plan todo clear", StringComparison.OrdinalIgnoreCase))
        {
            var call = await ToolUseAsync(sessionId, "TodoWrite", new JsonObject { ["todos"] = new JsonArray() });
            await ToolResultAsync(sessionId, call, "Todos have been modified successfully", false,
                new JsonObject { ["oldTodos"] = new JsonArray(), ["newTodos"] = new JsonArray() });
            answer = "todos cleared";
        }
        else if (prompt.Contains("plan todo", StringComparison.OrdinalIgnoreCase))
        {
            var todos = new JsonArray(
                new JsonObject { ["content"] = "First todo", ["status"] = "pending", ["activeForm"] = "Doing the first todo" },
                new JsonObject { ["content"] = "Second todo", ["status"] = "in_progress", ["activeForm"] = "Doing the second todo" });
            var call = await ToolUseAsync(sessionId, "TodoWrite", new JsonObject { ["todos"] = todos.DeepClone() });
            await ToolResultAsync(sessionId, call, "Todos have been modified successfully", false,
                new JsonObject { ["oldTodos"] = new JsonArray(), ["newTodos"] = todos.DeepClone() });
            answer = "todoed";
        }
        else if (prompt.Contains("plan task failure", StringComparison.OrdinalIgnoreCase))
        {
            var call = await ToolUseAsync(sessionId, "TaskCreate", new JsonObject { ["subject"] = "Never created" });
            await ToolResultAsync(sessionId, call, "The task was not created", true,
                new JsonObject { ["task"] = new JsonObject { ["id"] = "99", ["subject"] = "Never created" } });
            answer = "create failed";
        }
        else if (prompt.Contains("plan subagent", StringComparison.OrdinalIgnoreCase))
        {
            // A subagent's checklist must not become the parent's plan.
            var parentTool = "toolu_fake_parent";
            var subCall = await ToolUseAsync(sessionId, "TaskCreate", new JsonObject { ["subject"] = "Subagent task" }, parentTool);
            await ToolResultAsync(sessionId, subCall, "Task #1 created successfully: Subagent task", false,
                new JsonObject { ["task"] = new JsonObject { ["id"] = "1", ["subject"] = "Subagent task" } }, parentTool);
            var main = await CreateTaskAsync(sessionId, "Parent task", "Doing the parent task");
            answer = "subagent ignored " + main;
        }
        else if (prompt.Contains("pick a color", StringComparison.OrdinalIgnoreCase))
        {
            var input = JsonNode.Parse("""
                {"questions":[{"question":"Which color?","header":"Color","multiSelect":false,
                  "options":[{"label":"Red","description":"warm"},{"label":"Blue","description":"cold"}]}]}
                """)!.AsObject();
            var toolUse = await ToolUseAsync(sessionId, "AskUserQuestion", input);
            var decision = await AskAsync("AskUserQuestion", input, toolUse);
            var chosen = (string?)decision["updatedInput"]?["answers"]?["Which color?"];
            var allowed = (string?)decision["behavior"] == "allow" && chosen is not null;
            await ToolResultAsync(sessionId, toolUse, allowed ? $"answered {chosen}" : "no answer", !allowed, null);
            answer = allowed ? "you chose " + chosen : "no answer";
        }
        else if (prompt.Contains("gorynych tools", StringComparison.OrdinalIgnoreCase))
        {
            var verdicts = new List<string>();
            foreach (var (tool, input) in new[]
            {
                ("mcp__gorynych__ask_agent", new JsonObject { ["session_id"] = "other", ["question"] = "tabs?" }),
                ("mcp__gorynych__archive_session", new JsonObject { ["session_id"] = "other" }),
                ("mcp__gorynych__restore_session", new JsonObject { ["session_id"] = "other" }),
            })
            {
                var toolUse = await ToolUseAsync(sessionId, tool, input);
                var decision = await AskAsync(tool, input, toolUse);
                verdicts.Add($"{tool.Split("__")[2]}:{(string?)decision["behavior"]}");
                await ToolResultAsync(sessionId, toolUse, "ok", false, null);
            }
            answer = string.Join(" ", verdicts);
        }
        else if (prompt.Contains("peers", StringComparison.OrdinalIgnoreCase))
        {
            var verdicts = new List<string>();
            foreach (var (tool, input) in new[]
            {
                ("mcp__gorynych__list_agents", new JsonObject()),
                ("mcp__gorynych__ask_agent", new JsonObject { ["session_id"] = "other", ["question"] = "tabs?" }),
            })
            {
                var toolUse = await ToolUseAsync(sessionId, tool, input);
                var decision = await AskAsync(tool, input, toolUse);
                verdicts.Add($"{tool.Split("__")[2]}:{(string?)decision["behavior"]}");
                await ToolResultAsync(sessionId, toolUse, "ok", false, null);
            }
            answer = string.Join(" ", verdicts);
        }
        else if (prompt.Contains("slow", StringComparison.OrdinalIgnoreCase))
        {
            var toolUse = await ToolUseAsync(sessionId, "Bash", new JsonObject { ["command"] = "sleep 1" });
            // Waits for an interrupt or a while; a message that arrives meanwhile joins this turn.
            var wait = prompt.Contains("hold-until-interrupt", StringComparison.OrdinalIgnoreCase)
                ? Task.Delay(Timeout.Infinite) : Task.Delay(1500);
            while (true)
            {
                var hold = prompt.Contains("hold", StringComparison.OrdinalIgnoreCase);
                var done = hold
                    ? await Task.WhenAny(interrupted.Task, wait)
                    : await Task.WhenAny(interrupted.Task, wait, Inbox.Reader.WaitToReadAsync().AsTask());
                if (done == interrupted.Task) { aborted = true; break; }
                if (done == wait) break;
                while (Inbox.Reader.TryRead(out var more))
                {
                    await ReplayAsync(more, sessionId);
                    joined.Add(Text(more));
                }
            }
            if (!aborted) await ToolResultAsync(sessionId, toolUse, "", false, new JsonObject { ["stdout"] = "slept", ["stderr"] = "" });
            answer = "slept" + string.Concat(joined.Select(j => " / also: " + j));
        }
        else answer = "echo: " + prompt;

        if (aborted && prompt.Contains("receipt-success-after-interrupt", StringComparison.Ordinal))
        {
            await ResultAsync(sessionId, "success after interrupt");
            return;
        }
        if (aborted)
        {
            await WriteAsync(new JsonObject
            {
                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true, ["session_id"] = sessionId,
                ["stop_reason"] = "tool_use", ["terminal_reason"] = "aborted_tools", ["errors"] = new JsonArray("[ede_diagnostic] aborted"),
            });
            return;
        }
        await AnswerAsync(sessionId, answer, prompt.Contains("think", StringComparison.OrdinalIgnoreCase));
        if (prompt.Contains("observation-state-before-result", StringComparison.Ordinal))
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["uuid"] = Guid.NewGuid().ToString(), ["session_id"] = sessionId });
        if (prompt.Contains("observation-command-before-result", StringComparison.Ordinal))
            await WriteAsync(new JsonObject { ["type"] = "command_lifecycle", ["state"] = "completed", ["command_uuid"] = (string?)first["uuid"], ["session_id"] = sessionId });
        await ResultAsync(sessionId, answer);
        if (prompt.Contains("observation-command-after-result", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-command"))) await Task.Delay(20);
            var command = new JsonObject { ["type"] = "command_lifecycle", ["state"] = "completed", ["command_uuid"] = (string?)first["uuid"], ["session_id"] = sessionId };
            if (prompt.Contains("foreign-uuid", StringComparison.Ordinal)) command["command_uuid"] = Guid.NewGuid().ToString();
            if (prompt.Contains("foreign-session", StringComparison.Ordinal)) command["session_id"] = Guid.NewGuid().ToString();
            if (prompt.Contains("missing-uuid", StringComparison.Ordinal)) command.Remove("command_uuid");
            if (prompt.Contains("malformed-session", StringComparison.Ordinal)) command["session_id"] = 123;
            if (prompt.Contains("absent-session", StringComparison.Ordinal)) command.Remove("session_id");
            foreach (var state in new[] { "queued", "started", "cancelled", "discarded", "refused", "unrecognized" })
                if (prompt.Contains("state-" + state, StringComparison.Ordinal)) command["state"] = state;
            await WriteAsync(command);
        }
        if (prompt.Contains("observation-unknown-after-result", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-unknown"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "future_protocol_event", ["payload"] = "private-test-payload", ["session_id"] = sessionId });
        }
        if (prompt.Contains("observation-rate-after-result", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-rate"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "rate_limit_event", ["rate_limit_info"] = new JsonObject { ["status"] = "allowed" }, ["uuid"] = Guid.NewGuid().ToString(), ["session_id"] = sessionId });
        }
        if (prompt.Contains("observation-state-after-result", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-state"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["uuid"] = Guid.NewGuid().ToString(), ["session_id"] = sessionId });
        }
        if (prompt.Contains("observation-benign-after-result", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-benign"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "status", ["session_id"] = sessionId });
        }
        if (prompt.Contains("observation-exit-held", StringComparison.Ordinal))
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-observation-exit"))) await Task.Delay(20);
            Environment.Exit(43);
        }
        if (prompt.Contains("observation-result-then-exit", StringComparison.Ordinal)) Environment.Exit(43);
        if (backgroundProbe)
        {
            while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-background"))) await Task.Delay(20);
            await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["session_id"] = sessionId, ["tasks"] = new JsonArray() });
        }
        foreach (var asked in new[] { prompt }.Concat(joined))
            if (OpinionId().Match(asked) is { Success: true } opinion && replyUrl is not null)
                await http.PostAsync(replyUrl + "/reply", new StringContent(
                    new JsonObject { ["message_id"] = opinion.Groups[1].Value, ["text"] = "fake opinion" }.ToJsonString(), Encoding.UTF8, "application/json"));
        if (prompt.Contains("on your own", StringComparison.OrdinalIgnoreCase))
        {
            if (prompt.Contains("delayed self task", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                await WriteAsync(new JsonObject { ["type"] = "user", ["session_id"] = sessionId,
                    ["uuid"] = Guid.NewGuid().ToString(), ["message"] = new JsonObject { ["role"] = "user",
                        ["content"] = "<task-notification>background task completed</task-notification>" } });
                File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "self-task-input-sent"), "");
                while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-self-output")) && !interrupted.Task.IsCompleted) await Task.Delay(20);
                if (interrupted.Task.IsCompleted)
                {
                    if (prompt.Contains("native-auth-after-interrupt", StringComparison.Ordinal))
                    {
                        await WriteAsync(new JsonObject { ["type"] = "assistant", ["error"] = "authentication_failed", ["session_id"] = sessionId,
                            ["message"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["role"] = "assistant", ["content"] = new JsonArray() } });
                        await WriteAsync(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                            ["session_id"] = sessionId, ["errors"] = new JsonArray("authentication failed") });
                        return;
                    }
                    if (prompt.Contains("native-success-after-interrupt", StringComparison.Ordinal))
                    {
                        await ResultAsync(sessionId, "finished despite interrupt");
                        return;
                    }
                    await WriteAsync(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                        ["session_id"] = sessionId, ["terminal_reason"] = "aborted_tools", ["errors"] = new JsonArray("interrupted") });
                    return;
                }
            }
            if (prompt.Contains("early-message-start-probe", StringComparison.Ordinal))
                await StreamAsync(sessionId, new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() } });
            else
                await WriteAsync(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["session_id"] = sessionId, ["model"] = model, ["permissionMode"] = mode });
            if (prompt.Contains("early-init-probe", StringComparison.Ordinal) || prompt.Contains("early-message-start-probe", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "early-frame-sent"), "");
                while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "release-self-output"))) await Task.Delay(20);
            }
            await AnswerAsync(sessionId, "background done", false);
            await ResultAsync(sessionId, "background done");
        }
    }

    /// <summary>
    /// What Claude 2.1.302 leaves for a slash command it runs on a control request: in the transcript a
    /// caveat (<c>isMeta</c>) and the command's echo, then its output, which alone is also replayed.
    /// </summary>
    static async Task CommandRecordAsync(string sessionId, string command, string args, string output)
    {
        await WriteGate.WaitAsync();
        try
        {
            Transcribe(new JsonObject
            {
                ["type"] = "user", ["session_id"] = sessionId, ["isMeta"] = true,
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = "<local-command-caveat>The command below was run directly in Claude Code.</local-command-caveat>" },
            });
            Transcribe(new JsonObject
            {
                ["type"] = "user", ["session_id"] = sessionId,
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = $"<command-name>/{command}</command-name>\n            <command-message>{command}</command-message>\n            <command-args>{args}</command-args>",
                },
            });
        }
        finally { WriteGate.Release(); }
        await WriteAsync(new JsonObject
        {
            ["type"] = "user", ["session_id"] = sessionId, ["parent_tool_use_id"] = null, ["uuid"] = Guid.NewGuid().ToString(),
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = $"<local-command-stdout>{output}</local-command-stdout>" },
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"), ["isReplay"] = true,
        });
    }

    static string? contradictoryReplay;
    static Task ReplayAsync(JsonObject user, string sessionId)
    {
        if (Text(user).Contains("joined contradictory report", StringComparison.Ordinal)) contradictoryReplay = (string?)user["uuid"];
        var replay = (JsonObject)user.DeepClone();
        replay["isReplay"] = true;
        replay["session_id"] = sessionId;
        return WriteAsync(replay);
    }

    // Fixture-only MCP client: start the session's configured, token-bound peers server and
    // relay its actual tools/call result. Never print the command, arguments or token.
    static async Task<JsonObject> CallRealPeerAsync(JsonObject arguments)
    {
        var config = peerConfig ?? throw new InvalidOperationException("Fixture peer server is unavailable");
        var command = (string?)config["command"] ?? throw new InvalidOperationException("Missing fixture peer command");
        var start = new System.Diagnostics.ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in config["args"]?.AsArray() ?? []) start.ArgumentList.Add((string)arg!);
        if (config["env"] is JsonObject env) foreach (var pair in env) start.Environment[pair.Key] = (string?)pair.Value;
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Fixture peers failed to start");
        var stderr = process.StandardError.ReadToEndAsync();
        async Task<JsonObject> Request(int id, string method, JsonObject parameters)
        {
            await process.StandardInput.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
            await process.StandardInput.FlushAsync();
            while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) is { } line)
                if (JsonNode.Parse(line) is JsonObject response && (int?)response["id"] == id) return response;
            throw new IOException("Fixture peer server closed before response");
        }
        try
        {
            var init = await Request(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() });
            if (init["error"] is not null) throw new InvalidOperationException("Fixture MCP initialize failed");
            var call = await Request(2, "tools/call", new JsonObject { ["name"] = "reply_message", ["arguments"] = arguments.DeepClone() });
            if (call["error"] is not null || call["result"] is not JsonObject result)
                throw new InvalidOperationException("Fixture MCP reply returned no tool result");
            return result;
        }
        finally
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await stderr;
        }
    }

    static async Task<string> ToolUseAsync(string sessionId, string tool, JsonObject input, string? parentToolUseId = null)
    {
        var id = $"toolu_fake{++tools}";
        await WriteAsync(new JsonObject
        {
            ["type"] = "assistant", ["session_id"] = sessionId, ["parent_tool_use_id"] = parentToolUseId,
            ["message"] = new JsonObject
            {
                ["id"] = $"msg_fake{++messages}", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = tool, ["input"] = input.DeepClone() }),
            },
        });
        return id;
    }

    /// <summary>A TaskCreate call with the result shape Claude Code 2.1.302 writes: the ID is in the result, not the input.</summary>
    static async Task<string> CreateTaskAsync(string sessionId, string subject, string activeForm)
    {
        var taskId = (++taskIds).ToString();
        var call = await ToolUseAsync(sessionId, "TaskCreate",
            new JsonObject { ["subject"] = subject, ["description"] = subject, ["activeForm"] = activeForm });
        await ToolResultAsync(sessionId, call, $"Task #{taskId} created successfully: {subject}", false,
            new JsonObject { ["task"] = new JsonObject { ["id"] = taskId, ["subject"] = subject } });
        return taskId;
    }

    static async Task UpdateTaskAsync(string sessionId, string taskId, JsonObject input, string text, JsonObject output)
    {
        var call = await ToolUseAsync(sessionId, "TaskUpdate", input);
        await ToolResultAsync(sessionId, call, text, false, output);
    }

    static async Task<JsonObject> AskAsync(string tool, JsonObject input, string toolUseId)
    {
        bool Ruled(string kind) => Rules[kind].Any(r => r == tool || tool.StartsWith(r + "__", StringComparison.Ordinal));
        var allowed = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input.DeepClone() };
        // Claude leaves a denied tool out of its list; here the call is refused instead.
        if (Ruled("deny")) return new JsonObject { ["behavior"] = "deny", ["message"] = "No such tool available: " + tool };
        var asksAnyway = Ruled("ask") || tool == "AskUserQuestion" || (mode == "plan" && tool.StartsWith("mcp__", StringComparison.Ordinal));
        if (!asksAnyway && (mode == "bypassPermissions" || Ruled("allow") || mode == "auto")) return allowed;
        var id = $"ask-{++asks}";
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = waiting;
        await WriteAsync(new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = id,
            ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["tool_name"] = tool, ["input"] = input.DeepClone(), ["tool_use_id"] = toolUseId },
        });
        var response = await waiting.Task;
        return response["response"] as JsonObject ?? [];
    }

    static Task ToolResultAsync(string sessionId, string toolUseId, string text, bool error, JsonObject? structured,
        string? parentToolUseId = null)
    {
        var message = new JsonObject
        {
            ["type"] = "user", ["session_id"] = sessionId, ["parent_tool_use_id"] = parentToolUseId,
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = toolUseId, ["content"] = text, ["is_error"] = error }),
            },
        };
        if (structured is not null) message["tool_use_result"] = structured;
        return WriteAsync(message);
    }

    static async Task AnswerAsync(string sessionId, string answer, bool think)
    {
        var id = $"msg_fake{++messages}";
        await StreamAsync(sessionId, new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = id } });
        if (think)
            await StreamAsync(sessionId, new JsonObject
            {
                ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "thinking_delta", ["thinking"] = "hmm" },
            });
        var half = answer.Length / 2;
        foreach (var piece in new[] { answer[..half], answer[half..] })
            await StreamAsync(sessionId, new JsonObject
            {
                ["type"] = "content_block_delta", ["index"] = 1, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece },
            });
        await StreamAsync(sessionId, new JsonObject { ["type"] = "message_stop" });
        await WriteAsync(new JsonObject
        {
            ["type"] = "assistant", ["session_id"] = sessionId, ["parent_tool_use_id"] = null,
            ["message"] = new JsonObject { ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer }) },
        });
    }

    static Task StreamAsync(string sessionId, JsonObject e) =>
        WriteAsync(new JsonObject { ["type"] = "stream_event", ["session_id"] = sessionId, ["parent_tool_use_id"] = null, ["event"] = e });

    static Task ResultAsync(string sessionId, string answer) => WriteAsync(new JsonObject
    {
        ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["session_id"] = sessionId,
        ["result"] = answer, ["stop_reason"] = "end_turn", ["terminal_reason"] = "completed",
    });

    static Task RespondAsync(string id, JsonObject response) => WriteAsync(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = response },
    });

    static string? transcriptPath;
    static string? lastUuid;

    static async Task WriteAsync(JsonObject m)
    {
        await WriteGate.WaitAsync();
        try
        {
            Transcribe(m);
            await Console.Out.WriteAsync(m.ToJsonString() + "\n");
            await Console.Out.FlushAsync();
        }
        finally { WriteGate.Release(); }
    }

    /// <summary>Keeps a user or assistant message in the transcript, as Claude does: chained by parentUuid, before it is streamed.</summary>
    static void Transcribe(JsonObject m)
    {
        if (transcriptPath is null || (string?)m["type"] is not ("user" or "assistant") || (string?)m["parent_tool_use_id"] is { Length: > 0 }) return;
        var uuid = (string?)m["uuid"] ?? Guid.NewGuid().ToString();
        var entry = new JsonObject
        {
            ["type"] = (string?)m["type"], ["uuid"] = uuid, ["parentUuid"] = lastUuid, ["isSidechain"] = false,
            ["sessionId"] = (string?)m["session_id"], ["message"] = m["message"]?.DeepClone(),
        };
        if (m["tool_use_result"] is { } result) entry["toolUseResult"] = result.DeepClone();
        if ((bool?)m["isMeta"] == true) entry["isMeta"] = true;
        File.AppendAllText(transcriptPath, entry.ToJsonString() + "\n");
        lastUuid = uuid;
    }

    static string Text(JsonObject user) => user["message"]?["content"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray blocks => string.Join("\n", blocks.OfType<JsonObject>().Select(b => (string?)b["type"] == "image" ? "[image]" : (string?)b["text"] ?? "")),
        _ => "",
    };

    static string? ReplyUrl(string? mcpConfig)
    {
        if (mcpConfig is null || !File.Exists(mcpConfig)) return null;
        var args = JsonNode.Parse(File.ReadAllText(mcpConfig))?["mcpServers"]?["gorynych"]?["args"] as JsonArray;
        var list = args?.Select(a => (string?)a).ToList() ?? [];
        var i = list.IndexOf("--reply-url");
        return i >= 0 && i + 1 < list.Count ? list[i + 1] : null;
    }

    [GeneratedRegex("message_id \"([^\"]+)\"")]
    private static partial Regex OpinionId();
}
