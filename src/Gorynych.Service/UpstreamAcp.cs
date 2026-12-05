using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal static class UpstreamAcp
{
    public static void MarkFullAccess(string agent, JsonNode? state)
    {
        var full = agent switch { "claude-acp" => "bypassPermissions", "codex-acp" => "agent-full-access", _ => null };
        if (full is null || state is not JsonObject obj) return;
        static void Mark(JsonObject item)
        {
            if (item["_meta"] is not JsonObject) item["_meta"] = new JsonObject();
            item["_meta"]![GorynychProtocol.MetaFullAccess] = true;
        }
        if (obj["modes"]?["availableModes"] is JsonArray modes)
            foreach (var mode in modes.OfType<JsonObject>()) if ((string?)mode["id"] == full) Mark(mode);
        if (obj["configOptions"] is JsonArray configs)
            foreach (var config in configs.OfType<JsonObject>().Where(c => (string?)c["category"] == "mode"))
                if (config["options"] is JsonArray options)
                    foreach (var option in options.OfType<JsonObject>())
                    {
                        if ((string?)option["value"] == full) Mark(option);
                        if (option["options"] is JsonArray grouped)
                            foreach (var value in grouped.OfType<JsonObject>()) if ((string?)value["value"] == full) Mark(value);
                    }
    }

    public static JsonObject? AddPeerTools(string agent, JsonObject? meta, string? peerInstructions = null)
    {
        if (agent != "claude-acp") return meta;
        var result = meta?.DeepClone().AsObject() ?? new JsonObject();
        static JsonObject Object(JsonObject parent, string key)
        {
            if (parent[key] is null) parent[key] = new JsonObject();
            return parent[key] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, $"_meta.{key} must be an object");
        }
        var options = Object(Object(result, "claudeCode"), "options");
        if (peerInstructions is not null)
        {
            // Upstream computes its preset from _meta.systemPrompt or AIR before options are
            // spread over it. Carry that computed append forward when no SDK option overrides it.
            if (options["systemPrompt"] is null)
            {
                if (result["systemPrompt"] is JsonObject legacyPreset)
                    options["systemPrompt"] = legacyPreset.DeepClone();
                else if (result["systemPrompt"] is JsonValue legacyValue && legacyValue.TryGetValue<string>(out var replacement) && replacement.Length > 0)
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "_meta.systemPrompt cannot replace the Claude Code preset");
                else if (result["jetbrains"] is JsonObject jetbrains && jetbrains["air"] is JsonObject air &&
                    air["customInstructions"] is JsonValue value && value.TryGetValue<string>(out var custom) && custom.Length > 0)
                    options["systemPrompt"] = new JsonObject { ["append"] = custom };
            }
            if (options["systemPrompt"] is not null && options["systemPrompt"] is not JsonObject)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "claudeCode.options.systemPrompt must be a Claude Code preset");
            var prompt = Object(options, "systemPrompt");
            if ((prompt["type"] is not null && (string?)prompt["type"] != "preset") ||
                (prompt["preset"] is not null && (string?)prompt["preset"] != "claude_code"))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "claudeCode.options.systemPrompt must be a Claude Code preset");
            prompt["type"] = "preset";
            prompt["preset"] = "claude_code";
            var previous = (string?)prompt["append"];
            prompt["append"] = string.IsNullOrEmpty(previous) ? peerInstructions : previous + "\n\n" + peerInstructions;
        }
        if (options["allowedTools"] is null) options["allowedTools"] = new JsonArray();
        var tools = options["allowedTools"] as JsonArray ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "allowedTools must be an array");
        foreach (var name in GorynychProtocol.PeerTools)
            if (!tools.Any(value => value is JsonValue v && v.TryGetValue<string>(out var s) && s == name)) tools.Add((JsonNode?)JsonValue.Create(name));
        return result;
    }
}
