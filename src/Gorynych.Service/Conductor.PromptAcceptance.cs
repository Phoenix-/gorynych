using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // Both direct and reconnecting v2 clients treat an unkeyed write
    // loss as uncertain. Keep keyed receipts, commands and child reports local.
    static SessionFeed.AdapterPrompt? BeginAdapterPrompt(AgentHost host, SessionFeed feed, SessionRecord record,
        JsonRpcConnection rpc, PromptRequest prompt, bool localCommand, SessionFeed.V2Insertion? insertion)
    {
        if (insertion is not { Keyed: false } || record.ParentSessionId is not null ||
            localCommand || prompt.Prompt is not [TextContent { Text: var text }] || text.TrimStart().StartsWith('/'))
            return null;
        if (!host.OnCurrentRoute(record.SessionId, rpc, link =>
        {
            if (UpstreamV2Projection.ReportsPromptAcceptance(link.Info.Meta))
                feed.PendingAdapterPrompt = new(PromptIdOf(prompt)!, link, insertion);
            return true;
        }, false))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The session route changed before insertion.");
        return feed.PendingAdapterPrompt;
    }

    static async Task<Task<JsonNode?>> ForwardForInsertionAsync(AgentHost host, SessionFeed feed,
        SessionFeed.AdapterPrompt pending, ClientConnection client, JsonRpcRequest request, Func<bool> cancelled,
        CancellationToken ct, NativeDispatch? dispatch = null)
    {
        var route = pending.Route;
        var insertion = pending.Insertion;
        var parameters = request.Params!.DeepClone().AsObject();
        var meta = parameters["_meta"]!.AsObject();
        meta.Remove(GorynychProtocol.MetaMessageId);
        meta[UpstreamV2Connection.PromptAcceptance] = true;
        // Recheck the route and cancellation at the actual write boundary.
        // A downstream disconnect after dispatch does not cancel the turn.
        bool Admit() => host.OnCurrentRoute(feed.SessionId, route.Rpc, current =>
        {
            if (current != route || pending.Revoked || !ReferenceEquals(feed.PendingAdapterPrompt, pending) ||
                cancelled() || feed.Retired || dispatch is not null && (route.Stopping || !dispatch.Commit())) return false;
            insertion.ForwardedForAcceptance = true;
            return true;
        }, false);
        try
        {
            return await route.Rpc.StartForwardRequestAsync(AcpMethods.Agent.SessionPrompt, parameters, Admit, ct,
                canWithdraw: () => dispatch is null && !client.Rpc.IsClosed && !insertion.Acknowledged.Task.IsCompleted);
        }
        catch (JsonRpcException) when (!insertion.ForwardedForAcceptance && cancelled())
        {
            throw new JsonRpcException(JsonRpcException.RequestCancelled, "The prompt did not reach insertion.");
        }
    }

    static bool AcceptsInsertionFrame(AgentHost host, SessionFeed feed, JsonRpcConnection? source, string? sourceHostId,
        bool returningProjection, SessionFeed.AdapterPrompt? pending, string? hostStamp, JsonObject update, JsonNode receipt)
    {
        if (source is null || source.IsClosed || feed.Retired ||
            UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaPromptId]) is not { Length: > 0 } promptId)
            return false;
        var gap = UpdateMetadata.Text(receipt) == "gap";
        if (!gap && (receipt is not JsonValue flag || !flag.TryGetValue<bool>(out var accepted) || !accepted))
            return false;
        if (UpdateMetadata.Text(update["sessionUpdate"]) != (gap ? "session_info_update" : "user_message_chunk"))
            return false;
        if (sourceHostId is not null && (!SessionJournal.TryParseHostSeq(hostStamp, out var owner, out var seq) ||
            owner != sourceHostId || seq <= 0)) return false;
        if (pending is null)
            return returningProjection && sourceHostId is not null &&
                (host.RouteOf(feed.SessionId) is not { } current || current.Rpc == source);
        return pending.PromptId == promptId && host.OnCurrentRoute(feed.SessionId, source, link =>
            link == pending.Route && !pending.Revoked && pending.Insertion.ForwardedForAcceptance, false);
    }

    async Task ObserveInsertionAsync(AgentHost host, SessionFeed feed, JsonRpcConnection source,
        JsonObject update, SessionFeed.AdapterPrompt pending)
    {
        if (pending.Insertion.Acknowledged.Task.IsCompleted ||
            UpdateMetadata.Text(update["messageId"]) is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id) ||
            update["content"] is not JsonObject block || UpdateMetadata.Text(block["type"]) != "text") return;

        await feed.PublishV2PromptAsync([update], () => store.Touch(feed.SessionId), pending.Insertion,
            () => !ReferenceEquals(feed.PendingAdapterPrompt, pending) ||
                !host.OnCurrentRoute(feed.SessionId, source, link => link == pending.Route && !pending.Revoked, false),
            CancellationToken.None, confirmedId: id);
        if (store.Get(feed.SessionId) is { Deleted: false } record && UpdateMetadata.Text(block["text"]) is { } text)
            await ProvisionalTitleAsync(feed, record, source, [new TextContent { Text = text }]);
    }
}
