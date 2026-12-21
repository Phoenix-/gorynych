using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal static class UpstreamAcp
{
    internal const string OptionsCapability = "gorynych/upstreamSessionOptions";

    internal static void MarkOptions(JsonObject response, bool supported)
    {
        if (supported) (response["_meta"] ??= new JsonObject())[OptionsCapability] = true;
        else (response["_meta"] as JsonObject)?.Remove(OptionsCapability);
    }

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

    public static JsonObject? AddPeerTools(string agent, JsonObject? meta)
    {
        if (agent != "claude-acp") return meta;
        var result = meta?.DeepClone().AsObject() ?? new JsonObject();
        static JsonObject Object(JsonObject parent, string key)
        {
            if (parent[key] is null) parent[key] = new JsonObject();
            return parent[key] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, $"_meta.{key} must be an object");
        }
        var options = Object(Object(result, "claudeCode"), "options");
        if (options["allowedTools"] is null) options["allowedTools"] = new JsonArray();
        var tools = options["allowedTools"] as JsonArray ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "allowedTools must be an array");
        foreach (var name in GorynychProtocol.PeerTools)
            if (!tools.Any(value => value is JsonValue v && v.TryGetValue<string>(out var s) && s == name)) tools.Add((JsonNode?)JsonValue.Create(name));
        return result;
    }
}
