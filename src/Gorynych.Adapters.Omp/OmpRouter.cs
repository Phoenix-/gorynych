using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using static Gorynych.Adapters.Omp.OmpLines;

namespace Gorynych.Adapters.Omp;

/// <summary>One omp process of a mode behind its <see cref="OmpProxy"/>, as the router sees it.</summary>
internal sealed class OmpLane(OmpMode mode, Stream input, Stream output, Task completion, Func<ValueTask> stop)
{
    public OmpMode Mode => mode;

    /// <summary>Lines from omp, rewritten by the proxy.</summary>
    public Stream Input => input;

    /// <summary>Lines for omp, through the proxy.</summary>
    public Stream Output => output;

    public Task Completion => completion;
    public SemaphoreSlim WriteGate { get; } = new(1, 1);

    readonly Lock stopGate = new();
    Task? stopping;

    /// <summary>Stops the process once; later calls wait for the same stop.</summary>
    public Task StopAsync()
    {
        lock (stopGate) return stopping ??= stop().AsTask();
    }

    // The router's state of the lane, read and written under the router's lock.

    /// <summary>Holds nothing and is being stopped: nothing new goes to it.</summary>
    public bool Stopping { get; set; }

    /// <summary>Its output has ended: the process is gone.</summary>
    public bool Ended { get; set; }

    /// <summary>Switches that need the lane until they end; a held lane is not stopped as idle.</summary>
    public int Holds { get; set; }
}

/// <summary>Routes sessions to per-permission-mode omp processes.</summary>
internal sealed class OmpRouter
{
    /// <summary>The IDs of the router's own requests to a process.</summary>
    const string OwnPrefix = "gorynych-omp:";

    /// <summary>ACP's unstable fork. omp 0.2.2 does not offer it; a fork, should omp answer one, runs where its parent does.</summary>
    const string SessionFork = "session/fork";

    /// <summary>A service request sent to a process, kept until it is answered.</summary>
    readonly record struct Pending(OmpLane Lane, string Method, string? SessionId, JsonNode? Params);

    /// <summary>A session open in a process.</summary>
    sealed class Live(OmpLane lane, string cwd, JsonNode? mcpServers)
    {
        public OmpLane Lane => lane;
        public string Cwd => cwd;
        public JsonNode? McpServers => mcpServers;

        /// <summary>omp's own options (model, effort) as it last gave them, without the mode.</summary>
        public JsonArray? ConfigOptions { get; set; }
    }

    readonly OmpAdapterOptions options;
    readonly Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>> lease;
    readonly OmpLane main;
    readonly Func<OmpMode, Task<OmpLane>> startLane;
    readonly OmpModeStore modes;
    readonly Stream fromService, toService;
    readonly SemaphoreSlim serviceGate = new(1, 1);
    readonly Lock gate = new();
    /// <summary>Per mode, its running process or the start of one.</summary>
    readonly Dictionary<OmpMode, Task<OmpLane>> lanes = [];
    /// <summary>Every process started and not ended yet, also one still initializing.</summary>
    readonly HashSet<OmpLane> all = [];
    readonly Dictionary<string, Pending> pending = [];
    /// <summary>omp's requests to the service, by the router's ID.</summary>
    readonly Dictionary<string, (OmpLane Lane, JsonNode Id, string? Session)> laneRequests = [];
    readonly Dictionary<(OmpLane Lane, string Id), string> routerIds = [];
    readonly Dictionary<string, (OmpLane Lane, TaskCompletionSource<JsonObject> Answer)> own = [];
    readonly Dictionary<string, Live> live = [];
    readonly HashSet<string> switchingOpen = new(StringComparer.Ordinal);
    /// <summary>Sessions this adapter has seen: opened, resumed, forked or listed. A cache record for another one is not announced.</summary>
    readonly HashSet<string> known = new(StringComparer.Ordinal);
    /// <summary>Sessions that were open in a process that ended, with its mode, until they are opened again.</summary>
    readonly Dictionary<string, OmpMode> lost = [];
    /// <summary>
    /// Per mode, the last process whose output ended. Its output can end before it lets go of its
    /// sessions, so the next process of the mode starts only once it has stopped.
    /// </summary>
    readonly Dictionary<OmpMode, OmpLane> ended = [];
    readonly Dictionary<string, int> prompting = [];
    /// <summary>Per session, the work on its last message: the next one waits for it, so a session's messages keep their order.</summary>
    readonly Dictionary<string, Task> busy = [];
    readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    JsonNode? initializeParams;
    bool shuttingDown;
    long next;

