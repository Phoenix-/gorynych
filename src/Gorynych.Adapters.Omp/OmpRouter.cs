using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using static Gorynych.Adapters.Omp.OmpLines;

namespace Gorynych.Adapters.Omp;

/// <summary>The single omp process and its streams.</summary>
internal sealed class OmpLane(Stream input, Stream output, Func<ValueTask> stop)
{
    /// <summary>Lines from omp, rewritten by the proxy.</summary>
    public Stream Input => input;

    /// <summary>Lines for omp, through the proxy.</summary>
    public Stream Output => output;

    public SemaphoreSlim WriteGate { get; } = new(1, 1);

    readonly Lock stopGate = new();
    Task? stopping;

    /// <summary>Stops the process once; later calls wait for the same stop.</summary>
    public Task StopAsync()
    {
        lock (stopGate) return stopping ??= stop().AsTask();
    }

    // The router's state of the lane, read and written under the router's lock.

    /// <summary>Its output has ended: the process is gone.</summary>
    public bool Ended { get; set; }
}

/// <summary>Routes sessions through a single omp process.</summary>
internal sealed class OmpRouter
{
    /// <summary>ACP's unstable fork. omp 0.2.2 does not offer it; a fork, should omp answer one, runs where its parent does.</summary>
    const string SessionFork = "session/fork";

    /// <summary>A service request sent to a process, kept until it is answered.</summary>
    readonly record struct Pending(OmpLane Lane, string Method, string? SessionId, JsonNode? Params, PeerTurn? Peer = null);

    sealed class PeerTurn(string source, string promptId)
    {
        public string Source => source;
        public string PromptId => promptId;
        public OmpPeerReceipt Receipt { get; } = new(source);
        public string? NativeUuid;
        public bool Invalid;
    }
    readonly bool peerTerminalAvailable;
    bool peerTerminal;
    readonly string peerStream = Guid.NewGuid().ToString("N");

    /// <summary>A session open in a process.</summary>
    sealed class Live(OmpLane lane, string cwd, JsonNode? mcpServers)
    {
        public OmpLane Lane => lane;
        public OmpMode Mode { get; set; } = OmpModes.ReadOnly;
        public string Cwd => cwd;
        public JsonNode? McpServers => mcpServers;

        /// <summary>omp's own options (model, effort) as it last gave them, without the mode.</summary>
        public JsonArray? ConfigOptions { get; set; }
    }

    readonly OmpAdapterOptions options;
    readonly Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>> lease;
    readonly OmpLane main;
    readonly OmpModeStore modes;
    readonly Func<string?, JsonObject, string?> permissionPolicy;
    readonly Stream fromService, toService;
    readonly SemaphoreSlim serviceGate = new(1, 1);
    readonly Lock gate = new();
    readonly Dictionary<string, Pending> pending = [];
    /// <summary>omp's requests to the service, by the router's ID.</summary>
    readonly Dictionary<string, (OmpLane Lane, JsonNode Id, string? Session, string Method, JsonObject? Params)> laneRequests = [];
    readonly Dictionary<(OmpLane Lane, string Id), string> routerIds = [];
    readonly Dictionary<string, Live> live = [];
    /// <summary>Per session, the work on its last message: the next one waits for it, so a session's messages keep their order.</summary>
    readonly Dictionary<string, Task> busy = [];
    readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long next;

    public OmpRouter(OmpAdapterOptions options, (Stream Input, Stream Output) service, OmpLane main,
        OmpModeStore modes,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>> lease,
        Func<string?, JsonObject, string?>? permissionPolicy = null, bool peerTerminalAvailable = false)
    {
        this.options = options;
        this.peerTerminalAvailable = peerTerminalAvailable;
        this.lease = lease;
        (fromService, toService) = service;
        this.main = main;
        this.modes = modes;
        this.permissionPolicy = permissionPolicy ?? DecidePermission;
    }

    /// <summary>Completes when omp's output ends and everything from it has reached the service.</summary>
    public Task Completion => done.Task;

    public void Start()
    {
        _ = Task.Run(FromServiceAsync);
        _ = Task.Run(() => FromLaneAsync(main));
    }

    public Task StopAsync() => main.StopAsync();

    // ---------------------------------------------------------------- service -> omp

