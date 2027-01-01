using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // A surviving older host understands the same method names but
    // cannot put response-only changes on the native coordination stream.
    static void RequireOrderedSettings(HostLink? link)
    {
        if (link?.Info.Meta?[UpstreamV2Connection.OrderedSettings] is not JsonValue flag ||
            !flag.TryGetValue<bool>(out var ordered) || !ordered)
            throw new JsonRpcException(JsonRpcException.InvalidRequest,
                "This adapter host needs an upgrade. Restart it after active work finishes.");
    }

    internal async Task<JsonNode?> ChangeNativeSettingAsync(ClientConnection client, JsonRpcRequest request,
        string root, CancellationToken ct)
    {
        if (request.Params is not JsonObject args ||
            string.IsNullOrWhiteSpace(UpdateMetadata.Text(args["configId"])) ||
            args["value"] is not JsonValue value ||
            !(UpdateMetadata.Text(args["type"]) switch
            {
                "id" => value.TryGetValue<string>(out _),
                "boolean" => value.TryGetValue<bool>(out _),
                _ => false,
            }))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected an option ID and a typed value.");

        var agent = client.AgentScope ?? DefaultAgent;
        if (!NativeCatalog || ContinueAdapter(root) != agent || !feeds.TryGetValue(root, out var feed) ||
            feed.ActiveNativeReader(client) is not { } reader || feed.NativeViewOnly)
            throw new JsonRpcException(-32002, "No writable session on this connection.");
        using var use = await UseAsync(root, ct, nativeStart: true);
        var host = HostOf(use.Record);
        var link = reader.Link;
        if (use.Feed != feed || use.Record.Agent != agent || host.RouteOf(root) != link || !link.NativeRead)
            throw NativeHistoryUnavailable();

        RequireOrderedSettings(link);
        await feed.OpenGate.WaitAsync(ct);
        try
        {
            if (feed.Relaying) throw NativeHistoryUnavailable();
            await reader.RefreshAsync(ct);
            var cursor = reader.InputCursor();
            var parameters = new JsonObject
            {
                ["sessionId"] = root, ["configId"] = args["configId"]!.DeepClone(),
                ["type"] = args["type"]!.DeepClone(), ["value"] = value.DeepClone(),
                ["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(cursor) },
            };
            bool Admit() => !Draining && !ct.IsCancellationRequested && !IsStopping(agent) &&
                host.OnCurrentRoute(root, link.Rpc, route => route == link && !route.Stopping &&
                    !feed.Relaying && !feed.NativeViewOnly && feed.ActiveNativeReader(client) == reader, false);
            var peers = feed.CurrentAutomatic();
            await feed.ForwardGate.WaitAsync(ct);
            peers?.BeginConfiguration();
            try
            {
                // Once written the result belongs to the opening, even if the requesting tab goes away.
                JsonNode? response;
                try
                {
                    // Order the write with prompts, Steer and cancel. The adapter
                    // decides whether this setting can change during a turn.
                    Task<JsonNode?> pending;
                    try
                    {
                        pending = await link.Rpc.StartForwardRequestAsync(request.Method, parameters, Admit, CancellationToken.None);
                    }
                    finally { feed.ForwardGate.Release(); }
                    response = await pending;
                }
                catch (JsonRpcException)
                {
                    // An adapter refusal does not invalidate the opening.
                    // Consume any independent changes ordered before it.
                    await reader.RefreshAsync(CancellationToken.None);
                    throw;
                }
                if (response?["configOptions"] is not JsonArray)
                {
                    peers?.Dispose();
                    throw new JsonRpcException(JsonRpcException.InternalError, "Adapter returned no configuration.");
                }
                await reader.RefreshAsync(CancellationToken.None);
                return response;
            }
            catch (Exception error) when (error is not JsonRpcException)
            {
                // A lost response cannot establish the new authority.
                peers?.Dispose();
                throw;
            }
            finally { peers?.EndConfiguration(); }
        }
        finally { feed.OpenGate.Release(); }
    }

    internal async Task<JsonNode?> RenameNativeAsync(ClientConnection client, JsonRpcRequest request,
        string root, CancellationToken ct)
    {
        var scope = client.AgentScope ?? DefaultAgent;
        if (!NativeCatalog || UpdateMetadata.Text(request.Params?["title"]) is not { } title || string.IsNullOrWhiteSpace(title))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected a nonempty session title.");
        var record = await FindNativeRootAsync(options.NativeSelection!, root, ct, scope);
        var host = HostOf(record);
        using var operation = RegisterAgentOperation(scope);
        var rpc = host.RouteOf(root)?.Rpc ?? await host.GetAsync(ct);
        if (record.Agent != scope || !host.CanSetStandardTitleOn(rpc))
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "This adapter does not support session titles.");
        var target = host.RouteOf(root) ?? host.OptionsLink;
        if (target?.Rpc != rpc) throw NativeHistoryUnavailable();
        RequireOrderedSettings(target);
        var feed = Feed(root);
        await feed.OpenGate.WaitAsync(ct);
        try
        {
            bool Admit() => !Draining && !ct.IsCancellationRequested && !IsStopping(scope) &&
                !feed.Relaying && !feed.NativeViewOnly && ContinueAdapter(root) == scope &&
                !target.Stopping && (host.RouteOf(root) ?? host.OptionsLink) == target;
            var result = await rpc.ForwardRequestAsync(request.Method, new JsonObject
            {
                ["sessionId"] = root, ["title"] = title,
            }, Admit, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(UpdateMetadata.Text(result?["title"])))
                throw new JsonRpcException(JsonRpcException.InternalError, "Adapter returned no stored title.");
            AnnounceList(root, scope, "updated", activity: false);
            return result;
        }
        finally { feed.OpenGate.Release(); }
    }
}

internal sealed partial class UpstreamV2Connection
{
    internal const string OrderedSettings = "gorynych/nativeOrderedSettings";

    // Record a response-only change at its position on the adapter reader.
    // Later notifications supersede this snapshot in their original order.
    async Task<JsonNode?> ForwardNativeSettingAsync(string method, string root, JsonObject parameters, CancellationToken ct)
    {
        bool title = method == "session/set_title";
        NativeIngress.Cursor? cursor = null;
        if (!title)
        {
            if (parameters["_meta"] is not JsonObject meta ||
                NativeHostRead.InputCursor(meta[NativeHostRead.Key], root) is not { } after)
                throw Conductor.NativeHistoryUnavailable();
            cursor = after;
            parameters.Remove("_meta");
        }
        bool Admit() => IsV2 && subagents.RootOf(root) is null && (title ||
            openSessions.ContainsKey(root) && sessions.TryGetValue(root, out var session) &&
            session.NativeFollow && Ingress!.CoversInput(cursor!.Value));
        void Observe(JsonNode? response)
        {
            if (!openSessions.ContainsKey(root) || response is not JsonObject obj) return;
            var key = title ? "title" : "configOptions";
            if (title ? UpdateMetadata.Text(obj[key]) is null : obj[key] is not JsonArray) return;
            Ingress!.Append(new(root, null, new JsonObject
            {
                ["sessionUpdate"] = title ? "session_info_update" : "config_option_update",
                [key] = obj[key]!.DeepClone(),
            }));
        }
        return await await upstream.StartForwardRequestAsync(method, parameters, Admit, ct, Observe);
    }
}
