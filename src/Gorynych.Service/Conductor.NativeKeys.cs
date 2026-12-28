using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // One fresh session on one dedicated in-process v2 host. No transcript,
    // successful resume or lookup grants permission to forward a key.
    async Task<JsonNode?> SendNativeKeyAsync(SessionFeed feed, ClientConnection client, JsonRpcRequest request,
        string key, NativeIngress owner, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        var root = feed.SessionId;
        if (nativeNewRoot != root || !owner.OwnsNewKeys(root) ||
            feed.ActiveNativeReader(client) is not { Created: true } sender)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "No adapter-owned keys on this opening.");

        var prompt = request.ParamsAs<PromptRequest>();
        ValidatePromptMediaSize(prompt.Prompt);
        if (prompt.SessionId != root || prompt.Prompt is not [TextContent { Text: var text }] ||
            string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/') ||
            request.Params is not JsonObject { Count: 2 } parameters ||
            parameters["prompt"] is not JsonArray { Count: 1 } blocks || blocks[0] is not JsonObject { Count: 2 })
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected one plain text block.");

        var cancelled = client.PromptCancellation(root, request.Sequence);
        using var use = await UseAsync(root, ct, nativeStart: true);
        var host = HostOf(use.Record);
        var link = sender.Link;
        if (use.Feed != feed || use.Record.Agent != options.NativeNewAdapterForTests ||
            !link.NativeRead || !UpstreamV2Projection.ReportsPromptAcceptance(link.Info.Meta) || host.RouteOf(root) != link)
            throw NativeHistoryUnavailable();

        // The same adapter handles retries, including a retry of a still
        // pending request. Only the write is serialized with session/cancel.
        SessionFeed.NativeStream? admitted = null;
        string? accepted = null;
        try
        {
            Task<JsonNode?> response;
            await feed.ForwardGate.WaitAsync(ct);
            try
            {
                if (cancelled() || feed.ActiveNativeReader(client) != sender)
                    throw new JsonRpcException(JsonRpcException.RequestCancelled, "No active submission.");
                await sender.RefreshAsync(ct);
                var after = sender.InputCursor();
                bool Admit() => !IsStopping(host.Name) && host.OnCurrentRoute(root, link.Rpc, current =>
                    current == link && !current.Stopping && !cancelled() && !Draining &&
                    (admitted = feed.BeginNativeKey(client, sender, owner, after)) is not null, false);
                response = await link.Rpc.StartForwardRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
                {
                    ["sessionId"] = root, ["prompt"] = blocks.DeepClone(), ["idempotencyKey"] = key,
                    ["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.PromptCursor(after) },
                }, Admit, ct, canWithdraw: () => !client.Rpc.IsClosed);
            }
            finally { feed.ForwardGate.Release(); }

            if (await response is not JsonObject reply ||
                UpdateMetadata.Text(reply["messageId"]) is not { Length: > 0 } id ||
                string.IsNullOrWhiteSpace(id) || !host.OnCurrentRoute(root, link.Rpc,
                    current => current == link && feed.CurrentNativeKey(admitted!), false))
                throw SessionFeed.UncertainKeyedPrompt();

            accepted = id;
            return new JsonObject { ["messageId"] = id };
        }
        catch (JsonRpcException) when (admitted is null && cancelled())
        {
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "The prompt did not reach insertion.");
        }
        catch (Exception e) when (admitted is not null && e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            throw SessionFeed.UncertainKeyedPrompt();
        }
        finally
        {
            if (admitted is not null) feed.EndNativeKey(admitted, accepted);
        }
    }
}
