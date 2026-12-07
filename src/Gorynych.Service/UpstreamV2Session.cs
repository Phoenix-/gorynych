using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Model state for the native references and lifecycle of a single upstream session.</summary>
internal sealed class UpstreamV2Session
{
    readonly Lock gate = new();
    readonly Dictionary<string, string> legacyUserIds = new(StringComparer.Ordinal);
    UpstreamV2Updates updates = new();
    PromptExchange? prompt;
    TaskCompletionSource? replay;
    JsonObject? pendingMessage;
    readonly HashSet<(string Kind, string Id)> chunked = [];

    internal sealed class PromptExchange
    {
        public readonly TaskCompletionSource<JsonObject> Idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? NativeMessageId;
        public string? ObservedUser;
        public string? RunningMessageId;
        public JsonObject? TerminalState;
    }

    public PromptExchange BeginPrompt()
    {
        lock (gate)
        {
            if (prompt is not null)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "This session already has a foreground prompt.");
            return prompt = new PromptExchange();
        }
    }

    public void Accept(PromptExchange exchange, string messageId, string? legacyMessageId)
    {
        lock (gate)
        {
            exchange.NativeMessageId = messageId;
            if (exchange.RunningMessageId != messageId)
            {
                exchange.RunningMessageId = null;
                exchange.TerminalState = null;
            }
            if (legacyMessageId is { Length: > 0 })
            {
                if (legacyUserIds.Count >= 256) legacyUserIds.Remove(legacyUserIds.Keys.First());
                legacyUserIds[messageId] = legacyMessageId;
            }
            CompletePrompt(exchange);
        }
    }

    public void EndPrompt(PromptExchange exchange)
    {
        lock (gate)
            if (ReferenceEquals(prompt, exchange)) prompt = null;
    }

    public Task BeginReplay()
    {
        lock (gate)
        {
            if (replay is not null)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "This session is already replaying.");
            updates = new UpstreamV2Updates();
            chunked.Clear();
            return (replay = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public void EndReplay()
    {
        lock (gate)
        {
            replay = null;
            pendingMessage = null;
        }
    }

    public bool ProjectPermission(JsonObject permission)
    {
        lock (gate) return updates.ProjectPermission(permission);
    }

    public IReadOnlyList<JsonObject> Updates(JsonObject row)
    {
        lock (gate)
        {
            var output = new List<JsonObject>();
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            var id = UpdateMetadata.Text(row["messageId"]);
            if (pendingMessage is { } pending)
            {
                pendingMessage = null;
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
                            AddUpdate(output, chunk);
                        }
                }
            }

            switch (kind)
            {
                case "user_message":
                case "user_message_chunk":
                    if (replay is null && id is not null && (prompt is not null || legacyUserIds.ContainsKey(id)))
                    {
                        if (kind == "user_message" && prompt is { NativeMessageId: null } turn && turn.ObservedUser != id)
                        {
                            turn.ObservedUser = id;
                            turn.RunningMessageId = null;
                            turn.TerminalState = null;
                        }
                        return output; // the conductor has already published the user's prompt
                    }
                    if (kind == "user_message") RememberMessage(row, kind, id);
                    else AddUpdate(output, row);
                    break;
                case "agent_message":
                case "agent_thought":
                    RememberMessage(row, kind, id);
                    break;
                case "state_update":
                    if (row["background"] is JsonArray background && (replay is null || replay.Task.IsCompleted))
                        output.Add(UpstreamAirTasks.NativeV2Presence(background.Count != 0));
                    break;
                case "replay_complete":
                    break;
                default:
                    // The AIR replay mark cannot certify that v2 reported its background.
                    if (!UpstreamAirTasks.IsReplayEnd(row)) AddUpdate(output, row);
                    break;
            }
            return output;
        }
    }

    void RememberMessage(JsonObject row, string kind, string? id)
    {
        if (id is null || !chunked.Contains((kind + "_chunk", id)))
            pendingMessage = row;
    }

    void AddUpdate(List<JsonObject> output, JsonObject row)
    {
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        if (kind is "user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk" &&
            UpdateMetadata.Text(row["messageId"]) is { } id)
        {
            if (chunked.Count >= 512) chunked.Remove(chunked.First());
            chunked.Add((kind, id));
        }

        if (updates.Convert(row) is not { } update) return;
        if (UpdateMetadata.Text(update["sessionUpdate"]) == "user_message_chunk" &&
            UpdateMetadata.Text(update["messageId"]) is { } userId && legacyUserIds.TryGetValue(userId, out var legacyId))
            update["messageId"] = legacyId;
        output.Add(update);
    }

    // Called after the projected notifications are written. A response and the end state may
    // arrive in either order; both are needed before returning the blocking v1 prompt result.
    public void ObserveBoundary(JsonObject row)
    {
        lock (gate)
        {
            switch (UpdateMetadata.Text(row["sessionUpdate"]))
            {
                case "replay_complete":
                    replay?.TrySetResult();
                    break;
                case "state_update" when replay is null && prompt is { } turn:
                    switch (UpdateMetadata.Text(row["state"]))
                    {
                        case "running":
                        case "requires_action":
                            // Bind foreground work only after seeing the insertion, either
                            // in the response or in a user_message whose ID it can confirm.
                            turn.RunningMessageId = turn.NativeMessageId ?? turn.ObservedUser;
                            break;
                        case "idle" when turn.RunningMessageId is not null:
                            turn.TerminalState ??= row;
                            CompletePrompt(turn);
                            break;
                    }
                    break;
            }
        }
    }

    static void CompletePrompt(PromptExchange turn)
    {
        if (turn.NativeMessageId is { } id && turn.RunningMessageId == id && turn.TerminalState is { } terminal)
            turn.Idle.TrySetResult(terminal);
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
            if (terminals.TryGetValue(tool, out var terminal))
            {
                if (!terminal.Announced) terminal.Publish(tool, call);
                if (terminal.Exited && ended) terminals.Remove(tool);
            }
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
        if (patch["title"] is null) patch["title"] = request["title"]?.DeepClone();
        request["toolCall"] = patch;
        request.Remove("title");
        request.Remove("description");
        request.Remove("subject");
        return true;
    }

    JsonObject? ProjectTerminal(string id, JsonObject row)
    {
        if (!terminals.TryGetValue(id, out var terminal))
        {
            if (terminals.Count >= 256) terminals.Remove(terminals.Keys.First());
            terminals[id] = terminal = new DisplayTerminal();
        }

        var (output, delta, exited) = terminal.Observe(row);
        // Claude names display terminals after their tool call. Until the tool is
        // announced, save the terminal data for the real announcement.
        if (!converter.HasSeenTool(id) || terminal.Announced && output is null && !exited)
            return null;

        var tool = new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id };
        terminal.Publish(id, tool, output, delta, exited);
        return tool;
    }

    sealed class DisplayTerminal
    {
        const int DisplayLimit = 64 * 1024;
        string? text;
        string? cwd;
        JsonObject? exit;
        public bool Announced { get; private set; }
        public bool Exited => exit is not null;

        public (string? Output, bool Delta, bool Exited) Observe(JsonObject row)
        {
            cwd ??= UpdateMetadata.Text(row["cwd"]);
            string? output = null;
            var delta = false;
            if (UpdateMetadata.Text(row["output"]?["data"]) is { } snapshot && Decode(snapshot) is { } decoded)
            {
                var bounded = decoded.Length <= DisplayLimit ? decoded : decoded[..DisplayLimit];
                // v1 terminals append output. If v2 repeats a snapshot, send only
                // the suffix that has not already been displayed.
                var previous = text ?? "";
                output = bounded.StartsWith(previous, StringComparison.Ordinal) ? bounded[previous.Length..] : bounded;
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
            return (output is { Length: > 0 } ? output : null, delta, exited);
        }

        public void Publish(string id, JsonObject tool, string? output = null, bool delta = false, bool exited = false)
        {
            var meta = tool["_meta"] as JsonObject;
            if (meta is null) tool["_meta"] = meta = [];
            if (!Announced)
            {
                var info = new JsonObject { ["terminal_id"] = id };
                if (cwd is not null) info["cwd"] = cwd;
                meta["terminal_info"] = info;
                exited = Exited;
                Announced = true;
            }
            else if (text is not null && (delta || output != text))
            {
                // A plain client needs the full snapshot. A terminal-aware client
                // receives only the new text in the original snapshot or delta form.
                meta[SessionFeed.TerminalProjection] = output is null ? null : new JsonObject
                {
                    ["data"] = output, ["delta"] = delta,
                };
            }
            if (text is not null)
                meta["terminal_output"] = new JsonObject { ["terminal_id"] = id, ["data"] = text };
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