    public OmpRouter(OmpAdapterOptions options, (Stream Input, Stream Output) service, OmpLane main,
        Func<OmpMode, Task<OmpLane>> startLane, OmpModeStore modes,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>> lease)
    {
        this.options = options;
        this.lease = lease;
        (fromService, toService) = service;
        this.main = main;
        this.startLane = startLane;
        this.modes = modes;
        lanes[main.Mode] = Task.FromResult(main);
        all.Add(main);
    }

    /// <summary>Completes when the default process's output ends and everything from it has reached the service.</summary>
    public Task Completion => done.Task;

    public void Start()
    {
        _ = Task.Run(FromServiceAsync);
        _ = Task.Run(() => FromLaneAsync(main));
    }

    /// <summary>Stops every process, also one still starting; none starts after this.</summary>
    public async Task StopAsync()
    {
        foreach (var lane in BeginShutdown())
            try { await lane.StopAsync(); }
            catch (Exception e) { options.Log?.Invoke($"omp: stopping the {lane.Mode.Id} process failed: {e.Message}"); }
    }

    /// <summary>From now on no process starts; the ones there are.</summary>
    List<OmpLane> BeginShutdown()
    {
        lock (gate)
        {
            shuttingDown = true;
            return [.. all];
        }
    }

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
            // The service let go: each process's stdin ends, and each omp exits. One still
            // starting sees the shutdown and stops itself.
            foreach (var lane in BeginShutdown())
                try { await lane.Output.DisposeAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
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
        if (sessionId is null || method is AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionList)
        {
            if (method == AcpMethods.Agent.Initialize && id is not null) initializeParams = message["params"]?.DeepClone();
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
        // A session's messages wait for the work on its earlier ones (a switch, a process starting).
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
                return held.Where(id => ids.Contains(id) && !live.ContainsKey(id) && !opening.Contains(id) && !switchingOpen.Contains(id)).ToHashSet(StringComparer.Ordinal);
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
        OmpLane? open;
        OmpMode? gone;
        lock (gate)
        {
            open = live.GetValueOrDefault(sessionId)?.Lane;
            gone = open is null && lost.TryGetValue(sessionId, out var m) ? m : null;
        }
        if (method is AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad)
        {
            if (open is not null)
            {
                // Open already: the process that has it answers, as omp does to a second resume.
                await SendToAsync(open, message, id, new Pending(open, method, sessionId, message["params"]?.DeepClone()));
                return;
            }
            if ((await HeldElsewhereAsync([sessionId])).Contains(sessionId))
                throw new JsonRpcException(JsonRpcException.InvalidRequest,
                    "This Oh My Pi session is open in another omp process. Close it there to write here.");
            var mode = modes.Get(sessionId);
            var lane = await ReserveAsync(mode, l =>
            {
                lost.Remove(sessionId);
                if (id is not null) pending[Key(id)] = new Pending(l, method, sessionId, message["params"]?.DeepClone());
            });
            await SendToAsync(lane, message, id, null);
            return;
        }
        if (open is null && gone is not null)
        {
            if (id is null) return; // a cancel for a turn that ended with its process
            if (method == AcpMethods.Agent.SessionClose)
            {
                lock (gate) lost.Remove(sessionId);
                await ToServiceAsync(Result(id, []));
                return;
            }
            throw new JsonRpcException(JsonRpcException.InternalError,
                $"The {gone.Name.ToLowerInvariant()} Oh My Pi process stopped, and this session with it; open the session again.");
        }
        OmpLane target;
        lock (gate)
            target = open
                ?? (lanes.TryGetValue(modes.Get(sessionId), out var started) && started.IsCompletedSuccessfully && !started.Result.Stopping
                    ? started.Result : main);
        var keep = method == SessionFork ? message["params"]?.DeepClone() : null;
        await SendToAsync(target, message, id, new Pending(target, method, sessionId, keep));
    }

    /// <summary>
    /// Writes a service message to a process, with the request noted as pending (and a prompt as a
    /// running turn) unless <paramref name="track"/> is null. A write that fails takes both back.
    /// </summary>
    async Task SendToAsync(OmpLane lane, JsonObject message, JsonNode? id, Pending? track)
    {
        var key = id is null ? null : Key(id);
        var turn = track?.Method == AcpMethods.Agent.SessionPrompt && track.Value.SessionId is not null ? track.Value.SessionId : null;
        lock (gate)
        {
            if (lane.Ended)
            {
                // A request noted before the process ended was answered by its end already.
                if (key is not null && track is null && !pending.Remove(key)) return;
                throw new JsonRpcException(JsonRpcException.InternalError, $"The {lane.Mode.Name.ToLowerInvariant()} Oh My Pi process stopped.");
            }
            if (key is not null && track is { } p) pending[key] = p;
            if (key is not null && turn is not null) prompting[turn] = prompting.GetValueOrDefault(turn) + 1;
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
                if (key is not null && turn is not null) EndTurn(turn);
            }
            throw;
        }
    }

