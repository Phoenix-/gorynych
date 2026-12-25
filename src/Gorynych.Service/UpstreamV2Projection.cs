using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Service;

internal static class UpstreamV2Projection
{
    // The adapter and host use this negotiated marker to select one background source.
    const string MetaNegotiatedV2 = "gorynych/upstreamAcpV2";

    internal static bool ProjectsSubagents(string adapter) => adapter is "claude-acp" or "codex-acp";

    internal static bool CarriesNativeEntity(string? kind, string? messageId) => kind switch
    {
        "tool_call_update" or "tool_call_content_chunk" or "terminal_update" or "terminal_output_chunk" => true,
        "agent_message" or "agent_message_chunk" or "agent_thought" or "agent_thought_chunk" => messageId is { Length: > 0 },
        _ => false,
    };

    internal static bool IsNegotiated(JsonNode? meta) =>
        meta?[MetaNegotiatedV2] is JsonValue value && value.TryGetValue<bool>(out var negotiated) && negotiated;

    internal static JsonObject Initialize(V2.InitializeResponse response, bool peerTerminal)
    {
        var native = JsonSerializer.SerializeToNode(response, V2.AcpV2JsonContext.Default.InitializeResponse)!.AsObject();
        var legacy = new JsonObject
        {
            ["protocolVersion"] = AcpMethods.ProtocolVersion,
            ["agentInfo"] = native["info"]!.DeepClone(),
            ["authMethods"] = native["authMethods"]?.DeepClone(),
        };
        var visible = (native["_meta"] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
        visible.Remove(GorynychProtocol.CapPeerTerminalAdapter);
        visible.Remove(GorynychProtocol.CapPeerTerminalReceiver);
        visible[MetaNegotiatedV2] = true;
        if (peerTerminal) visible[GorynychProtocol.CapPeerTerminalAdapter] = true;
        legacy["_meta"] = visible;

        if (native["capabilities"]?["session"] is JsonObject session)
        {
            var features = new JsonObject { ["list"] = new JsonObject(), ["close"] = new JsonObject(), ["resume"] = new JsonObject() };
            foreach (var name in new[] { "delete", "additionalDirectories", "systemPrompt", "title" })
                if (session[name] is JsonObject capability) features[name] = capability.DeepClone();
            legacy["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = true,
                ["sessionCapabilities"] = features,
                ["promptCapabilities"] = new JsonObject
                {
                    ["image"] = session["prompt"]?["image"] is JsonObject,
                    ["audio"] = session["prompt"]?["audio"] is JsonObject,
                    ["embeddedContext"] = session["prompt"]?["embeddedContext"] is JsonObject,
                },
                ["mcpCapabilities"] = new JsonObject
                {
                    ["http"] = session["mcp"]?["http"] is JsonObject,
                },
            };
        }
        return legacy;
    }

    internal static void UpgradeMcpServers(JsonObject? parameters)
    {
        if (parameters?["mcpServers"] is not JsonArray servers) return;
        foreach (var server in servers.OfType<JsonObject>())
            if (!server.ContainsKey("type")) server["type"] = "stdio";
    }

    internal static JsonObject ConfigRequest(string method, JsonObject? parameters)
    {
        var result = parameters?.DeepClone().AsObject() ?? [];
        switch (method)
        {
            case AcpMethods.Agent.SessionSetMode:
                result["configId"] = "mode";
                Rename(result, "modeId", "value");
                break;
            case "session/set_model":
                result["configId"] = "model";
                Rename(result, "modelId", "value");
                break;
        }

        if (UpdateMetadata.Text(result["configId"]) is "fast" or "ultracode" &&
            UpdateMetadata.Text(result["value"]) is "off" or "on")
            result["value"] = UpdateMetadata.Text(result["value"]) == "on";
        if (result["value"] is JsonValue value && value.TryGetValue<bool>(out _)) result["type"] = "boolean";
        else result["type"] = "id";
        return result;
    }

    internal static JsonNode? ConfigResult(JsonNode? result)
    {
        if (result is not JsonObject obj || obj["configOptions"] is not JsonArray options) return result;
        foreach (var option in options.OfType<JsonObject>())
        {
            Rename(option, "configId", "id");
            if (UpdateMetadata.Text(option["type"]) == "boolean" &&
                option["currentValue"] is JsonValue value && value.TryGetValue<bool>(out var enabled))
            {
                option["type"] = "select";
                option["currentValue"] = enabled ? "on" : "off";
                option["options"] = new JsonArray(Choice("off", "Off"), Choice("on", "On"));
            }
            if (option["options"] is JsonArray values)
                foreach (var group in values.OfType<JsonObject>())
                    Rename(group, "groupId", "group");
        }
        return result;
    }

    internal static void AddModes(JsonObject result)
    {
        if (result["configOptions"] is not JsonArray options) return;
        var mode = options.OfType<JsonObject>().FirstOrDefault(option => UpdateMetadata.Text(option["category"]) == "mode");
        if (mode?["options"] is not JsonArray choices || mode["currentValue"] is not { } current) return;
        var available = new JsonArray();
        foreach (var choice in choices.OfType<JsonObject>())
        {
            if (choice["value"] is not JsonValue id) continue;
            var legacy = choice.DeepClone().AsObject();
            Rename(legacy, "value", "id");
            available.Add((JsonNode)legacy);
        }
        result["modes"] = new JsonObject { ["currentModeId"] = current.DeepClone(), ["availableModes"] = available };
    }

    static JsonObject Choice(string value, string name) => new() { ["value"] = value, ["name"] = name };

    static void Rename(JsonObject obj, string from, string to)
    {
        if (obj.Remove(from, out var value)) obj[to] = value;
    }

    internal static JsonObject PromptResult(JsonObject idle)
    {
        var reason = UpdateMetadata.Text(idle["stopReason"]);
        if (reason == "error")
        {
            var error = idle["error"] as JsonObject;
            var code = error?["code"] is JsonValue v && v.TryGetValue<int>(out var actual) ? actual : JsonRpcException.InternalError;
            throw new JsonRpcException(code, UpdateMetadata.Text(error?["message"]) ?? "Upstream ACP v2 turn failed.", error?["data"]?.DeepClone());
        }
        var result = new JsonObject { ["stopReason"] = reason is null or "none" ? "end_turn" : reason };
        foreach (var name in new[] { "usage", "_meta" })
            if (idle[name] is { } value) result[name] = value.DeepClone();
        (result["_meta"] as JsonObject)?.Remove(GorynychProtocol.MetaPeerTerminal);
        return result;
    }
}
