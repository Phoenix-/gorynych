using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Model state for the native references and lifecycle of a single upstream session.</summary>
internal sealed class UpstreamV2Session
{
    readonly Lock gate = new();
    readonly Dictionary<string, string> legacyUserIds = new(StringComparer.Ordinal);
    public UpstreamV2SteerBuffer Steering { get; } = new();
    UpstreamV2Updates updates = new();
    PromptExchange? prompt;
    bool foregroundActive;
    Guid? observedInterval;
    bool observedRunning;
    Guid? observedAttachment;
    TaskCompletionSource? replay;
    bool replayComplete;
    ProjectedUpdate? pendingMessage;
    internal readonly record struct ProjectedUpdate(JsonObject Update, string? CapturePromptId);
    readonly HashSet<(string Kind, string Id)> chunked = [];

    // Owned by the session lock. Insertion into active work can share its existing
    // running or requires_action state without a second foreground notification.
    internal sealed class PromptExchange(string? capturePromptId, UpstreamV2PeerReceipt? receipt, string? servicePromptId = null)
    {
        // A response can arrive after several user updates and even after idle.
        // Echoes in the same foreground share its outcome. Only the response
        // selects the native ID for this request.
        sealed class Foreground(bool active, Guid? interval)
        {
            public bool Running = active;
            public Guid? Interval = active ? interval : null;
            public JsonObject? Terminal;
        }

        Foreground? current;
        Dictionary<string, Foreground>? echoes;
        const int MaxEchoes = 64;
        int remainingBytes = 1 << 20;
        bool overflow, lostContinuity;
        bool sawRunning, endedBeforeAck;

        public readonly TaskCompletionSource<JsonObject> Idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? NativeMessageId { get; private set; }
        public Guid? Interval => current?.Interval;
        public string? ConfirmedRunningPrompt => !lostContinuity && current is { Running: true, Terminal: null } &&
            NativeMessageId is not null ? servicePromptId : null;
        public bool HasObservedInsertion => current is not null || overflow;
        bool IsBound => current is { Terminal: null };
        public string? CapturePromptId => IsBound ? capturePromptId : null;

        public void ObserveInsertion(string messageId, bool foregroundActive, Guid? interval)
        {
            if (NativeMessageId is not null || overflow || echoes?.ContainsKey(messageId) == true) return;
            if (current is not null) receipt?.Invalidate();
            echoes ??= new(StringComparer.Ordinal);
            var idBytes = Encoding.UTF8.GetByteCount(messageId);
            if (echoes.Count >= MaxEchoes || idBytes > remainingBytes)
            {
                overflow = true;
                return;
            }
            remainingBytes -= idBytes;
            if (current is not { Terminal: null }) current = new(foregroundActive, interval);
            echoes.Add(messageId, current);
        }

        public void Accept(string messageId, bool foregroundActive, Guid? interval, bool adapterReceipt = false)
        {
            NativeMessageId = messageId;
            var seen = echoes?.GetValueOrDefault(messageId);
            echoes = null;
            if (seen is null && current is not null) receipt?.Invalidate();
            // An uncorrelated running/idle pair cannot complete this prompt.
            // Waiting for the next turn's idle would also misattribute work.
            if (seen is null && (overflow || adapterReceipt && endedBeforeAck && !foregroundActive))
            {
                current = null;
                Idle.TrySetException(new JsonRpcException(JsonRpcException.InternalError,
                    "The prompt was inserted, but its foreground could not be identified."));
                return;
            }
            current = seen ?? new(foregroundActive, interval);
            if (current.Terminal is { } terminal) Idle.TrySetResult(terminal);
        }

        public void ObserveTool(string? child, JsonObject row)
        {
            if (IsBound) receipt?.ObserveTool(child, row);
        }

        public void ObserveForeground(string? state, JsonObject row, Guid? interval, int frameBytes)
        {
            if (NativeMessageId is null)
            {
                if (state is "running" or "requires_action") sawRunning = true;
                if (state == "idle" && sawRunning) endedBeforeAck = true;
            }
            if (current is not { Terminal: null } work) return;
            switch (work.Running, state)
            {
                case (false, "running" or "requires_action"):
                    work.Running = true;
                    work.Interval = interval;
                    break;
                case (true, "unknown"):
                    lostContinuity = true;
                    work.Interval = null;
                    break;
                case (true, "idle"):
                    work.Terminal = row;
                    // The single current result is always needed. Limit additional
                    // observations using the size of the original idle frame.
                    remainingBytes -= frameBytes;
                    if (NativeMessageId is not null) Idle.TrySetResult(row);
                    break;
            }
        }
    }

