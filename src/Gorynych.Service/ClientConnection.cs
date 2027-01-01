using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Service;

/// <summary>One connected client (a GUI): the service is the ACP agent on this connection.</summary>
internal sealed class ClientConnection
{
    readonly Conductor conductor;

    public ClientConnection(Conductor conductor, JsonRpcConnection rpc)
    {
        this.conductor = conductor;
        if (conductor.NativeRuntime) nativeOpenings = new(StringComparer.Ordinal);
        Rpc = rpc;
        rpc.RequestHandler = HandleAsync;
        rpc.NotificationHandler = OnNotificationAsync;
        if (conductor.AcpV2Enabled)
        {
            rpc.RequestArrived = request =>
            {
                if (IsV2 && request.Method == AcpMethods.Agent.SessionPrompt && UpdateMetadata.Text(request.Params?["sessionId"]) is { } sessionId)
                    promptEpochs[request.Sequence] = conductor.PromptCancelEpoch(sessionId);
            };
            rpc.RequestDone = request => promptEpochs.TryRemove(request.Sequence, out _);
        }
        rpc.Log = m => ServiceLog.Warn(m);
        _ = Task.Run(SendNoticesAsync);
        _ = rpc.Completion.ContinueWith(_ => notices.Writer.TryComplete(), TaskScheduler.Default);
    }

    readonly Channel<(string Method, JsonNode? Params)> notices =
        Channel.CreateUnbounded<(string, JsonNode?)>(new UnboundedChannelOptions { SingleReader = true });

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> cancelledAt = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> promptEpochs = new();

    public JsonRpcConnection Rpc { get; }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> held = new(StringComparer.Ordinal);

    /// <summary>
    /// The sessions this client attached to and has not closed. When it goes away it lets go of
    /// each, also of one it was detached from on the way, because a request or an update to it
    /// failed before the service saw it go.
    /// </summary>
    public ICollection<string> Held => held.Keys;

    public void Hold(string sessionId) => held[sessionId] = 0;

    /// <summary>The client closed the session with <c>session/close</c>.</summary>
    public void Release(string sessionId) => held.TryRemove(sessionId, out _);

    /// <summary>Captures the prompt's cancellation order, which can outlive its RPC after v2 insertion.</summary>
    internal Func<bool> PromptCancellation(string sessionId, long sequence)
    {
        var tracked = promptEpochs.TryGetValue(sequence, out var epoch);
        return () => cancelledAt.TryGetValue(sessionId, out var at) && at > sequence ||
            tracked && conductor.PromptCancelEpoch(sessionId) != epoch;
    }

    /// <summary>The client's <c>initialize</c> params.</summary>
    public InitializeRequest? Init { get; private set; }
    public bool IsV2 { get; private set; }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonObject> v2Foreground = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> sessionLifecycles = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> closingV2 = new(StringComparer.Ordinal);

    internal SemaphoreSlim SessionLifecycle(string sessionId) => sessionLifecycles.GetOrAdd(sessionId, static _ => new(1, 1));
    internal bool IsClosingV2(string sessionId) => closingV2.ContainsKey(sessionId);
    internal void BeginV2Close(string sessionId) => closingV2[sessionId] = 0;
    internal void EndV2Close(string sessionId) => closingV2.TryRemove(sessionId, out _);

