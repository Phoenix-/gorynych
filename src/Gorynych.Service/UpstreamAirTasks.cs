using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Reduces one upstream adapter process's AIR v1 lifecycle to known background work.</summary>
internal sealed class UpstreamAirTasks(string agent)
{
    readonly Lock gate = new();
    readonly HashSet<string> replayEnded = new(StringComparer.Ordinal);
    readonly HashSet<string> verifiedImports = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, string?>> sessions = new(StringComparer.Ordinal);
    readonly Dictionary<string, (string Id, long Generation)> autonomousTurns = new(StringComparer.Ordinal);
    long nextTurnGeneration;

    internal (string Id, long Generation)? AutonomousTurn(string sessionId)
    {
        lock (gate) return autonomousTurns.TryGetValue(sessionId, out var turn) ? turn : null;
    }

    internal JsonObject? CancelAutonomousTurn(string sessionId, (string Id, long Generation) turn)
    {
        lock (gate)
        {
            if (!autonomousTurns.TryGetValue(sessionId, out var current) || current != turn) return null;
            autonomousTurns.Remove(sessionId);
            return NativeTurn("ended", "cancelled");
        }
    }

    internal static bool Supports(string agent) => agent is "claude-acp" or "codex-acp";

    // OMP supplies a live turn boundary only. It has no baseline for background work.
    internal static bool ObservesAir(string agent) => agent == "omp" || Supports(agent);

    internal static JsonObject? ClientMeta(string agent)
    {
        if (!ObservesAir(agent)) return null;
        var meta = new JsonObject
        {
            ["jetbrains"] = new JsonObject
            {
                ["air"] = new JsonObject
                {
                    ["version"] = 1,
                    ["capabilities"] = agent == "claude-acp" ? new JsonArray("asyncTasks", "loadReplayEnd", "sessionWriterGuard") : new JsonArray("asyncTasks"),
                },
            },
        };
        if (agent == "claude-acp") meta["terminal_output"] = true;
        if (agent == "omp") meta["omp/asyncJobTurns"] = true;
        return meta;
    }

    internal static bool IsTaskUpdate(JsonObject update) =>
        Text(update["sessionUpdate"]) is "async_task_spawned" or "async_task_progress" or "async_task_state_update";

    internal static bool IsReplayEnd(JsonObject update) =>
        update["_meta"] is JsonObject meta && meta["jetbrains"] is JsonObject vendor &&
        vendor["air"] is JsonObject air && air["loadReplayEnd"] is JsonValue end &&
        end.TryGetValue<bool>(out var ended) && ended;

    internal void EndImport(string sessionId)
    {
        lock (gate)
        {
            if (replayEnded.Remove(sessionId)) verifiedImports.Add(sessionId);
            else verifiedImports.Remove(sessionId);
        }
    }

    internal void Forget(string sessionId)
    {
        lock (gate)
        {
            replayEnded.Remove(sessionId);
            verifiedImports.Remove(sessionId);
            sessions.Remove(sessionId);
            autonomousTurns.Remove(sessionId);
        }
    }

    // Claude renders AIR tasks from history before its replay-end marker. Codex re-announces
    // live terminals after replay but before the load response, with no AIR events in its history.
    internal bool AcceptLiveUpdate(string sessionId, JsonObject update, bool importing)
    {
        lock (gate)
        {
            if (IsReplayEnd(update))
            {
                if (importing) replayEnded.Add(sessionId);
                return false;
            }
            return !importing || agent == "codex-acp" || agent == "claude-acp" && replayEnded.Contains(sessionId);
        }
    }