    public PromptExchange BeginPrompt(string? capturePromptId = null, UpstreamV2PeerReceipt? receipt = null, string? servicePromptId = null)
    {
        lock (gate)
        {
            if (prompt is not null)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "This session already has a foreground prompt.");
            return prompt = new PromptExchange(capturePromptId, receipt, servicePromptId);
        }
    }

    public bool HasObservedInsertion(PromptExchange exchange) { lock (gate) return exchange.HasObservedInsertion; }

    public void Accept(PromptExchange exchange, string messageId, string? legacyMessageId, bool adapterReceipt = false)
    {
        lock (gate)
        {
            if (legacyMessageId is { Length: > 0 }) RememberLegacyUserId(messageId, legacyMessageId);
            exchange.Accept(messageId, foregroundActive, observedInterval, adapterReceipt);
        }
    }

    void RememberLegacyUserId(string nativeId, string legacyId)
    {
        if (legacyUserIds.Count >= 256) legacyUserIds.Remove(legacyUserIds.Keys.First());
        legacyUserIds[nativeId] = legacyId;
    }

    internal bool InNativeTurn(Guid interval)
    {
        lock (gate) return replay is null && foregroundActive && observedRunning && observedInterval == interval;
    }

    public bool CanMatchSteerEcho(string nativeId)
    {
        lock (gate) return replay is null && foregroundActive && !legacyUserIds.ContainsKey(nativeId) &&
            !chunked.Contains(("user_message_chunk", nativeId));
    }

    public void RememberSteerEcho(string nativeId, string messageId)
    {
        lock (gate) RememberLegacyUserId(nativeId, messageId);
    }

    public void EndPrompt(PromptExchange exchange)
    {
        lock (gate)
            if (ReferenceEquals(prompt, exchange)) prompt = null;
    }

    public bool Reopening { get { lock (gate) return replay is not null; } }

    // Sample before down-conversion. A replay boundary belongs to its own route.
    // Repeated active snapshots describe one interval. The closing idle belongs
    // to that interval, subsequent background-only idle snapshots do not.
    internal (bool History, Guid? Interval) ObserveInterval(JsonObject row, bool ownerReplaying, Guid? attachment = null, bool? stagedHistory = null)
    {
        lock (gate)
        {
            if (attachment != observedAttachment)
            {
                observedAttachment = attachment;
                observedInterval = null;
            }
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (kind == "replay_complete" || (stagedHistory ?? (!replayComplete && (replay is not null || ownerReplaying))))
            {
                observedInterval = null;
                return (kind != "replay_complete", null);
            }
            if (kind != "state_update") return (false, observedInterval);
            var state = UpdateMetadata.Text(row["state"]);
            observedRunning = state == "running";
            if (state is "running" or "requires_action") return (false, observedInterval ??= Guid.NewGuid());
            var closing = state == "idle" ? observedInterval : null;
            observedInterval = null;
            return (false, closing);
        }
    }

    public void ResetReplayCompletion()
    {
        lock (gate) replayComplete = false;
    }

    bool nativeFollow, previousFollow, nativeReply;
    internal bool ReplayingChildren { get { lock (gate) return replay is not null && !nativeReply; } }

    // Runs on the upstream wire reader before it can process another
    // notification. EndReplay can run later on the request continuation.
    internal void NativeReplayAnswered()
    {
        lock (gate) nativeReply = true;
    }

    internal void FollowCreation()
    {
        lock (gate) nativeFollow = true;
    }

    public bool NativeFollow { get { lock (gate) return nativeFollow; } }

    public Task BeginReplay(bool follow = false)
    {
        lock (gate)
        {
            if (replay is not null)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "This session is already replaying.");
            previousFollow = nativeFollow;
            nativeFollow = follow;
            nativeReply = false;
            updates = new UpstreamV2Updates();
            replayComplete = false;
            chunked.Clear();
            return (replay = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public void EndReplay(bool accepted = true)
    {
        lock (gate)
        {
            if (!accepted) nativeFollow = previousFollow;
            replay = null;
            pendingMessage = null;
        }
    }

    public bool ProjectPermission(JsonObject permission)
    {
        lock (gate) return updates.ProjectPermission(permission);
    }

    public void ObservePeerChildTool(string child, JsonObject row)
    {
        lock (gate)
            if (replay is null || replay.Task.IsCompleted) prompt?.ObserveTool(child, row);
    }

    public IReadOnlyList<ProjectedUpdate> Updates(JsonObject row, bool emitBackground = true,
        bool projectSubagents = false, bool ownerReopening = false, bool classifySteerChunk = false)
    {
        lock (gate)
        {
            var output = new List<ProjectedUpdate>();
            var capturePromptId = replay is null || replay.Task.IsCompleted ? prompt?.CapturePromptId : null;
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            var id = UpdateMetadata.Text(row["messageId"]);
            if (pendingMessage is { } buffered)
            {
                pendingMessage = null;
                var pending = buffered.Update;
                var chunkKind = UpdateMetadata.Text(pending["sessionUpdate"]) + "_chunk";
                var messageId = UpdateMetadata.Text(pending["messageId"]);
                if (id != messageId || kind != chunkKind)
                {
                    if (pending["content"] is JsonArray blocks)
                        foreach (var block in blocks)
                        {
                            var chunk = pending.DeepClone().AsObject();
                            chunk["sessionUpdate"] = chunkKind;
                            chunk["content"] = block?.DeepClone();
                            AddUpdate(output, chunk, buffered.CapturePromptId);
                        }
                }
            }

            switch (kind)
            {
                case "user_message":
                case "user_message_chunk":
                    if (!classifySteerChunk && replay is null && id is not null && (prompt is not null || legacyUserIds.ContainsKey(id)))
                    {
                        if (!legacyUserIds.ContainsKey(id)) prompt?.ObserveInsertion(id, foregroundActive, observedInterval);
                        return output; // the conductor has already published the user's prompt
                    }
                    if (kind == "user_message") RememberMessage(row, kind, id, capturePromptId);
                    else AddUpdate(output, row, capturePromptId, retainNativeUserId: classifySteerChunk);
                    break;
                case "agent_message":
                case "agent_thought":
                    RememberMessage(row, kind, id, capturePromptId);
                    break;
                case "state_update":
                    if (emitBackground && (replay is null || replay.Task.IsCompleted))
                        output.Add(new(new JsonObject
                        {
                            ["sessionUpdate"] = "session_info_update",
                            ["_meta"] = new JsonObject
                            {
                                [GorynychProtocol.MetaBackgroundWork] = row["background"]?.DeepClone(),
                                [GorynychProtocol.MetaUpstreamForeground] = new JsonObject
                                {
                                    ["promptId"] = UpdateMetadata.Text(row["state"]) == "idle" ? prompt?.ConfirmedRunningPrompt : null,
                                    ["state"] = row["state"]?.DeepClone(),
                                    ["stopReason"] = row["stopReason"]?.DeepClone(),
                                    ["error"] = row["error"]?.DeepClone(),
                                },
                            },
                        }, null));
                    break;
                case "replay_complete":
                    break;
                case "subagent_update" when projectSubagents:
                    var announcement = row.DeepClone().AsObject();
                    // The v1 child transcript is read-only through its owning session.
                    announcement.Remove("capabilities");
                    string? marker = null;
                    if (row["state"] is JsonObject && (replayComplete || replay is null && !ownerReopening))
                        marker = replay is not null || ownerReopening
                            ? GorynychProtocol.MetaSubagentSnapshot : GorynychProtocol.MetaSubagentLiveState;
                    AddUpdate(output, announcement, capturePromptId, marker);
                    break;
                case "tool_call_update" when replay is null || replay.Task.IsCompleted:
                    prompt?.ObserveTool(null, row);
                    AddUpdate(output, row, capturePromptId);
                    break;
                default:
                    if (!UpstreamAirTasks.IsTaskUpdate(row) && !UpstreamAirTasks.IsReplayEnd(row))
                        AddUpdate(output, row, capturePromptId);
                    break;
            }
            return output;
        }
    }

    void RememberMessage(JsonObject row, string kind, string? id, string? capturePromptId)
    {
        if (id is null || !chunked.Contains((kind + "_chunk", id)))
            pendingMessage = new(row, capturePromptId);
    }

    void AddUpdate(List<ProjectedUpdate> output, JsonObject row, string? capturePromptId, string? subagentStateMarker = null,
        bool retainNativeUserId = false)
    {
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        if (kind is "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk" &&
            UpdateMetadata.Text(row["messageId"]) is { } id)
        {
            if (chunked.Count >= 512) chunked.Remove(chunked.First());
            chunked.Add((kind, id));
        }

        if (updates.Convert(row) is not { } update) return;
        if (subagentStateMarker is not null)
        {
            if (update["_meta"] is not JsonObject meta) update["_meta"] = meta = new JsonObject();
            meta[subagentStateMarker] = true;
        }
        if (!retainNativeUserId && UpdateMetadata.Text(update["sessionUpdate"]) == "user_message_chunk" &&
            UpdateMetadata.Text(update["messageId"]) is { } userId && legacyUserIds.TryGetValue(userId, out var legacyId))
            update["messageId"] = legacyId;
        var captureKind = UpdateMetadata.Text(update["sessionUpdate"]) is "agent_message_chunk" or "tool_call";
        output.Add(new(update, captureKind ? capturePromptId : null));
    }

    // Called after the projected notifications are written. A response and the end state may
    // arrive in either order; both are needed before returning the blocking v1 prompt result.
    public void ObserveBoundary(JsonObject row, int frameBytes = 0)
    {
        lock (gate)
        {
            switch (UpdateMetadata.Text(row["sessionUpdate"]))
            {
                case "replay_complete":
                    replayComplete = true;
                    replay?.TrySetResult();
                    break;
                case "state_update" when replay is null || replay.Task.IsCompleted:
                    var state = UpdateMetadata.Text(row["state"]);
                    foregroundActive = state is "running" or "requires_action";
                    prompt?.ObserveForeground(state, row, observedInterval, frameBytes);
                    break;
            }
        }
    }
}

/// <summary>Down-converts native tool, plan and terminal updates for the v1 adapter link.</summary>
internal sealed class UpstreamV2Updates
{
    readonly V2ToV1Updates converter = new();
    readonly Dictionary<string, JsonArray> toolContent = new(StringComparer.Ordinal);
    // Claude names display terminals after the tool that owns them. Keep state until each
    // terminal exits, including terminals whose initial report precedes the tool upsert.
    readonly Dictionary<string, DisplayTerminal> terminals = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> terminalOwners = new(StringComparer.Ordinal);

    public JsonObject? Convert(JsonObject row)
    {
        switch (UpdateMetadata.Text(row["sessionUpdate"]))
        {
            case "terminal_update":
            case "terminal_output_chunk":
                return UpdateMetadata.Text(row["terminalId"]) is { } terminalId ? ProjectTerminal(terminalId, row) : null;
            case "cursor_update":
                return null; // a native sequence cursor is not a Gorynych journal position
            case "plan_removed":
                return new JsonObject { ["sessionUpdate"] = "plan", ["entries"] = new JsonArray(), ["_meta"] = row["_meta"]?.DeepClone() };
            case "plan_update" when row["plan"] is JsonObject plan &&
                                    UpdateMetadata.Text(plan["type"]) == "markdown" && plan["content"] is { } markdown:
                return new JsonObject
                {
                    ["sessionUpdate"] = "plan",
                    ["entries"] = new JsonArray(new JsonObject { ["content"] = markdown.DeepClone(), ["priority"] = "medium", ["status"] = "in_progress" }),
                };
            case "tool_call_content_chunk":
                if (UpdateMetadata.Text(row["toolCallId"]) is not { } target || row["content"] is not { } item) return null;
                if (!toolContent.TryGetValue(target, out var content)) RememberToolContent(target, content = new JsonArray());
                if (content.Count >= 128) content.RemoveAt(0);
                content.Add(item.DeepClone());
                return ProjectTool(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = target, ["content"] = content.DeepClone(),
                });
            case "tool_call_update":
                if (UpdateMetadata.Text(row["toolCallId"]) is { } id && row.ContainsKey("content"))
                {
                    if (row["content"] is JsonArray snapshot) RememberToolContent(id, snapshot.DeepClone().AsArray());
                    else toolContent.Remove(id);
                }
                return ProjectTool(row);
            case "config_option_update":
                return (JsonObject?)UpstreamV2Projection.ConfigResult(row.DeepClone());
            default:
                return converter.Convert(row);
        }
    }

    void RememberToolContent(string id, JsonArray content)
    {
        if (toolContent.Count >= 128 && !toolContent.ContainsKey(id)) toolContent.Remove(toolContent.Keys.First());
        toolContent[id] = content;
    }

    JsonObject ProjectTool(JsonObject row)
    {
        var call = converter.Convert(row);
        if (UpdateMetadata.Text(call["status"]) == "cancelled") call["status"] = "failed";
        if (UpdateMetadata.Text(call["toolCallId"]) is { } tool)
        {
            var ended = UpdateMetadata.Text(call["status"]) is "completed" or "failed";
            var terminalId = (call["content"] as JsonArray)?.OfType<JsonObject>()
                .Where(item => UpdateMetadata.Text(item["type"]) == "terminal")
                .Select(item => UpdateMetadata.Text(item["terminalId"]))
                .FirstOrDefault(id => id is { Length: > 0 });
            if (terminalId is not null)
            {
                if (terminalOwners.Count >= 256 && !terminalOwners.ContainsKey(terminalId)) terminalOwners.Remove(terminalOwners.Keys.First());
                terminalOwners[terminalId] = tool;
            }
            terminalId ??= tool;
            if (terminals.TryGetValue(terminalId, out var terminal) && !terminal.Announced)
                terminal.Publish(terminalId, call);
            else
                PreserveTerminalOutput(call);
            if (ended) toolContent.Remove(tool);
        }
        return call;
    }

    public bool ProjectPermission(JsonObject request)
    {
        if (request["subject"] is not JsonObject subject ||
            UpdateMetadata.Text(subject["type"]) != "tool_call" ||
            subject["toolCall"] is not JsonObject tool) return false;
        var patch = tool.DeepClone().AsObject();
        patch["sessionUpdate"] = "tool_call_update";
        converter.ApplyToolMetadata(patch);
        patch.Remove("sessionUpdate");
        patch.Remove("capabilities");
        UpdateDiffs.Downgrade(patch);
        PreserveTerminalOutput(patch);
        if (patch["title"] is null) patch["title"] = request["title"]?.DeepClone();
        request["toolCall"] = patch;
        request.Remove("title");
        request.Remove("description");
        request.Remove("subject");
        return true;
    }

    void PreserveTerminalOutput(JsonObject tool)
    {
        if (tool["content"] is not JsonArray content) return;
        // The native history can reference an exited terminal again in a later
        // tool update. Keep its bounded snapshot for the life of this projection.
        foreach (var item in content.OfType<JsonObject>())
            if (UpdateMetadata.Text(item["type"]) == "terminal" &&
                UpdateMetadata.Text(item["terminalId"]) is { } id && terminals.TryGetValue(id, out var terminal) &&
                terminal.TryAddFallback(id, tool))
                return;
    }

    JsonObject? ProjectTerminal(string id, JsonObject row)
    {
        if (!terminals.TryGetValue(id, out var terminal))
        {
            if (terminals.Count >= 256) terminals.Remove(terminals.Keys.First());
            terminals[id] = terminal = new DisplayTerminal();
        }

        var (output, delta, exited, infoChanged, replace) = terminal.Observe(row);
        // Claude names display terminals after their tool call. Until the tool is
        // announced, save the terminal data for the real announcement.
        var tool = terminalOwners.GetValueOrDefault(id) ?? id;
        if (!converter.HasSeenTool(tool))
        {
            // A standalone terminal may exit without ever acquiring a tool.
            // Carry its outcome over the compatibility link without inventing one.
            if (!exited || row["exitStatus"] is not JsonObject status) return null;
            var exit = new JsonObject { ["terminal_id"] = id };
            if (status["exitCode"] is { } code) exit["exit_code"] = code.DeepClone();
            if (status["signal"] is { } signal) exit["signal"] = signal.DeepClone();
            return new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject { ["terminal_exit"] = exit },
            };
        }
        if (terminal.Announced && output is null && !exited && !infoChanged) return null;

        var update = new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = tool };
        terminal.Publish(id, update, output, delta, exited, infoChanged, replace);
        return update;
    }

    sealed class DisplayTerminal
    {
        const int DisplayLimit = 64 * 1024;
        string? text;
        string? cwd;
        string? command;
        JsonObject? exit;
        public bool Announced { get; private set; }
        public bool TryAddFallback(string id, JsonObject tool)
        {
            if (text is null) return false;
            var meta = tool["_meta"] as JsonObject;
            if (meta is null) tool["_meta"] = meta = [];
            meta["terminal_output"] = OutputSnapshot(id);
            meta[SessionFeed.TerminalProjection] = null;
            return true;
        }

        JsonObject OutputSnapshot(string id) => new() { ["terminal_id"] = id, ["data"] = text };

        public (string? Output, bool Delta, bool Exited, bool InfoChanged, bool Replace) Observe(JsonObject row)
        {
            var nextCwd = UpdateMetadata.Text(row["cwd"]);
            var nextCommand = UpdateMetadata.Text(row["command"]);
            var infoChanged = nextCwd is not null && nextCwd != cwd || nextCommand is not null && nextCommand != command;
            cwd = nextCwd ?? cwd;
            command = nextCommand ?? command;
            string? output = null;
            var delta = false;
            var replace = false;
            if (UpdateMetadata.Text(row["output"]?["data"]) is { } snapshot && Decode(snapshot) is { } decoded)
            {
                var bounded = decoded.Length <= DisplayLimit ? decoded : decoded[..DisplayLimit];
                // v1 terminals append output. If v2 repeats a snapshot, send only
                // the suffix that has not already been displayed.
                var previous = text ?? "";
                replace = !bounded.StartsWith(previous, StringComparison.Ordinal);
                output = replace ? bounded : bounded[previous.Length..];
                text = bounded;
            }
            else if (UpdateMetadata.Text(row["data"]) is { } chunk && Decode(chunk) is { } decodedChunk)
            {
                output = decodedChunk[..Math.Min(decodedChunk.Length, DisplayLimit - (text?.Length ?? 0))];
                text += output;
                delta = true;
            }

            var exited = false;
            if (row["exitStatus"] is JsonObject status)
            {
                var next = new JsonObject();
                if (status["exitCode"] is { } code) next["exit_code"] = code.DeepClone();
                if (status["signal"] is { } signal) next["signal"] = signal.DeepClone();
                exited = !JsonNode.DeepEquals(exit, next);
                exit = next;
            }
            return (output is { Length: > 0 } || replace ? output : null, delta, exited, infoChanged, replace);
        }

        public void Publish(string id, JsonObject tool, string? output = null, bool delta = false, bool exited = false, bool infoChanged = false, bool replace = false)
        {
            var meta = tool["_meta"] as JsonObject;
            if (meta is null) tool["_meta"] = meta = [];
            var wasAnnounced = Announced;
            if (!Announced || infoChanged)
            {
                var info = new JsonObject { ["terminal_id"] = id };
                if (cwd is not null) info["cwd"] = cwd;
                if (command is not null) info["command"] = command;
                meta["terminal_info"] = info;
                if (!Announced) exited = exit is not null;
                Announced = true;
            }
            if (wasAnnounced && text is not null && (replace || delta || output != text))
            {
                // A plain client needs the full snapshot. A terminal-aware client
                // receives only the new text in the original snapshot or delta form.
                meta[SessionFeed.TerminalProjection] = output is null ? null : new JsonObject
                {
                    ["data"] = output, ["delta"] = delta, ["replace"] = replace,
                };
            }
            if (text is not null)
                meta["terminal_output"] = OutputSnapshot(id);
            if (exited && exit is not null)
            {
                var terminalExit = exit.DeepClone().AsObject();
                terminalExit["terminal_id"] = id;
                meta["terminal_exit"] = terminalExit;
            }
            var content = tool["content"] as JsonArray;
            if (content is null) tool["content"] = content = [];
            if (!content.OfType<JsonObject>().Any(entry =>
                    UpdateMetadata.Text(entry["type"]) == "terminal" && UpdateMetadata.Text(entry["terminalId"]) == id))
                content.Add((JsonNode)new JsonObject { ["type"] = "terminal", ["terminalId"] = id });
        }

        static string? Decode(string encoded)
        {
            if (encoded.Length > 1024 * 1024) return null;
            try { return Encoding.UTF8.GetString(System.Convert.FromBase64String(encoded)).Replace("\r\n", "\n"); }
            catch (FormatException) { return null; }
        }
    }
}
