using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>The beta ACP v2 wire view of the conductor's v2 journal model.</summary>
internal static class V2ClientProjection
{
    static readonly HashSet<string> HistoryKinds =
    [
        "user_message", "user_message_chunk", "agent_message", "agent_message_chunk", "agent_thought", "agent_thought_chunk",
        "tool_call_update", "plan_update", "plan_removed", "terminal_update", "terminal_output_chunk", "compaction_update",
    ];

    static readonly string[] InternalOrReplacedMeta =
    [
        GorynychProtocol.CapLink, GorynychProtocol.MetaReplayFrom, GorynychProtocol.MetaPosition, GorynychProtocol.MetaSessionState,
        GorynychProtocol.MetaPromptId, GorynychProtocol.MetaPrompts, GorynychProtocol.MetaTurn,
        GorynychProtocol.MetaAgentTurn, GorynychProtocol.MetaStopReason, GorynychProtocol.MetaError,
        GorynychProtocol.MetaSteered, GorynychProtocol.MetaMessageId, GorynychProtocol.MetaLocalCommand,
        GorynychProtocol.MetaHostSeq, GorynychProtocol.MetaHistoryMark, GorynychProtocol.MetaForegroundState,
        GorynychProtocol.MetaBackgroundWork, GorynychProtocol.MetaBackgroundKnown, "gorynych/v1Diff",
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
            foreach (var session in sessions.OfType<JsonObject>()) CleanMeta(session);
        CleanMeta(result);
        return result;
    }

    internal static JsonObject SessionResult(JsonNode? result)
    {
        var visible = result as JsonObject ?? [];
        visible.Remove("modes");
        visible.Remove("models");
        ConfigOptions(visible);
        CleanMeta(visible);
        return visible;
    }

    internal static JsonObject? Update(JsonObject model, bool history)
    {
        var kind = UpdateMetadata.Text(model["sessionUpdate"]);
        if (kind is null || !HistoryKinds.Contains(kind) &&
            (history || kind is not ("session_info_update" or "usage_update" or "available_commands_update" or "config_option_update" or "notice" or "state_update" or "replay_complete") &&
                !kind.StartsWith('_')))
            return null;
        var visible = model.DeepClone().AsObject();
        visible.Remove(JournalUpdateFormat.Marker);
        CleanMeta(visible);
        if (kind == "session_info_update" && visible.Count == 1) return null;
        if (kind == "config_option_update") ConfigOptions(visible);
        if (kind == "tool_call_update")
        {
            SessionFeed.ProjectTerminalOutput(visible, takesTerminalOutput: false);
            if (visible["content"] is JsonArray content)
                for (var index = content.Count - 1; index >= 0; index--)
                {
                    if (content[index] is not JsonObject item) continue;
                    if (UpdateMetadata.Text(item["type"]) == "session") content.RemoveAt(index); // Subagent projection follows in 4c.
                    else
                    {
                        UpdateDiffs.AddLegacyPatch(item);
                        CleanMeta(item);
                    }
                }
        }
        return visible;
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

    internal static void CleanMeta(JsonObject visible)
    {
        if (visible["_meta"] is not JsonObject meta) return;
        foreach (var name in InternalOrReplacedMeta) meta.Remove(name);
        if (meta.Count == 0) visible.Remove("_meta");
    }

    internal static void Permission(JsonObject request)
    {
        if (!request.Remove("toolCall", out var value) || value is not JsonObject tool) return;
        request["title"] = UpdateMetadata.Text(tool["title"]) ?? "Tool permission";
        tool["sessionUpdate"] = "tool_call_update";
        var projected = Update(new V1ToV2Updates().Convert(tool), history: false)!;
        projected.Remove("sessionUpdate");
        request["subject"] = new JsonObject { ["type"] = "tool_call", ["toolCall"] = projected };
        CleanMeta(request);
    }
}
