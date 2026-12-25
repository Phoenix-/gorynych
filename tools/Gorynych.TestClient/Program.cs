using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

// A console ACP client for the Gorynych service, for manual and scripted checks.
//
//   gorynych-test [--pipe <name>] [--service <exe>] [--acp-v2] [--approve ask|allow|deny] <command>
//     status | list | shutdown
//     new --agent <claude|kimi> --cwd <dir> [--wait-title <s>] <prompt…>
//     prompt <sessionId> [--idempotency-key <key>] [--insert-only] <prompt…>
//     --acp-v2 pending <sessionId> | steer <sessionId> <text> | dismiss <sessionId> <pendingId>
//     config <sessionId> [<configId> id|boolean <value>]
//     load <sessionId> [--follow]          replay the history, then optionally keep watching
Console.OutputEncoding = System.Text.Encoding.UTF8;
const string pendingKey = "gorynych/pendingSteering";
var options = Options.Parse(args);
bool pendingCommand = options.Command is "pending" or "steer" or "dismiss";
if (pendingCommand && (!options.AcpV2 || !options.HasPositional(0) ||
    options.Command != "pending" && !options.HasPositional(1) ||
    options.Command == "dismiss" && options.HasPositional(2)))
{
    Console.Error.WriteLine("Use --acp-v2 pending SESSION, steer SESSION TEXT, or dismiss SESSION ID.");
    return 2;
}
if (options.Command is null)
{
    Console.Error.WriteLine("usage: gorynych-test [--pipe name] [--acp-v2] [--approve ask|allow|deny] status|list|new|prompt|pending|steer|dismiss|config|load|close|delete|shutdown …");
    return 2;
}

await using var client = await Client.ConnectAsync(options);
var printer = new FeedPrinter();
client.Rpc.NotificationHandler = (method, p) =>
{
    if (method == AcpMethods.Client.SessionUpdate) printer.Print(p);
    return Task.CompletedTask;
};
client.Rpc.RequestHandler = (req, ct) => req.Method switch
{
    AcpMethods.Client.SessionRequestPermission => Approvals.AnswerAsync(req, options.Approve, printer),
    AcpMethods.Client.ElicitationCreate => Approvals.FillAsync(req, options.Approve, printer),
    _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, $"test client does not handle {req.Method}"),
};
client.Rpc.Start();

