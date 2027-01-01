using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Upstream;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Service;

/// <summary>Keeps the native ACP connection inside the adapter lifetime, including conductor reattachment.</summary>
internal sealed class UpstreamV2Adapter(UpstreamAdapter adapter, bool preferV2 = true) : IAgentAdapter, IGenerationIdentity
{
    public string Name => adapter.Name;
    internal bool PrefersV2 => preferV2;
    internal NativeIngress? Ingress { get; init; }
    internal Hosts.NativeHostShadow? Shadow { get; } = preferV2 ? new() : null;
    public string DisplayName => adapter.DisplayName;
    public PromptCapabilities PromptCapabilities => adapter.PromptCapabilities;
    public string? GenerationIdentity => adapter.GenerationIdentity;
    public void RefreshGenerationIdentity() => adapter.RefreshGenerationIdentity();

    public async Task<AgentInstance> StartAsync(CancellationToken ct) =>
        Project(await adapter.StartAsync(ct), Name, preferV2: preferV2, shadow: Shadow, ingress: Ingress,
            nativePermissions: Ingress is not null);

    internal static AgentInstance Project(AgentInstance native, string name, TimeProvider? time = null,
        bool preferV2 = true, Func<string, bool?>? holder = null, Action<NativeSessionUpdate>? observeNative = null,
        Action<NativePromptBinding>? observeBinding = null, Hosts.NativeHostShadow? shadow = null, NativeIngress? ingress = null,
        bool nativePermissions = false)
    {
        var link = new DuplexLink();
        var (input, output) = link.AgentEnd;
        var local = new JsonRpcConnection(input, output, name + " compatibility");
        var upstream = new JsonRpcConnection(native.Input, native.Output, name + " upstream");
        var pid = native.NativeProcessId;
        var clock = time ?? TimeProvider.System;
        var claude = new ClaudeSessionWriters(ClaudeSessionWriters.DefaultDirectory(), pid);
        var codex = new CodexThreadHolders(CodexThreadHolders.DefaultDirectory(), () => pid is { } own ? [own] : []);
        holder ??= name == "claude-acp" ? id => claude.IsHeld(id, clock.GetUtcNow()) : codex.IsHeld;
        var connection = new UpstreamV2Connection(local, upstream, name, clock, preferV2, holder)
        {
            ObserveNative = observeNative, ObserveBinding = observeBinding, Shadow = shadow, Ingress = ingress,
            NativePermissions = nativePermissions,
        };
        connection.Start();

        var service = link.ClientEnd;
        var closeGate = new object();
        Task? closeTask = null;
        return new AgentInstance(service.Input, service.Output, RelayExitAsync(),
            async () =>
            {
                await CloseLocalAsync();
                await upstream.DisposeAsync();
                await native.DisposeAsync();
            });

        async Task RelayExitAsync()
        {
            var first = await Task.WhenAny(native.Exited, upstream.Completion, local.Completion);
            // Process exit can be observed before the stdout reader sees the last frames.
            if (first == native.Exited && connection.BuffersSteering)
                await Task.WhenAny(upstream.Completion, local.Completion, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await CloseLocalAsync();
        }

        Task CloseLocalAsync()
        {
            lock (closeGate) return closeTask ??= CloseCoreAsync();
        }

        async Task CloseCoreAsync()
        {
            connection.StopReading();
            var flush = connection.FlushSteeringOnCloseAsync();
            try
            {
                if (await Task.WhenAny(flush, Task.Delay(TimeSpan.FromSeconds(2))) != flush)
                    ServiceLog.Warn($"{name}: abandoning held steering updates on close: the link did not drain");
            }
            finally { await local.DisposeAsync(); }
            try { await flush; }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}

/// <summary>One ordered observation on a negotiated adapter connection. IDs are local to
/// this connection and route. The observer owns its copy of the native patch.</summary>
internal readonly record struct NativeSessionUpdate(string SessionId, string? OwnerSessionId, JsonObject Update)
{
    public bool History { get; init; }
    // Only the host can identify a reset during an admitted tool refresh.
    internal bool PeerReset { get; init; }
    internal long Position { get; init; }
    // A connection-local interval, never a durable execution ID. A gap breaks attribution.
    public Guid? ForegroundInterval { get; init; }
}

internal readonly record struct NativePromptBinding(string SessionId, string? ServiceMessageId,
    string NativeMessageId, Guid? ForegroundInterval);

/// <summary>Projects a negotiated ACP connection onto the host's v1 adapter contract.</summary>
internal sealed partial class UpstreamV2Connection(JsonRpcConnection local, JsonRpcConnection upstream, string name,
    TimeProvider? clock = null, bool preferV2 = true, Func<string, bool?>? writerHeld = null)
{
    // Observe before echo suppression and legacy conversion. This tap carries no authority
    // to commit, submit or acknowledge input. No payload copy on the normal path.
    internal NativeIngress? Ingress { get; init => field = value?.Claim(); }
    internal bool NativePermissions { get; init; }
    internal Action<NativeSessionUpdate>? ObserveNative { get; init; }
    internal Hosts.NativeHostShadow? Shadow { get; init; }
    internal Action<NativePromptBinding>? ObserveBinding { get; init; }

    internal static string UninsertedMailboxReason(string sessionId) =>
        $"Not delivered: {sessionId} dropped pending input before taking the message (it was stopped or closed). Send it again if it still applies.";
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, UpstreamV2Session> sessions = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> openSessions = new(StringComparer.Ordinal);
    readonly SubagentRouting subagents = new();
    readonly Lock nativeRoutes = new();
    readonly ConcurrentDictionary<string, PromptWrite> promptWrites = new(StringComparer.Ordinal);
    readonly string peerStream = Guid.NewGuid().ToString("N");
    readonly SemaphoreSlim projectionGate = new(1, 1);
    sealed class TitleResponseBoundary
    {
        public volatile bool Received;
        public readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    readonly ConcurrentDictionary<string, TitleResponseBoundary> titleResponses = new(StringComparer.Ordinal);
    UpstreamAcpHandshake? handshake;
    bool peerTerminal;
    const string SteeringMessageId = GorynychProtocol.MetaSteeringMessageId;
    bool steeringMessageIds;
    bool v2Steering;
    bool steeringClosing;
    static readonly TimeSpan SteerHoldLimit = TimeSpan.FromSeconds(2);
    sealed record PromptWrite(long Sequence)
    {
        public readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    bool IsV2 => Volatile.Read(ref handshake) is UpstreamAcpHandshake.Version2;
    public bool BuffersSteering => IsV2 && v2Steering;
    const string Initialize = AcpMethods.Agent.Initialize;
    const string Update = AcpMethods.Client.SessionUpdate;

    UpstreamV2Session Session(string id) => sessions.GetOrAdd(id, _ => new());

    public void Start()
    {
        local.RequestHandler = RequestWithReadFallbackAsync;
        local.RequestArrived = request =>
        {
            if (request.Method == AcpMethods.Agent.SessionPrompt && UpdateMetadata.Text(request.Params?["sessionId"]) is { } id)
            {
                if (Ingress?.IsKeyRoot(id) == true)
                    (nativeWrites ??= new()).Arrived(request.Sequence);
                else promptWrites.TryAdd(id, new PromptWrite(request.Sequence));
            }
        };
        local.NotificationHandler = async (method, args) =>
        {
            if (method == AcpMethods.Agent.SessionCancel && UpdateMetadata.Text(args?["sessionId"]) is { } id)
            {
                if (nativeWrites is not null && Ingress?.IsKeyRoot(id) == true)
                    await nativeWrites.ThroughLatest();
                else if (promptWrites.TryGetValue(id, out var write)) await write.Written.Task;
            }
            await upstream.SendNotificationAsync(method, args);
        };
        upstream.RequestArrived = request =>
        {
            if (IsV2 && !NativePermissions && request.Method == AcpMethods.Client.SessionRequestPermission &&
                request.Params is JsonObject permission && UpdateMetadata.Text(permission["sessionId"]) is { } id &&
                openSessions.ContainsKey(subagents.RootOf(id) ?? id))
                Session(id).ProjectPermission(permission);
        };
        upstream.RequestHandler = ClientRequestAsync;
        upstream.NotificationHandler = ClientNotificationAsync;
        local.Log = upstream.Log = ServiceLog.Warn;
        upstream.Start();
        local.Start();
    }

    async Task<JsonNode?> AgentRequestAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (request.Method == Initialize)
        {
            var v1 = request.ParamsAs<InitializeRequest>();
            if (!preferV2)
            {
                var response = await upstream.SendRequestAsync(Initialize,
                    UpstreamAcpHandshake.OfferReadCursors(request.Params!.DeepClone().AsObject()), ct);
                if (response?["_meta"] is JsonObject oneMeta) oneMeta.Remove(PromptAcceptance);
                ReadCapabilities(response?["_meta"]);
                if (response is JsonObject legacy)
                    UpstreamAcp.MarkOptions(legacy, legacy["agentCapabilities"]?["sessionCapabilities"]?["options"] is JsonObject);
                return AdvertiseCatchUp(response);
            }
            var meta = v1.ClientCapabilities?.Meta?.DeepClone().AsObject();
            // AIR is a v1 fallback. Codex treats session/delete as archive when the v2 client declares AIR.
            if (meta?["jetbrains"] is JsonObject jetbrains)
            {
                jetbrains.Remove("air");
                if (jetbrains.Count == 0) meta.Remove("jetbrains");
            }
            if (name == "codex-acp" || NativePermissions && Ingress is not null && name == "claude-acp")
                (meta ??= new JsonObject())[SteeringMessageId] = true;
            var v2 = new V2.ClientCapabilities { Meta = meta is { Count: > 0 } ? meta : null };
            // Both versions support the ordinary form elicitation that the conductor relays.
            if (v1.ClientCapabilities?.Elicitation?.Form is not null)
                v2.Elicitation = new V2.ElicitationCapabilities { Form = new V2.ElicitationFormCapabilities() };
            var acceptsPeerTerminal = v1.Meta?[GorynychProtocol.CapPeerTerminalReceiver] is JsonValue receiver &&
                receiver.TryGetValue<bool>(out var enabled) && enabled;
            v1.Meta?.Remove(GorynychProtocol.CapPeerTerminalReceiver);
            var selected = await UpstreamAcpHandshake.InitializeAsync(upstream, v1, v2, ct, offerReadCursors: true);
            ReadCapabilities(selected switch
            {
                UpstreamAcpHandshake.Version1 one => one.Response.Meta,
                UpstreamAcpHandshake.Version2 two => two.Response.Meta,
                _ => null,
            });
            peerTerminal = name == "claude-acp" && acceptsPeerTerminal && selected is UpstreamAcpHandshake.Version2;
            var projected = selected switch
            {
                UpstreamAcpHandshake.Version1 one => AcpJson.ToNode(one.Response),
                UpstreamAcpHandshake.Version2 two => UpstreamV2Projection.Initialize(two.Response, peerTerminal),
                _ => throw new InvalidOperationException("Unknown upstream ACP version"),
            };
            if (selected is UpstreamAcpHandshake.Version1 && projected?["_meta"] is JsonObject legacyMeta)
                legacyMeta.Remove(PromptAcceptance);
            v2Steering = selected is UpstreamAcpHandshake.Version2 && AcpSteering.Supports(projected);
            if (projected?["_meta"] is JsonObject localMeta)
            {
                localMeta.Remove(WorkCancel);
                localMeta.Remove(OrderedSettings);
                if (selected is UpstreamAcpHandshake.Version2 && Ingress is { FullCatalog: true })
                {
                    localMeta[WorkCancel] = true;
                    localMeta[OrderedSettings] = true;
                }
            }
            if (v2Steering && projected?["_meta"] is JsonObject extensions)
            {
                steeringMessageIds = extensions[SteeringMessageId] is JsonValue flag && flag.TryGetValue<bool>(out var ids) && ids;
                if (!NativePermissions || Ingress is null || !steeringMessageIds) extensions.Remove(SteeringMessageId);
            }
            UpstreamAcp.MarkOptions(projected!.AsObject(), selected.SupportsOptions);
            Volatile.Write(ref handshake, selected);
            ServiceLog.Info($"{name}: negotiated upstream ACP v{(IsV2 ? 2 : 1)}");
            return AdvertiseCatchUp(projected);
        }
        var parameters = request.Params as JsonObject;
        var sessionId = UpdateMetadata.Text(parameters?["sessionId"]);
        if (Ingress is not null && request.Method is V2.AcpMethods.Agent.TerminalCancel or V2.AcpMethods.Agent.ToolCallCancel)
            return await ForwardNativeCancelAsync(request.Method, parameters, sessionId, ct);
        if (Ingress is { FullCatalog: true } && sessionId is not null &&
            request.Method is AcpMethods.Agent.SessionSetConfigOption or "session/set_title")
            return await ForwardNativeSettingAsync(request.Method, sessionId, parameters!, ct);
        if (request.Method == GorynychProtocol.MethodSteering && NativePermissions && Ingress is not null)
            return await ForwardNativeSteerAsync(parameters, sessionId, ct);
        if (Ingress is not null && request.Method == AcpMethods.Agent.SessionList &&
            parameters?["_meta"] is JsonObject listing && listing.Remove(Hosts.NativeHostRead.Key, out var purpose))
            return await ListPilotAsync(parameters, listing, purpose, ct);
        if (Ingress is not null && request.Method == AcpMethods.Agent.SessionNew &&
            parameters?["_meta"] is JsonObject creation &&
            creation.Remove(Hosts.NativeHostRead.Key, out var reservation))
            return UpdateMetadata.Text(reservation) == "pilot"
                ? await CreatePilotAsync(request, parameters, creation, ct)
                : await CreateWithKeysAsync(request, parameters, creation, reservation, ct);
        if (request.Method == AcpMethods.Agent.SessionPrompt && sessionId is not null)
        {
            try
            {
                if (nativeWrites is not null && Ingress?.IsKeyRoot(sessionId) == true)
                {
                    await nativeWrites.Before(request.Sequence);
                    if (parameters!.ContainsKey("idempotencyKey"))
                        return await SubmitNativeKeyAsync(sessionId, request, ct);
                }
                if (Ingress is not null && parameters!.ContainsKey("idempotencyKey"))
                    throw Conductor.NativeHistoryUnavailable();
                return IsV2
                    ? await PromptAsync(Session(sessionId), sessionId, request, ct)
                    : await SendPromptAsync(sessionId, request, ct);
            }
            finally { PromptWritten(sessionId, request.Sequence); }
        }
        if (preferV2 && request.Method == "session/set_title" && sessionId is not null)
        {
            var boundary = new TitleResponseBoundary();
            if (!titleResponses.TryAdd(sessionId, boundary))
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "A title write is already pending.");
            void Release()
            {
                titleResponses.TryRemove(sessionId, out _);
                boundary.Written.TrySetResult();
            }
            request.AfterResult(() => { Release(); return Task.CompletedTask; });
            try
            {
                var titleResult = await upstream.StartRequestWithResultObserverAsync(request.Method, request.Params,
                    _ => boundary.Received = true, ct);
                return await titleResult;
            }
            catch
            {
                Release();
                throw;
            }
        }
        if (!IsV2) return await upstream.SendRequestAsync(request.Method, request.Params, ct);
        if (request.Method == GorynychProtocol.MethodSteering)
        {
            if (!v2Steering)
                throw AcpSteering.Refused("notSupported", "The upstream ACP v2 connection has no insert-only steering operation.");
            if (sessionId is not null && parameters?["prompt"] is JsonArray { Count: > 0 } blocks &&
                UpdateMetadata.Text(parameters["_meta"]?[GorynychProtocol.MetaMessageId]) is { Length: > 0 } messageId)
                return await SteerAsync(Session(sessionId), request, blocks, messageId, ct);
        }

        switch (request.Method)
        {
            case AcpMethods.Agent.SessionLoad when sessionId is not null:
                return await LoadAsync(Session(sessionId), parameters!, request, ct);
            case "session/options":
                return UpstreamV2Projection.ConfigResult(await upstream.SendRequestAsync(request.Method, parameters, ct));
            case AcpMethods.Agent.SessionSetConfigOption:
            case AcpMethods.Agent.SessionSetMode:
            case "session/set_model":
                var change = UpstreamV2Projection.ConfigRequest(request.Method, parameters);
                var configured = await upstream.SendRequestAsync(V2.AcpMethods.Agent.SessionSetConfigOption, change, ct);
                return UpstreamV2Projection.ConfigResult(configured);
        }

        if (request.Method is AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionResume)
        {
            UpstreamV2Projection.UpgradeMcpServers(parameters);
            if (Ingress is { FullCatalog: true } && parameters?["mcpServers"] is JsonArray { Count: > 0 } tools)
                NativePeerApprovals.Automatic(tools);
            var opening = sessionId is not null && openSessions.TryAdd(sessionId, 0);
            try
            {
                var opened = await upstream.SendRequestAsync(request.Method, request.Params, ct);
                var id = sessionId ?? UpdateMetadata.Text(opened?["sessionId"]);
                if (id is not null && openSessions.TryAdd(id, 0) && request.Method == AcpMethods.Agent.SessionNew &&
                    NativePermissions && Ingress is not null && v2Steering && steeringMessageIds)
                    Session(id).FollowCreation();
                return OpenResult(opened, id, request);
            }
            catch
            {
                if (opening) ForgetSession(sessionId!);
                throw;
            }
        }

        JsonNode? result;
        if (Ingress is { } ingress && request.Method == AcpMethods.Agent.SessionClose &&
            parameters?["_meta"] is JsonObject close && close.Remove(Hosts.NativeHostRead.Key, out var raw))
        {
            if (sessionId is null || Hosts.NativeHostRead.InputCursor(raw, sessionId) is not { } cursor)
                return Hosts.NativeHostRead.ViewerCloseRefused();
            if (close.Count == 0) parameters.Remove("_meta");
            // New work may already be visible in the host while the service
            // still sees idle. Check under the actual upstream writer.
            bool admitted = false;
            try
            {
                await upstream.ForwardRequestAsync(request.Method, parameters, () => admitted = ingress.Unchanged(cursor), ct);
            }
            catch (JsonRpcException) when (!admitted) { return Hosts.NativeHostRead.ViewerCloseRefused(); }
            result = new JsonObject(); // Never copy an agent's private-looking outcome into the host reply.
        }
        else result = await upstream.SendRequestAsync(request.Method, request.Params, ct);
        if (sessionId is not null && request.Method is AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete)
        {
            if (v2Steering && sessions.TryGetValue(sessionId, out var closing)) await FinishSteerBufferAsync(closing);
            ForgetSession(sessionId);
        }
        return result;
    }

    // The catalog bypasses the legacy update queue. Preserve the position
    // of commands returned inline relative to later command replacements.
    void PublishNativeCommands(string root, JsonNode? reply)
    {
        if (Ingress is { FullCatalog: true } ingress && reply is JsonObject obj &&
            obj["availableCommands"] is JsonArray commands)
        {
            obj.Remove("availableCommands");
            ingress.Append(new(root, null, new JsonObject
            {
                ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = commands,
            }));
        }
    }

    JsonNode? OpenResult(JsonNode? result, string? id, JsonRpcRequest request)
    {
        UpstreamV2Projection.ConfigResult(result);
        if (id is not null && result?["availableCommands"] is JsonArray commands)
        {
            var update = new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = commands.DeepClone() };
            request.AfterResult(() => SendUpdateAsync(id, update));
        }
        if (result is JsonObject obj)
        {
            obj.Remove("availableCommands");
            UpstreamV2Projection.AddModes(obj);
        }
        return result;
    }

    bool RequestsNativeHistory(JsonObject parameters) => Ingress is not null && parameters["_meta"] is JsonObject options &&
        (options[Hosts.NativeHostRead.Key] is JsonValue flag &&
            (flag.TryGetValue<bool>(out var enabled) && enabled || UpdateMetadata.Text(flag) == "follow") ||
            Hosts.NativeHostRead.RelayId(options[Hosts.NativeHostRead.Key]) is not null);

    async Task<JsonNode?> LoadAsync(UpstreamV2Session session, JsonObject parameters, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = (string)parameters["sessionId"]!;
        if (v2Steering) await FinishSteerBufferAsync(session);
        // Private load option on the test host link only. Do not send it to the agent.
        var requestStart = RequestsNativeHistory(parameters);
        var option = requestStart ? parameters["_meta"]?[Hosts.NativeHostRead.Key] : null;
        var transfer = Hosts.NativeHostRead.RelayId(option);
        var follow = transfer is not null || UpdateMetadata.Text(option) == "follow";
        NativeIngress.Relay? relay = null;
        bool accepted = false;
        if (requestStart) parameters["_meta"]!.AsObject().Remove(Hosts.NativeHostRead.Key);
        NativeIngress.Cursor? after = null;
        Task? replay = null;
        bool opening;
        Action? acceptReplay = null;
        // A direct opening and a child's first announcement compete for
        // the same address. Register the marker and root together.
        lock (nativeRoutes)
        {
            if (follow && subagents.RootOf(sessionId) is not null) throw Conductor.NativeHistoryUnavailable();
            if (transfer is { } id)
                relay = Ingress!.StagePeerRefresh(sessionId, id, openSessions.ContainsKey(sessionId));
            if (relay is null)
            {
                replay = session.BeginReplay(follow);
                try
                {
                    if (transfer is { } startId)
                        relay = Ingress!.StartRelay(sessionId, startId, openSessions.ContainsKey(sessionId));
                    else acceptReplay = Ingress?.BeginReplay(sessionId, out after, follow);
                }
                catch { session.EndReplay(false); throw; }
            }
            opening = openSessions.TryAdd(sessionId, 0);
        }
        void ResetChildren()
        {
            if (name == "codex-acp" || Ingress is not null || ObserveNative is not null || ObserveBinding is not null || Shadow?.Current is not null)
                foreach (var (child, projected) in sessions)
                    if (subagents.RootOf(child) == sessionId) projected.ResetReplayCompletion();
        }
        // The adapter can still report a live update on the original
        // subscription while this request waits behind a different write.
        // Begin classifying history only after that final admission.
        bool BeginRefresh()
        {
            lock (nativeRoutes)
            {
                if (!openSessions.ContainsKey(sessionId) || sessions.GetValueOrDefault(sessionId) != session ||
                    !Ingress!.AdmitPeerRefresh(relay!)) return false;
                replay = session.BeginReplay(follow);
                ResetChildren();
                return true;
            }
        }
        if (replay is not null) ResetChildren();
        try
        {
            parameters["replayFrom"] = new JsonObject { ["type"] = "start" };
            UpstreamV2Projection.UpgradeMcpServers(parameters);
            JsonNode? result;
            if (requestStart)
            {
                // Check on the ordered RPC reader. A late marker must not turn
                // a successful but incomplete response into a complete opening.
                bool marked = false;
                void Receipt(JsonNode? reply)
                {
                    marked = replay?.IsCompletedSuccessfully == true;
                    if (relay is not null)
                    {
                        Ingress!.EndRelay(relay, marked,
                            reply is JsonObject answer ? Conductor.ReadOnlyOf(answer["_meta"]) : null);
                        marked &= !relay.Failed;
                        after = relay.End;
                    }
                    else if (follow) marked &= after is { } cursor && Ingress!.SealFollowReply(cursor);
                    if (follow && marked)
                    {
                        session.NativeReplayAnswered();
                        PublishNativeCommands(sessionId, reply);
                    }
                }
                if (relay is not null && parameters["mcpServers"] is JsonArray { Count: > 0 } tools)
                {
                    if (relay.Idle is null && !(relay.Automatic && opening && !relay.Repeat))
                        throw Conductor.NativeHistoryUnavailable();
                    if (Ingress is { FullCatalog: true }) NativePeerApprovals.Automatic(tools);
                }
                var pending = relay?.Idle is not null
                    ? await upstream.StartForwardRequestAsync(V2.AcpMethods.Agent.SessionResume, parameters,
                        BeginRefresh, ct, Receipt)
                    : await upstream.StartRequestWithResultObserverAsync(V2.AcpMethods.Agent.SessionResume,
                        parameters, Receipt, ct);
                result = await pending;
                if (!marked || result is not JsonObject)
                    throw new JsonRpcException(JsonRpcException.InternalError, "Incomplete native replay response.");
            }
            else
            {
                result = await upstream.SendRequestAsync(V2.AcpMethods.Agent.SessionResume, parameters, ct);
                await WaitForPeerAsync(replay!, ct);
            }
            if (result is JsonObject obj) obj["sessionId"] = sessionId;
            var opened = OpenResult(result, sessionId, request);
            acceptReplay?.Invoke();
            if (requestStart && opened is JsonObject response)
            {
                if (after is not { } start) throw new JsonRpcException(JsonRpcException.InternalError,
                    "No retained start for this opening.");
                // Only this bridge can supply the position. Overwrite any agent-supplied value.
                (response["_meta"] ??= new JsonObject())[Hosts.NativeHostRead.Key] = new JsonObject
                {
                    ["connection"] = start.Connection.ToString("D"), ["position"] = start.Position,
                };
                if (follow && NativePermissions)
                {
                    if (relay is null) Ingress!.RememberOpening(start, response.ToJsonString());
                    else if (relay.CanRetake && relay.Start is { } origin)
                    {
                        var saved = response.DeepClone();
                        saved["_meta"]![Hosts.NativeHostRead.Key]!["position"] = origin.Position;
                        Ingress!.RememberRelay(relay, saved.ToJsonString());
                    }
                }
            }
            accepted = true;
            return opened;
        }
        catch
        {
            if (relay is not null) Ingress!.EndRelay(relay, false);
            else if (follow && after is { } start) Ingress!.DiscardOpening(start);
            if (opening) ForgetSession(sessionId);
            throw;
        }
        finally { if (replay is not null) session.EndReplay(accepted); }
    }

    void ForgetSession(string id)
    {
        Ingress?.Forget(subagents.RootOf(id) ?? id);
        openSessions.TryRemove(id, out _);
        sessions.TryRemove(id, out _);
        foreach (var child in sessions.Keys)
            if (subagents.RootOf(child) == id)
                sessions.TryRemove(child, out _);
        subagents.Forget(id);
    }

    async Task<JsonNode?> SteerAsync(UpstreamV2Session session, JsonRpcRequest request, JsonArray blocks, string messageId, CancellationToken ct)
    {
        UpstreamV2SteerBuffer.Steer steer;
        await projectionGate.WaitAsync(ct);
        try
        {
            if (steeringClosing) throw new IOException("Upstream ACP connection is closing.");
            steer = session.Steering.Expect(messageId, blocks);
        }
        finally { projectionGate.Release(); }

        Task flush = Task.CompletedTask;
        JsonNode? result;
        try
        {
            // Start the decision on the wire reader so the next update can't overtake it.
            var response = await upstream.StartRequestWithResultObserverAsync(request.Method, request.Params, reply =>
                flush = CompleteAsync(reply as JsonObject), ct);
            result = await response;
        }
        catch
        {
            await CompleteAsync(null);
            throw;
        }
        await flush;
        return result;

        async Task CompleteAsync(JsonObject? reply)
        {
            await projectionGate.WaitAsync();
            try
            {
                var injected = UpdateMetadata.Text(reply?["outcome"]) == AcpSteering.Injected;
                if (steeringMessageIds)
                {
                    var meta = reply?["_meta"] as JsonObject;
                    var nativeId = UpdateMetadata.Text(meta?[SteeringMessageId]);
                    meta?.Remove(SteeringMessageId);
                    if (meta is { Count: 0 }) reply!.Remove("_meta");
                    session.Steering.OnIdentifiedResult(steer, injected ? nativeId : null, session.RememberSteerEcho);
                }
                else session.Steering.OnResult(steer, injected, session.RememberSteerEcho);
                await DrainSteeringAsync(session.Steering);
            }
            finally { projectionGate.Release(); }
        }
    }

    async Task DrainSteeringAsync(UpstreamV2SteerBuffer buffer)
    {
        await buffer.DrainAsync(SendUpdateAsync);
        if (!steeringMessageIds && !steeringClosing && buffer.BeginHold() is { } token)
            _ = ReleaseSteeringAfterDelayAsync(buffer, token);
    }

    async Task ReleaseSteeringAfterDelayAsync(UpstreamV2SteerBuffer buffer, object token)
    {
        await Task.Delay(SteerHoldLimit, time, CancellationToken.None);
        await projectionGate.WaitAsync();
        try
        {
            if (!steeringClosing && !local.IsClosed && buffer.ReleaseHold(token))
                await buffer.DrainAsync(SendUpdateAsync);
        }
        catch (IOException e) { ServiceLog.Warn($"{name}: could not send held steering updates: {e.Message}"); }
        finally { projectionGate.Release(); }
    }

    public async Task FlushSteeringOnCloseAsync()
    {
        if (!BuffersSteering) return;
        await projectionGate.WaitAsync();
        try
        {
            if (steeringClosing) return;
            steeringClosing = true;
            if (local.IsClosed) return;
            foreach (var session in sessions.Values)
            {
                session.Steering.KeepUnresolved();
                await session.Steering.DrainAsync(SendUpdateAsync);
            }
        }
        catch (IOException e) { ServiceLog.Warn($"{name}: could not send held steering updates before close: {e.Message}"); }
        finally { projectionGate.Release(); }
    }

    async Task FinishSteerBufferAsync(UpstreamV2Session session)
    {
        await projectionGate.WaitAsync();
        try
        {
            session.Steering.FinishTurn(session.RememberSteerEcho);
            await session.Steering.DrainAsync(SendUpdateAsync);
        }
        finally { projectionGate.Release(); }
    }

    async Task<JsonNode?> SendPromptAsync(string sessionId, JsonRpcRequest request, CancellationToken ct,
        Action<JsonNode?>? onReceipt = null)
    {
        var result = await upstream.StartRequestWithResultObserverAsync(AcpMethods.Agent.SessionPrompt, request.Params, onReceipt, ct);
        PromptWritten(sessionId, request.Sequence);
        return await result;
    }

    void PromptWritten(string sessionId, long sequence)
    {
        nativeWrites?.Complete(sequence);
        if (promptWrites.TryGetValue(sessionId, out var write) && write.Sequence == sequence &&
            promptWrites.TryRemove(new KeyValuePair<string, PromptWrite>(sessionId, write)))
            write.Written.TrySetResult();
    }

    async Task<JsonNode> PromptAsync(UpstreamV2Session session, string sessionId, JsonRpcRequest request, CancellationToken ct)
    {
        var meta = request.Params?["_meta"] as JsonObject;
        var source = peerTerminal && meta?[GorynychProtocol.MetaPeerTerminal] is JsonObject marker && marker.Count == 1
            ? UpdateMetadata.Text(marker["sourceMessageId"]) : null;
        meta?.Remove(GorynychProtocol.MetaPeerTerminal);
        var promptId = UpdateMetadata.Text(meta?[GorynychProtocol.MetaPromptId]);
        var receipt = source is { Length: > 0 and <= 256 } && promptId is { Length: > 0 }
            ? new UpstreamV2PeerReceipt(source) : null;
        var exchange = session.BeginPrompt(peerTerminal ? promptId : null, receipt, promptId);
        try
        {
            var legacyMessageId = UpdateMetadata.Text(meta?[GorynychProtocol.MetaMessageId]);
            var relay = promptId is { Length: > 0 } && meta?[PromptAcceptance] is JsonValue flag &&
                flag.TryGetValue<bool>(out var requested) && requested;
            var incomplete = false;
            void ObserveResult(JsonNode? response)
            {
                if (response is JsonObject reply && UpdateMetadata.Text(reply["messageId"]) is { Length: > 0 } id &&
                    (!relay || !string.IsNullOrWhiteSpace(id)))
                    session.Accept(exchange, id, relay ? id : legacyMessageId, adapterReceipt: relay);
            }
            try
            {
                if (relay)
                    incomplete = await SendForInsertionAsync(sessionId, request, promptId!, ObserveResult, ct);
                else
                    await SendPromptAsync(sessionId, request, ct, ObserveResult);
            }
            catch (JsonRpcException e) when (e.Code == JsonRpcException.RequestCancelled)
            {
                if (relay) throw;
                if (!session.HasObservedInsertion(exchange) && promptId is { Length: > 0 } &&
                    UpdateMetadata.Text(meta?[GorynychProtocol.MetaMailboxMessage]) is { Length: > 0 })
                    throw new JsonRpcException(JsonRpcException.RequestCancelled,
                        UninsertedMailboxReason(sessionId));
                return new JsonObject { ["stopReason"] = "cancelled" };
            }
            if (exchange.NativeMessageId is null)
                throw new JsonRpcException(JsonRpcException.InternalError, "Upstream ACP v2 did not acknowledge a message ID.");
            var idle = await WaitForPeerAsync(exchange.Idle.Task, relay ? CancellationToken.None : ct);
            if (ObserveBinding is { } binding)
                NotifyObserver(binding, new(sessionId, legacyMessageId, exchange.NativeMessageId, exchange.Interval));
            if (incomplete)
                throw new JsonRpcException(JsonRpcException.InternalError,
                    "The prompt was inserted, but the stream of updates is incomplete. Check the native history before continuing.");
            var result = UpstreamV2Projection.PromptResult(idle);
            if (receipt is not null && UpdateMetadata.Text(idle["stopReason"]) == "end_turn" &&
                Guid.TryParseExact(exchange.NativeMessageId, "D", out var native) &&
                receipt.TryGetAcceptedMessage(out var accepted))
            {
                if (result["_meta"] is not JsonObject resultMeta) result["_meta"] = resultMeta = new JsonObject();
                resultMeta[GorynychProtocol.MetaPeerTerminal] = new JsonObject
                {
                    ["sessionId"] = sessionId, ["promptId"] = promptId, ["sourceMessageId"] = source,
                    ["nativeUuid"] = native.ToString("D"), ["stream"] = peerStream, ["acceptedMessageId"] = accepted,
                };
            }
            return result;
        }
        finally { session.EndPrompt(exchange); }
    }

    async Task WaitForPeerAsync(Task result, CancellationToken ct)
    {
        var first = await Task.WhenAny(result, upstream.Completion).WaitAsync(ct);
        if (first != result) throw new IOException("Upstream ACP v2 closed before completing the operation.");
        await result;
    }

    async Task<T> WaitForPeerAsync<T>(Task<T> result, CancellationToken ct)
    {
        await WaitForPeerAsync((Task)result, ct);
        return await result;
    }

    async Task<JsonNode?> ClientRequestAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var args = request.Params;
        if (IsV2)
        {
            var sessionId = UpdateMetadata.Text(args?["sessionId"]);
            var root = sessionId is null ? null : subagents.RootOf(sessionId);
            // This isolated host has only v2 readers. The v1 projection
            // would conflate the question and tool titles, drop the
            // explanation and reject command subjects. Never relabel a
            // child's permission as a question from the root.
            if (NativePermissions && request.Method == AcpMethods.Client.SessionRequestPermission)
            {
                if (sessionId is null || root is not null || !openSessions.ContainsKey(sessionId) ||
                    args is not JsonObject permission || !NativePermission(permission) || Ingress is not { } ingress)
                    return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
                var (connection, position) = ingress.Boundary();
                var decision = await local.SendRequestAsync(request.Method, permission, ct);
                return ingress.CoversInput(new(connection, sessionId, position)) ? decision
                    : new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
            }
            // The v1 client may have only the owning session attached. The native
            // request still receives its answer on the original JSON-RPC ID.
            if (root is not null && args is JsonObject parameters) parameters["sessionId"] = root;
            if (request.Method == AcpMethods.Client.SessionRequestPermission &&
                (args?["toolCall"] is not JsonObject || (root ?? sessionId) is not { } owner ||
                 !openSessions.ContainsKey(owner)))
                return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        }
        return await local.SendRequestAsync(request.Method, args, ct);
    }

    static bool NativePermission(JsonObject request)
    {
        if (request.ContainsKey("toolCall") || string.IsNullOrWhiteSpace(UpdateMetadata.Text(request["title"])) ||
            request["subject"] is not JsonObject subject || request["options"] is not JsonArray options)
            return false;
        // A hidden choice must not share the ID of an offered one. Check
        // before any session or persistence policy can remove an option.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in options)
            if (item is not JsonObject option || UpdateMetadata.Text(option["optionId"]) is not { } id ||
                string.IsNullOrWhiteSpace(id) || !ids.Add(id) || UpdateMetadata.Text(option["kind"]) is null)
                return false;
        return UpdateMetadata.Text(subject["type"]) switch
        {
            "tool_call" => subject["toolCall"] is JsonObject call &&
                !string.IsNullOrWhiteSpace(UpdateMetadata.Text(call["toolCallId"])),
            "command" => !string.IsNullOrWhiteSpace(UpdateMetadata.Text(subject["command"])) &&
                UpdateMetadata.Text(subject["cwd"]) is { } cwd && Path.IsPathFullyQualified(cwd),
            _ => false,
        };
    }

    async Task ClientNotificationAsync(string method, JsonNode? args)
    {
        if (method == Update && args is JsonObject notification)
        {
            if (StageReadUpdate(notification)) return;
            if (UpdateMetadata.Text(notification["update"]?["sessionUpdate"]) == "cursor_update") return;
        }
        await ForwardNotificationAsync(method, args);
    }

    static void NotifyObserver<T>(Action<T> observer, T value)
    {
        try { observer(value); }
        catch (Exception e) { ServiceLog.Warn($"Native observer failed: {e.GetType().Name}"); }
    }

    async Task ForwardNotificationAsync(string method, JsonNode? args, ReadBatch? batch = null)
    {
        if (method == Update && UpdateMetadata.Text(args?["sessionId"]) is { } titleSession &&
            UpdateMetadata.Text(args?["update"]?["sessionUpdate"]) == "session_info_update" &&
            args?["update"]?["title"] is not null && titleResponses.TryGetValue(titleSession, out var boundary) && boundary.Received)
            await Task.WhenAny(boundary.Written.Task, local.Completion);
        if (!IsV2 || method != Update)
        {
            if (method == Update && args?["_meta"] is JsonObject metadata) metadata.Remove(PromptAcceptance);
            await local.SendNotificationAsync(method, args);
            return;
        }
        if (UpdateMetadata.Text(args?["sessionId"]) is not { } id || args?["update"] is not JsonObject update) return;
        if (!v2Steering)
        {
            await ProjectUpdateAsync(id, update, batch);
            return;
        }
        await projectionGate.WaitAsync();
        try { await ProjectUpdateAsync(id, update, batch); }
        finally { projectionGate.Release(); }
    }

    async Task ProjectUpdateAsync(string id, JsonObject update, ReadBatch? batch)
    {
        var owner = subagents.RootOf(id);
        var session = Session(id);
        var ownerReplaying = owner is not null && sessions.TryGetValue(owner, out var parent) && parent.ReplayingChildren;
        var announcement = SubagentRouting.Announcement(update);
        if (announcement is { Length: > 0 } address && batch is null && Ingress is { } ingress &&
            sessions.TryGetValue(owner ?? id, out var followed) && followed.NativeFollow)
        {
            var root = owner ?? id;
            lock (nativeRoutes)
            {
                if (openSessions.ContainsKey(root) &&
                    (openSessions.ContainsKey(address) || !subagents.Announce(id, address, root)))
                {
                    // Future packets for this ID would have two possible
                    // destinations. Fence both streams before the next row.
                    ingress.Forget(root);
                    var other = subagents.RootOf(address) ?? address;
                    if (other != root && openSessions.ContainsKey(other)) ingress.Forget(other);
                    return;
                }
            }
            announcement = null;
        }
        bool relayedHistory = false;
        var subscription = Shadow?.Current;
        if (Ingress is not null || ObserveNative is not null || ObserveBinding is not null || subscription is not null)
        {
            var observedOwner = batch is null ? owner : batch.Owner(id);
            var (history, interval) = session.ObserveInterval(update, ownerReplaying, subscription?.Attachment,
                batch?.IsHistory(id, update));
            // _session/read is a separate, possibly filtered or incremental view.
            // Never mix its staged rows into the live connection checkpoint.
            if (batch is null && Ingress is { } source)
                relayedHistory = await source.AppendAsync(new(id, observedOwner, update)
                    { History = history, ForegroundInterval = interval });
            subscription?.Publish(new(id, observedOwner, update.DeepClone().AsObject())
            {
                History = history, ForegroundInterval = interval,
            });
            if (ObserveNative is { } observer)
                NotifyObserver(observer, new(id, observedOwner, update.DeepClone().AsObject())
                {
                    History = history, ForegroundInterval = interval,
                });
        }
        if (announcement is { Length: > 0 } child)
        {
            var root = owner ?? id;
            if (openSessions.ContainsKey(root) && !openSessions.ContainsKey(child))
                subagents.Announce(id, child, root);
        }
        // The native subscription owns this child through its root. A
        // down-converted copy with only the child's address would look like
        // a separate session to the conductor and create a second journal.
        // A streamed native opening already has its own ordered reader.
        // Projecting its history to v1 would build a second tool transcript.
        if (relayedHistory || owner is not null && batch is null &&
            sessions.TryGetValue(owner, out var direct) && direct.NativeFollow)
        {
            session.ObserveBoundary(update);
            return;
        }
        if (owner is null && batch is null && !session.Reopening &&
            UpdateMetadata.Text(update["sessionUpdate"]) is "user_message" or "user_message_chunk" &&
            pendingPrompts.TryGetValue(id, out var awaiting))
            awaiting.Hold(update, echo: true);

        // SendMessage can resume a child under its existing ID. Ownership is
        // connection-wide, while the root prompt bounds which tool updates count.
        if (owner is not null && UpdateMetadata.Text(update["sessionUpdate"]) == "tool_call_update" &&
            sessions.TryGetValue(owner, out var ownerSession))
            ownerSession.ObservePeerChildTool(id, update);

        // The parent snapshot already accounts for background child sessions on the v1 face.
        var projectSubagents = name == "codex-acp";
        var ownerReopening = projectSubagents && ownerReplaying;
        var steering = v2Steering && !steeringClosing ? Session(owner ?? id).Steering : null;
        var candidate = owner is not null ? null : steeringMessageIds
            ? steering?.OnIdentifiedUpdate(update, session.CanMatchSteerEcho)
            : steering?.OnRootUpdate(update, session.CanMatchSteerEcho, session.RememberSteerEcho);
        foreach (var projection in session.Updates(update, emitBackground: owner is null, projectSubagents,
            ownerReopening, classifySteerChunk: candidate is not null))
        {
            if (steering is null) await SendUpdateAsync(id, projection.Update, projection.CapturePromptId);
            else steering.Enqueue(id, projection, candidate);
        }
        if (steering is not null) await DrainSteeringAsync(steering);
        // Replay and completion promises must run after the v1 projections are queued on the wire.
        // Measure the original idle frame without serializing its JSON again under the session lock.
        session.ObserveBoundary(update, UpdateMetadata.Text(update["state"]) == "idle" ? upstream.NotificationFrameBytes : 0);
    }

    Task SendUpdateAsync(string sessionId, JsonObject update, string? capturePromptId = null)
    {
        var parameters = new JsonObject { ["sessionId"] = sessionId, ["update"] = update };
        if (capturePromptId is not null)
            parameters["_meta"] = new JsonObject { [GorynychProtocol.MetaBoundReportPrompt] = capturePromptId };
        if (!pendingPrompts.IsEmpty && pendingPrompts.TryGetValue(subagents.RootOf(sessionId) ?? sessionId, out var pending)
            && pending.Hold(parameters)) return Task.CompletedTask;
        return local.SendNotificationAsync(Update, parameters);
    }
}
