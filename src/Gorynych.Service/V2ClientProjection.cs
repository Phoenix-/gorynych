using System.Text.Json.Nodes;
using System.Text;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>The beta ACP v2 wire view of the conductor's v2 journal model.</summary>
internal static class V2ClientProjection
{
    static readonly HashSet<string> HistoryKinds =
    [
        "user_message", "user_message_chunk", "agent_message", "agent_message_chunk", "agent_thought", "agent_thought_chunk",
        "tool_call_update", "tool_call_content_chunk", "plan_update", "plan_removed",
        "terminal_update", "terminal_output_chunk", "compaction_update", "compaction_summary_chunk",
        "subagent_update", "session_message", "session_message_chunk",
    ];

    static readonly string[] InternalOrReplacedMeta =
    [
        GorynychProtocol.CapLink, GorynychProtocol.MetaReplayFrom, GorynychProtocol.MetaPosition, GorynychProtocol.MetaSessionState,
        GorynychProtocol.MetaPromptId, GorynychProtocol.MetaPrompts, GorynychProtocol.MetaTurn,
        GorynychProtocol.MetaAgentTurn, GorynychProtocol.MetaStopReason, GorynychProtocol.MetaError,
        GorynychProtocol.MetaSteered, GorynychProtocol.MetaMessageId, GorynychProtocol.MetaLocalCommand,
        GorynychProtocol.MetaHostSeq, GorynychProtocol.MetaHistoryMark, GorynychProtocol.MetaForegroundState, Hosts.NativeHostShadow.Key,
        GorynychProtocol.MetaBackgroundWork, GorynychProtocol.MetaBackgroundKnown,
        GorynychProtocol.MetaSubagentSnapshot, GorynychProtocol.MetaSubagentLiveState, "gorynych/v1Diff", JournalTerminalDelta.Marker,
    ];

    static readonly string[] PrivateNativeMeta =
    [
        UpstreamV2Connection.NativeEntity, UpstreamV2Connection.LegacyOnly, NativePublication.Key, NativePublication.PromptBinding,
        GorynychProtocol.MetaUpstreamForeground, SubagentRouting.MetaSession, GorynychProtocol.MetaHost, GorynychProtocol.MetaHostTurnKind,
        GorynychProtocol.MetaHostBackgroundEvidence, GorynychProtocol.MetaBackgroundCompleteStream,
        GorynychProtocol.MetaBackgroundProcessExited, GorynychProtocol.MetaBoundReportPrompt,
        GorynychProtocol.MetaPeerTerminal, SessionFeed.TerminalProjection,
        "gorynych/steeringMessageId", "terminal_info", "terminal_output", "terminal_output_delta", "terminal_exit",
    ];

    static readonly string[] NativePayloadFields =
    [
        "content", "summary", "changes", "locations", "plan", "entries", "resource", "state", "background",
        "output", "size", "exitStatus", "error", "usage", "configOptions", "options", "availableCommands",
    ];

    internal static JsonObject SessionRequest(JsonNode? parameters)
    {
        if (parameters is not JsonObject obj)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected session parameters.");
        var request = obj.DeepClone().AsObject();
        CleanMeta(request);
        if (request["mcpServers"] is JsonArray servers)
            foreach (var server in servers.OfType<JsonObject>())
                if (UpdateMetadata.Text(server["type"]) == "stdio") server.Remove("type");
        return request;
    }

    internal static JsonObject SessionList(JsonObject result)
    {
        if (result["sessions"] is JsonArray sessions)
            foreach (var session in sessions.OfType<JsonObject>()) CleanMeta(session, keepListActivity: true);
        CleanMeta(result);
        return result;
    }

    internal static JsonObject SessionResult(JsonNode? result)
    {
        var visible = result as JsonObject ?? [];
        Configuration(visible);
        CleanMeta(visible);
        return visible;
    }

    internal static JsonObject? Update(JsonObject model, bool history) => Update(model, history, native: false);

