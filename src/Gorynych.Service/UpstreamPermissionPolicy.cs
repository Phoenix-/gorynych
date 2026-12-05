using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Upstream options known to retain permissions only for the current turn or session.</summary>
internal static class UpstreamPermissionPolicy
{
    static readonly HashSet<string> ClaudeSession = ["exit-plan-auto", "exit-plan-bypass", "exit-plan-accept-edits", "exit-plan-clear-auto", "exit-plan-clear-bypass", "exit-plan-clear-accept-edits"];
    static readonly HashSet<string> CodexSession = ["allow_for_session", "allow_session", "allow_permissions_session"];
    static readonly HashSet<string> ClaudeAllowOnce = ["allow-once", "exit-plan-default"];
    static readonly HashSet<string> ClaudeRejectOnce = ["reject"];
    static readonly HashSet<string> CodexAllowOnce = ["allow_once", "accept", "allow_permissions_turn", "allow_permissions_turn_strict_auto_review"];
    static readonly HashSet<string> CodexRejectOnce = ["decline", "cancel", "reject_permissions"];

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
            var once = id is not null && (kind switch
            {
                "allow_once" => (agent == "claude-acp" ? ClaudeAllowOnce : CodexAllowOnce).Contains(id),
                "reject_once" => (agent == "claude-acp" ? ClaudeRejectOnce : CodexRejectOnce).Contains(id),
                _ => false,
            });
            var session = kind == "allow_always" && id is not null &&
                (agent == "claude-acp" ? ClaudeSession.Contains(id) : CodexSession.Contains(id));
            // Fail closed on unfamiliar persistent options; only retain known session choices.
            if (!once && !session) options.RemoveAt(index);
        }
        return copy;
    }

    public static bool Offered(JsonObject request, JsonNode? answer)
    {
        if ((string?)answer?["outcome"]?["outcome"] == "cancelled") return true;
        var option = (string?)answer?["outcome"]?["optionId"];
        return (string?)answer?["outcome"]?["outcome"] == "selected" && option is not null &&
            request["options"] is JsonArray options && options.OfType<JsonObject>().Any(o => (string?)o["optionId"] == option);
    }
}