var offer = AcpJson.ToNode(new InitializeRequest
{
    ProtocolVersion = (ushort)(options.AcpV2 ? Gorynych.Acp.V2.AcpMethods.ProtocolVersion : AcpMethods.ProtocolVersion),
    ClientCapabilities = new ClientCapabilities
    {
        Fs = new FileSystemCapabilities { ReadTextFile = false, WriteTextFile = false },
        Terminal = false,
        Subagents = new SubagentCapabilities(),
        Elicitation = new ElicitationCapabilities { Form = new ElicitationFormCapabilities() },
    },
    ClientInfo = new Implementation { Name = "gorynych-test", Version = "0.1.0" },
})!.AsObject();
if (options.AcpV2)
{
    offer["info"] = offer["clientInfo"]?.DeepClone();
    if (options.Agent is { } scope) offer["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = scope };
    offer["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } };
}
if (pendingCommand)
    offer["capabilities"]!["_meta"] = new JsonObject { [pendingKey] = true };
var init = await client.Rpc.SendRequestAsync(AcpMethods.Agent.Initialize, offer);
var v2 = (int?)init?["protocolVersion"] == Gorynych.Acp.V2.AcpMethods.ProtocolVersion;
var info = init?[v2 ? "info" : "agentInfo"];
Info($"connected to {(string?)info?["name"]} {(string?)info?["version"]} via ACP v{(int?)init?["protocolVersion"]}, " +
    $"service {(string?)init?["_meta"]?[GorynychProtocol.MetaServiceId]}");

try
{
    if (pendingCommand)
    {
        if (!v2 || (bool?)init?["capabilities"]?["_meta"]?[pendingKey] != true)
        {
            Console.Error.WriteLine("Pending steering is unavailable on this service.");
            return 1;
        }
        var session = options.Positional(0);
        await client.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = session });
        var snapshot = await client.Rpc.SendRequestAsync("_gorynych/pendingSteering", new JsonObject { ["sessionId"] = session });
        if (options.Command == "steer")
        {
            var id = Guid.NewGuid().ToString("N");
            Console.WriteLine($"Submitting {id}");
            var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, new JsonObject
            {
                ["sessionId"] = session,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = options.TextAfter(1) }),
                ["_meta"] = new JsonObject
                {
                    ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
                    [pendingKey] = new JsonObject { ["id"] = id, ["incarnation"] = snapshot!["incarnation"]!.DeepClone() }
                }
            });
            Console.WriteLine((string?)result?["outcome"]);
            return (string?)result?["outcome"] == "injected" ? 0 : 1;
        }
        var items = snapshot!["items"]!.AsArray();
        static string Preview(JsonNode item) => string.Join(" ", item["prompt"]!.AsArray()
            .Select(block => block!["text"]!.ToJsonString()));
        if (options.Command == "pending")
        {
            if (items.Count == 0) Console.WriteLine("No pending steering.");
            foreach (var item in items)
                Console.WriteLine($"{item!["id"]!.ToJsonString()}  {item["state"]}  {Preview(item)}");
            return 0;
        }
        var selected = items.SingleOrDefault(i => (string?)i?["id"] == options.Positional(1));
        if ((string?)selected?["confirmation"] is not { } token)
        {
            Console.Error.WriteLine("No matching unresolved entry available for dismissal.");
            return 1;
        }
        if (!await Approvals.ConfirmDismissalAsync(Preview(selected!)))
        {
            Console.WriteLine("Unchanged.");
            return 0;
        }
        await client.Rpc.SendRequestAsync("_gorynych/dismissSteering", new JsonObject
        {
            ["sessionId"] = session, ["id"] = options.Positional(1), ["confirmation"] = token, ["confirmed"] = true
        });
        Console.WriteLine("Removed from pending.");
        return 0;
    }
    return await RunAsync(client, options, printer, v2);
}
catch (JsonRpcException e)
{
    printer.EndLine();
    Console.Error.WriteLine($"· error {e.Code}: {e.Message}");
    return 1;
}