    internal static JsonObject? Update(NativeSessionUpdate observation, bool history) =>
        Update(observation.Update, history || observation.History, native: true);

    static JsonObject? Update(JsonObject model, bool history, bool native)
    {
        var kind = UpdateMetadata.Text(model["sessionUpdate"]);
        // The compatibility bridge expands tool chunks, but retains compaction deltas.
        if (!native && kind == "tool_call_content_chunk") return null;
        if (kind is null || !HistoryKinds.Contains(kind) &&
            (history || kind is not ("session_info_update" or "usage_update" or "available_commands_update" or "config_option_update" or "notice" or "state_update" or "replay_complete") &&
                !kind.StartsWith('_')))
            return null;
        var visible = model.DeepClone().AsObject();
        if (native) return NativeUpdate(visible, kind, history);

        visible.Remove(JournalUpdateFormat.Marker);
        var steerPromptId = kind == "user_message_chunk" && visible["_meta"] is JsonObject originalMeta &&
            originalMeta[GorynychProtocol.MetaSteered] is JsonValue steered && steered.TryGetValue<bool>(out var accepted) && accepted
            ? UpdateMetadata.Text(originalMeta[GorynychProtocol.MetaPromptId])
            : null;
        CleanMeta(visible);
        if (steerPromptId is not null)
        {
            var meta = visible["_meta"] as JsonObject ?? [];
            meta[GorynychProtocol.MetaPromptId] = steerPromptId;
            visible["_meta"] = meta;
        }
        if (kind == "session_info_update" && visible.Count == 1) return null;
        if (history && kind == "subagent_update")
        {
            visible.Remove("state");
            visible.Remove("capabilities");
        }
        if (kind == "config_option_update") ConfigOptions(visible);
        if (kind == "tool_call_update")
        {
            visible.Remove("capabilities");
            if (visible["_meta"] is JsonObject terminalMeta)
            {
                terminalMeta.Remove("terminal_info");
                terminalMeta.Remove("terminal_output");
                terminalMeta.Remove("terminal_output_delta");
                terminalMeta.Remove("terminal_exit");
                terminalMeta.Remove(SessionFeed.TerminalProjection);
                if (terminalMeta.Count == 0) visible.Remove("_meta");
            }
            if (visible["content"] is JsonArray content)
                for (var index = content.Count - 1; index >= 0; index--)
                {
                    if (content[index] is not JsonObject item) continue;
                    UpdateDiffs.AddLegacyPatch(item);
                    CleanMeta(item);
                }
        }
        return visible;
    }

    static JsonObject? NativeUpdate(JsonObject update, string kind, bool history)
    {
        if (kind is "tool_call_update" or "terminal_update" or "subagent_update")
            update.Remove("capabilities"); // This face does not route these controls.
        if (history && kind == "subagent_update") update.Remove("state");
        CleanNativeMeta(update);
        return kind == "session_info_update" && update.Count == 1 ? null : update;
    }

