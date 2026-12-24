using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal async Task AnnounceV2RequestTargetAsync(ClientConnection client,
        IReadOnlyList<(string Parent, string Child)> native)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired || !Clients().Contains(client)) return;
            // A plain resume may not have replayed the native association. These
            // IDs and edges have already been validated on the adapter connection.
            foreach (var (parent, child) in native)
                if (client.Subagents.RootOf(child) != SessionId && !await SendV2UpdateAsync(client, new JsonObject
                {
                    ["sessionUpdate"] = "subagent_update", ["sessionId"] = child,
                }, target: parent)) break;
        }
        finally { gate.Release(); }
    }

    // A terminal can be introduced with just its ID. A subagent requires an
    // established route on this connection before the client can address it.
    void FilterV2Background(ClientConnection client, JsonObject update)
    {
        bool CanList(JsonNode? item) => UpdateMetadata.Text(item?["type"]) switch
        {
            "terminal" => !string.IsNullOrWhiteSpace(UpdateMetadata.Text(item?["terminalId"])),
            "subagent" => client.Subagents.RootOf(UpdateMetadata.Text(item?["sessionId"]) ?? "") == SessionId,
            _ => true,
        };
        if (update["background"] is JsonArray background && !background.All(CanList))
        {
            // Filtering a complete list makes it partial, including when every
            // item was filtered and nothing reliable can be sent to the client.
            update.Remove("background");
            var known = new JsonArray(background.Where(CanList).Select(item => item?.DeepClone()).ToArray());
            if (known.Count > 0) SetKnownV2Background(update, known);
        }
    }

    // Resume can skip history or start after the terminal's first frame.
    // An ID-only ACP patch introduces the entity without replacing any output,
    // command, cwd or exit status the client already has.
    static IEnumerable<JsonObject> BackgroundTerminalHeaders(JsonObject state)
    {
        var items = state["background"] as JsonArray ??
            state["_meta"]?[GorynychProtocol.MetaBackgroundKnown] as JsonArray;
        if (items is null) yield break;
        foreach (var item in items)
            if (UpdateMetadata.Text(item?["type"]) == "terminal" &&
                UpdateMetadata.Text(item?["terminalId"]) is { Length: > 0 } id)
                yield return new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = id };
    }

    static void SetKnownV2Background(JsonObject update, JsonArray list)
    {
        if (update["_meta"] is not JsonObject meta) update["_meta"] = meta = [];
        meta[GorynychProtocol.MetaBackgroundKnown] = list;
    }

    async Task<bool> ReplayV2HistoryAsync(ClientConnection client, IEnumerable<JsonObject> rows, HashSet<string> replayed,
        CancellationToken ct, JsonRpcConnection.NotificationBatch batch, ReplayTail tail)
    {
        var messages = new HashSet<(string Session, string Kind, string Id)>();
        var terminalBase = new ReplayTerminalBase();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            tail.Check();
            if (Retired) return false;
            var target = SubagentRouting.SessionOf(row) ?? SessionId;
            if (target != SessionId && client.Subagents.RootOf(target) != SessionId) continue;
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (kind is "user_message" or "agent_message" or "agent_thought" &&
                UpdateMetadata.Text(row["messageId"]) is { } wholeId) messages.Add((target, kind, wholeId));
            var visible = V2ClientProjection.Update(row, history: true);
            var projectedMail = visible is not null && target == SessionId &&
                client.TakesSubagents && SessionMessageProjection.IsIncomingChunk(visible, out _);
            var initialKind = projectedMail ? "session_message" : kind is not null && SessionJournal.IsChunkKind(kind) ? kind[..^6] : null;
            if (initialKind is not null && UpdateMetadata.Text(row["messageId"]) is { } id &&
                messages.Add((target, initialKind, id)))
            {
                var initial = new JsonObject { ["sessionUpdate"] = initialKind, ["messageId"] = id, ["content"] = new JsonArray() };
                if (!await SendV2UpdateAsync(client, initial, history: true, target: target, batch: batch)) return false;
            }
            var replayRow = (JsonObject)terminalBase.Apply(row, v2: true);
            if (!await SendV2UpdateAsync(client, replayRow, history: true, target: target, batch: batch)) return false;
            if (batch.IsFull && !await FlushSnapshotAsync(client, batch)) return false;
            if (SubagentRouting.Announcement(row) is { } child && client.Subagents.RootOf(child) == SessionId)
                replayed.Add(child);
        }
        return true;
    }
}
