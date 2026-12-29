using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

// The isolated coordinator owns its address space. A tuple is an opaque
// SQLite participant ID. Only the native root goes on the ACP wire.
internal sealed record NativeMailAddress(string Machine, string Agent, string Root)
{
    internal string Participant => new JsonArray(Machine, Agent, Root).ToJsonString();

    internal bool LocalTo(string machine) => !string.IsNullOrWhiteSpace(machine) && Machine == machine &&
        Agent is "claude-acp" or "codex-acp" && !string.IsNullOrWhiteSpace(Root) && Participant.Length <= 512;
}

internal sealed record NativeMailRoute(NativeMailAddress Sender, NativeMailAddress Target)
{
    internal bool LocalTo(string machine) => Sender != Target && Sender.LocalTo(machine) && Target.LocalTo(machine) &&
        Sender.Root != "service" && !Sender.Root.StartsWith("outside:", StringComparison.Ordinal);

    internal JsonObject Accept(MailboxStore store, string id, string body, string? replyTo = null, bool steer = false)
    {
        if (!LocalTo(Target.Machine) || id.StartsWith("report-", StringComparison.Ordinal))
            throw new InvalidOperationException("Expected a local route and an ordinary request ID.");
        return store.Accept(id, Sender.Participant, Target.Participant, body, replyTo, delivery: steer ? "steer" : "queue");
    }

    internal bool Owns(JsonObject entry) =>
        (string?)entry["sender"] == Sender.Participant && (string?)entry["recipient"] == Target.Participant;

    internal string Envelope(JsonObject entry)
    {
        if (!Owns(entry)) throw new InvalidOperationException("Wrong mail route.");
        var copy = entry.DeepClone().AsObject();
        copy["sender"] = Sender.Root;
        return (bool?)copy["delegation"] == true ? MailboxLetter.FormatDelegation(copy) : MailboxLetter.Format(copy);
    }
}

// One direct ACP connection per opening. The caller supplies the trusted
// local machine and test pipe. There is no reconnect or automatic retry.
internal sealed class NativeMailboxOpening : IAsyncDisposable
{
    readonly MailboxStore store;
    readonly NativeMailRoute route;
    readonly JsonRpcConnection rpc;
    readonly Lock gate = new();
    readonly List<(string Address, JsonObject Update)> evidence = [];
    readonly HashSet<string> previousIds = new(StringComparer.Ordinal);
    readonly HashSet<string> children = new(StringComparer.Ordinal), replayed = new(StringComparer.Ordinal);
    readonly bool steer, followNext;
    readonly string endpoint;
    bool idleSeen;
    string? startId;
    bool complete, ready, answered, invalid, withdrawn, consumed, dispatched;
    int evidenceBytes, liveStart;
    sealed record Permission(string Id, long Sequence, MailboxStore.AcpAssignment? Assignment,
        NativeAssignmentClient? Coordinator = null, string? Report = null)
    {
        internal bool CanSend(NativeMailRoute route, JsonObject head) =>
            Report is null ? !Id.StartsWith("report-", StringComparison.Ordinal) :
            Coordinator is not null && Coordinator.Ready(route, Report, head);
    }
    Permission? approval;

    NativeMailboxOpening(MailboxStore store, NativeMailRoute route, Stream pipe, bool steer, bool followNext, string endpoint)
    {
        this.store = store;
        this.route = route;
        this.steer = steer;
        this.followNext = followNext;
        this.endpoint = endpoint;
        rpc = new JsonRpcConnection(pipe, pipe, "isolated mail reader");
        rpc.NotificationHandler = OnNotification;
        rpc.Start();
    }

