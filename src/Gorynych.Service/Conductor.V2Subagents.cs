using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal string? ManagedV2Parent(string sessionId) =>
        store.Get(sessionId) is { Draft: false, Deleted: false, ParentSessionId: { } parent } &&
        store.Get(parent) is { Deleted: false } ? parent : null;

    SessionRecord[] ManagedV2Lineage(string id, out string root)
    {
        var path = new List<SessionRecord>();
        var seen = new HashSet<string>();
        root = id;
        while (store.Get(root) is { Draft: false, Deleted: false, ParentSessionId: { } parent } child &&
            store.Get(parent) is { Deleted: false })
        {
            if (!seen.Add(root)) return [];
            path.Add(child);
            root = parent;
        }
        path.Reverse();
        return path.ToArray();
    }

    IReadOnlyList<SessionFeed.V2ManagedChild> ManagedV2Children(string root)
    {
        var byParent = store.All()
            .Where(record => record is { Draft: false, Deleted: false, ParentSessionId: not null })
            .ToLookup(record => record.ParentSessionId!, StringComparer.Ordinal);
        var children = new List<SessionFeed.V2ManagedChild>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { root };
        var parents = new Queue<string>();
        parents.Enqueue(root);
        while (parents.TryDequeue(out var parent))
            foreach (var child in byParent[parent])
                if (visited.Add(child.SessionId))
                {
                    feeds.TryGetValue(child.SessionId, out var live);
                    children.Add(new(child, live?.Journal ?? NewJournal(child.SessionId), live,
                        RouteForV2State(child.SessionId) is not null));
                    parents.Enqueue(child.SessionId);
                }
        return children;
    }

    Task MirrorV2ManagedUpdateAsync(string sessionId, IReadOnlyList<JsonObject> rows, bool history = false)
    {
        var lineage = ManagedV2Lineage(sessionId, out var root);
        // The root may be replaying for its only v2 watcher. Its publication
        // gate orders this batch after the replay and its journal high-water mark.
        return lineage.Length > 0 && feeds.TryGetValue(root, out var feed)
            ? feed.PublishManagedV2UpdateAsync(lineage, rows, history) : Task.CompletedTask;
    }

    void RefuseV2CloseWithManagedWork(string sessionId)
    {
        // Managed work may be held by a v1 watcher or an independent host. Keep the
        // attachment if the close cannot release the whole tree.
        if (ManagedV2Children(sessionId).Any(child => child.Live is { } feed &&
            (feed.TurnGate.CurrentCount == 0 || feed.TurnRunning || feed.Users > 0 || feed.HasBackgroundWork)))
            throw new JsonRpcException(JsonRpcException.InternalError,
                "The session still has active work in a spawned child and cannot be closed.");
    }

    async Task<(ClientConnection Client, SessionFeed Attached)> WaitForAgentClientAsync(SessionFeed feed, string sessionId,
        Func<ClientConnection, bool> prefer, CancellationToken ct)
    {
        if (!options.AcpV2) return (await feed.WaitForClientAsync(prefer, ct), feed);
        var lineage = ManagedV2Lineage(feed.SessionId, out var root);
        if (lineage.Length == 0) return (await feed.WaitForClientAsync(prefer, ct), feed);

        // A direct (v1) watcher can handle its own session. Otherwise a v2
        // watcher of the root can answer on the announced child session.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var direct = feed.WaitForClientAsync(prefer, waiting.Token);
        if (direct.IsCompletedSuccessfully) return (await direct, feed);
        var parent = Feed(root);
        var observer = parent.WaitForClientAsync(prefer, waiting.Token, client => client.IsV2 && !client.IsClosingV2(root));
        var selected = await Task.WhenAny(direct, observer);
        await waiting.CancelAsync();
        if (selected == direct) return (await direct, feed);
        var client = await observer;
        await parent.AnnounceV2RequestTargetAsync(client, lineage, subagents.LineageOf(sessionId));
        return (client, parent);
    }
}