    /// <summary>A prompt of the session ended. Called under the lock.</summary>
    void EndTurn(string sessionId)
    {
        if (prompting.GetValueOrDefault(sessionId) is > 1 and var n) prompting[sessionId] = n - 1;
        else prompting.Remove(sessionId);
    }

    /// <summary>
    /// The running process of <paramref name="mode"/>, started if there is none, with
    /// <paramref name="hold"/> run under the router's lock while the process is surely not stopping.
    /// </summary>
    async Task<OmpLane> ReserveAsync(OmpMode mode, Action<OmpLane> hold)
    {
        while (true)
        {
            Task<OmpLane> starting;
            lock (gate)
            {
                if (shuttingDown) throw new JsonRpcException(JsonRpcException.InternalError, "Oh My Pi is stopping.");
                if (!lanes.TryGetValue(mode, out starting!) || starting.IsFaulted || starting.IsCanceled
                    || (starting.IsCompletedSuccessfully && starting.Result.Stopping))
                    lanes[mode] = starting = Task.Run(() => StartLaneAsync(mode));
            }
            var lane = await starting;
            lock (gate)
            {
                if (lane.Stopping) continue;
                hold(lane);
                return lane;
            }
        }
    }

    async Task<OmpLane> StartLaneAsync(OmpMode mode)
    {
        OmpLane? before;
        lock (gate) ended.Remove(mode, out before);
        if (before is not null)
        {
            // Otherwise a resume in the new process could find a session the old one still holds
            // owned by an active write handle, and be refused as open in another omp app.
            try
            {
                await before.StopAsync();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                options.Log?.Invoke($"omp: the {mode.Name.ToLowerInvariant()} process that ended did not stop cleanly: {e.Message}");
            }
        }
        options.Log?.Invoke($"omp: starting the {mode.Name.ToLowerInvariant()} process");
        var lane = await startLane(mode);
        bool late;
        lock (gate)
        {
            late = shuttingDown;
            if (!late) all.Add(lane);
        }
        if (late)
        {
            await lane.StopAsync();
            throw new JsonRpcException(JsonRpcException.InternalError, "Oh My Pi is stopping.");
        }
        _ = Task.Run(() => FromLaneAsync(lane));
        var asking = RequestAsync(lane, AcpMethods.Agent.Initialize, initializeParams?.DeepClone() ?? new JsonObject { ["protocolVersion"] = 1 });
        string? failure = null;
        if (await Task.WhenAny(asking, Task.Delay(options.StartTimeout)) != asking)
            failure = $"no answer to initialize within {options.StartTimeout.TotalSeconds:0} s";
        else if ((await asking)["error"] is JsonObject error)
            failure = Str(error["message"]) ?? "initialize failed";
        if (failure is null) return lane;
        lock (gate) lane.Stopping = true;
        await lane.StopAsync();
        throw new JsonRpcException(JsonRpcException.InternalError, $"Oh My Pi ({mode.Name.ToLowerInvariant()}) did not start: {failure}");
    }

