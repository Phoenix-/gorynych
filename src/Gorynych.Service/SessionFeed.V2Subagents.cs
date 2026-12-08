using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal sealed record V2ManagedChild(SessionRecord Record, SessionJournal Journal, SessionFeed? Live);

    internal Func<IReadOnlyList<V2ManagedChild>>? ManagedV2Children { get; init; }
    internal Func<JsonObject, Task>? MirrorV2ManagedUpdate { get; init; }

    JsonObject ManagedV2State()
    {
        var snapshot = CurrentV2State();
        CompleteV2State(snapshot);
        if (lastV2Foreground is null && UpdateMetadata.Text(snapshot["state"]) == "idle") snapshot["state"] = "unknown";
        snapshot.Remove("sessionUpdate");
        return snapshot;
    }

    internal async Task PublishManagedV2UpdateAsync(IReadOnlyList<SessionRecord> lineage, JsonObject? model)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            var child = lineage[^1];
            foreach (var client in Clients())
            {
                if (!client.IsV2) continue;
                var announced = true;
                foreach (var member in lineage)
                {
                    if (client.Subagents.RootOf(member.SessionId) == SessionId) continue;
                    if (!(announced = await SendManagedAssociationAsync(client, member))) break;
                }
                if (!announced || model is null ||
                    client.ReplayedManagedPosition(child.SessionId, SessionJournal.PositionOf(model))) continue;
                var row = ManagedChildMessage(model, child.SessionId, child.ParentSessionId);
                if (!await SendV2UpdateAsync(client, row, target: child.SessionId)) continue;
                if (UpdateMetadata.Text(row["sessionUpdate"]) == "state_update")
                {
                    var current = row.DeepClone().AsObject();
                    current.Remove("sessionUpdate");
                    if (!await SendManagedAssociationAsync(client, child, state: current)) continue;
                    await SendV2UpdateAsync(client, CurrentV2State());
                }
            }
        }
        finally { gate.Release(); }
    }

    // Never name an unannounced child in a background snapshot. When the
    // native snapshot is unknown, managed observations are a partial list.
    void V2ChildBackground(ClientConnection client, JsonObject update, string target)
    {
        if (update["background"] is JsonArray background && background.Any(item =>
            UpdateMetadata.Text(item?["type"]) == "subagent" &&
            client.Subagents.RootOf(UpdateMetadata.Text(item?["sessionId"]) ?? "") != SessionId))
        {
            // A filtered complete list is only partial. In particular, do not
            // report confirmed empty if all work belonged to an unknown child.
            var known = new JsonArray(background.Where(item => UpdateMetadata.Text(item?["type"]) != "subagent" ||
                client.Subagents.RootOf(UpdateMetadata.Text(item?["sessionId"]) ?? "") == SessionId)
                .Select(item => item?.DeepClone()).ToArray());
            update.Remove("background");
            if (known.Count > 0) SetKnownV2Background(update, known);
        }

        if (target != SessionId || ManagedV2Children is null) return;
        var active = ManagedV2Children().Where(child => child.Record.ParentSessionId == SessionId &&
            client.Subagents.RootOf(child.Record.SessionId) == SessionId &&
            client.HasActiveV2Work(child.Record.SessionId)).ToArray();
        if (active.Length == 0) return;
        var list = update["background"] as JsonArray;
        if (list is null)
        {
            list = update["_meta"]?[GorynychProtocol.MetaBackgroundKnown] as JsonArray ?? [];
            if (list.Parent is null) SetKnownV2Background(update, list);
        }
        foreach (var child in active)
            if (!list.Any(item => UpdateMetadata.Text(item?["sessionId"]) == child.Record.SessionId))
                list.Add((JsonNode)new JsonObject { ["type"] = "subagent", ["sessionId"] = child.Record.SessionId });
    }

    static void SetKnownV2Background(JsonObject update, JsonArray list)
    {
        if (update["_meta"] is not JsonObject meta) update["_meta"] = meta = [];
        meta[GorynychProtocol.MetaBackgroundKnown] = list;
    }

    Task<bool> SendManagedAssociationAsync(ClientConnection client, SessionRecord child, bool history = false, JsonObject? state = null)
    {
        var announcement = new JsonObject
        {
            ["sessionUpdate"] = "subagent_update", ["sessionId"] = child.SessionId,
            ["title"] = child.Title ?? child.Agent,
        };
        if (Path.IsPathFullyQualified(child.Cwd)) announcement["cwd"] = child.Cwd;
        if (state is not null) announcement["state"] = state;
        return SendV2UpdateAsync(client, announcement, history, snapshot: state is not null, target: child.ParentSessionId);
    }

    async Task<bool> ReplayV2HistoryAsync(ClientConnection client, IEnumerable<JsonObject> rows, string session, HashSet<string> replayed,
        CancellationToken ct, string? managedParent = null)
    {
        var messages = new HashSet<(string Session, string Kind, string Id)>();
        foreach (var model in rows)
        {
            ct.ThrowIfCancellationRequested();
            var target = SubagentRouting.SessionOf(model) ?? session;
            if (target != SessionId && client.Subagents.RootOf(target) != SessionId) continue;
            var row = ManagedChildMessage(model, target, target == session ? managedParent : null);
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (kind is "user_message" or "agent_message" or "agent_thought" &&
                UpdateMetadata.Text(row["messageId"]) is { } wholeId) messages.Add((target, kind, wholeId));
            if (kind is not null && SessionJournal.IsChunkKind(kind) && UpdateMetadata.Text(row["messageId"]) is { } id &&
                messages.Add((target, kind[..^6], id)))
            {
                var initial = new JsonObject { ["sessionUpdate"] = kind[..^6], ["messageId"] = id, ["content"] = new JsonArray() };
                if (!await SendV2UpdateAsync(client, initial, history: true, target: target)) return false;
            }
            if (!await SendV2UpdateAsync(client, row, history: true, target: target)) return false;
            if (SubagentRouting.Announcement(row) is { } child && client.Subagents.RootOf(child) == SessionId)
                replayed.Add(child);
        }
        return true;
    }

    static JsonObject ManagedChildMessage(JsonObject model, string child, string? parent)
    {
        if (parent is null || UpdateMetadata.Text(model["sessionUpdate"]) != "user_message_chunk" ||
            UpdateMetadata.Text(model["_meta"]?[GorynychProtocol.MetaOrigin]) != "spawn" || model["content"] is not { } block)
            return model;
        var message = model.DeepClone().AsObject();
        message["sessionUpdate"] = "session_message";
        message["senderSessionId"] = parent;
        message["recipientSessionId"] = child;
        message["content"] = new JsonArray(block.DeepClone());
        return message;
    }
}