    internal async Task<JsonNode?> SendClientRequestAsync(string method, JsonNode? parameters, CancellationToken ct,
        bool foregroundCandidate = true)
    {
        if (!conductor.AcpV2Enabled || method is not (AcpMethods.Client.SessionRequestPermission or AcpMethods.Client.ElicitationCreate) ||
            parameters is not JsonObject || UpdateMetadata.Text(parameters["sessionId"]) is not { } sessionId)
            return await Rpc.SendRequestAsync(method, parameters, ct);

        var nativeRoot = conductor.RootOfSubagent(sessionId);
        var feed = conductor.Feed(nativeRoot ?? sessionId);
        var tool = parameters["toolCall"] as JsonObject;
        var toolId = UpdateMetadata.Text(tool?["toolCallId"] ?? parameters["toolCallId"]);
        var terminal = (tool?["_meta"] as JsonObject)?["terminal_info"] as JsonObject;
        var terminalId = UpdateMetadata.Text(terminal?["terminal_id"]) ??
            (tool?["content"] as JsonArray)?.OfType<JsonObject>()
                .Where(item => UpdateMetadata.Text(item["type"]) == "terminal")
                .Select(item => UpdateMetadata.Text(item["terminalId"])).FirstOrDefault();
        var approval = foregroundCandidate && nativeRoot is null && !feed.NativeHistoryOnly
            ? await feed.BeginV2ApprovalAsync(toolId, terminalId) : null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsV2) return await Rpc.SendRequestAsync(method, parameters, ct);
            if (method == AcpMethods.Client.SessionRequestPermission && parameters is JsonObject permission)
            {
                if (conductor.NativeRuntime) V2ClientProjection.CleanMeta(permission);
                else V2ClientProjection.Permission(permission, toolId is null ? null : feed.ToolTitle(toolId));
            }
            // A session close withdraws this connection's outstanding permission and form requests.
            var signal = V2RequestLifetime(sessionId);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, signal);
            try { return await Rpc.SendRequestAsync(method, parameters, request.Token); }
            catch (OperationCanceledException) when (signal.IsCancellationRequested)
            {
                return method == AcpMethods.Client.SessionRequestPermission
                    ? new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } }
                    : new JsonObject { ["action"] = "cancel" };
            }
        }
        finally
        {
            if (approval is not null) await feed.EndV2ApprovalAsync(approval);
        }
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> v2Requests = new(StringComparer.Ordinal);

    CancellationToken V2RequestLifetime(string sessionId) =>
        v2Requests.GetOrAdd(sessionId, static _ => new()).Token;

    internal async Task WithdrawV2RequestsAsync(string sessionId) =>
        await v2Requests.GetOrAdd(sessionId, static _ => new()).CancelAsync();

    internal void ResetV2Requests(string sessionId)
    {
        if (v2Requests.TryGetValue(sessionId, out var lifetime) && lifetime.IsCancellationRequested)
            v2Requests.TryRemove(new KeyValuePair<string, CancellationTokenSource>(sessionId, lifetime));
    }

    internal async Task<RequestPermissionResponse> AskPermissionAsync(RequestPermissionRequest request, CancellationToken ct)
    {
        var result = await SendClientRequestAsync(AcpMethods.Client.SessionRequestPermission, AcpJson.ToNode(request), ct);
        return AcpJson.FromNode<RequestPermissionResponse>(result ?? new JsonObject())
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{AcpMethods.Client.SessionRequestPermission}: empty result");
    }

    internal bool HasNonIdleV2State(string sessionId) =>
        v2Foreground.TryGetValue(sessionId, out var state) && UpdateMetadata.Text(state["state"]) != "idle";

    internal bool RememberV2State(string sessionId, JsonObject update)
    {
        var changed = !v2Foreground.TryGetValue(sessionId, out var previous) ||
            !JsonNode.DeepEquals(previous["state"], update["state"]) ||
            !JsonNode.DeepEquals(previous["background"], update["background"]) ||
            !JsonNode.DeepEquals(previous["_meta"]?[GorynychProtocol.MetaBackgroundKnown],
                update["_meta"]?[GorynychProtocol.MetaBackgroundKnown]);
        v2Foreground[sessionId] = update;
        return changed;
    }
    internal string? PeerMachine { get; private set; }
    readonly object initializeGate = new();

    /// <summary>
    /// The agent this connection is scoped to by <c>initialize</c>'s <c>_meta["gorynych/agent"]</c>
    /// (the stdio bridge sets it for plain ACP clients): new sessions use it, lists show only it.
    /// </summary>
    public string? AgentScope { get; private set; }

    /// <summary>
    /// The client is on the resumable link (<c>initialize</c> <c>_meta["gorynych/link"]</c>): when it
    /// goes, it may come back and resume its sessions, drafts too.
    /// </summary>
    bool OfferedLink => Init?.Meta?[GorynychProtocol.CapLink] is JsonValue v && v.TryGetValue<int>(out var version) && version >= 1;
    public bool OnLink => !IsV2 && OfferedLink;
    internal bool IsV2Bridge => IsV2 && OfferedLink;

    /// <summary>
    /// Whether the agents' requests (approvals, forms) may go to this client: not when its
    /// <c>initialize</c> <c>_meta</c> says <c>gorynych/requests: false</c> (the AHP face before it answers
    /// them), which then waits for another client to attach, as with none.
    /// </summary>
    public bool TakesRequests => !(Init?.Meta?[GorynychProtocol.MetaRequests] is JsonValue v && v.TryGetValue<bool>(out var takes) && !takes);

    /// <summary>The client shows ACP's <c>notice</c> session updates (<c>clientCapabilities.session.notices</c>); none is sent to another.</summary>
    public bool TakesNotices => IsV2 || Init?.ClientCapabilities?.Session?.Notices is not null;
    public bool TakesSubagents => IsV2 || Init?.ClientCapabilities?.Subagents is not null;
    public bool TakesTerminalOutput => Init?.ClientCapabilities?.Meta?["terminal_output"] is JsonValue v && v.TryGetValue<bool>(out var enabled) && enabled;
    internal bool ServiceGroups { get; private set; }
    internal void ProjectAttributes(JsonNode? metadata)
    {
        if (!ServiceGroups && metadata?[GorynychProtocol.MetaAttributes] is JsonObject attrs)
            metadata[GorynychProtocol.MetaAttributes] = conductor.AttributesFor(this, attrs);
    }
    void ProjectAttributes(ListSessionsResponse response)
    {
        foreach (var session in response.Sessions) ProjectAttributes(session.Meta);
    }
    internal SubagentRouting Subagents { get; } = new();

    // What this client was told of each session's interactivity (null: full): on this connection, or
    // before it, as its resumable link says when it resumes the session after a reconnect.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, SessionFeed.ReadOnlyState?> told = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the session's interactivity is news to this client: it was told another state, or
    /// none and this one is read-only (a full session is no news). Notes it as told, so a notice of
    /// it is sent to the client once.
    /// </summary>
    public bool Tell(string sessionId, SessionFeed.ReadOnlyState? state)
    {
        var news = told.TryGetValue(sessionId, out var before) ? !Equals(before, state) : state is not null;
        told[sessionId] = state;
        return news;
    }

    /// <summary>The client shows this already (its resumable link said so on a resume after a reconnect).</summary>
    public void Knows(string sessionId, SessionFeed.ReadOnlyState? state) => told[sessionId] = state;

    /// <summary>Whether this client can take <paramref name="method"/> requests from an agent.</summary>
    public bool Accepts(string method) => method switch
    {
        AcpMethods.Client.ElicitationCreate => Init?.ClientCapabilities?.Elicitation?.Form is not null,
        _ => true,
    };

    internal bool NativeSteeringIds { get; private set; }
    // A peer enrollment uses a dedicated direct connection. Its end also
    // invalidates that external coordinator's authority over this reader.
    // null until the first opening, "" on a regular multi-tab connection,
    // the selected ID on a dedicated one. Coordinate even different roots,
    // since the normal lifecycle semaphore is per session.
    string? peerRoot;

    void ChooseNativeReader(string opening)
    {
        if (!conductor.NativePilot) return;
        var prior = Interlocked.CompareExchange(ref peerRoot, opening, null);
        if (prior is not null && (prior.Length != 0 || opening.Length != 0))
            throw Conductor.NativeHistoryUnavailable();
    }

    // Restrict the isolated process to the selected root, even before a
    // client initializes or when an old catalog survives a service restart.
    bool NativeRequestAllowed(JsonRpcRequest request) => request.Method switch
    {
        V2.AcpMethods.Agent.TerminalCancel or V2.AcpMethods.Agent.ToolCallCancel => IsV2 && conductor.NativeCatalog,
        GorynychProtocol.MethodStatus or GorynychProtocol.MethodRestart or GorynychProtocol.MethodShutdown => true,
        GorynychProtocol.MethodStop or GorynychProtocol.MethodStart or GorynychProtocol.MethodDoctorStatus => conductor.NativeCatalog,
        GorynychProtocol.MethodArchive => IsV2 && conductor.NativeArchiveAvailable,
        AcpMethods.Agent.SessionSetConfigOption or "session/set_title" => IsV2 && conductor.NativeCatalog,
        AcpMethods.Agent.SessionList or AcpMethods.Agent.SessionNew => IsV2,
        AcpMethods.Agent.SessionResume => IsV2 && (conductor.NativeCatalog || conductor.SelectedNativeRoot(RequireSession(request))),
        AcpMethods.Agent.SessionPrompt or AcpMethods.Agent.SessionClose => IsV2 && NativeAction(RequireSession(request)),
        GorynychProtocol.MethodSteering => IsV2 && (conductor.NativePilot || NativeSteeringIds) && NativeAction(RequireSession(request)),
        _ => false,
    };

    // The creator can send immediately after the response delimiter.
    // Only that RPC has the pending opening. AfterNativeOpenAsync still
    // verifies ordering, successful activation and exact reader identity.
    bool NativeAction(string root) => conductor.SelectedNativeRoot(root) ||
        conductor.NativePilot && nativeOpenings?.ContainsKey(root) == true;

    async Task<JsonNode?> HandleAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (request.Method == AcpMethods.Agent.Initialize)
        {
            lock (initializeGate)
            {
                var init = request.ParamsAs<InitializeRequest>();
                var meta = init.Meta;
                if (conductor.NativeRuntime && meta?["gorynych/peer"] is not null) throw Conductor.NativeHistoryUnavailable();
                var chooseV2 = conductor.AcpV2Enabled && init.ProtocolVersion >= Gorynych.Acp.V2.AcpMethods.ProtocolVersion &&
                    meta?["gorynych/peer"] is null;
                if (chooseV2 && request.Params?["info"] is not JsonObject)
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "ACP v2 initialize requires client info.");
                if (Init is not null && (IsV2 || chooseV2 || PeerMachine is not null || meta?["gorynych/peer"] is not null))
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, "Already initialized");
                if (meta?["gorynych/peer"] is not null)
                {
                    if (meta["gorynych/peer"] is not JsonValue marker || !marker.TryGetValue<bool>(out var peer) || !peer ||
                        meta["gorynych/machine"] is not JsonValue machine || !machine.TryGetValue<string>(out var name) || name is null ||
                        !PeerConfiguration.ValidName(name))
                        throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid peer identity");
                    if (conductor.AddMachinePeer(name, this) is { } refusal)
                        throw new JsonRpcException(JsonRpcException.InvalidRequest, refusal);
                    PeerMachine = name;
                }
                else if (meta?["gorynych/machine"] is not null)
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "Machine name requires peer connection");
                Init = init;
                var requestedScope = (string?)init.Meta?[GorynychProtocol.MetaAgent];
                AgentScope = requestedScope is null ? null : conductor.OfferedAgent(requestedScope);
                if (PeerMachine is not null)
                {
                    request.AfterResult(() => { conductor.PeerConnected(PeerMachine, Rpc); return Task.CompletedTask; });
                    return new JsonObject { ["protocolVersion"] = AcpMethods.ProtocolVersion,
                        ["agentInfo"] = new JsonObject { ["name"] = "gorynych", ["version"] = AgentHost.Version },
                        ["agentCapabilities"] = new JsonObject(), ["authMethods"] = new JsonArray(),
                        ["_meta"] = new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = conductor.MachineName } };
                }
                if (requestedScope is not null && AgentScope is null)
                {
                    Init = null;
                    throw new JsonRpcException(JsonRpcException.InvalidParams, $"No offered agent for '{requestedScope}'. Pass one of: {string.Join(", ", conductor.OfferedAgents)}.");
                }
                IsV2 = chooseV2;
                NativeSteeringIds = IsV2 && (conductor.NativePilot || !IsV2Bridge && conductor.NativeDirectSteering) &&
                    request.Params?["capabilities"]?["_meta"]?[GorynychProtocol.MetaSteeringMessageId] is JsonValue ids &&
                    ids.TryGetValue<bool>(out var wantsIds) && wantsIds;
                var groupCapability = IsV2 ? request.Params?["capabilities"]?["_meta"]?[GorynychProtocol.CapServiceGroups] : Init.ClientCapabilities?.Meta?[GorynychProtocol.CapServiceGroups];
                ServiceGroups = groupCapability is JsonValue flag && flag.TryGetValue<bool>(out var serviceGroups) && serviceGroups;
                if (IsV2 && request.Params?["capabilities"]?["elicitation"]?["form"] is JsonObject)
                {
                    Init.ClientCapabilities ??= new ClientCapabilities();
                    Init.ClientCapabilities.Elicitation = new ElicitationCapabilities { Form = new ElicitationFormCapabilities() };
                }
                if (conductor.RestartingNotice() is { } restarting)
                    request.AfterResult(() => { Notify(GorynychProtocol.MethodRestarting, restarting); return Task.CompletedTask; });
            }
            return IsV2 ? InitializeV2() : AcpJson.ToNode(Initialize());
        }
        // The native catalog exposes no client MCP transports. Reject
        // unsupported offers before opening a host or resolving the root.
        if (IsV2 && conductor.NativeCatalog && request.Method is (AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionResume) &&
            request.Params is JsonObject setup && setup["mcpServers"] is not (null or JsonArray { Count: 0 }))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "This agent does not accept client MCP servers.");
        if (conductor.NativePilot && IsV2 && request.Method == AcpMethods.Agent.SessionResume)
            await conductor.AwaitPilotHostAsync(RequireSession(request), ct);
        if (conductor.NativeRuntime && !NativeRequestAllowed(request)) throw Conductor.NativeHistoryUnavailable();
        if (IsV2 && conductor.NativeCatalog && request.Method is V2.AcpMethods.Agent.TerminalCancel or V2.AcpMethods.Agent.ToolCallCancel)
            return await conductor.CancelNativeWorkAsync(this, request, ct);
        if (PeerMachine is not null && request.Method == "_gorynych/peer/sessions") return conductor.PeerSessions(request.Params);
        if (PeerMachine is not null && request.Method is "_gorynych/peer/send" or "_gorynych/peer/hold_notice") return await conductor.ReceiveMachineMessageAsync(PeerMachine, request, ct);
        if (PeerMachine is not null && request.Method == GorynychProtocol.MethodStopSession)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, Conductor.StopSessionRule);
        if (PeerMachine is not null || request.Method.StartsWith("_gorynych/peer/", StringComparison.Ordinal))
            throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
        var timing = conductor.MeasureClientOpen(request, IsV2);
        if (request.Params?["sessionId"] is JsonValue id && id.TryGetValue<string>(out var sessionId)
            && conductor.RootOfSubagent(sessionId) is not null)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "A native subagent is available through its parent session.");
        // Delete has the same request and response on both faces.
        if (IsV2 && request.Method.StartsWith("session/", StringComparison.Ordinal) && request.Method != AcpMethods.Agent.SessionDelete)
            return await HandleV2SessionAsync(request, ct, timing);
        if (request.Method == GorynychProtocol.MethodCatchUp &&
            (IsV2 || request.Params?["_meta"] is JsonObject extension && extension.ContainsKey(UpstreamV2Connection.PreviewHistory)))
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "Use session/resume with replayFrom.");
        switch (request.Method)
        {
            case GorynychProtocol.MethodPromptReceipt when IsV2Bridge:
                var active = RequireSession(request);
                if (!held.ContainsKey(active) || IsClosingV2(active))
                    throw new JsonRpcException(-32002, "Session is not active on this connection.");
                var key = PromptKey(request) ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "idempotencyKey is required.");
                return conductor.LookupPromptReceipt(active, key) is { } inserted
                    ? new JsonObject { ["messageId"] = inserted }
                    : new JsonObject();
            case GorynychProtocol.MethodPromptReceipt:
            case AcpMethods.Agent.Authenticate:
            case AcpMethods.Agent.Logout:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
            case AcpMethods.Agent.SessionList:
                var listed = await conductor.ListAsync(request.ParamsAs<ListSessionsRequest>(), ct, AgentScope);
                ProjectAttributes(listed);
                return AcpJson.ToNode(listed);
            case AcpMethods.Agent.SessionNew:
                return AcpJson.ToNode(await conductor.NewSessionAsync(this, request.ParamsAs<NewSessionRequest>(), request.AfterResult, ct));
            case AcpMethods.Agent.SessionLoad:
                return await conductor.LoadAsync(this, request.ParamsAs<LoadSessionRequest>(), request.AfterResult, ct, timing!);
            case AcpMethods.Agent.SessionResume:
                return await conductor.ResumeAsync(this, request.ParamsAs<ResumeSessionRequest>(), request.AfterResult, ct, timing!);
            case AcpMethods.Agent.SessionPrompt:
                return await conductor.PromptAsync(this, request, ct);
            case GorynychProtocol.MethodSteering:
                if (!conductor.NativeRuntime) return await conductor.SteeringAsync(this, request, ct);
                var target = RequireSession(request);
                if (!await AfterNativeOpenAsync(target, request.Sequence, ct) || !held.ContainsKey(target) || IsClosingV2(target))
                    throw AcpSteering.Refused("turnNotSteerable", "This reader has no active native opening.");
                return await conductor.SteerNativeAsync(this, request, NativeSteeringIds, ct);
            case AcpMethods.Agent.SessionClose:
                var closing = RequireSession(request);
                return await conductor.CloseAsync(this, closing, ct);
            case AcpMethods.Agent.SessionDelete:
                var deleting = RequireSession(request);
                return await conductor.DeleteAsync(deleting, ct);
            case GorynychProtocol.MethodStatus:
                // An explicit status check is a bounded recovery opportunity after storage heals.
                conductor.QueueReportDeliveries();
                return conductor.Status();
            case GorynychProtocol.MethodDoctorStatus:
                return conductor.DoctorStatus();
            case GorynychProtocol.MethodAttributesGet:
            case GorynychProtocol.MethodAttributesPatch:
            case GorynychProtocol.MethodGroupsList:
            case GorynychProtocol.MethodGroupsSet:
            case GorynychProtocol.MethodGroupsDelete:
            case GorynychProtocol.MethodGroupsMove:
                return await conductor.UiMetadataAsync(this, request.Method, request.Params, ct);
            case GorynychProtocol.MethodStop:
                ServiceLog.Info($"{Rpc.Name}: asked for a management stop");
                return await conductor.StopAsync(request);
            case GorynychProtocol.MethodStart:
                ServiceLog.Info($"{Rpc.Name}: asked to start adapters");
                return conductor.Start(request);
            // Native report-note receipts are a private conductor-to-host protocol. Never send an
            // external ACP client's request through the generic session forwarding path.
            case GorynychProtocol.MethodHostState:
            case GorynychProtocol.MethodReportNote:
            case GorynychProtocol.MethodReportNoteStatus:
            case GorynychProtocol.MethodReportNoteAck:
            case GorynychProtocol.MethodHostReportNoteAck:
            case GorynychProtocol.MethodHostReportNote:
            case GorynychProtocol.MethodHostReportNoteStatus:
            case GorynychProtocol.MethodHostReportNoteReceipt:
            case GorynychProtocol.MethodCodexProvisionalIdle:
            case GorynychProtocol.MethodHostCodexProvisionalIdle:
            case GorynychProtocol.MethodClaudePromptObservation:
            case GorynychProtocol.MethodHostClaudePromptObservation:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
            case GorynychProtocol.MethodReadReport:
                return conductor.ReadReport(request);
            case GorynychProtocol.MethodListReports:
                return conductor.ListReports(request);
            case GorynychProtocol.MethodSendMessage:
                return await conductor.SendMessageAsync(request, reply: false, ct);
            case GorynychProtocol.MethodStopSession:
                return await conductor.StopSessionAsync(request, ct);
            case GorynychProtocol.MethodListAssignments:
                return conductor.ListAssignments(request);
            case GorynychProtocol.MethodReadAssignment:
                return conductor.ReadAssignment(request);
            case GorynychProtocol.MethodUpdateAssignment:
                return conductor.UpdateAssignment(request);
            case GorynychProtocol.MethodReplyMessage:
                return await conductor.SendMessageAsync(request, reply: true, ct);
            case GorynychProtocol.MethodPeers:
                return await conductor.PeersAsync(request, ct);
            case GorynychProtocol.MethodSpawn:
                return await conductor.SpawnAsync(request, ct);
            case GorynychProtocol.MethodArchive:
                return conductor.NativeCatalog ? await conductor.ArchiveNativeAsync(this, request, ct)
                    : await conductor.ArchiveAsync(request, ct);
            case GorynychProtocol.MethodRead:
                return await conductor.ReadMethodAsync(request, ct, timing!, TakesSubagents);
            case GorynychProtocol.MethodMcpMessage:
                return await conductor.Outside.HandleAsync(this, request, ct);
            case GorynychProtocol.MethodShutdown:
                ServiceLog.Info($"{Rpc.Name}: asked the service to exit");
                _ = Task.Delay(200).ContinueWith(_ => conductor.RequestShutdown(), TaskScheduler.Default);
                return new JsonObject();
            case GorynychProtocol.MethodRestart:
                ServiceLog.Info($"{Rpc.Name}: asked the service to restart");
                return await conductor.RestartAsync(request);
            default:
                // Anything else about a session (modes, config options) goes to its agent.
                if (!IsV2 && (string?)request.Params?["sessionId"] is { } sid)
                    return await conductor.ForwardAsync(request, sid, ct);
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
        }
    }

    async Task OnNotificationAsync(string method, JsonNode? @params)
    {
        if (PeerMachine is not null)
        {
            if (method == "_gorynych/peer/sessions_changed") conductor.PeerDirectoryChanged(PeerMachine, Rpc);
            return;
        }
        if (method.StartsWith("_gorynych/peer/", StringComparison.Ordinal)) return;
        if (method is GorynychProtocol.MethodHostState or GorynychProtocol.MethodReportNote or GorynychProtocol.MethodReportNoteStatus or GorynychProtocol.MethodReportNoteAck or
            GorynychProtocol.MethodHostReportNote or GorynychProtocol.MethodHostReportNoteStatus or GorynychProtocol.MethodHostReportNoteAck or GorynychProtocol.MethodHostReportNoteReceipt or
            GorynychProtocol.MethodCodexProvisionalIdle or GorynychProtocol.MethodHostCodexProvisionalIdle or
            GorynychProtocol.MethodClaudePromptObservation or GorynychProtocol.MethodHostClaudePromptObservation) return;
        if ((string?)@params?["sessionId"] is not { } sid) return;
        if (conductor.NativeRuntime)
        {
            if (!IsV2 || !NativeAction(sid) || method != AcpMethods.Agent.SessionCancel) return;
            // Keep the relative order even while activation is pending.
            // A preceding prompt waiting on the same opening must see this
            // cancellation before it can race to dispatch.
            cancelledAt[sid] = Rpc.NotificationSequence;
            if (!await AfterNativeOpenAsync(sid, Rpc.NotificationSequence, CancellationToken.None)) return;
        }
        if (conductor.RootOfSubagent(sid) is not null || IsV2 &&
            (!held.ContainsKey(sid) || method != AcpMethods.Agent.SessionCancel)) return;
        if (method == AcpMethods.Agent.SessionCancel)
        {
            cancelledAt[sid] = Rpc.NotificationSequence;
            if (IsV2) conductor.CancelV2Prompts(sid);
        }
        try
        {
            await conductor.ForwardNotificationAsync(method, @params, sid, method == AcpMethods.Agent.SessionCancel ? "client" : "service", this);
        }
            catch (Exception e) when (e is IOException or JsonRpcException) { ServiceLog.Warn($"{method} for {sid}: {e.Message}"); }
    }

    // Between the response delimiter and AfterResult the peer can already
    // use its ID. Keep the latest opening for each explicitly selected root
    // on this RPC. An unrelated tab cannot grant or revoke another's access.
    sealed record NativeOpening(JsonRpcRequest.ResultOrder Order)
    {
        internal readonly TaskCompletionSource<bool> Active = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, NativeOpening>? nativeOpenings;

    void TrackNativeOpening(JsonRpcRequest request, string session)
    {
        if (nativeOpenings is null) return;
        var open = new NativeOpening(request.ObserveResultOrder());
        nativeOpenings[session] = open;
        request.ResponseCompleted += (error, _) =>
        {
            if (error is not null) open.Active.TrySetResult(false);
        };
        // Registered after the exact reader's activation. No response
        // writer, session or routing lock is held by a waiting caller.
        request.AfterResult(() =>
        {
            open.Active.TrySetResult(held.ContainsKey(session) && !Rpc.IsClosed);
            return Task.CompletedTask;
        });
    }

    // Another RPC can have observed this reader's reply before
    // AfterResult activates it. Await only its already registered opening.
    // A lost connection cannot keep the requesting RPC waiting.
    internal async Task AwaitNativeReaderAsync(string root, CancellationToken ct)
    {
        if (nativeOpenings?.GetValueOrDefault(root) is not { } opening)
            throw Conductor.NativeHistoryUnavailable();
        var active = opening.Active.Task;
        if (await Task.WhenAny(active, Rpc.Completion).WaitAsync(ct) != active || !await active ||
            !ReferenceEquals(nativeOpenings.GetValueOrDefault(root), opening))
            throw Conductor.NativeHistoryUnavailable();
    }

    async ValueTask<bool> AfterNativeOpenAsync(string session, long sequence, CancellationToken ct)
    {
        return nativeOpenings is not null && nativeOpenings.TryGetValue(session, out var open) && open.Order.MayPrecede(sequence) &&
            await open.Active.Task.WaitAsync(ct) && ReferenceEquals(nativeOpenings.GetValueOrDefault(session), open);
    }

    async Task<JsonNode?> HandleV2SessionAsync(JsonRpcRequest request, CancellationToken ct, SessionOpenTiming? timing)
    {
        switch (request.Method)
        {
            case AcpMethods.Agent.SessionNew:
                ChooseNativeReader("");
                var create = request with { Params = V2ClientProjection.SessionRequest(request.Params) };
                var created = await conductor.NewSessionAsync(this, create.ParamsAs<NewSessionRequest>(), request.AfterResult, ct);
                var result = V2ClientProjection.SessionResult(AcpJson.ToNode(created));
                TrackNativeOpening(request, created.SessionId);
                return result;
            case AcpMethods.Agent.SessionList:
                var list = request with { Params = V2ClientProjection.SessionRequest(request.Params ?? new JsonObject()) };
                var sessions = await conductor.ListAsync(list.ParamsAs<ListSessionsRequest>(), ct, AgentScope, v2: true);
                ProjectAttributes(sessions);
                return V2ClientProjection.SessionList(AcpJson.ToNode(sessions)!.AsObject());
            case AcpMethods.Agent.SessionPrompt:
                var sessionId = RequireSession(request);
                if (conductor.NativeRuntime && !await AfterNativeOpenAsync(sessionId, request.Sequence, ct) ||
                    !held.ContainsKey(sessionId) || IsClosingV2(sessionId))
                    throw new JsonRpcException(-32002, "Session is not active on this connection.");
                if (request.Params?["prompt"] is not JsonArray { Count: > 0 })
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "session/prompt needs a nonempty prompt.");
                var key = PromptKey(request);
                var prompt = V2ClientProjection.SessionRequest(request.Params);
                prompt.Remove("idempotencyKey");
                return await conductor.PromptV2Async(this, request with { Params = prompt }, sessionId, key, ct);
            case "session/set_title" when conductor.NativeCatalog:
                return await conductor.RenameNativeAsync(this, request, RequireSession(request), ct);
            case AcpMethods.Agent.SessionSetConfigOption:
                var configuring = RequireSession(request);
                var configGate = SessionLifecycle(configuring);
                await configGate.WaitAsync(ct);
                try
                {
                    if (conductor.NativeCatalog && !await AfterNativeOpenAsync(configuring, request.Sequence, ct) ||
                        !held.ContainsKey(configuring) || IsClosingV2(configuring))
                        throw new JsonRpcException(-32002, "Session is not active on this connection.");
                    if (conductor.NativeCatalog)
                        return await conductor.ChangeNativeSettingAsync(this, request, configuring, ct);
                    return await conductor.ForwardAsync(request with { Params = V2ClientProjection.SessionRequest(request.Params) },
                        configuring, ct, configV2: true);
                }
                finally { configGate.Release(); }
            case AcpMethods.Agent.SessionResume:
                var peer = conductor.CheckNativePeers(this, RequireSession(request), request.Params?["mcpServers"]);
                var parameters = V2ClientProjection.SessionRequest(request.Params);
                var resume = (request with { Params = parameters }).ParamsAs<ResumeSessionRequest>();
                if (peer is not null && parameters["replayFrom"] is null) throw Conductor.NativeHistoryUnavailable();
                if (parameters["replayFrom"] is { } replay)
                {
                    if (replay is not JsonObject || UpdateMetadata.Text(replay["type"]) != "start")
                        throw new JsonRpcException(JsonRpcException.InvalidParams, "Unsupported or malformed replayFrom. Expected type start.");
                    resume.Meta ??= [];
                    resume.Meta[GorynychProtocol.MetaReplayFrom] = new JsonObject { ["type"] = "start" };
                }
                var resumeGate = SessionLifecycle(resume.SessionId);
                using (timing?.Measure(SessionOpenTiming.Phase.Queue)) await resumeGate.WaitAsync(ct);
                try
                {
                    if (!held.ContainsKey(resume.SessionId)) ResetV2Requests(resume.SessionId);
                    ChooseNativeReader(peer is null ? "" : resume.SessionId);
                    JsonObject resumed;
                    try
                    {
                        resumed = V2ClientProjection.SessionResult(await conductor.ResumeAsync(this, resume, request.AfterResult, ct, timing!, peer));
                    }
                    catch
                    {
                        if (peer is not null) Interlocked.Exchange(ref peerRoot, null);
                        throw;
                    }
                    TrackNativeOpening(request, resume.SessionId);
                    return resumed;
                }
                finally { resumeGate.Release(); }
            case AcpMethods.Agent.SessionClose:
                var closing = RequireSession(request);
                if (conductor.RootOfSubagent(closing) is not null)
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "Close the parent session to stop its subagents.");
                if (conductor.NativeRuntime && !await AfterNativeOpenAsync(closing, request.Sequence, ct))
                    return new JsonObject();
                var closeGate = SessionLifecycle(closing);
                await closeGate.WaitAsync(ct);
                try
                {
                    if (held.ContainsKey(closing))
                    {
                        BeginV2Close(closing);
                        try
                        {
                            if (Volatile.Read(ref peerRoot) == closing)
                            {
                                // This dedicated connection is leaving. It
                                // must never cancel an editor's current turn.
                                await WithdrawV2RequestsAsync(closing);
                                await conductor.Feed(closing).DetachV2Async(this, ct);
                                await conductor.CloseAsync(this, closing, ct);
                                request.AfterResult(() => Rpc.DisposeAsync().AsTask());
                            }
                            else await conductor.CloseV2Async(this, closing, ct);
                        }
                        finally
                        {
                            EndV2Close(closing);
                            if (held.ContainsKey(closing)) ResetV2Requests(closing);
                        }
                    }
                    return new JsonObject();
                }
                finally { closeGate.Release(); }
            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not available on the v2 client face: {request.Method}");
        }
    }

    JsonObject InitializeV2()
    {
        var initialize = Initialize();
        var legacy = AcpJson.ToNode(initialize)!.AsObject();
        var capabilities = initialize.AgentCapabilities!;
        var extensions = capabilities.Meta!;
        extensions.Remove(GorynychProtocol.CapLink);
        if (conductor.NativeRuntime)
        {
            extensions.Clear();
            if (conductor.NativePilot || NativeSteeringIds)
            {
                extensions[GorynychProtocol.MetaSteeringEcho] = true;
                if (NativeSteeringIds) legacy["_meta"]![GorynychProtocol.MetaSteeringMessageId] = true;
            }
            else legacy["_meta"]?.AsObject().Remove(GorynychProtocol.MetaSteering);
            if (conductor.NativeArchiveAvailable)
            {
                extensions[GorynychProtocol.MetaArchive] = true;
                extensions[GorynychProtocol.MetaSessionsChanged] = true;
            }
            else legacy["_meta"]?.AsObject().Remove(GorynychProtocol.MetaArchive);
        }
        else
        {
            extensions[GorynychProtocol.MetaSteeringEcho] = true;
            if (IsV2Bridge) extensions[GorynychProtocol.CapPromptReceipt] = true;
        }
        V2ClientProjection.CleanMeta(legacy);

        // List, resume (including replay) and close are part of the v2 session baseline.
        var prompt = capabilities.PromptCapabilities;
        var session = new V2.SessionCapabilities
        {
            Title = conductor.NativeCatalog ? new JsonObject() : null,
            Prompt = conductor.NativeRuntime && !conductor.NativeCatalog ? null : new V2.PromptCapabilities
            {
                Image = prompt?.Image == true ? new V2.PromptImageCapabilities() : null,
                Audio = prompt?.Audio == true ? new V2.PromptAudioCapabilities() : null,
                EmbeddedContext = prompt?.EmbeddedContext == true ? new V2.PromptEmbeddedContextCapabilities() : null,
            },
            // Stdio is implicit in v1. V2 advertises it explicitly and has no SSE transport.
            Mcp = conductor.NativeRuntime ? null : new V2.McpCapabilities
            {
                Stdio = new V2.McpStdioCapabilities(),
                Http = capabilities.McpCapabilities?.Http == true ? new V2.McpHttpCapabilities() : null,
            },
            Delete = !conductor.NativeRuntime && capabilities.SessionCapabilities?.Delete is not null ? new V2.SessionDeleteCapabilities() : null,
        };
        return new JsonObject
        {
            ["protocolVersion"] = V2.AcpMethods.ProtocolVersion,
            ["info"] = legacy["agentInfo"]?.DeepClone(),
            ["capabilities"] = new JsonObject
            {
                ["session"] = JsonSerializer.SerializeToNode(session, V2.AcpV2JsonContext.Default.SessionCapabilities),
                ["_meta"] = extensions,
            },
            ["_meta"] = legacy["_meta"]?.DeepClone(),
        };
    }

    InitializeResponse Initialize() => new()
    {
        ProtocolVersion = (ushort)Math.Min((int)(Init?.ProtocolVersion ?? AcpMethods.ProtocolVersion), AcpMethods.ProtocolVersion),
        AgentInfo = new Implementation
        {
            Name = "gorynych",
            Title = AgentScope is { } scope && conductor.Agents.TryGetValue(scope, out var host) ? $"Gorynych: {host.DisplayName}" : "Gorynych",
            Version = AgentHost.Version,
        },
        AgentCapabilities = new AgentCapabilities
        {
            LoadSession = true,
            PromptCapabilities = AgentScope is { } agent && conductor.Agents.TryGetValue(agent, out var scoped)
                ? scoped.PromptCapabilities
                : new PromptCapabilities { Image = false, Audio = false, EmbeddedContext = false },
            SessionCapabilities = new SessionCapabilities
            {
                List = new SessionListCapabilities(),
                Resume = new SessionResumeCapabilities(),
                Close = new SessionCloseCapabilities(),
                Delete = new SessionDeleteCapabilities(),
            },
            // ACP's extensibility rules advertise custom capabilities in the capability object's _meta.
            Meta = Extensions(),
        },
        AuthMethods = [],
        Meta = ResultMeta(),
    };

    /// <summary>The service's extension flags, advertised in <c>agentCapabilities._meta</c>.</summary>
    JsonObject Extensions()
    {
        var flags = DeprecatedFlags();
        flags[GorynychProtocol.CapSessionAttributes] = true;
        flags[GorynychProtocol.CapGroups] = true;
        flags[GorynychProtocol.CapServiceGroups] = true;
        flags[GorynychProtocol.CapReportRetrieval] = true;
        flags[GorynychProtocol.CapAssignments] = true;
        flags[GorynychProtocol.CapAssignmentDiagnostics] = true;
        flags[GorynychProtocol.CapLink] = GorynychProtocol.LinkVersion;
        flags[GorynychProtocol.MetaSessionState] = 1;
        flags[GorynychProtocol.CapSharedRequests] = 1;
        return flags;
    }

    /// <summary>The flags that were in the result's <c>_meta</c> before they moved.</summary>
    static JsonObject DeprecatedFlags() => new()
    {
        [GorynychProtocol.MetaSessionsChanged] = true,
        [GorynychProtocol.MetaArchive] = true,
    };

    /// <summary>The <c>initialize</c> result's <c>_meta</c>: data about the service, not flags.</summary>
    JsonObject ResultMeta()
    {
        var meta = new JsonObject
        {
            [GorynychProtocol.MetaServiceId] = conductor.ServiceId,
            [GorynychProtocol.MetaAgents] = new JsonArray(conductor.OfferedAgents
                .Select(name => conductor.Agents[name])
                .Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["displayName"] = a.DisplayName }).ToArray()),
            // The shared ACP v1 steering extension, at the top level as its agreed wire shape says.
            [GorynychProtocol.MetaSteering] = new JsonObject { ["supported"] = true },
        };
        // Deprecated: the flags' old place, kept for one release for clients built before they moved.
        foreach (var (key, value) in DeprecatedFlags()) meta[key] = value?.DeepClone();
        return meta;
    }

    static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Queues a notification that belongs to no session, such as <c>_gorynych/sessions_changed</c>.
    /// Never blocks: each client has its own queue and sender, so a client that is slow or broken
    /// delays and stops only its own notices, which keep their order.
    /// </summary>
    public void Notify(string method, JsonNode? @params) { if (PeerMachine is null) notices.Writer.TryWrite((method, @params)); }

    async Task SendNoticesAsync()
    {
        await foreach (var (method, @params) in notices.Reader.ReadAllAsync())
        {
            if (Rpc.IsClosed) continue; // drain without sending
            try
            {
                await Rpc.SendNotificationAsync(method, @params).WaitAsync(NotifyTimeout);
            }
            catch (TimeoutException)
            {
                // A client that stops reading for 15 seconds is disconnected, as for session updates.
                ServiceLog.Warn($"{Rpc.Name}: not reading; disconnecting it");
                _ = Rpc.DisposeAsync().AsTask();
            }
            catch (Exception e)
            {
                if (e is not (IOException or OperationCanceledException or ObjectDisposedException))
                    ServiceLog.Warn($"{Rpc.Name}: {method} not sent: {e.Message}");
            }
        }
    }

    static string? PromptKey(JsonRpcRequest request)
    {
        if (request.Params?["idempotencyKey"] is not { } value) return null;
        var key = UpdateMetadata.Text(value);
        if (key is null || key.Length == 0 || key.EnumerateRunes().Count() > 255)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "idempotencyKey must be a nonempty string of up to 255 characters.");
        return key;
    }

    static string RequireSession(JsonRpcRequest request) =>
        (string?)request.Params?["sessionId"] ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "sessionId is required");
}