    internal static async Task<NativeMailboxOpening> OpenAsync(MailboxStore store, NativeMailRoute route,
        string machine, string pipe, CancellationToken ct, bool steer = false, bool followNext = false)
    {
        if (followNext && !steer) throw new ArgumentException("Only an explicit Steer can target the next turn.");
        if (!route.LocalTo(machine) || !pipe.StartsWith("gyn207-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipe[7..], "N", out _))
            throw new InvalidOperationException("Expected a local test endpoint.");
        var stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(15), ct)
            ?? throw new IOException("Isolated endpoint unavailable.");
        var reader = new NativeMailboxOpening(store, route, stream, steer, followNext, pipe);
        try
        {
            await reader.ResumeAsync(ct);
            return reader;
        }
        catch
        {
            await reader.DisposeAsync();
            throw;
        }
    }

    async Task ResumeAsync(CancellationToken ct)
    {
        var init = await rpc.SendRequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 2,
            ["info"] = new JsonObject { ["name"] = "mail-reader", ["version"] = "1" },
            ["capabilities"] = steer ? new JsonObject
            {
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteeringMessageId] = true },
            } : new JsonObject(),
            ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaAgent] = route.Target.Agent,
                [GorynychProtocol.MetaRequests] = false,
            },
        }, ct);
        if ((int?)init?["protocolVersion"] != 2 ||
            init?["_meta"]?[GorynychProtocol.MetaAgents] is not JsonArray { Count: 1 } agents ||
            (string?)agents[0]?["name"] != route.Target.Agent ||
            steer && (bool?)init?["_meta"]?[GorynychProtocol.MetaSteeringMessageId] != true)
            throw new InvalidDataException("Expected a single, matching ACP v2 adapter.");

        await await rpc.StartRequestWithResultObserverAsync("session/resume", new JsonObject
        {
            ["sessionId"] = route.Target.Root, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, answer =>
        {
            lock (gate)
            {
                if (!complete || answer is not JsonObject result || !replayed.SetEquals(children)) invalid = true;
                else if (Restricted(result) || steer && (bool?)result["_meta"]?[GorynychProtocol.MetaSessionSteering] != true)
                    withdrawn = true;
                answered = true;
            }
        }, ct);
        lock (gate)
            if (!answered || invalid) throw new InvalidDataException("No complete root replay.");
    }

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    static bool Restricted(JsonObject item) => item["_meta"] is { } meta &&
        (meta is not JsonObject obj || obj.ContainsKey(GorynychProtocol.MetaInteractivity) &&
            Text(obj[GorynychProtocol.MetaInteractivity]) != GorynychProtocol.InteractivityFull);

    Task OnNotification(string method, JsonNode? parameters)
    {
        lock (gate)
        {
            if (method == GorynychProtocol.MethodRestarting) withdrawn = true;
            if (method != "session/update" || invalid) return Task.CompletedTask;
            if (parameters is not JsonObject frame || frame["update"] is not JsonObject update ||
                Text(frame["sessionId"]) is not { Length: > 0 } address ||
                Text(update["sessionUpdate"]) is not { } kind)
                invalid = true;
            else if (followNext && !answered && kind == "subagent_update") ObserveDeclaration(address, update);
            else if (address == route.Target.Root) Observe(update, kind);
            else if (followNext && !answered) ObserveChild(address, update, kind);
            else withdrawn = true; // No grant survives a new child's activity.
        }
        return Task.CompletedTask;
    }

    // The pilot already validates the tree. Before the root is answered
    // we check every address and marker independently. Existing children
    // never contribute user IDs, text, permissions or root activity.
    void ObserveDeclaration(string address, JsonObject update)
    {
        if (address != route.Target.Root && !children.Contains(address) ||
            SubagentRouting.Announcement(update) is not { Length: > 0 } id ||
            id == route.Sender.Root || id == route.Target.Root)
        {
            invalid = true;
            return;
        }
        bool done = address == route.Target.Root ? complete : replayed.Contains(address);
        if (!done) children.Add(id);
        else if (!children.Contains(id) || update["state"] is JsonObject state && !QuietChild(state))
            withdrawn = true;
    }

    static bool QuietChild(JsonObject update) =>
        Text(update["state"]) is "idle" or "unknown" && update["background"] is null or JsonArray { Count: 0 };

    void ObserveChild(string address, JsonObject update, string kind)
    {
        if (!children.Contains(address)) invalid = true;
        else if (kind == "replay_complete")
        {
            if (!replayed.Add(address)) invalid = true;
        }
        else if (kind == "state_update")
        {
            if (!replayed.Contains(address) || !QuietChild(update)) withdrawn = true;
        }
        else if (replayed.Contains(address) && kind is not ("session_info_update" or "usage_update")) withdrawn = true;
    }

    void Observe(JsonObject update, string kind)
    {
        if (kind is "user_message" or "user_message_chunk" or "replay_complete")
        {
            if (evidence.Count >= 8192 || rpc.NotificationFrameBytes > 8 * 1024 * 1024 - evidenceBytes)
            {
                invalid = true;
                return;
            }
            evidenceBytes += rpc.NotificationFrameBytes;
            evidence.Add((route.Target.Root, update));
        }
        if (kind == "replay_complete")
        {
            if (complete) invalid = true;
            complete = true;
            return;
        }
        if (!complete)
        {
            if (kind is "state_update" or "session_info_update") invalid = true;
            if (kind is "user_message" or "user_message_chunk")
            {
                if (Text(update["messageId"]) is { Length: > 0 } id) previousIds.Add(id);
                else invalid = true;
            }
            return;
        }
        if (kind == "state_update")
        {
            // A paged history needs an idle resume. This observer watches
            // exactly one following turn and has no implicit permission to write.
            var clear = update["background"] is JsonArray { Count: 0 };
            if (followNext && !ready && startId is null && clear && Text(update["state"]) == "idle")
            {
                idleSeen = true;
                return;
            }
            ready = Text(update["state"]) == (steer ? "running" : "idle") && clear &&
                (!followNext || answered && idleSeen);
            if (!ready) withdrawn = true;
        }
        else if (followNext && !dispatched && kind is "user_message" or "user_message_chunk")
        {
            var id = Text(update["messageId"]);
            if (!answered || !idleSeen || string.IsNullOrWhiteSpace(id) || previousIds.Contains(id) ||
                startId is not null && (id != startId || kind == "user_message")) withdrawn = true;
            else startId = id;
        }
        else if (kind == "session_info_update")
        {
            if (Restricted(update)) withdrawn = true;
        }
        // On a join the host emits its current command catalog between the
        // replay marker and the answer. It is not a new input or an idle
        // witness. A later change still withdraws the existing permission.
        else if (!answered && kind == "available_commands_update" && update["availableCommands"] is JsonArray)
        {
            if (Restricted(update)) withdrawn = true;
        }
        // A running peer can keep typing while the letter is committed.
        // Another input, request for action or turn boundary revokes approval.
        else if (kind != "usage_update" && !(steer && kind is "agent_message" or "agent_message_chunk" or "agent_thought_chunk"
            or "tool_call" or "tool_call_update")) withdrawn = true;
    }

    bool Eligible => answered && complete && ready && !invalid && !withdrawn && !rpc.IsClosed;

    // Policy can approve exactly this outstanding letter, once, on this
    // opening. Opening a writable user tab supplies no such authorization.
    internal bool Approve(string id, long sequence) => !followNext && ApproveHead(new(id, sequence, null));

    internal bool Following(string input)
    {
        lock (gate) return followNext && Eligible && startId == input && !string.IsNullOrWhiteSpace(input);
    }

    internal bool ApproveTurn(MailboxStore mailbox, NativeMailRoute target, string pipe, string input, string id, long sequence) =>
        store == mailbox && target == route && endpoint == pipe && Following(input) &&
        ApproveHead(new(id, sequence, null));

    internal bool ApproveAssignment(MailboxStore.AcpAssignment task, long sequence) =>
        route.Sender.Participant == task.Parent && route.Target.Participant == task.Child &&
        store.AcpAssignmentCurrentForTests(task, sequence) && ApproveHead(new(task.Id, sequence, task));

    internal bool ApproveNotice(NativeAssignmentClient coordinator, string report, long sequence) =>
        ApproveHead(new("report-" + report, sequence, null, coordinator, report));

    bool ApproveHead(Permission permit)
    {
        var head = store.Read(route.Target.Participant, 0, 1, pendingOnly: true).FirstOrDefault();
        if (head is null || (string?)head["delivery"] != (steer ? "steer" : "queue") ||
            steer && (permit.Assignment is not null || permit.Report is not null) || !route.Owns(head) || (string?)head["id"] != permit.Id ||
            (long?)head["sequence"] != permit.Sequence || (bool?)head["started"] == true ||
            (head["assignmentId"] is not null) != (permit.Assignment is not null) || !permit.CanSend(route, head)) return false;
        lock (gate)
        {
            if (!Eligible || consumed || approval is not null) return false;
            approval = permit;
            return true;
        }
    }

    internal bool Disconnected => rpc.IsClosed;
    internal bool Withdrawn { get { lock (gate) return withdrawn; } }

    internal void Withdraw()
    {
        lock (gate) withdrawn = true;
    }

    internal async Task<MailboxStore.AcpClaim?> SubmitHeadAsync(CancellationToken ct, Func<bool>? stillAuthorized = null)
    {
        ct.ThrowIfCancellationRequested();
        Permission offer;
        lock (gate)
        {
            if (!Eligible || consumed || approval is not { } granted) return null;
            consumed = true;
            offer = granted;
        }
        var entry = store.Find(offer.Id);
        if (entry is null || !route.Owns(entry) || (long?)entry["sequence"] != offer.Sequence) return null;
        var body = route.Envelope(entry);
        var request = new JsonObject
        {
            ["sessionId"] = route.Target.Root,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body }),
        };

        if (steer)
            request["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = "promptRequired" },
            };

        // Commit the attempt under this RPC's writer before the first byte.
        // Changes while SQLite is busy must still be able to revoke the send.
        MailboxStore.AcpClaim? claim = null;
        bool Commit()
        {
            lock (gate) if (!Eligible) return false;
            if (stillAuthorized?.Invoke() == false || !offer.CanSend(route, entry)) return false;
            claim = store.ClaimAcpHeadForTests(route.Target.Participant, route.Target.Agent, offer.Sequence,
                offer.Assignment, offer.Report, steer);
            if (claim is null || claim.Id != offer.Id || !store.AcpClaimCurrentForTests(claim)) return false;
            lock (gate)
            {
                if (!Eligible || ct.IsCancellationRequested || stillAuthorized?.Invoke() == false) return false;
                liveStart = evidence.Count;
                dispatched = true;
                return true;
            }
        }

        JsonNode? reply;
        try
        {
            var pending = await rpc.StartForwardRequestAsync(steer ? GorynychProtocol.MethodSteering : "session/prompt",
                request, Commit, ct,
                canWithdraw: () => false);
            reply = await pending.WaitAsync(ct);
        }
        catch (JsonRpcException) when (claim is null) { return null; }
        var id = steer
            ? Text(reply?["outcome"]) == "injected" ? Text(reply?["_meta"]?[GorynychProtocol.MetaSteeringMessageId]) : null
            : Text(reply?["messageId"]);
        if (claim is null || string.IsNullOrWhiteSpace(id) ||
            previousIds.Contains(id) || !store.RecordAcpReplyForTests(claim, id))
            throw new InvalidDataException("No fresh ACP user message ID for this attempt.");
        return claim;
    }

    internal bool Confirm(string id)
    {
        if (store.Find(id) is not { } entry || !route.Owns(entry) || MailboxStore.AcpClaimOf(entry) is not { } claim ||
            claim.Agent != route.Target.Agent || Text(entry["acpSubmission"]!["messageId"]) is not { } message)
            return false;
        lock (gate)
        {
            if (!answered || invalid || !complete || dispatched && (approval?.Id != id || approval.Sequence != claim.Sequence) ||
                !NativeMailboxEvidence.Matches(dispatched ? evidence.Skip(liveStart) : evidence,
                    route.Target.Root, message, route.Envelope(entry), replay: !dispatched)) return false;
        }
        return store.ConfirmAcpInsertionForTests(claim, message);
    }

    public ValueTask DisposeAsync()
    {
        Withdraw();
        return rpc.DisposeAsync();
    }
}
