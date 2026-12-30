using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

// One isolated, local pair. The two stock "peers" processes call this ACP
// endpoint. Neither session service can open the coordinator's stores.
internal sealed partial class NativePeerCoordinator : IAsyncDisposable
{
    internal sealed class Offer(string pipe)
    {
        internal readonly string Pipe = pipe;
        internal readonly string Token = Guid.NewGuid().ToString("N");
        internal readonly string Server = "pair_" + Guid.NewGuid().ToString("N")[..10];
        internal string Pin(string adapter, string root) =>
            NativePeerApprovals.Fingerprint(adapter, root, Server, Pipe, Token);

        internal JsonObject Resume(string root, string exe) => new()
        {
            ["sessionId"] = root, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["type"] = "stdio", ["name"] = Server, ["command"] = exe,
                ["args"] = new JsonArray("peers", "--pipe", Pipe, "--token", Token), ["env"] = new JsonArray(),
            }),
        };
    }

    internal sealed class Creator(string agent, string pipe, JsonRpcConnection rpc, Offer? binding = null)
    {
        internal readonly string? Coordinator = binding?.Pipe;
        internal readonly string Token = binding?.Token ?? Guid.NewGuid().ToString("N");
        internal readonly string Server = binding?.Server ?? "pair_" + Guid.NewGuid().ToString("N")[..10];
        internal readonly string Pipe = pipe;
        internal NativeMailAddress? Address { get; private set; }
        internal bool Active => Address is not null && !rpc.IsClosed;
        int issued;

        // The test supervisor, not the MCP caller, selects an existing
        // writable root. Keep the two original connections alive throughout.
        internal async Task ResumeAsync(string root, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref issued, 1) != 0) throw Denied();
            var request = binding?.Resume(root, Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE")
                ?? BridgeTests.ServiceExe()) ?? new JsonObject
            {
                ["sessionId"] = root, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            };
            var result = await rpc.SendRequestAsync("session/resume", request, ct);
            if (rpc.IsClosed || (bool?)result?["_meta"]?[GorynychProtocol.MetaSessionSteering] != true)
                throw Denied();
            Address = new NativeMailAddress("test-station", agent, root);
        }

        internal async Task<string> NewAsync(string cwd, string executable, string coordinator, CancellationToken ct)
        {
            if (binding is not null || Interlocked.Exchange(ref issued, 1) != 0)
                throw new InvalidOperationException("This connection cannot create another root.");
            var request = new JsonObject
            {
                ["cwd"] = cwd,
                ["mcpServers"] = new JsonArray(new JsonObject
                {
                    ["type"] = "stdio", ["name"] = Server, ["command"] = executable,
                    ["args"] = new JsonArray("peers", "--pipe", coordinator, "--token", Token), ["env"] = new JsonArray(),
                }),
            };
            if (agent == "claude-acp")
                request["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
            var result = await rpc.SendRequestAsync("session/new", request, ct);
            if (result?["sessionId"] is not JsonValue id || !id.TryGetValue<string>(out var root) ||
                string.IsNullOrWhiteSpace(root) || rpc.IsClosed)
                throw new InvalidDataException("No live creator response.");
            Address = new NativeMailAddress("test-station", agent, root);
            return root;
        }
    }

    internal readonly string Pipe;
    readonly Creator parent, child;
    readonly MailboxStore box;
    readonly ReportStore reports;
    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    readonly Task listener;
    NativeAssignmentClient? worker;
    NativeMailRoute? pair;
    string? permitted, assignment, nativeInput, report;
    MailboxStore.AcpClaim? work;
    bool revoked;
    readonly TaskCompletionSource<bool> taskSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<bool> noticeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource<bool>? dispatch;
    internal Func<string, bool>? BeforeReceiptForTests { get; init; }
    internal Action<bool>? WaitingForInputForTests { get; init; }
    internal int TaskReads { get; private set; }
    internal int ReportReads { get; private set; }
    internal string? AssignmentId { get { lock (gate) return assignment; } }
    internal string? ReportId { get { lock (gate) return report; } }

    internal NativePeerCoordinator(Creator parent, Creator child, MailboxStore box, ReportStore reports,
        bool pauseList = false)
    {
        if (parent.Coordinator != child.Coordinator || parent.Token == child.Token) throw Denied();
        Pipe = parent.Coordinator ?? "gyn207-tools-" + Guid.NewGuid().ToString("N");
        this.parent = parent;
        this.child = child;
        this.box = box;
        this.reports = reports;
        // A held tools/call must not prevent the second peer's send.
        if (pauseList) listing = new();
        listener = pauseList ? Task.WhenAll(ListenAsync(), ListenAsync()) : ListenAsync();
    }

    // Only the test supervisor can enroll a pair and authorize one exact
    // request. Starting the MCP server or knowing a session ID grants nothing.
    internal void Authorize(string text)
    {
        lock (gate)
        {
            if (revoked || pair is not null || !parent.Active || !child.Active || parent.Pipe == child.Pipe ||
                string.IsNullOrWhiteSpace(text)) throw Denied();
            var route = new NativeMailRoute(parent.Address!, child.Address!);
            if (!route.LocalTo(route.Sender.Machine) || route.Sender.Root == route.Target.Root) throw Denied();
            pair = route;
            worker = new NativeAssignmentClient(box, reports, route);
            permitted = text;
        }
    }

    internal void Revoke()
    {
        lock (gate)
        {
            revoked = true;
            listing?.Release.TrySetResult(false);
            dispatch?.TrySetResult(false);
        }
    }

    bool Current()
    {
        lock (gate) return !revoked && pair is not null && parent.Active && child.Active;
    }

    static JsonRpcException Denied() => new(JsonRpcException.InvalidParams, "No authorization for this operation.");

    // A real peers process makes one initialized connection per request.
    // Keep serving during setup for tools/list, without granting tool calls.
    async Task ListenAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await using var port = PipeListener.Create(Pipe);
                await port.WaitForConnectionAsync(stop.Token);
                await using var rpc = new JsonRpcConnection(port, port, "isolated coordinator");
                bool initialized = false;
                rpc.RequestHandler = async (req, ct) =>
                {
                    if (req.Method == AcpMethods.Agent.Initialize && !initialized)
                    {
                        initialized = true;
                        return new JsonObject { ["protocolVersion"] = AcpMethods.ProtocolVersion,
                            ["agentCapabilities"] = new JsonObject() };
                    }
                    if (!initialized) throw Denied();
                    var result = await RequestAsync(req.Method, req.Params as JsonObject, ct);
                    if (BeforeReceiptForTests?.Invoke(req.Method) == true) await rpc.DisposeAsync();
                    return result;
                };
                rpc.Start();
                await rpc.Completion.WaitAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task<JsonNode?> RequestAsync(string method, JsonObject? args, CancellationToken ct)
    {
        if (args is null) throw Denied();
        if (method == GorynychProtocol.MethodPeers && (bool?)args["offeredOnly"] == true)
            return new JsonObject { ["offeredAgents"] = new JsonArray() };
        if (method == GorynychProtocol.MethodPeers && listing is not null)
            return await ListPeerAsync(args, ct);
        var meta = args["_meta"] as JsonObject;
        var token = (string?)meta?[GorynychProtocol.MetaPeerToken];
        var fromParent = token == parent.Token;
        if (!fromParent && token != child.Token) throw Denied();
        Task<bool>? wait = null;
        lock (gate)
        {
            if (!Current()) throw Denied();
            // The native turn can request a tool before the separate ACP
            // reader receives the response and user echo. Never infer either.
            if (dispatch == taskSeen && !fromParent && (method == GorynychProtocol.MethodListAssignments ||
                conversation is not null && method == GorynychProtocol.MethodReplyMessage))
                wait = taskSeen.Task;
            if (dispatch == noticeSeen && fromParent && method == GorynychProtocol.MethodReadReport &&
                (string?)args["reportId"] == report)
                wait = noticeSeen.Task;
        }
        if (wait is not null)
        {
            if (!wait.IsCompleted) WaitingForInputForTests?.Invoke(fromParent);
            if (!await wait.WaitAsync(ct)) throw Denied();
        }
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) throw Denied();
            if (conversation is { } chat)
                return AcceptLetter(chat, fromParent, method, args, (string?)meta?[GorynychProtocol.MetaMessageRequestId]);
            if (fromParent && method == GorynychProtocol.MethodSendMessage)
            {
                var id = (string?)meta?[GorynychProtocol.MetaMessageRequestId];
                if (!Guid.TryParseExact(id, "N", out _) || assignment is not null && id != assignment ||
                    args.Any(k => k.Key is not ("sessionId" or "text" or "delivery" or "_meta")) ||
                    (string?)args["sessionId"] != pair!.Target.Root || (string?)args["text"] != permitted ||
                    (string?)args["delivery"] is not (null or "queue")) throw Denied();
                worker!.Delegate(pair.Sender, id!, permitted!);
                assignment = id;
                return new JsonObject { ["status"] = "accepted", ["messageId"] = id, ["delivery"] = "queue" };
            }
            if (fromParent && method == GorynychProtocol.MethodReadReport)
                return ReadReport(args);
            if (fromParent || work?.Assignment is not { } task || !taskSeen.Task.IsCompletedSuccessfully ||
                !taskSeen.Task.Result || box.FindAssignment(task.Id, task.Child) is not { } state ||
                (string?)state["generation"] != task.Generation) throw Denied();
            if (method == GorynychProtocol.MethodListAssignments)
                return new JsonObject { ["items"] = new JsonArray(View(state)) };
            if ((string?)args["source"] != "delegation" || (string?)args["assignmentId"] != task.Id) throw Denied();
            if (method == GorynychProtocol.MethodReadAssignment)
            {
                TaskReads++;
                return View(state);
            }
            if (method != GorynychProtocol.MethodUpdateAssignment || TaskReads == 0 ||
                (string?)args["generation"] != task.Generation || (string?)args["outcome"] != "completed" ||
                args.ContainsKey("reportId") || args.ContainsKey("expectedRevision") && (long?)args["expectedRevision"] != task.Revision ||
                (string?)args["operationId"] is not { Length: > 0 } operation ||
                (string?)args["summary"] is not { Length: > 0 } summary) throw Denied();
            // An explicit outcome can precede the end of the turn. It is
            // neither an assistant message nor proof of a retained report.
            return View(box.TransitionAssignment(task.Id, task.Child, task.Revision, operation, "completed",
                summary, generation: task.Generation));
        }
    }

    JsonObject View(JsonObject state)
    {
        var result = new JsonObject { ["parent"] = pair!.Sender.Root, ["child"] = pair.Target.Root };
        foreach (var key in new[] { "source", "assignmentId", "status", "generation", "revision", "summary", "delivery" })
            result[key] = state[key]?.DeepClone();
        return result;
    }

    JsonObject ReadReport(JsonObject args)
    {
        if (report is null || (string?)args["reportId"] != report || !noticeSeen.Task.IsCompletedSuccessfully ||
            !noticeSeen.Task.Result || work?.Assignment is not { } task) throw Denied();
        var page = reports.Read(report, task.Parent, (string?)args["cursor"], (int?)args["limit"] ?? 4096);
        if (page.Identity.AssignmentGeneration != task.Generation || page.Identity.TurnKey != work.Key ||
            page.Identity.Parent != task.Parent || page.Identity.Child != task.Child ||
            page.Identity.AssignmentId != task.Id) throw Denied();
        ReportReads++;
        return new JsonObject
        {
            ["reportId"] = report, ["text"] = page.Text, ["nextCursor"] = page.NextCursor, ["totalBytes"] = page.TotalBytes,
            ["outcome"] = page.NativeOutcome, ["incompleteReason"] = page.IncompleteReason, ["deliveryStatus"] = page.Status,
            ["identity"] = new JsonObject { ["assignmentId"] = task.Id, ["assignmentGeneration"] = task.Generation,
                ["parent"] = pair!.Sender.Root, ["child"] = pair.Target.Root, ["cause"] = "delegation" },
        };
    }

    internal async Task<MailboxStore.AcpClaim> DeliverAsync(bool notice, CancellationToken ct,
        NativeMailboxOpening? following = null, string? startedBy = null)
    {
        NativeMailRoute route;
        JsonObject row;
        bool steer = false;
        var ready = notice ? noticeSeen : taskSeen;
        lock (gate)
        {
            if (!Current() || dispatch is not null || ready.Task.IsCompleted) throw Denied();
            route = notice ? new NativeMailRoute(pair!.Target, pair.Sender) : pair!;
            if (conversation is { } chat)
            {
                var id = (notice ? chat.Replied : chat.Sent) ?? throw Denied();
                row = box.Find(id) ?? throw Denied();
                steer = !notice || chat.SteerReply;
            }
            else
            {
                if (assignment is null || notice && report is null) throw Denied();
                row = box.Find(notice ? "report-" + report : assignment) ?? throw Denied();
            }
            dispatch = ready;
        }
        try
        {
            if ((following is null) != (startedBy is null) || following is not null && !steer) throw Denied();
            var pipe = notice ? parent.Pipe : child.Pipe;
            await using var fresh = following is null
                ? await NativeMailboxOpening.OpenAsync(box, route, route.Target.Machine, pipe, ct, steer) : null;
            var opening = following ?? fresh!;
            var sequence = (long)row["sequence"]!;
            var authorized = following is not null
                ? following.ApproveTurn(box, route, pipe, startedBy!, (string)row["id"]!, sequence) :
                conversation is not null ? opening.Approve((string)row["id"]!, sequence) :
                notice ? opening.ApproveNotice(worker!, report!, sequence) :
                opening.ApproveAssignment(worker!.Current(assignment!), sequence);
            if (!authorized) throw Denied();
            var claim = await opening.SubmitHeadAsync(ct, Current) ?? throw Denied();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!opening.Confirm(claim.Id))
            {
                if (!Current() || opening.Disconnected) throw Denied();
                await Task.Delay(20, timeout.Token);
            }
            lock (gate)
            {
                if (!Current()) throw Denied();
                if (conversation is null && notice)
                    worker!.ReconcileNotice(work!, report!);
                else if (conversation is null)
                {
                    work = claim;
                    nativeInput = (string)box.Find(claim.Id)!["acpSubmission"]!["messageId"]!;
                }
                ready.TrySetResult(true);
            }
            return claim;
        }
        finally
        {
            lock (gate)
            {
                ready.TrySetResult(false);
                dispatch = null;
            }
        }
    }

    internal string PublishTurn(IEnumerable<(string Address, JsonObject Update)> rows)
    {
        lock (gate)
        {
            if (!Current() || work?.Assignment is not { } task || nativeInput is null ||
                box.FindAssignment(task.Id, task.Child) is not { } state || (string?)state["status"] != "completed" ||
                (string?)state["generation"] != task.Generation || (long?)state["revision"] != task.Revision + 1)
                throw Denied();
            var result = NativePeerTurn.Read(rows, pair!.Target.Root, nativeInput, pair.Envelope(box.Find(task.Id)!));
            report = worker!.Publish(pair.Target, work, nativeInput, result);
            worker.ReconcileNotice(work, report);
            return report;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Revoke();
        stop.Cancel();
        try { await listener; }
        finally { stop.Dispose(); }
    }
}