    /// <summary>
    /// The router's own request to a process, answered to the router alone. A process that is gone,
    /// or cannot be written to, answers with an error.
    /// </summary>
    async Task<JsonObject> RequestAsync(OmpLane lane, string method, JsonNode? @params)
    {
        var id = OwnPrefix + Interlocked.Increment(ref next);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (lane.Ended) return Gone(id, lane);
            own[id] = (lane, answer);
        }
        try
        {
            await ToLaneAsync(lane, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            lock (gate) own.Remove(id);
            return Gone(id, lane);
        }
        return await answer.Task;
    }

    static JsonObject Gone(string id, OmpLane lane) =>
        Error(id, JsonRpcException.InternalError, $"The {lane.Mode.Name.ToLowerInvariant()} Oh My Pi process stopped.");

    /// <summary>The service's answer to one of omp's requests goes back to its process, with omp's ID.</summary>
    async Task AnswerToLaneAsync(JsonObject message, JsonNode id)
    {
        (OmpLane Lane, JsonNode Id, string? Session) request;
        lock (gate)
        {
            var key = Str(id) ?? Key(id);
            if (!laneRequests.TryGetValue(key, out request)) return; // withdrawn, or not omp's
        }
        message["id"] = request.Id.DeepClone();
        try { await ToLaneAsync(request.Lane, message); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        finally
        {
            lock (gate)
            {
                laneRequests.Remove(Str(id) ?? Key(id));
                var nativeKey = (request.Lane, Key(request.Id));
                if (routerIds.GetValueOrDefault(nativeKey) == (Str(id) ?? Key(id))) routerIds.Remove(nativeKey);
            }
        }
    }

    // ---------------------------------------------------------------- switching

    /// <summary>
    /// <c>session/set_config_option</c> for <c>mode</c>: the session is closed in its process and resumed in
    /// the other one (omp's resume brings back its model and effort). 
    /// Read-only is saved before the switch: a session must never stay full access on disk while the
    /// client shows it default. Full access is saved after; a failure there only loses the choice.
    /// </summary>
    async Task SwitchAsync(JsonObject message, JsonNode id, string sessionId)
    {
        var value = Str(message["params"]?["value"]);
        Live? open;
        int turns;
        lock (gate)
        {
            open = live.GetValueOrDefault(sessionId);
            turns = prompting.GetValueOrDefault(sessionId);
        }
        if (open is null)
            throw new JsonRpcException(JsonRpcException.InvalidParams, $"The Oh My Pi session {sessionId} is not open.");
        var target = OmpModes.ById(value);
        var now = open.Lane.Mode;
        if (target is not null && target == now)
        {
            await ToServiceAsync(Result(id, Options(open, open.Lane.Mode)));
            return;
        }
        if (target is null)
            throw new JsonRpcException(JsonRpcException.InvalidParams, $"No mode {value}: Oh My Pi sessions use default or full-access.");
        if (turns > 0)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "A turn of this session is running; switch the mode once it has ended.");

        var from = open.Lane;
        var held = new List<OmpLane>();
        void Hold(OmpLane lane) // under the lock
        {
            lane.Holds++;
            held.Add(lane);
        }
        var closed = false;
        var lowering = target == OmpModes.ReadOnly;
        lock (gate) switchingOpen.Add(sessionId);
        try
        {
            lock (gate) Hold(from);
            await ReserveAsync(target, Hold); // started first: a process that cannot start leaves the session where it is
            if (lowering)
                try
                {
                    modes.Set(sessionId, target);
                }
                catch (IOException e)
                {
                    throw new JsonRpcException(JsonRpcException.InternalError,
                        $"Gorynych could not save this session as default ({e.Message}), so it stays in full access.");
                }

            var answer = await RequestAsync(from, AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId });
            if (answer["error"] is JsonObject closeError)
                throw new JsonRpcException(JsonRpcException.InternalError, $"Could not close the session: {Str(closeError["message"])}");
            lock (gate) if (live.GetValueOrDefault(sessionId) == open) live.Remove(sessionId);
            closed = true;

            var resume = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = open.Cwd, ["mcpServers"] = open.McpServers?.DeepClone() ?? new JsonArray() };
            var (resumed, opened, why) = await ResumeInAsync(target, resume, open, Hold);
            if (opened is null)
            {
                // Back where it was, so the session stays usable; the client hears why the switch failed.
                var (_, back, whyNot) = await ResumeInAsync(from.Mode, resume.DeepClone().AsObject(), open, Hold);
                if (back is not null)
                {
                    closed = false;
                    if (lowering) TrySave(sessionId, from.Mode);
                }
                else options.Log?.Invoke($"omp {sessionId}: could not resume it in the {from.Mode.Id} process either: {whyNot}");
                await ToServiceAsync(Error(id, JsonRpcException.InternalError,
                    $"Oh My Pi could not open this session in {target.Name.ToLowerInvariant()} mode: {why}"));
                return;
            }
            closed = false;
            if (!lowering && !TrySave(sessionId, target))
                options.Log?.Invoke($"omp {sessionId}: full access was not saved; the session opens default next time");
            options.Log?.Invoke($"omp {sessionId}: now {target.Id}");
            await ToServiceAsync(Result(id, Options(opened, target)));
        }
        catch when (closed)
        {
            // Closed in its process and open nowhere: back where it was before the error is answered.
            var resume = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = open.Cwd, ["mcpServers"] = open.McpServers?.DeepClone() ?? new JsonArray() };
            try
            {
                var (_, back, whyNot) = await ResumeInAsync(from.Mode, resume, open, Hold);
                if (back is null) options.Log?.Invoke($"omp {sessionId}: could not resume it in the {from.Mode.Id} process: {whyNot}");
                else if (lowering) TrySave(sessionId, from.Mode);
            }
            catch (Exception e)
            {
                options.Log?.Invoke($"omp {sessionId}: could not resume it in the {from.Mode.Id} process: {e.Message}");
            }
            throw;
        }
        finally
        {
            lock (gate)
            {
                switchingOpen.Remove(sessionId);
                foreach (var lane in held) lane.Holds--;
            }
            foreach (var lane in held.Distinct()) StopIfIdle(lane);
        }
    }

    /// <summary>
    /// A <c>session/resume</c> of the router's own in the process of <paramref name="mode"/>, held for the
    /// switch. On success the session is open there (registered with its answer); otherwise the reason.
    /// </summary>
    async Task<(JsonObject? Answer, Live? Opened, string Why)> ResumeInAsync(OmpMode mode, JsonObject resume, Live was, Action<OmpLane> hold)
    {
        var id = Str(resume["sessionId"])!;
        var lane = await ReserveAsync(mode, hold);
        var answer = await RequestAsync(lane, AcpMethods.Agent.SessionResume, resume);
        if (answer["result"] is not JsonObject result) return (answer, null, Str(answer["error"]?["message"]) ?? "no reason given");
        if (options.BeforeResumeRegistration is { } before) await before();
        var opened = Opened(lane, was.Cwd, was.McpServers, result);
        lock (gate)
        {
            if (lane.Ended) return (answer, null, "The process ended after resume.");
            live[id] = opened;
        }
        return (answer, opened, "");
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

    /// <summary>Stops a second process that holds nothing any more; the default process stays.</summary>
    void StopIfIdle(OmpLane lane)
    {
        if (lane == main) return;
        lock (gate)
        {
            if (lane.Stopping || lane.Holds > 0
                || live.Values.Any(s => s.Lane == lane)
                || pending.Values.Any(p => p.Lane == lane)
                || own.Values.Any(o => o.Lane == lane)
                || laneRequests.Values.Any(r => r.Lane == lane))
                return;
            lane.Stopping = true;
            if (lanes.TryGetValue(lane.Mode, out var t) && t.IsCompletedSuccessfully && t.Result == lane) lanes.Remove(lane.Mode);
        }
        options.Log?.Invoke($"omp: the {lane.Mode.Name.ToLowerInvariant()} process holds no session; stopping it");
        _ = Task.Run(lane.StopAsync);
    }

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
                    await ToServiceAsync(line);
                    continue;
                }
                try
                {
                    await FromLaneAsync(lane, message);
                }
                catch (Exception e) when (e is not (IOException or ObjectDisposedException or OperationCanceledException))
                {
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

    async Task FromLaneAsync(OmpLane lane, JsonObject message)
    {
        var id = message["id"];
        if (message["method"] is null && id is not null)
        {
            await AnswerFromLaneAsync(lane, message, id);
            return;
        }
        var method = Str(message["method"]);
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
            // omp's own request: each process numbers its own, so the service gets the router's numbers.
            var routerId = $"omp-{Interlocked.Increment(ref next)}";
            lock (gate)
            {
                laneRequests[routerId] = (lane, id.DeepClone(), Str(message["params"]?["sessionId"]));
                routerIds[(lane, Key(id))] = routerId;
            }
            message["id"] = routerId;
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
            Live? open;
            lock (gate) open = live.GetValueOrDefault(sessionId);
            if (open is not null && open.Lane != lane) return; // from a process that no longer has the session
            if (open is not null) open.ConfigOptions = OwnOptions(update);
            OmpModes.AddTo(update, lane.Mode);
        }
        await ToServiceAsync(message);
    }

    async Task AnswerFromLaneAsync(OmpLane lane, JsonObject message, JsonNode id)
    {
        var key = Key(id);
        var result = message["result"] as JsonObject;
        Pending request;
        Live? open;
        string? forked = null;
        lock (gate)
        {
            if (Str(id) is { } ownId && ownId.StartsWith(OwnPrefix, StringComparison.Ordinal))
            {
                if (own.Remove(ownId, out var mine)) mine.Answer.TrySetResult(message);
                return;
            }
            if (!pending.Remove(key, out request)) request = default;
            var sessionId = request.SessionId;
            // A session that opens is registered together with its request's end, so no stop of an idle process comes in between.
            switch (request.Method)
            {
                case AcpMethods.Agent.SessionNew when result is not null && Str(result["sessionId"]) is { } created:
                    live[created] = Opened(lane, Str(request.Params?["cwd"]) ?? "", request.Params?["mcpServers"], result);
                    known.Add(created);
                    break;
                case AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad when result is not null && sessionId is not null:
                    if (!live.ContainsKey(sessionId))
                        live[sessionId] = Opened(lane, Str(request.Params?["cwd"]) ?? "", request.Params?["mcpServers"], result);
                    known.Add(sessionId);
                    break;
                case SessionFork when result is not null && Str(result["sessionId"]) is { } fork && sessionId is not null:
                    var parent = live.GetValueOrDefault(sessionId);
                    live[fork] = Opened(lane, Str(request.Params?["cwd"]) ?? parent?.Cwd ?? "", request.Params?["mcpServers"] ?? parent?.McpServers, result);
                    known.Add(fork);
                    forked = fork;
                    break;
                case AcpMethods.Agent.SessionPrompt when sessionId is not null:
                    EndTurn(sessionId);
                    break;
            }
            open = sessionId is null ? null : live.GetValueOrDefault(sessionId);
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
                if (result["agentCapabilities"] is not JsonObject capabilities) result["agentCapabilities"] = capabilities = new JsonObject();
                if (capabilities["_meta"] is not JsonObject meta) capabilities["_meta"] = meta = new JsonObject();
                meta[GorynychProtocol.CapOpenElsewhere] = true;
                break;
            case AcpMethods.Agent.SessionNew or AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad when result is not null:
                OmpModes.AddTo(result, lane.Mode);
                break;
            case SessionFork when result is not null && forked is not null:
                // A fork runs in the process of its parent, so it has its parent's mode.
                if (lane.Mode != OmpModes.ReadOnly && !TrySave(forked, lane.Mode))
                    options.Log?.Invoke($"omp {forked}: full access was not saved; the fork opens default next time");
                OmpModes.AddTo(result, lane.Mode);
                break;
            case AcpMethods.Agent.SessionSetConfigOption when result is not null:
                if (open is not null && open.Lane == lane) open.ConfigOptions = OwnOptions(result);
                OmpModes.AddTo(result, lane.Mode);
                break;
            case AcpMethods.Agent.SessionList when (result?["sessions"]) is JsonArray sessions:
                if (request.Params?["cursor"] is null && result?["nextCursor"] is null)
                    MergeOpen(sessions, Str(request.Params?["cwd"]));
                break;
        }
        if (request.SessionId is { } ended
            && ((request.Method == AcpMethods.Agent.SessionClose && message["error"] is null)
                || (Str(message["error"]?["message"]) ?? "").Contains("unknown session", StringComparison.OrdinalIgnoreCase)))
        {
            // A successful close releases the session.
            lock (gate)
                if (live.TryGetValue(ended, out var gone) && gone.Lane == lane) live.Remove(ended);
            StopIfIdle(lane);
        }
        await ToServiceAsync(message);
    }

    // Only merge into a complete, unpaged list: adding rows to a page would break its cursor.
    void MergeOpen(JsonArray sessions, string? cwd)
    {
        var ids = sessions.Select(s => Str(s?["sessionId"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        List<KeyValuePair<string, Live>> snapshot;
        lock (gate) snapshot = live.ToList();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (id, session) in snapshot)
        {
            if (!ids.Add(id) || (cwd is not null && !string.Equals(cwd, session.Cwd, comparison))) continue;
            sessions.Add((JsonNode)new JsonObject { ["sessionId"] = id, ["cwd"] = session.Cwd });
        }
    }

    /// <summary>
    /// A process ended. Its open sessions are gone, the service's requests to it are answered with an
    /// error and its own requests withdrawn. The default process ending ends the adapter.
    /// </summary>
    async Task LaneEndedAsync(OmpLane lane)
    {
        List<JsonNode> failed = [];
        List<string> withdrawn = [];
        lock (gate)
        {
            lane.Stopping = true;
            lane.Ended = true;
            all.Remove(lane);
            if (lanes.TryGetValue(lane.Mode, out var t) && t.IsCompletedSuccessfully && t.Result == lane) lanes.Remove(lane.Mode);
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
            foreach (var (ownId, o) in own.Where(kv => kv.Value.Lane == lane).ToList())
            {
                own.Remove(ownId);
                o.Answer.TrySetResult(Gone(ownId, lane));
            }
            foreach (var sessionId in live.Where(kv => kv.Value.Lane == lane).Select(kv => kv.Key).ToList())
            {
                live.Remove(sessionId);
                prompting.Remove(sessionId);
                if (lane != main) lost[sessionId] = lane.Mode;
            }
            if (lane != main) ended[lane.Mode] = lane;
        }
        // Its output ended; the process may not have yet (StartLaneAsync waits for this stop).
        if (lane != main) _ = Task.Run(lane.StopAsync);
        foreach (var requestId in withdrawn)
            await TryToServiceAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = AcpMethods.Protocol.CancelRequest,
                ["params"] = new JsonObject { ["requestId"] = requestId },
            });
        foreach (var requestId in failed)
            await TryToServiceAsync(Error(requestId, JsonRpcException.InternalError, $"The {lane.Mode.Name.ToLowerInvariant()} Oh My Pi process stopped."));
        if (lane != main) return;
        try
        {
            try { await lane.StopAsync(); }
            catch (Exception e) { options.Log?.Invoke($"omp: stopping the main process failed: {e.Message}"); }
            await StopAsync();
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
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await serviceGate.WaitAsync();
        try
        {
            await toService.WriteAsync(bytes);
            await toService.FlushAsync();
        }
        finally
        {
            serviceGate.Release();
        }
    }
}