static async Task<int> RunAsync(Client client, Options options, FeedPrinter printer, bool v2)
{
switch (options.Command)
{
    case "status":
        Console.WriteLine((await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject()))?.ToJsonString(new() { WriteIndented = true }));
        return 0;
    case "shutdown":
        await client.Rpc.SendRequestAsync(GorynychProtocol.MethodShutdown, new JsonObject());
        Info("service asked to exit");
        return 0;
    case "list":
    {
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest { Cwd = options.Cwd });
        foreach (var s in list.Sessions)
            Console.WriteLine($"{s.UpdatedAt,-34} {(string?)s.Meta?[GorynychProtocol.MetaAgent],-7} {s.SessionId}  {s.Title}  [{s.Cwd}]");
        if (list.NextCursor is not null) Console.WriteLine("(more…)");
        return 0;
    }
    case "new":
    {
        var cwd = Path.GetFullPath(options.Cwd ?? Environment.CurrentDirectory);
        var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = cwd,
            McpServers = [],
            Meta = options.Agent is null ? null : new JsonObject { [GorynychProtocol.MetaAgent] = options.Agent },
        });
        Info($"session {created.SessionId} ({(string?)created.Meta?[GorynychProtocol.MetaAgent]}) in {cwd}");
        var stop = await PromptAsync(client, created.SessionId, options.Text, printer, v2, options);
        await WaitForTitleAsync(printer, options.WaitTitleSeconds);
        Info($"session {created.SessionId}: {stop}; title: {printer.Title ?? "(none yet)"}");
        return 0;
    }
    case "prompt":
    {
        var id = options.Positional(0);
        if (v2) await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id });
        var stop = await PromptAsync(client, id, options.TextAfter(1), printer, v2, options);
        await WaitForTitleAsync(printer, options.WaitTitleSeconds);
        Info($"stop: {stop}; title: {printer.Title ?? "(unchanged)"}");
        return 0;
    }
    case "config":
    {
        if (!v2) throw new JsonRpcException(JsonRpcException.MethodNotFound, "The config command needs a negotiated ACP v2 connection.");
        var session = options.Positional(0);
        var state = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = session });
        if (options.HasPositional(1))
        {
            var id = options.Positional(1);
            var type = options.Positional(2);
            var text = options.Positional(3);
            var value = type switch
            {
                "id" => JsonValue.Create(text),
                "boolean" when bool.TryParse(text, out var enabled) => JsonValue.Create(enabled),
                _ => throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected 'id <value>' or 'boolean true|false'."),
            };
            state = await client.Rpc.SendRequestAsync(Gorynych.Acp.V2.AcpMethods.Agent.SessionSetConfigOption, new JsonObject
            {
                ["sessionId"] = session, ["configId"] = id, ["type"] = type, ["value"] = value,
            });
        }
        Console.WriteLine(state?["configOptions"]?.ToJsonString(new() { WriteIndented = true }) ?? "[]");
        return 0;
    }
    case "load":
    {
        var id = options.Positional(0);
        if (v2)
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume,
                new JsonObject { ["sessionId"] = id, ["replayFrom"] = new JsonObject { ["type"] = "start" } });
        else
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
                AcpJson.ToNode(new LoadSessionRequest { SessionId = id, Cwd = options.Cwd ?? Environment.CurrentDirectory, McpServers = [] }));
        printer.EndLine();
        Info($"history replayed: {printer.Count} updates; title: {printer.Title ?? "(none)"}");
        if (options.Follow)
        {
            Info("following; Ctrl+C to stop");
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
        }
        return 0;
    }
    case "close":
    {
        var id = options.Positional(0);
        if (v2)
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id, ["cwd"] = options.Cwd });
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        Info($"session {id} closed");
        return 0;
    }
    case "delete":
    {
        var id = options.Positional(0);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id });
        Info($"session {id} deleted");
        return 0;
    }
    default:
        Console.Error.WriteLine($"unknown command {options.Command}");
        return 2;
}
}

static async Task<string> PromptAsync(Client client, string sessionId, string text, FeedPrinter printer, bool v2, Options options)
{
    if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("a prompt is required");
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        _ = client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId });
    };
    var prompt = new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] };
    if (v2)
    {
        var ended = printer.TrackTurn(sessionId);
        var parameters = AcpJson.ToNode(prompt)!.AsObject();
        if (options.IdempotencyKey is { } key) parameters["idempotencyKey"] = key;
        var inserted = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, parameters);
        Info($"inserted message {(string?)inserted?["messageId"]}");
        if (options.InsertOnly) return "inserted";
        if (await Task.WhenAny(ended, client.Rpc.Completion) != ended)
            throw new JsonRpcException(JsonRpcException.InternalError, "The connection closed before the turn ended.");
        return await ended;
    }
    var response = await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, prompt);
    return response.StopReason.Value;
}

static async Task WaitForTitleAsync(FeedPrinter printer, int seconds)
{
    var deadline = DateTime.UtcNow.AddSeconds(seconds);
    var start = printer.TitleUpdates;
    while (DateTime.UtcNow < deadline && printer.TitleUpdates == start) await Task.Delay(250);
    printer.EndLine();
}

static void Info(string s) => Console.Error.WriteLine("· " + s);