    async Task FromServiceAsync()
    {
        try
        {
            using var reader = new StreamReader(fromService, Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                try
                {
                    await FromServiceAsync(line);
                }
                catch (Exception e) when (e is not (IOException or ObjectDisposedException or OperationCanceledException))
                {
                    options.Log?.Invoke($"omp: could not route a message from the service ({e.Message}): {Shorten(line)}");
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            // The service let go: omp's stdin ends and the process exits.
            try { await main.Output.DisposeAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    async Task FromServiceAsync(string line)
    {
        if (Parse(line) is not JsonObject message)
        {
            await ToLaneAsync(main, line);
            return;
        }
        var id = message["id"];
        var method = Str(message["method"]);
        if (message["method"] is null)
        {
            if (id is not null) await AnswerToLaneAsync(message, id);
            return;
        }
        if (method is null)
        {
            await ToLaneAsync(main, line); // omp answers what it cannot read
            return;
        }
        if (method == GorynychProtocol.MethodOpenElsewhere && id is not null)
        {
            _ = AnswerElsewhereAsync(message, id.DeepClone());
            return;
        }
        var sessionId = Str(message["params"]?["sessionId"]);
        if (method == AcpMethods.Protocol.CancelRequest)
        {
            // The service withdraws a request of its own: it went to one process.
            OmpLane lane = main;
            if (message["params"]?["requestId"] is { } requestId)
                lock (gate)
                    if (pending.TryGetValue(Key(requestId), out var p)) lane = p.Lane;
            await ToLaneAsync(lane, message);
            return;
        }
        if (method == AcpMethods.Agent.Initialize && message["params"]?["_meta"] is JsonObject initMeta)
        {
            peerTerminal = peerTerminalAvailable && (bool?)initMeta[GorynychProtocol.CapPeerTerminalReceiver] == true;
            initMeta.Remove(GorynychProtocol.CapPeerTerminalReceiver);
        }
        if (sessionId is null || method is AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionList)
        {
            var keep = method is AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionList ? message["params"]?.DeepClone() : null;
            try
            {
                await SendToAsync(main, message, id, new Pending(main, method, null, keep));
            }
            catch (Exception e) when (id is not null && e is not OperationCanceledException)
            {
                await TryToServiceAsync(Error(id, e is JsonRpcException j ? j.Code : JsonRpcException.InternalError, e.Message));
            }
            return;
        }
        // A session's messages wait for its earlier messages.
        Task prior;
        lock (gate) prior = busy.GetValueOrDefault(sessionId) ?? Task.CompletedTask;
        var work = SessionMessageAfterAsync(prior, message, id, method, sessionId);
        lock (gate) busy[sessionId] = work;
        _ = work.ContinueWith(_ =>
        {
            lock (gate)
                if (busy.GetValueOrDefault(sessionId) == work) busy.Remove(sessionId);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    async Task<HashSet<string>> HeldElsewhereAsync(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return [];
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var held = await lease(ids, timeout.Token).WaitAsync(timeout.Token);
            lock (gate)
            {
                var opening = pending.Values.Where(p => p.Method is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
                    .Select(p => p.SessionId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                return held.Where(id => ids.Contains(id) && !live.ContainsKey(id) && !opening.Contains(id)).ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            options.Log?.Invoke($"omp: warning: could not check session leases: {e.Message}");
            return [];
        }
    }

    async Task AnswerElsewhereAsync(JsonObject message, JsonNode id)
    {
        try
        {
            var ids = (message["params"]?["sessionIds"] as JsonArray ?? []).Select(Str).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var sessions = new JsonObject();
            foreach (var held in await HeldElsewhereAsync(ids)) sessions[held] = "another omp process";
            await TryToServiceAsync(Result(id, new JsonObject { ["sessions"] = sessions }));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            await TryToServiceAsync(Error(id, JsonRpcException.InternalError, e.Message));
        }
    }

    async Task SessionMessageAfterAsync(Task prior, JsonObject message, JsonNode? id, string method, string sessionId)
    {
        try { await prior; } catch { /* its own failure was answered already */ }
        try
        {
            if (id is not null && method == AcpMethods.Agent.SessionSetConfigOption && Str(message["params"]?["configId"]) == OmpModes.OptionId)
                await SwitchAsync(message, id, sessionId);
            else
                await SessionMessageAsync(message, id, method, sessionId);
        }
        catch (Exception e)
        {
            // A process that stopped under the message counts too: the service must not wait for an answer.
            options.Log?.Invoke($"omp {sessionId}: {method} failed in the adapter: {e.Message}");
            if (id is not null)
            {
                var error = Error(id, e is JsonRpcException j ? j.Code : JsonRpcException.InternalError, e.Message);
                if (e is JsonRpcException { ErrorData: { } data }) error["error"]!["data"] = data.DeepClone();
                await TryToServiceAsync(error);
            }
        }
    }

    async Task SessionMessageAsync(JsonObject message, JsonNode? id, string method, string sessionId)
    {
        if (method is AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad)
        {
            bool alreadyOpen;
            lock (gate) alreadyOpen = live.ContainsKey(sessionId);
            if (!alreadyOpen && (await HeldElsewhereAsync([sessionId])).Contains(sessionId))
                throw new JsonRpcException(JsonRpcException.InvalidRequest,
                    "This Oh My Pi session is open in another omp process. Close it there to write here.");
        }
        var keep = method is SessionFork or AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad
            ? message["params"]?.DeepClone() : null;
        PeerTurn? peer = null;
        if (method == AcpMethods.Agent.SessionPrompt && message["params"]?["_meta"] is JsonObject meta)
        {
            var prompt = Str(meta[GorynychProtocol.MetaPromptId]);
            var marker = meta[GorynychProtocol.MetaPeerTerminal] as JsonObject;
            var source = marker is { Count: 1 } ? Str(marker["sourceMessageId"]) : null;
            meta.Remove(GorynychProtocol.MetaPeerTerminal);
            if (peerTerminal && source is { Length: > 0 and <= 256 } && prompt is { Length: > 0 and <= 512 })
                peer = new PeerTurn(source, prompt);
        }
        await SendToAsync(main, message, id, new Pending(main, method, sessionId, keep, peer));
    }

    /// <summary>
    /// Writes a service message to the process, noting a request until it is answered.
    /// </summary>
    async Task SendToAsync(OmpLane lane, JsonObject message, JsonNode? id, Pending? track)
    {
        var key = id is null ? null : Key(id);
        lock (gate)
        {
            if (lane.Ended)
            {
                // A request noted before the process ended was answered by its end already.
                if (key is not null && track is null && !pending.Remove(key)) return;
                throw new JsonRpcException(JsonRpcException.InternalError, "The Oh My Pi process stopped.");
            }
            if (key is not null && track is { } p)
            {
                // History replay and another prompt cannot be attributed to this prompt's live stream.
                if (p.Method is AcpMethods.Agent.SessionPrompt or AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume)
                    foreach (var existing in pending.Values.Where(x => x.SessionId == p.SessionId &&
                        x.Method is AcpMethods.Agent.SessionPrompt or AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume))
                    {
                        if (existing.Peer is not null) existing.Peer.Invalid = true;
                        if (p.Peer is not null) p.Peer.Invalid = true;
                    }
                pending[key] = p;
            }
        }
        try
        {
            if (track is { Method: GorynychProtocol.MethodSteering, SessionId: { } session })
                await ToLaneSteeringAsync(lane, message, session);
            else
                await ToLaneAsync(lane, message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lock (gate)
            {
                if (key is not null && !pending.Remove(key)) return; // answered by the process's end
            }
            throw;
        }
    }

    /// <summary>The service's answer to one of omp's requests goes back to its process, with omp's ID.</summary>
    async Task AnswerToLaneAsync(JsonObject message, JsonNode id)
    {
        (OmpLane Lane, JsonNode Id, string? Session, string Method, JsonObject? Params) request;
        lock (gate)
        {
            var key = Str(id) ?? Key(id);
            if (!laneRequests.Remove(key, out request)) return;
            routerIds.Remove((request.Lane, Key(request.Id)));
        }
        message["id"] = request.Id.DeepClone();
        try { await ToLaneAsync(request.Lane, message); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // ---------------------------------------------------------------- switching

    // Policy seam for future service-wide permission decisions; called under gate.
    string? DecidePermission(string? sessionId, JsonObject request) => sessionId is not null
        && live.GetValueOrDefault(sessionId)?.Mode == OmpModes.FullAccess ? "allow_once" : null;

    static JsonObject Allow(JsonNode id, string optionId = "allow_once") => Result(id, new JsonObject
    { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } });

    async Task SwitchAsync(JsonObject message, JsonNode id, string sessionId)
    {
        var value = Str(message["params"]?["value"]);
        var target = OmpModes.ById(value) ?? throw new JsonRpcException(JsonRpcException.InvalidParams,
            $"No mode {value}: Oh My Pi sessions use default or full-access.");
        Live open;
        List<(string RouterId, OmpLane Lane, JsonNode Id, string Option)> withdrawn = [];
        await serviceGate.WaitAsync();
        try
        {
            lock (gate)
            {
                open = live.GetValueOrDefault(sessionId) ?? throw new JsonRpcException(JsonRpcException.InvalidParams,
                    $"The Oh My Pi session {sessionId} is not open.");
                modes.Set(sessionId, target);
                open.Mode = target;
                if (target == OmpModes.FullAccess)
                    foreach (var (routerId, request) in laneRequests.Where(kv => kv.Value.Session == sessionId
                        && kv.Value.Method == AcpMethods.Client.SessionRequestPermission).ToList())
                    {
                        if (request.Params is not { } requestParams || permissionPolicy(sessionId, requestParams) is not { } option)
                            continue;
                        laneRequests.Remove(routerId);
                        routerIds.Remove((request.Lane, Key(request.Id)));
                        withdrawn.Add((routerId, request.Lane, request.Id, option));
                    }
            }
            foreach (var (routerId, _, _, _) in withdrawn)
                await WriteServiceUnlockedAsync(new JsonObject { ["jsonrpc"] = "2.0",
                    ["method"] = AcpMethods.Protocol.CancelRequest,
                    ["params"] = new JsonObject { ["requestId"] = routerId } }.ToJsonString(Wire));
            var result = Options(open, target);
            await WriteServiceUnlockedAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = AcpMethods.Client.SessionUpdate,
                ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = new JsonObject
                    { ["sessionUpdate"] = "config_option_update", ["configOptions"] = result["configOptions"]!.DeepClone() } } }.ToJsonString(Wire));
            await WriteServiceUnlockedAsync(Result(id, result).ToJsonString(Wire));
        }
        finally { serviceGate.Release(); }
        foreach (var (_, lane, nativeId, option) in withdrawn) await ToLaneAsync(lane, Allow(nativeId, option));
    }

    bool TrySave(string sessionId, OmpMode mode)
    {
        try
        {
            modes.Set(sessionId, mode);
            return true;
        }
        catch (IOException e)
        {
            options.Log?.Invoke($"omp {sessionId}: {e.Message}");
            return false;
        }
    }

    static Live Opened(OmpLane lane, string cwd, JsonNode? mcpServers, JsonObject? result) =>
        new(lane, cwd, mcpServers?.DeepClone()) { ConfigOptions = OwnOptions(result) };

    /// <summary>omp's options from a result, without a mode option.</summary>
    static JsonArray? OwnOptions(JsonObject? holder) =>
        holder?["configOptions"] is JsonArray options
            ? new JsonArray(options.Where(o => Str(o?["id"]) != OmpModes.OptionId).Select(o => o?.DeepClone()).ToArray())
            : null;

    static JsonObject Options(Live session, OmpMode mode)
    {
        var result = new JsonObject { ["configOptions"] = session.ConfigOptions?.DeepClone() ?? new JsonArray() };
        OmpModes.AddTo(result, mode);
        return result;
    }

    static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    // ---------------------------------------------------------------- omp -> service

    async Task FromLaneAsync(OmpLane lane)
    {
        try
        {
            using var reader = new StreamReader(lane.Input, Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                if (Parse(line) is not JsonObject message)
                {
                    InvalidatePeerTurns();
                    await ToServiceAsync(line);
                    continue;
                }
                try
                {
                    await FromLaneAsync(lane, message);
                }
                catch (Exception e) when (e is not (IOException or ObjectDisposedException or OperationCanceledException))
                {
                    InvalidatePeerTurns();
                    options.Log?.Invoke($"omp: passed on a message from omp unread ({e.Message}): {Shorten(line)}");
                    await ToServiceAsync(line);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            await LaneEndedAsync(lane);
        }
    }

    void InvalidatePeerTurns()
    {
        lock (gate)
            foreach (var request in pending.Values)
                if (request.Peer is not null) request.Peer.Invalid = true;
    }

    async Task FromLaneAsync(OmpLane lane, JsonObject message)
    {
        var id = message["id"];
        if (message["method"] is null && id is not null)
        {
            await AnswerFromLaneAsync(lane, message, id);
            return;
        }
        var method = Str(message["method"]);
        if (id is null && method == AcpMethods.Client.SessionUpdate && message["params"]?["update"] is JsonObject peerUpdate &&
            Str(message["params"]?["sessionId"]) is { } peerSession)
        {
            lock (gate)
                foreach (var p in pending.Values.Where(p => p.Method == AcpMethods.Agent.SessionPrompt && p.SessionId == peerSession && p.Peer is not null))
                {
                    var peer = p.Peer!;
                    try
                    {
                        peer.Receipt.Observe(peerUpdate);
                        if (Str(peerUpdate["sessionUpdate"]) == "agent_message_chunk")
                        {
                            // ACP live message IDs differ on replay; only this live turn's last agent ID is provenance.
                            var uuid = Str(peerUpdate["messageId"]);
                            if (uuid is null || !Guid.TryParseExact(uuid, "D", out var parsed) || uuid != parsed.ToString("D")) peer.Invalid = true;
                            else peer.NativeUuid = uuid;
                        }
                    }
                    catch (Exception e) when (e is not OutOfMemoryException) { peer.Invalid = true; }
                }
        }
        if (id is null && method == AcpMethods.Client.SessionUpdate
            && Str(message["params"]?["sessionId"]) is { } replaySession
            && message["params"]?["update"] is JsonObject replayUpdate
            && Str(replayUpdate["sessionUpdate"]) is "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk")
        {
            // omp generates new IDs for every load replay; they cannot identify the live messages.
            // Only the matching lane and session's pending load is replay, not another live session.
            lock (gate)
                if (pending.Values.Any(p => p.Lane == lane && p.Method == AcpMethods.Agent.SessionLoad && p.SessionId == replaySession))
                    replayUpdate.Remove("messageId");
        }
        if (id is not null && method is not null)
        {
            await serviceGate.WaitAsync();
            string? option;
            try
            {
                lock (gate)
                {
                    var session = Str(message["params"]?["sessionId"]);
                    option = method == AcpMethods.Client.SessionRequestPermission && message["params"] is JsonObject requestParams
                        ? permissionPolicy(session, requestParams) : null;
                    if (option is null)
                    {
                        var routerId = $"omp-{Interlocked.Increment(ref next)}";
                        laneRequests[routerId] = (lane, id.DeepClone(), session, method,
                            method == AcpMethods.Client.SessionRequestPermission ? message["params"]?.DeepClone() as JsonObject : null);
                        routerIds[(lane, Key(id))] = routerId;
                        message["id"] = routerId;
                    }
                }
                if (option is null) await WriteServiceUnlockedAsync(message.ToJsonString(Wire));
            }
            finally { serviceGate.Release(); }
            if (option is not null) await ToLaneAsync(lane, Allow(id, option));
            return;
        }
        else if (method == AcpMethods.Protocol.CancelRequest && message["params"] is JsonObject cancel && cancel["requestId"] is { } requestId)
        {
            string? routerId;
            lock (gate)
                if (routerIds.Remove((lane, Key(requestId)), out routerId)) laneRequests.Remove(routerId);
            if (routerId is null) return; // answered already
            cancel["requestId"] = routerId;
        }
        else if (method == AcpMethods.Client.SessionUpdate
            && message["params"]?["update"] is JsonObject update && Str(update["sessionUpdate"]) == "config_option_update"
            && Str(message["params"]?["sessionId"]) is { } sessionId)
        {
            await PublishNativeConfigAsync(message, update, sessionId);
            return;
        }
        await ToServiceAsync(message);
    }

    async Task AnswerFromLaneAsync(OmpLane lane, JsonObject message, JsonNode id)
    {
        var key = Key(id);
        var result = message["result"] as JsonObject;
        Pending request;
        string? forked = null;
        lock (gate)
        {
            if (!pending.Remove(key, out request)) request = default;
            var sessionId = request.SessionId;
            // Register an opened session together with its request's end.
            switch (request.Method)
            {
                case AcpMethods.Agent.SessionNew when result is not null && Str(result["sessionId"]) is { } created:
                    live[created] = Opened(lane, Str(request.Params?["cwd"]) ?? "", request.Params?["mcpServers"], result);
                    break;
                case AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad when result is not null && sessionId is not null:
                    if (!live.ContainsKey(sessionId))
                        live[sessionId] = Opened(lane, Str(request.Params?["cwd"]) ?? "", request.Params?["mcpServers"], result);
                    live[sessionId].Mode = modes.Get(sessionId);
                    break;
                case SessionFork when result is not null && Str(result["sessionId"]) is { } fork && sessionId is not null:
                    var parent = live.GetValueOrDefault(sessionId);
                    live[fork] = Opened(lane, Str(request.Params?["cwd"]) ?? parent?.Cwd ?? "", request.Params?["mcpServers"] ?? parent?.McpServers, result);
                    live[fork].Mode = parent?.Mode ?? OmpModes.ReadOnly;
                    forked = fork;
                    break;
            }
        }
        // A native process cannot supply our negotiated producer proof.
        if (request.Method == AcpMethods.Agent.SessionPrompt && result?["_meta"] is JsonObject untrusted)
            untrusted.Remove(GorynychProtocol.MetaPeerTerminal);
        if (request.Method == AcpMethods.Agent.SessionPrompt && request.Peer is { } peer && result is not null &&
            Str(result["stopReason"]) == "end_turn" && !peer.Invalid && peer.NativeUuid is { } uuid &&
            request.SessionId is { } peerSession && peer.Receipt.TryGetAcceptedMessage(out var accepted))
        {
            if (result["_meta"] is not JsonObject meta) result["_meta"] = meta = new JsonObject();
            meta[GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sessionId"] = peerSession, ["promptId"] = peer.PromptId,
                ["sourceMessageId"] = peer.Source, ["nativeUuid"] = uuid, ["stream"] = peerStream, ["acceptedMessageId"] = accepted };
        }
        if (request.Method == "_session/steering" && result is not null)
        {
            var outcome = Str(result["outcome"]);
            if (outcome == "promptRequired" && result["reason"] is null) result["reason"] = "noRunningTurn";
            if (outcome == "failed")
            {
                var reason = Str(result["reason"]) ?? "Steering failed";
                message.Remove("result");
                message["error"] = new JsonObject { ["code"] = JsonRpcException.InvalidRequest,
                    ["message"] = reason, ["data"] = new JsonObject { ["gorynych/steerRefused"] = "turnNotSteerable" } };
            }
        }
        switch (request.Method)
        {
            case AcpMethods.Agent.Initialize when result is not null:
                if (result["_meta"] is not JsonObject initMeta) result["_meta"] = initMeta = new JsonObject();
                initMeta[GorynychProtocol.CapPeerTerminalAdapter] = peerTerminal;
                if (result["agentCapabilities"] is not JsonObject capabilities) result["agentCapabilities"] = capabilities = new JsonObject();
                if (capabilities["_meta"] is not JsonObject meta) capabilities["_meta"] = meta = new JsonObject();
                meta[GorynychProtocol.CapOpenElsewhere] = true;
                break;
            case AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad when result is not null:
                await PublishNativeConfigAsync(message, result,
                    request.Method == AcpMethods.Agent.SessionNew ? Str(result["sessionId"]) : request.SessionId, pauseForTest: false);
                return;
            case SessionFork when result is not null && forked is not null:
                // A fork inherits its parent's permission mode.
                var forkMode = live[forked].Mode;
                if (forkMode != OmpModes.ReadOnly && !TrySave(forked, forkMode))
                    options.Log?.Invoke($"omp {forked}: full access was not saved; the fork opens default next time");
                OmpModes.AddTo(result, forkMode);
                break;
            case AcpMethods.Agent.SessionSetConfigOption when result is not null:
                await PublishNativeConfigAsync(message, result, request.SessionId);
                return;
        }
        if (request.SessionId is { } ended
            && ((request.Method == AcpMethods.Agent.SessionClose && message["error"] is null)
                || (Str(message["error"]?["message"]) ?? "").Contains("unknown session", StringComparison.OrdinalIgnoreCase)))
        {
            // A successful close releases the session.
            lock (gate)
                if (live.TryGetValue(ended, out var gone) && gone.Lane == lane) live.Remove(ended);
        }
        if (message["error"] is JsonObject error && Str(error["data"]?["details"]) is { Length: > 0 } details)
        {
            var description = Str(error["message"]);
            error["message"] = string.IsNullOrEmpty(description) ? details : $"{description}: {details}";
        }
        await ToServiceAsync(message);
    }

    // The chosen mode and its publication must be ordered with SwitchAsync.
    async Task PublishNativeConfigAsync(JsonObject message, JsonObject holder, string? sessionId, bool pauseForTest = true)
    {
        if (pauseForTest && options.BeforeNativeConfigPublish is { } before) await before();
        await serviceGate.WaitAsync();
        try
        {
            lock (gate)
            {
                var open = sessionId is null ? null : live.GetValueOrDefault(sessionId);
                if (open is not null) open.ConfigOptions = OwnOptions(holder);
                OmpModes.AddTo(holder, open?.Mode ?? OmpModes.ReadOnly);
            }
            await WriteServiceUnlockedAsync(message.ToJsonString(Wire));
        }
        finally { serviceGate.Release(); }
    }

    /// <summary>
    /// A process ended. Its open sessions are gone, the service's requests to it are answered with an
    /// error and its own requests withdrawn. Its termination ends the adapter.
    /// </summary>
    async Task LaneEndedAsync(OmpLane lane)
    {
        List<JsonNode> failed = [];
        List<string> withdrawn = [];
        lock (gate)
        {
            lane.Ended = true;
            foreach (var (key, p) in pending.Where(kv => kv.Value.Lane == lane).ToList())
            {
                pending.Remove(key);
                if (Parse(key) is { } requestId) failed.Add(requestId);
            }
            foreach (var (routerId, r) in laneRequests.Where(kv => kv.Value.Lane == lane).ToList())
            {
                laneRequests.Remove(routerId);
                routerIds.Remove((lane, Key(r.Id)));
                withdrawn.Add(routerId);
            }
            foreach (var sessionId in live.Where(kv => kv.Value.Lane == lane).Select(kv => kv.Key).ToList())
            {
                live.Remove(sessionId);
            }
        }
        foreach (var requestId in withdrawn)
            await TryToServiceAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = AcpMethods.Protocol.CancelRequest,
                ["params"] = new JsonObject { ["requestId"] = requestId },
            });
        foreach (var requestId in failed)
            await TryToServiceAsync(Error(requestId, JsonRpcException.InternalError, "The Oh My Pi process stopped."));
        try
        {
            try { await lane.StopAsync(); }
            catch (Exception e) { options.Log?.Invoke($"omp: stopping the main process failed: {e.Message}"); }
        }
        finally
        {
            try { await toService.DisposeAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            done.TrySetResult();
        }
    }

    // ---------------------------------------------------------------- framing

    async Task ToLaneSteeringAsync(OmpLane lane, JsonObject message, string session)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(Wire) + "\n");
        await lane.WriteGate.WaitAsync();
        try
        {
            ValueTask write;
            lock (gate)
            {
                if (lane.Ended) throw new JsonRpcException(JsonRpcException.InternalError, "The Oh My Pi process stopped.");
                if (laneRequests.Values.Any(r => r.Lane == lane && (r.Session is null || r.Session == session)))
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, "A client decision is pending; steer after it is answered.",
                        new JsonObject { [GorynychProtocol.MetaSteerRefused] = "turnNotSteerable" });
                // Starting the write under the same lock orders it with registration of incoming requests.
                write = lane.Output.WriteAsync(bytes);
            }
            await write;
            await lane.Output.FlushAsync();
        }
        finally { lane.WriteGate.Release(); }
    }

    Task ToLaneAsync(OmpLane lane, JsonObject message) => ToLaneAsync(lane, message.ToJsonString(Wire));

    async Task ToLaneAsync(OmpLane lane, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await lane.WriteGate.WaitAsync();
        try
        {
            await lane.Output.WriteAsync(bytes);
            await lane.Output.FlushAsync();
        }
        finally
        {
            lane.WriteGate.Release();
        }
    }

    Task ToServiceAsync(JsonObject message) => ToServiceAsync(message.ToJsonString(Wire));

    async Task TryToServiceAsync(JsonObject message)
    {
        try { await ToServiceAsync(message); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    async Task ToServiceAsync(string line)
    {
        await serviceGate.WaitAsync();
        try
        {
            await WriteServiceUnlockedAsync(line);
        }
        finally
        {
            serviceGate.Release();
        }
    }
    async Task WriteServiceUnlockedAsync(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await toService.WriteAsync(bytes);
        await toService.FlushAsync();
    }

}
