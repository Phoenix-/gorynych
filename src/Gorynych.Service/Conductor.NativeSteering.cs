using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // The pair of direct MCP test clients can also opt in on their freshly
    // created, unkeyed roots. A later resume cannot recreate that opening.
    internal bool NativeDirectSteering => NativeRuntime && options.NativeSelection is null &&
        options.NativeNewAdapterForTests is not null && !options.NativePromptKeysForTests;

    string? SteeringAdapter(ClientConnection client, string root, SessionFeed.NativeReader sender) =>
        NativePilot && options.NativeSelection?.CanWrite(root) == true ? ContinueAdapter(root) :
        NativeDirectSteering && client.NativeSteeringIds && !client.IsV2Bridge && sender.Created &&
            nativeCreationPublished && nativeNewRoot == root ? options.NativeNewAdapterForTests : null;

    static bool NativeSteerSupported(HostLink link) =>
        link.NativeRead && UpstreamV2Projection.ReportsPromptAcceptance(link.Info.Meta) &&
        AcpSteering.Supports(link.Info) && link.Info.Meta?[GorynychProtocol.MetaSteeringMessageId] is JsonValue ids &&
        ids.TryGetValue<bool>(out var on) && on;

    // Isolated profiles only. Keep the original turn's owner, cancellation and terminal.
    // A client which wants an idle fallback must own that separate prompt.
    internal async Task<JsonObject> SteerNativeAsync(ClientConnection client, JsonRpcRequest request,
        bool returnId, CancellationToken ct, NativeDispatch? dispatch = null)
    {
        if (Draining) throw Restarting();
        var steer = AcpSteering.Parse(request.Params);
        var root = steer.SessionId;
        if (!client.IsV2 || !steer.PromptRequired ||
            !feeds.TryGetValue(root, out var feed) || feed.NativeViewOnly ||
            feed.ActiveNativeReader(client) is not { } sender || SteeringAdapter(client, root, sender) is not { } adapter ||
            !NativeSteerSupported(sender.Link))
            throw AcpSteering.Refused("notSupported", "Steering needs a writable native opening with native input IDs and promptRequired.");
        if (steer.Prompt is not [TextContent { Text: var text }] || string.IsNullOrWhiteSpace(text) ||
            text.TrimStart().StartsWith('/') || request.Params is not JsonObject { Count: 3 } parameters ||
            parameters["prompt"] is not JsonArray { Count: 1 } blocks || blocks[0] is not JsonObject { Count: 2 })
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected one plain text block without a key.");

        Func<bool> cancelled = dispatch is null ? client.PromptCancellation(root, request.Sequence) : dispatch.Withdrawn;
        var accepted = dispatch is null ? feed.TrackUnpublishedInput(client) : null;
        var interval = feed.NativeSteerInterval(client, sender);
        using var use = await UseAsync(root, ct, nativeStart: true);
        var host = HostOf(use.Record);
        var link = sender.Link;
        if (use.Feed != feed || use.Record.Agent != adapter || host.RouteOf(root) != link)
            throw NativeHistoryUnavailable();

        SessionFeed.NativeSteer? attempt = null;
        try
        {
            Task<JsonNode?> response;
            await feed.ForwardGate.WaitAsync(ct);
            try
            {
                await sender.RefreshAsync(ct);
                var after = sender.InputCursor();
                var current = feed.NativeSteerInterval(client, sender);
                if (cancelled() || Draining) throw new OperationCanceledException();
                if (current is null) return AcpSteering.PromptRequiredResult();
                if (interval != current)
                    throw AcpSteering.Refused("turnNotSteerable", "The foreground turn changed before delivery.");

                var guard = NativeHostRead.PromptCursor(after);
                guard["interval"] = current.Value.ToString("D");
                bool Admit() => !IsStopping(host.Name) && host.OnCurrentRoute(root, link.Rpc, route =>
                    route == link && !route.Stopping && !cancelled() && !Draining &&
                    (attempt = feed.BeginNativeSteer(client, sender, current.Value, text)) is not null &&
                    (dispatch is null || dispatch.Commit()), false);
                response = await link.Rpc.StartForwardRequestAsync(GorynychProtocol.MethodSteering, new JsonObject
                {
                    ["sessionId"] = root, ["prompt"] = blocks.DeepClone(),
                    ["_meta"] = new JsonObject { [NativeHostRead.Key] = guard },
                }, Admit, ct, canWithdraw: () => dispatch is null && !client.Rpc.IsClosed);
            }
            finally { feed.ForwardGate.Release(); }

            var reply = await response as JsonObject;
            if (UpdateMetadata.Text(reply?["outcome"]) == AcpSteering.PromptRequired &&
                UpdateMetadata.Text(reply?["reason"]) == AcpSteering.NoRunningTurn && reply?["_meta"] is null)
                return AcpSteering.PromptRequiredResult();
            // Include the complete batch already visible at the time of the
            // ACK, including any correction after an apparent last chunk.
            await sender.RefreshAsync(ct);
            if (attempt is null || UpdateMetadata.Text(reply?["outcome"]) != AcpSteering.Injected ||
                reply?["_meta"] is not JsonObject meta ||
                UpdateMetadata.Text(meta[GorynychProtocol.MetaSteeringMessageId]) is not { } id ||
                string.IsNullOrWhiteSpace(id) || !await feed.SawNativeSteerAsync(client, sender, attempt, id, ct) ||
                !host.OnCurrentRoute(root, link.Rpc, route => route == link && feed.ActiveNativeReader(client) == sender, false))
                throw new IOException("Missing native steering receipt or insertion in this turn.");

            accepted?.Invoke();
            await RestoreNativeAfterInputAsync(root);
            var result = AcpSteering.Result(AcpSteering.Injected);
            if (returnId) result["_meta"] = new JsonObject { [GorynychProtocol.MetaSteeringMessageId] = id };
            return result;
        }
        catch (Exception e) when (attempt is not null && e is IOException or OperationCanceledException or JsonRpcException or ObjectDisposedException)
        {
            // Even a disconnect before the response can follow actual input.
            throw UncertainSteering(e);
        }
        finally
        {
            if (attempt is not null) feed.EndNativeSteer(attempt);
        }
    }
}