sealed class Options
{
    readonly List<string> positional = [];
    public string? Command { get; private set; }
    public string? Pipe { get; private set; }
    public string? Service { get; private set; }
    public string Approve { get; private set; } = "ask";
    public string? Agent { get; private set; }
    public string? Cwd { get; private set; }
    public bool Follow { get; private set; }
    public bool AcpV2 { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public bool InsertOnly { get; private set; }
    public int WaitTitleSeconds { get; private set; }

    public string Text => string.Join(' ', positional);
    public string TextAfter(int index) => string.Join(' ', positional.Skip(index));
    public bool HasPositional(int index) => index < positional.Count;

    public string Positional(int index) => index < positional.Count ? positional[index] : throw new ArgumentException("missing argument");

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
            switch (args[i])
            {
                case "--pipe": o.Pipe = Next(); break;
                case "--service": o.Service = Next(); break;
                case "--approve": o.Approve = Next(); break;
                case "--agent": o.Agent = Next(); break;
                case "--cwd": o.Cwd = Next(); break;
                case "--wait-title": o.WaitTitleSeconds = int.Parse(Next()); break;
                case "--follow": o.Follow = true; break;
                case "--acp-v2": o.AcpV2 = true; break;
                case "--idempotency-key": o.IdempotencyKey = Next(); break;
                case "--insert-only": o.InsertOnly = true; break;
                default:
                    if (o.Command is null) o.Command = args[i];
                    else o.positional.Add(args[i]);
                    break;
            }
        }
        return o;
    }
}

sealed class Client : IAsyncDisposable
{
    Client(JsonRpcConnection rpc) => Rpc = rpc;
    public JsonRpcConnection Rpc { get; }

    /// <summary>Connects to the service, starting it in the background if it is not running.</summary>
    public static async Task<Client> ConnectAsync(Options options)
    {
        var pipe = options.Pipe ?? GorynychProtocol.DefaultPipeName;
        var stream = await TryConnectAsync(pipe, 300);
        if (stream is null)
        {
            var exe = options.Service ?? Environment.GetEnvironmentVariable("GORYNYCH_SERVICE") ?? FindService()
                ?? throw new InvalidOperationException("the service is not running and Gorynych.Service.exe was not found; pass --service");
            Console.Error.WriteLine($"· starting {exe}");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            if (options.Pipe is not null) { psi.ArgumentList.Add("--pipe"); psi.ArgumentList.Add(options.Pipe); }
            if (options.AcpV2) psi.ArgumentList.Add("--acp-v2");
            if (Environment.GetEnvironmentVariable("GORYNYCH_SERVICE_ARGS") is { Length: > 0 } extra)
                foreach (var a in extra.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
            Process.Start(psi);
            stream = await TryConnectAsync(pipe, 15000) ?? throw new TimeoutException("the service did not open its pipe");
        }
        return new Client(new JsonRpcConnection(stream, stream, "service"));
    }

    static Task<NamedPipeClientStream?> TryConnectAsync(string pipe, int timeoutMs) =>
        ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(timeoutMs));

    static string? FindService()
    {
        var name = OperatingSystem.IsWindows() ? "Gorynych.Service.exe" : "Gorynych.Service";
        var sibling = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(sibling)) return sibling;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var bin = Path.Combine(dir.FullName, "src", "Gorynych.Service", "bin");
            if (!Directory.Exists(bin)) continue;
            return Directory.EnumerateFiles(bin, name, SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        return null;
    }

    public ValueTask DisposeAsync() => Rpc.DisposeAsync();
}

/// <summary>Prints the feed: streamed text inline, everything else on its own line.</summary>
sealed class FeedPrinter
{
    readonly Lock gate = new();
    bool midLine;
    string? stream;
    string? trackedSession;
    TaskCompletionSource<string>? terminal;

    public Task<string> TrackTurn(string sessionId)
    {
        lock (gate)
        {
            trackedSession = sessionId;
            terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return terminal.Task;
        }
    }

    public int Count { get; private set; }
    public int TitleUpdates { get; private set; }
    public string? Title { get; private set; }

