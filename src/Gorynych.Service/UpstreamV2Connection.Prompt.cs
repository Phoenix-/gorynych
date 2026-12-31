using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class UpstreamV2Connection
{
    // Private to the local v1 projection. Older hosts finish a prompt at idle
    // and cannot report the earlier ACP v2 insertion boundary.
    internal const string PromptAcceptance = "gorynych/promptAcceptance";
    readonly ConcurrentDictionary<string, PendingPrompt> pendingPrompts = new(StringComparer.Ordinal);

    // Buffer the projected notifications, leaving native observations, permission
    // RPCs and the foreground tracker free to run before the response. A child
    // shares its root's queue so it cannot get ahead of its announcement.
    sealed class PendingPrompt
    {
        readonly Queue<(JsonObject Row, bool Echo)> updates = new();
        int remaining = 1 << 20;
        bool released;
        public bool Incomplete { get; private set; }

        public bool Hold(JsonObject parameters, bool echo = false)
        {
            lock (updates)
            {
                if (released) return false;
                if (Incomplete) return true;
                var size = Encoding.UTF8.GetByteCount(parameters.ToJsonString(AcpJson.TextOptions));
                if (updates.Count == 512 || size > remaining) Incomplete = true;
                else
                {
                    updates.Enqueue((parameters, echo));
                    remaining -= size;
                }
                return true;
            }
        }

        // The adapter may normalize the submitted text. Only a complete
        // update for the response ID can replace the caller's single block.
        // A later chunk makes the earlier full snapshot insufficient.
        public JsonObject? AcceptedBlock(string id)
        {
            JsonObject? block = null;
            lock (updates)
                foreach (var (row, echo) in updates)
                {
                    if (!echo || UpdateMetadata.Text(row["messageId"]) != id || !row.ContainsKey("content")) continue;
                    block = row["content"] is JsonArray { Count: 1 } content && content[0] is JsonObject input &&
                        UpdateMetadata.Text(input["type"]) == "text" && UpdateMetadata.Text(input["text"]) is not null
                        ? input : null;
                }
            return block;
        }

        public async Task DrainAsync(JsonRpcConnection local)
        {
            while (true)
            {
                (JsonObject Row, bool Echo) next;
                lock (updates)
                    if (!updates.TryDequeue(out next)) { released = true; return; }
                if (!next.Echo) await local.SendNotificationAsync(Update, next.Row);
            }
        }
    }

    async Task<bool> SendForInsertionAsync(string sessionId, JsonRpcRequest request, string promptId,
        Action<JsonNode?> accept, CancellationToken ct)
    {
        var parameters = request.Params!.AsObject();
        // A retry can return a retained ID with no new update or idle.
        // Publishing the request body under that ID could overwrite history.
        if (parameters.ContainsKey("idempotencyKey"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected an unkeyed prompt.");
        var meta = parameters["_meta"]!.AsObject();
        var after = Hosts.NativeHostRead.TakePromptCursor(meta, sessionId);
        meta.Remove(PromptAcceptance);
        meta.Remove(GorynychProtocol.MetaPromptId);
        meta.Remove(GorynychProtocol.MetaMessageId);
        if (meta.Count == 0) parameters.Remove("_meta");
        var native = after is not null && Ingress is { FullCatalog: true };
        if (parameters["prompt"] is not JsonArray { Count: > 0 } prompt ||
            !native && (prompt.Count != 1 || UpdateMetadata.Text(prompt[0]?["type"]) != "text"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected one text block.");

        // The native feed owns the original echo. Keep media out of the
        // legacy receipt and its bounded pre-response projection buffer.
        var block = native ? null : prompt[0];
        var pending = new PendingPrompt();
        void Accepted(JsonNode? response)
        {
            accept(response);
            if (!native && response is JsonObject reply && UpdateMetadata.Text(reply["messageId"]) is { Length: > 0 } id)
                block = pending.AcceptedBlock(id) ?? block;
        }
        if (!native && !pendingPrompts.TryAdd(sessionId, pending))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "A prompt is already awaiting insertion.");
        try
        {
            try
            {
                var response = await upstream.StartForwardRequestAsync(AcpMethods.Agent.SessionPrompt, parameters,
                    () => openSessions.ContainsKey(sessionId) &&
                        (after is null || Ingress?.CoversInput(after.Value) == true), ct, Accepted);
                PromptWritten(sessionId, request.Sequence);
                var result = await response;
                if (result is not JsonObject reply || UpdateMetadata.Text(reply["messageId"]) is not { Length: > 0 } id ||
                    string.IsNullOrWhiteSpace(id))
                    throw new JsonRpcException(JsonRpcException.InternalError, "Upstream ACP v2 did not acknowledge a message ID.");

                // A numbered, replayable user update also survives a conductor
                // restart with this host. Only the response can produce it.
                await local.SendNotificationAsync(Update, new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["_meta"] = new JsonObject { [PromptAcceptance] = true },
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                        ["content"] = block?.DeepClone(),
                        ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = promptId },
                    },
                });
            }
            catch (JsonRpcException e) when (e.ErrorData is JsonObject data &&
                (data.ContainsKey(GorynychProtocol.MetaRestarting) || data.ContainsKey(GorynychProtocol.MetaRestart)))
            {
                // Only the service can refuse work before dispatch for a restart.
                // Preserve all other error details from the adapter.
                var details = data.DeepClone().AsObject();
                details.Remove(GorynychProtocol.MetaRestarting);
                details.Remove(GorynychProtocol.MetaRestart);
                throw new JsonRpcException(e.Code, e.Message, details);
            }
            finally
            {
                await pending.DrainAsync(local);
                if (pending.Incomplete)
                    await local.SendNotificationAsync(Update, new JsonObject
                    {
                        ["sessionId"] = sessionId, ["_meta"] = new JsonObject { [PromptAcceptance] = "gap" },
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "session_info_update",
                            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = promptId },
                        },
                    });
            }
        }
        finally { if (!native) pendingPrompts.TryRemove(sessionId, out _); }
        return pending.Incomplete;
    }
}
