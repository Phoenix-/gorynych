using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Upstream options known to retain permissions only for the current turn or session.</summary>
internal static class UpstreamPermissionPolicy
{
    static readonly HashSet<string> ClaudeSession = ["exit-plan-auto", "exit-plan-bypass", "exit-plan-accept-edits", "exit-plan-clear-auto", "exit-plan-clear-bypass", "exit-plan-clear-accept-edits"];
    static readonly HashSet<string> CodexSession = ["allow_for_session", "allow_session", "allow_permissions_session"];
    static readonly HashSet<string> Persistent = ["allow-with-updates", "allow-skill-exact", "allow-skill-prefix", "accept_execpolicy_amendment", "allow_always"];

    public static bool Applies(string agent) => agent is "claude-acp" or "codex-acp";

    public static JsonObject Filter(string agent, JsonObject request)
    {
        var copy = request.DeepClone().AsObject();
        if (copy["options"] is not JsonArray options) return copy;
        for (var index = options.Count - 1; index >= 0; index--)
        {
            if (options[index] is not JsonObject option) { options.RemoveAt(index); continue; }
            var kind = (string?)option["kind"];
            var id = (string?)option["optionId"];
            var once = id is { Length: > 0 } && (kind switch
            {
                "allow_once" => !Persistent.Contains(id) && !id.StartsWith("apply_network_policy_amendment:", StringComparison.Ordinal),
                "reject_once" => true,
                _ => false,
            });
            var session = kind == "allow_always" && id is not null &&
                (agent == "claude-acp" ? ClaudeSession.Contains(id) : CodexSession.Contains(id));
            // Fail closed on unfamiliar persistent options; only retain known session choices.
            if (!once && !session) options.RemoveAt(index);
        }
        return copy;
    }

    public static bool HasReject(JsonObject request) => request["options"] is JsonArray options &&
        options.OfType<JsonObject>().Any(o => (string?)o["kind"] == "reject_once" && (string?)o["optionId"] is { Length: > 0 });

    public static bool Offered(JsonObject request, JsonNode? answer)
    {
        if ((string?)answer?["outcome"]?["outcome"] == "cancelled") return true;
        var option = (string?)answer?["outcome"]?["optionId"];
        return (string?)answer?["outcome"]?["outcome"] == "selected" && option is not null &&
            request["options"] is JsonArray options && options.OfType<JsonObject>().Any(o => (string?)o["optionId"] == option);
    }
}