    public void Print(JsonNode? p)
    {
        if (p?["update"] is not JsonObject u) return;
        lock (gate)
        {
            Count++;
            var kind = (string?)u["sessionUpdate"];
            switch (kind)
            {
                case "state_update":
                    var state = (string?)u["state"];
                    if (state == "idle" && (string?)u["stopReason"] is { } stop && (string?)p["sessionId"] == trackedSession)
                        terminal?.TrySetResult(stop);
                    var background = u["background"] is JsonArray complete ? $"; background: {complete.Count}" :
                        u["_meta"]?[GorynychProtocol.MetaBackgroundKnown] is JsonArray known ? $"; background known: {known.Count}" : "";
                    Line($"  [state] {state}{((string?)u["stopReason"] is { } reason ? $" ({reason})" : "")}{background}");
                    break;
                case "subagent_update":
                    Line($"  [subagent] {(string?)u["sessionId"]} {(string?)u["title"]} {(string?)u["state"]?["state"]}");
                    break;
                case "agent_message_chunk":
                    Stream("message", "", (string?)u["content"]?["text"] ?? "");
                    break;
                case "agent_thought_chunk":
                    Stream("thought", "  (thinking) ", (string?)u["content"]?["text"] ?? "");
                    break;
                case "user_message_chunk":
                    var origin = (string?)u["_meta"]?[GorynychProtocol.MetaOrigin];
                    Line($"> {(origin is null ? "" : $"[{origin}] ")}{(string?)u["content"]?["text"]}");
                    break;
                case "session_message":
                    Line($"  [session message] from {(string?)u["senderSessionId"] ?? "unknown"} to {(string?)u["recipientSessionId"] ?? "unknown"}");
                    break;
                case "session_message_chunk":
                    Stream("session-message", "  ", (string?)u["content"]?["text"] ?? "");
                    break;
                case "tool_call":
                    Line($"  [tool] {(string?)u["title"]} ({(string?)u["kind"]}, {(string?)u["status"]}) #{Short((string?)u["toolCallId"])}");
                    break;
                case "tool_call_update":
                    var text = (string?)u["content"]?[0]?["content"]?["text"];
                    Line($"  [tool] #{Short((string?)u["toolCallId"])} {(string?)u["status"]}{(text is null ? "" : ": " + OneLine(text))}");
                    break;
                case "session_info_update":
                    if ((string?)u["title"] is { } title) { Title = title; TitleUpdates++; Line($"  [title] {title}"); }
                    break;
                case "plan":
                    Line($"  [plan] {u["entries"]?.AsArray().Count} entries");
                    break;
                case "usage_update":
                case "available_commands_update":
                    break;
                default:
                    Line($"  [{kind}]");
                    break;
            }
        }
    }

    public void Prompt(string text)
    {
        lock (gate) Line(text);
    }

    public void EndLine()
    {
        lock (gate)
        {
            if (midLine) { Console.WriteLine(); midLine = false; }
            stream = null;
        }
    }

    /// <summary>Streams text chunks inline; a new kind of stream starts on its own line.</summary>
    void Stream(string kind, string prefix, string s)
    {
        if (stream != kind)
        {
            if (midLine) Console.WriteLine();
            Console.Write(prefix);
            midLine = prefix.Length > 0;
            stream = kind;
        }
        Console.Write(s);
        if (s.Length > 0) midLine = !s.EndsWith('\n');
    }

    void Line(string s)
    {
        stream = null;
        if (midLine) { Console.WriteLine(); midLine = false; }
        Console.WriteLine(s);
    }

    static string Short(string? id) => id is null ? "?" : id.Length <= 8 ? id : id[^8..];
    static string OneLine(string s) { var l = s.ReplaceLineEndings(" "); return l.Length > 100 ? l[..99] + "…" : l; }
}

static class Approvals
{
    static readonly SemaphoreSlim ConsoleGate = new(1, 1);

    public static async Task<bool> ConfirmDismissalAsync(string preview)
    {
        await ConsoleGate.WaitAsync();
        try
        {
            Console.WriteLine($"Remove from pending? {preview}");
            Console.Write("This cannot cancel delivery or allow a retry. Type DISMISS to confirm: ");
            return Console.ReadLine() == "DISMISS";
        }
        finally { ConsoleGate.Release(); }
    }