    /// <summary>Returns a replacement activity update, or null to consume the vendor frame.</summary>
    internal JsonObject? Apply(string sessionId, JsonObject update)
    {
        if (Text(update["asyncTaskId"]) is not { Length: > 0 and <= 512 } id) return null;
        var tool = Text(update["toolCallId"]);
        lock (gate)
        {
            var kind = Text(update["sessionUpdate"]);
            if (agent is ("claude-acp" or "omp") && kind == "async_task_spawned" &&
                Text(update["taskType"]) == "turn" && id.StartsWith("autonomous-turn-", StringComparison.Ordinal))
            {
                if (autonomousTurns.ContainsKey(sessionId)) return null;
                autonomousTurns[sessionId] = (id, ++nextTurnGeneration);
                return NativeTurn("started", null);
            }
            if (autonomousTurns.TryGetValue(sessionId, out var turnId) && id == turnId.Id)
            {
                if (kind != "async_task_state_update" || Text(update["state"]) is not ("completed" or "failed" or "stopped")) return null;
                autonomousTurns.Remove(sessionId);
                return NativeTurn("ended", Text(update["state"]) switch
                {
                    "failed" => "failed",
                    "stopped" when agent == "omp" => "cancelled",
                    _ => null
                });
            }
            if (agent == "omp") return null;
            sessions.TryGetValue(sessionId, out var tasks);
            if (kind == "async_task_spawned")
            {
                if (tasks is null) sessions[sessionId] = tasks = new(StringComparer.Ordinal);
                if (tasks.TryGetValue(id, out var existing) && (tool is null || tool == existing)) return null;
                tasks[id] = tool;
            }
            else
            {
                if (tasks is null || !tasks.TryGetValue(id, out var existing)) return null;
                var state = Text(update["state"]);
                if (kind == "async_task_state_update" && state is "completed" or "failed" or "stopped")
                    tasks.Remove(id);
                else if ((kind == "async_task_progress" || state is "running" or "paused") &&
                    tool is { Length: > 0 } && tool != existing)
                    tasks[id] = tool;
                else
                    return null;
            }

            // AIR does not establish a baseline for all background work. This list replaces only
            // the observed subset, and becomes empty once its last known task reaches a terminal state.
            var references = new JsonArray();
            var tools = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (task, toolCall) in tasks ?? [])
            {
                JsonNode reference = !string.IsNullOrWhiteSpace(toolCall) && tools.Add(toolCall)
                    ? new JsonObject { ["type"] = "tool_call", ["toolCallId"] = toolCall }
                    : new JsonObject { ["type"] = "air_task", ["_meta"] = new JsonObject { ["asyncTaskId"] = task } };
                references.Add(reference);
            }
            if (tasks?.Count == 0) sessions.Remove(sessionId);
            return new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaBackgroundKnown] = references },
            };
        }
    }

    static JsonObject NativeTurn(string mark, string? outcome)
    {
        var meta = new JsonObject { [GorynychProtocol.MetaAgentTurn] = mark };
        if (outcome is not null) meta["gorynych/nativeTurnOutcome"] = outcome;
        return new JsonObject { ["sessionUpdate"] = "session_info_update", ["_meta"] = meta };
    }

    internal T Synchronized<T>(Func<T> action)
    {
        lock (gate) return action();
    }

    internal JsonArray? Snapshot(string sessionId)
    {
        lock (gate)
        {
            if (agent == "omp" || agent == "claude-acp" && !verifiedImports.Contains(sessionId)) return null;
            var references = new JsonArray();
            if (!sessions.TryGetValue(sessionId, out var tasks)) return references;
            var tools = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (task, toolCall) in tasks)
            {
                JsonNode reference = !string.IsNullOrWhiteSpace(toolCall) && tools.Add(toolCall)
                    ? new JsonObject { ["type"] = "tool_call", ["toolCallId"] = toolCall }
                    : new JsonObject { ["type"] = "air_task", ["_meta"] = new JsonObject { ["asyncTaskId"] = task } };
                references.Add(reference);
            }
            return references;
        }
    }

    internal static void StripTaskMarker(JsonObject update)
    {
        if (update["_meta"] is not JsonObject meta || meta["jetbrains"] is not JsonObject vendor ||
            vendor["air"] is not JsonObject air || !air.Remove("asyncTasks")) return;
        if (air.All(pair => pair.Key == "version")) vendor.Remove("air");
        if (vendor.Count == 0) meta.Remove("jetbrains");
        if (meta.Count == 0) update.Remove("_meta");
    }

    static string? Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
}
