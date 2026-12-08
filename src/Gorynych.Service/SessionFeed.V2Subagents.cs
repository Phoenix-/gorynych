using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal sealed record V2ManagedChild(SessionRecord Record, SessionJournal Journal, SessionFeed? Live, bool Loaded)
    {
        public JsonObject State() => Live?.ManagedV2State(Loaded) ?? new JsonObject { ["state"] = Loaded ? "unknown" : "idle" };
    }

    internal Func<IReadOnlyList<V2ManagedChild>>? ManagedV2Children { get; init; }
    internal Func<IReadOnlyList<JsonObject>, bool, Task>? MirrorV2ManagedUpdate { get; init; }

    JsonObject ManagedV2State(bool loaded)
    {
        var snapshot = CurrentV2State();
        if (!loaded) snapshot["state"] = "idle";
        else if (lastV2Foreground is null && UpdateMetadata.Text(snapshot["state"]) == "idle") snapshot["state"] = "unknown";
        CompleteV2State(snapshot);
        snapshot.Remove("sessionUpdate");
        return snapshot;
    }

    internal async Task PublishManagedV2UpdateAsync(IReadOnlyList<SessionRecord> lineage, IReadOnlyList<JsonObject> rows,
        bool history)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            var child = lineage[^1];
            foreach (var client in Clients())
            {
                if (!client.IsV2 || !await AnnounceManagedLineageAsync(client, lineage)) continue;
                foreach (var model in rows)
                {
                    if (client.ReplayedManagedPosition(child.SessionId, SessionJournal.PositionOf(model))) continue;
                    var row = ManagedChildMessage(model, child.SessionId, child.ParentSessionId);
                    if (!await SendV2UpdateAsync(client, row, history, target: child.SessionId)) break;
                    if (!history && SubagentRouting.SessionOf(row) is null && UpdateMetadata.Text(row["sessionUpdate"]) == "state_update")
                    {
                        var current = row.DeepClone().AsObject();
                        current.Remove("sessionUpdate");
                        if (!await SendManagedAssociationAsync(client, child, state: current)) break;
                        if (!await SendV2UpdateAsync(client, CurrentV2State())) break;
                    }
                }
            }
        }
        finally { gate.Release(); }
    }

    async Task<bool> AnnounceManagedLineageAsync(ClientConnection client, IReadOnlyList<SessionRecord> lineage)
    {
        foreach (var member in lineage)
            if (client.Subagents.RootOf(member.SessionId) != SessionId && !await SendManagedAssociationAsync(client, member))
                return false;
        return true;
    }

    internal async Task AnnounceV2RequestTargetAsync(ClientConnection client, IReadOnlyList<SessionRecord> lineage,
        IReadOnlyList<(string Parent, string Child)> native)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired || !Clients().Contains(client) || !await AnnounceManagedLineageAsync(client, lineage)) return;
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

    // The v2 face folds display terminals into tool text. It can only put
    // entities it announced as such in the standard background list.
    void V2ChildBackground(ClientConnection client, JsonObject update, string target)
    {
        bool CanList(JsonNode? item) => UpdateMetadata.Text(item?["type"]) switch
        {
            "terminal" => false,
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