    public static async Task<JsonNode?> AnswerAsync(JsonRpcRequest request, string mode, FeedPrinter printer)
    {
        var r = request.ParamsAs<RequestPermissionRequest>();
        var title = (string?)request.Params?["title"] ?? r.ToolCall?.Title;
        await ConsoleGate.WaitAsync();
        try
        {
            printer.Prompt($"  [approval] {title}");
            for (var i = 0; i < r.Options.Count; i++)
                printer.Prompt($"     {i + 1}. {r.Options[i].Name} ({r.Options[i].Kind.Value})");
            PermissionOption? chosen = mode switch
            {
                "allow" => r.Options.FirstOrDefault(o => o.Kind.Value.StartsWith("allow", StringComparison.Ordinal)),
                "deny" => r.Options.FirstOrDefault(o => o.Kind.Value.StartsWith("reject", StringComparison.Ordinal)),
                _ => Ask(r.Options),
            };
            printer.Prompt($"     -> {chosen?.Name ?? "cancelled"}");
            RequestPermissionOutcome outcome = chosen is null
                ? new RequestPermissionOutcomeCancelled()
                : new SelectedPermissionOutcome { OptionId = chosen.OptionId };
            return AcpJson.ToNode(new RequestPermissionResponse { Outcome = outcome });
        }
        finally
        {
            ConsoleGate.Release();
        }
    }

    /// <summary>Fills an <c>elicitation/create</c> form: choices by number, text as typed.</summary>
    public static async Task<JsonNode?> FillAsync(JsonRpcRequest request, string mode, FeedPrinter printer)
    {
        var form = request.ParamsAs<CreateElicitationRequest>() as ElicitationFormMode
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "only form elicitation is supported");
        await ConsoleGate.WaitAsync();
        try
        {
            printer.Prompt($"  [question] {form.Message}");
            if (mode == "deny")
            {
                printer.Prompt("     -> declined");
                return AcpJson.ToNode<CreateElicitationResponse>(new CreateElicitationResponseDecline());
            }
            var content = new Dictionary<string, JsonNode?>();
            foreach (var (key, schema) in form.RequestedSchema.Properties ?? [])
            {
                var (title, choices, many) = schema switch
                {
                    StringPropertySchema s => (s.Title ?? key, s.OneOf?.Select(o => (o.Const, o.Title, o.Description)).ToList(), false),
                    MultiSelectPropertySchema m => (m.Title ?? key, (m.Items as TitledMultiSelectItems)?.AnyOf.Select(o => (o.Const, o.Title, o.Description)).ToList(), true),
                    _ => (key, null, false),
                };
                printer.Prompt($"     {title}{(many ? " (several)" : "")}");
                if (choices is null)
                {
                    var text = mode == "allow" || Console.IsInputRedirected ? "" : Read("     text: ");
                    content[key] = text;
                    continue;
                }
                for (var i = 0; i < choices.Count; i++)
                    printer.Prompt($"       {i + 1}. {choices[i].Title}{(choices[i].Description is { } d ? " — " + d : "")}");
                var picked = mode == "allow" || Console.IsInputRedirected
                    ? [0]
                    : Read("     choose: ").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(t => int.TryParse(t, out var n) ? n - 1 : -1).Where(n => n >= 0 && n < choices.Count).ToArray();
                if (picked.Length == 0)
                {
                    printer.Prompt("     -> cancelled");
                    return AcpJson.ToNode<CreateElicitationResponse>(new CreateElicitationResponseCancel());
                }
                content[key] = many
                    ? new JsonArray(picked.Select(n => (JsonNode)choices[n].Const).ToArray())
                    : choices[picked[0]].Const;
                printer.Prompt($"     -> {string.Join(", ", picked.Select(n => choices[n].Title))}");
            }
            return AcpJson.ToNode<CreateElicitationResponse>(new ElicitationAcceptAction { Content = content });
        }
        finally
        {
            ConsoleGate.Release();
        }
    }

    static string Read(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine() ?? "";
    }

    static PermissionOption? Ask(List<PermissionOption> options)
    {
        if (Console.IsInputRedirected) return null;
        Console.Write("     choose 1-" + options.Count + ": ");
        var line = Console.ReadLine();
        return int.TryParse(line, out var n) && n >= 1 && n <= options.Count ? options[n - 1] : null;
    }
}