internal sealed partial class UpstreamV2Connection
{
    // This hop knows the actual adapter connection. Strip the private cursor
    // and avoid the journal projection's echo suppression and message aliases.
    async Task<JsonNode?> ForwardNativeSteerAsync(JsonObject? parameters, string? root, CancellationToken ct)
    {
        if (!IsV2 || !v2Steering || !steeringMessageIds || root is null || parameters is not { Count: 3 } ||
            parameters["_meta"] is not JsonObject { Count: 1 } meta ||
            meta[NativeHostRead.Key] is not JsonObject guard || !guard.Remove("interval", out var value) ||
            NativeHostRead.Id(value) is not { } interval || NativeHostRead.InputCursor(guard, root) is not { } cursor ||
            !sessions.TryGetValue(root, out var session) || !session.NativeFollow ||
            parameters["prompt"] is not JsonArray { Count: 1 } blocks || blocks[0] is not JsonObject { Count: 2 } block ||
            UpdateMetadata.Text(block["type"]) != "text" || UpdateMetadata.Text(block["text"]) is not { } text ||
            string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/'))
            throw Conductor.NativeHistoryUnavailable();
        parameters["_meta"] = new JsonObject
        {
            [GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = AcpSteering.PromptRequiredIdle },
        };
        return await upstream.ForwardRequestAsync(GorynychProtocol.MethodSteering, parameters,
            () => openSessions.ContainsKey(root) && Ingress!.CoversInput(cursor) && session.InNativeTurn(interval), ct);
    }
}