    // Visit ACP payload fields only. Tool input/output, error data and extension values are opaque.
    internal static void CleanNativeMeta(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array) CleanNativeMeta(item);
            return;
        }
        if (node is not JsonObject obj) return;

        obj.Remove(JournalUpdateFormat.Marker);
        CleanMeta(obj);
        if (obj["_meta"] is JsonObject meta)
        {
            foreach (var name in PrivateNativeMeta) meta.Remove(name);
            if (meta.Count == 0) obj.Remove("_meta");
        }
        foreach (var field in NativePayloadFields)
            CleanNativeMeta(obj[field]);
    }

    // The journal retains the v1 extension. Its private projection selects the
    // incremental part of a native v2 snapshot, avoiding a second append.
    internal static IEnumerable<JsonObject> Terminals(JsonObject model)
    {
        var kind = UpdateMetadata.Text(model["sessionUpdate"]);
        if (kind == "session_info_update")
        {
            if (model["_meta"]?["terminal_exit"] is JsonObject standalone &&
                UpdateMetadata.Text(standalone["terminal_id"]) is { Length: > 0 } standaloneId)
                yield return TerminalExit(standalone, standaloneId);
            yield break;
        }
        if (kind != "tool_call_update") yield break;
        var replacement = (bool?)model["_meta"]?[SessionFeed.TerminalProjection]?["replace"] == true;
        var row = model.DeepClone().AsObject();
        SessionFeed.ProjectTerminalOutput(row, takesTerminalOutput: true);
        var meta = row["_meta"] as JsonObject;
        var info = meta?["terminal_info"] as JsonObject;
        var infoId = UpdateMetadata.Text(info?["terminal_id"]);
        var announced = new HashSet<string>(StringComparer.Ordinal);
        if (infoId is { Length: > 0 })
        {
            var terminal = new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = infoId };
            foreach (var field in new[] { "command", "cwd" })
                if (info![field] is { } value) terminal[field] = value.DeepClone();
            announced.Add(infoId);
            yield return terminal;
        }
        if (row["content"] is JsonArray content)
            foreach (var item in content.OfType<JsonObject>())
                if (UpdateMetadata.Text(item["type"]) == "terminal" && UpdateMetadata.Text(item["terminalId"]) is { Length: > 0 } id && announced.Add(id))
                    yield return new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = id };
        foreach (var key in new[] { "terminal_output", "terminal_output_delta" })
            if (meta?[key] is JsonObject output && UpdateMetadata.Text(output["terminal_id"]) is { Length: > 0 } id &&
                UpdateMetadata.Text(output["data"]) is { } data)
            {
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(data));
                yield return replacement
                    ? new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = id, ["output"] = new JsonObject { ["data"] = encoded } }
                    : new JsonObject { ["sessionUpdate"] = "terminal_output_chunk", ["terminalId"] = id, ["data"] = encoded };
            }
        if (meta?["terminal_exit"] is JsonObject exit && UpdateMetadata.Text(exit["terminal_id"]) is { Length: > 0 } exitId)
            yield return TerminalExit(exit, exitId);

        static JsonObject TerminalExit(JsonObject exit, string exitId)
        {
            var status = new JsonObject();
            if (exit.TryGetPropertyValue("exit_code", out var code)) status["exitCode"] = code?.DeepClone();
            if (exit.TryGetPropertyValue("signal", out var signal)) status["signal"] = signal?.DeepClone();
            return new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = exitId, ["exitStatus"] = status };
        }
    }

    internal static JsonObject ConfigChange(JsonObject request, JsonObject state, out string method)
    {
        method = AcpMethods.Agent.SessionSetConfigOption;
        var id = UpdateMetadata.Text(request["configId"]);
        var type = UpdateMetadata.Text(request["type"]);
        var value = request["value"];
        if (string.IsNullOrEmpty(id) || value is not JsonValue json ||
            !(type == "id" && json.TryGetValue<string>(out _) || type == "boolean" && json.TryGetValue<bool>(out _)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected a configId and a typed configuration value.");

        var native = (state["configOptions"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(option => UpdateMetadata.Text(option["id"]) == id);
        if (native is not null)
        {
            if ((UpdateMetadata.Text(native["type"]) == "boolean") != (type == "boolean"))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "The value type does not match the configuration option.");
            request["type"] = type == "id" ? "value_id" : type;
            return request;
        }

        var legacy = LegacyOptions(state).FirstOrDefault(option => UpdateMetadata.Text(option["id"]) == id);
        if (legacy is null || type != "id" || legacy["options"] is not JsonArray choices ||
            !choices.Any(option => JsonNode.DeepEquals(option?["value"], value)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Unknown configuration option or value.");
        method = id == "mode" ? AcpMethods.Agent.SessionSetMode : "session/set_model";
        request.Remove("configId");
        request.Remove("type");
        request.Remove("value");
        request[id == "mode" ? "modeId" : "modelId"] = value;
        return request;
    }

    internal static JsonObject ConfigurationUpdate(JsonObject state)
    {
        Configuration(state);
        return new JsonObject
        {
            ["sessionUpdate"] = "config_option_update",
            ["configOptions"] = state["configOptions"]!.DeepClone(),
        };
    }

    static void Configuration(JsonObject visible)
    {
        var options = visible["configOptions"] as JsonArray ?? [];
        foreach (var legacy in LegacyOptions(visible))
            options.Add((JsonNode)legacy);
        visible.Remove("modes");
        visible.Remove("models");
        if (visible["configOptions"] is null) visible["configOptions"] = options;
        ConfigOptions(visible);
    }

    static IEnumerable<JsonObject> LegacyOptions(JsonObject state)
    {
        var native = (state["configOptions"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        foreach (var (id, name, key, current, available) in new[]
        {
            ("mode", "Mode", "modes", "currentModeId", "availableModes"),
            ("model", "Model", "models", "currentModelId", "availableModels"),
        })
        {
            if (native.Any(option => UpdateMetadata.Text(option["id"]) == id || UpdateMetadata.Text(option["category"]) == id) ||
                state[key] is not JsonObject legacy || legacy[available] is not JsonArray choices ||
                UpdateMetadata.Text(legacy[current]) is not { } value)
                continue;
            var options = new JsonArray();
            foreach (var entry in choices.OfType<JsonObject>())
                if (entry.DeepClone() is JsonObject choice && choice.Remove(id == "model" && choice.ContainsKey("modelId") ? "modelId" : "id", out var choiceId))
                {
                    choice["value"] = choiceId;
                    options.Add((JsonNode)choice);
                }
            if (options.Count != 0)
                yield return new JsonObject
                {
                    ["id"] = id, ["category"] = id, ["name"] = name, ["type"] = "select",
                    ["currentValue"] = value, ["options"] = options,
                };
        }
    }

    static void ConfigOptions(JsonObject visible)
    {
        if (visible["configOptions"] is not JsonArray options) return;
        foreach (var option in options.OfType<JsonObject>())
        {
            if (option.Remove("id", out var id)) option["configId"] = id;
            if (option["options"] is JsonArray values)
                foreach (var group in values.OfType<JsonObject>())
                    if (group.Remove("group", out var groupId)) group["groupId"] = groupId;
        }
    }

    internal static void CleanMeta(JsonObject visible, bool keepListActivity = false)
    {
        if (visible["_meta"] is not JsonObject meta) return;
        foreach (var name in InternalOrReplacedMeta)
            if (!keepListActivity || name != GorynychProtocol.MetaSessionState) meta.Remove(name);
        if (meta.Count == 0) visible.Remove("_meta");
    }

    internal static void Permission(JsonObject request, string? recordedTitle = null)
    {
        if (!request.Remove("toolCall", out var value) || value is not JsonObject tool) return;
        request["title"] = UpdateMetadata.Text(tool["title"]) ?? recordedTitle ?? "Tool permission";
        var terminal = (tool["_meta"] as JsonObject)?["terminal_info"] as JsonObject;
        var input = tool["rawInput"] as JsonObject;
        var command = UpdateMetadata.Text(terminal?["command"] ?? input?["command"]);
        var cwd = UpdateMetadata.Text(terminal?["cwd"] ?? input?["cwd"]);
        if ((terminal is not null || UpdateMetadata.Text(tool["kind"]) == "execute") &&
            command is { Length: > 0 } && cwd is not null && Path.IsPathFullyQualified(cwd))
        {
            request["subject"] = new JsonObject
            {
                ["type"] = "command", ["command"] = command, ["cwd"] = cwd,
                ["toolCallId"] = tool["toolCallId"]?.DeepClone(),
            };
            CleanMeta(request);
            return;
        }
        tool["sessionUpdate"] = "tool_call_update";
        var projected = Update(new V1ToV2Updates().Convert(tool), history: false)!;
        projected.Remove("sessionUpdate");
        request["subject"] = new JsonObject { ["type"] = "tool_call", ["toolCall"] = projected };
        CleanMeta(request);
    }
}
