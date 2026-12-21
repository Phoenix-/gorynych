using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Omp;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    static string? Recommendation(string agent) => agent switch
    {
        "codex-acp" => "agent",
        "claude-acp" => "auto",
        _ => null,
    };

    internal static string? RecommendedMode(string agent, JsonObject state)
    {
        if (Recommendation(agent) is not { } id) return null;
        var matches = ChildModes(state).Where(m => NativeModeId(m.Value) == id).ToArray();
        return matches.Length == 1 && matches[0].Value["_meta"]?[GorynychProtocol.MetaFullAccess]?.GetValue<bool>() != true
            ? id : null;
    }

    // MCP can list tools inside session/new, before we have a session ID to bind.
    readonly ConcurrentDictionary<string, string> openingWorkspaces = new();
    IDisposable OpeningWorkspace(string token, string cwd)
    {
        openingWorkspaces[token] = cwd;
        return new AgentOperation(() => openingWorkspaces.TryRemove(token, out _));
    }

    // Short-lived hints only. Never consult this cache when deciding a child's permissions.
    readonly Lock optionGate = new();
    readonly Dictionary<(HostLink, string), (long Time, Task<JsonObject?> Result)> optionCache = new();

    Task<JsonObject?> PreviewAsync(AgentHost host, string cwd)
    {
        if (host.Name == "omp") return Task.FromResult<JsonObject?>(OmpAdapter.ChildPermissions());
        if (host.OptionsLink is not { } link || link.Info.Meta?[UpstreamAcp.OptionsCapability]?.GetValue<bool>() != true)
            return Task.FromResult<JsonObject?>(null);
        lock (optionGate)
        {
            var key = (link, cwd);
            var now = Environment.TickCount64;
            if (optionCache.TryGetValue(key, out var hit) && now - hit.Time < 60000 &&
                (!hit.Result.IsCompleted || hit.Result.IsCompletedSuccessfully && hit.Result.Result is not null))
                return hit.Result;
            if (optionCache.Count >= 32) optionCache.Remove(optionCache.MinBy(p => p.Value.Time).Key);
            var result = ReadPreviewAsync(host.Name, link, cwd);
            optionCache[key] = (now, result);
            return result;
        }
    }

    static async Task<JsonObject?> ReadPreviewAsync(string agent, HostLink link, string cwd)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var result = await link.Rpc.SendRequestAsync("session/options",
                new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, timeout.Token) as JsonObject;
            if (result?["configOptions"] is not JsonArray && result?["modes"] is not JsonObject) return null;
            return result;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonRpcException or InvalidOperationException or TimeoutException)
        {
            ServiceLog.Warn($"{agent}: session/options unavailable ({e.GetType().Name})");
            return null;
        }
    }

    JsonObject PreviewForPeer(string agent, JsonObject? state)
    {
        var configured = options.SessionDefaults?.ChildModeFor(agent);
        try { return DescribeOptions(agent, state, configured); }
        catch (Exception e) when (e is InvalidOperationException or FormatException or InvalidCastException)
        {
            // A malformed preview must not take down tools/list for the other agents.
            ServiceLog.Warn($"{agent}: invalid session/options response ({e.GetType().Name})");
            return DescribeOptions(agent, null, configured);
        }
    }

    async Task<JsonObject> DiscoverOptionsAsync(JsonObject args, CancellationToken ct)
    {
        var token = (string?)args["token"] ?? "";
        var parent = peerTokens.TryGetValue(token, out var sid) ? store.Get(sid)?.Cwd : null;
        parent ??= openingWorkspaces.GetValueOrDefault(token);
        if ((bool?)args["offeredOnly"] == true)
        {
            var result = new JsonObject { ["offeredAgents"] = new JsonArray(OfferedAgents.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) };
            if (string.IsNullOrEmpty(parent)) return result;
            var previews = OfferedAgents.Select(a => (Agent: a, Task: PreviewAsync(Agent(a), parent))).ToArray();
            // The peers process has a two-second budget. Keep successful hints even if one host stalls.
            try { await Task.WhenAll(previews.Select(p => p.Task)).WaitAsync(TimeSpan.FromMilliseconds(1400), ct); }
            catch (TimeoutException) { }
            var lines = new List<string>();
            foreach (var (agent, task) in previews)
            {
                var preview = PreviewForPeer(agent, task.IsCompletedSuccessfully ? task.Result : null);
                lines.Add(ModeHint(preview));
            }
            result["modeHints"] = string.Join("\n", lines);
            return result;
        }
        if (parent is null) throw new JsonRpcException(JsonRpcException.InvalidRequest, "Unknown peer token");
        var name = (string?)args["agent"];
        if (string.IsNullOrWhiteSpace(name)) throw new JsonRpcException(JsonRpcException.InvalidParams, "agent is required");
        var host = Agent(name);
        if (args["cwd"] is not null && (args["cwd"] is not JsonValue folder || !folder.TryGetValue<string>(out _)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "cwd must be a string");
        var cwd = ResolveFolder(parent, (string?)args["cwd"]);
        var state = await PreviewAsync(host, cwd).WaitAsync(ct);
        return PreviewForPeer(host.Name, state);
    }

    internal static JsonObject DescribeOptions(string agent, JsonObject? state, string? configured)
    {
        var modes = new JsonArray();
        var configs = new JsonObject();
        var options = (state?["configOptions"] as JsonArray ?? []).OfType<JsonObject>();
        var native = (string?)state?["modes"]?["currentModeId"];
        foreach (var option in options)
        {
            var category = (string?)option["category"] ?? "";
            if (category == "mode") native = (string?)option["currentValue"] ?? native;
            if (SessionConfigOptions.AllowedCategories.Contains(category) && (string?)option["id"] is { } id)
                configs[id] = new JsonObject { ["category"] = category, ["current"] = option["currentValue"]?.DeepClone(),
                    ["options"] = option["options"]?.DeepClone() };
        }
        if (state is not null)
            foreach (var (_, value) in ChildModes(state))
                modes.Add((JsonNode)new JsonObject { ["id"] = NativeModeId(value), ["name"] = value["name"]?.DeepClone(),
                    ["description"] = value["description"]?.DeepClone() });
        var recommended = state is null ? null : RecommendedMode(agent, state);
        return new JsonObject
        {
            ["agent"] = agent, ["modes"] = modes,
            ["default_mode"] = configured ?? recommended ?? native,
            ["default_source"] = configured is not null ? "configured" : recommended is not null ? "recommended" :
                state is null ? "unknown" : "native",
            ["config_options"] = configs.Count == 0 ? null : configs,
            ["availability"] = state is null ? "unavailable before session creation" :
                agent == "omp" ? "permissions only before session creation" : "preview",
        };
    }

    internal static string ModeHint(JsonObject preview)
    {
        var id = (string?)preview["default_mode"];
        var source = (string)preview["default_source"]!;
        var modes = preview["modes"]!.AsArray().OfType<JsonObject>().ToArray();
        var choices = modes.Select(m => $"{m["id"]} ({m["name"]})" + ((string?)m["id"] == id ? $" [{source} default]" : "")).ToList();
        if (id is not null && !modes.Any(m => (string?)m["id"] == id))
            choices.Add($"{id} [{source} default, unverified]");
        return $"{preview["agent"]}: " + (choices.Count == 0 ? "options unavailable" : string.Join(", ", choices));
    }
}
