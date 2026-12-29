using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

// Explicit read-only selection on one isolated upstream v2 connection.
// Listing another session must never extend the selection.
internal sealed record NativeDiscovery(string Adapter, IReadOnlyList<string> Roots)
{
    internal const int Limit = 8;
    internal bool Contains(string root) => gates.ContainsKey(root);

    // Independent cold lookups. A slow page for one tab must not hold
    // other roots, or let two simultaneous readers open it twice.
    readonly Dictionary<string, SemaphoreSlim> gates = Roots.ToDictionary(
        root => root, _ => new SemaphoreSlim(1, 1), StringComparer.Ordinal);
    internal SemaphoreSlim Gate(string root) => gates[root];
}

public sealed partial class Conductor
{
    // One session/list on the client connection corresponds to one native
    // page. In particular an empty filtered page can have a next cursor,
    // and "" is a valid opaque cursor. Listing never registers ownership.
    async Task<ListSessionsResponse> ListNativePageAsync(NativeDiscovery selection, ListSessionsRequest request,
        string? scope, CancellationToken ct)
    {
        if (scope is not null && scope != selection.Adapter || !agents.TryGetValue(selection.Adapter, out var host))
            throw NativeHistoryUnavailable();
        using var operation = RegisterAgentOperation(host.Name);
        var rpc = await host.GetAsync(ct);
        return await NativePageAsync(host, rpc, selection, request.Cwd, request.Cursor, ct);
    }

    async Task<ListSessionsResponse> NativePageAsync(AgentHost host, JsonRpcConnection rpc, NativeDiscovery selection,
        string? cwd, string? cursor, CancellationToken ct)
    {
        bool Current() => !rpc.IsClosed && host.OptionsLink is { NativeRead: true } link && link.Rpc == rpc;
        // One upstream handles all selected roots. Never queue a list
        // behind live work or manufacture a partial page of busy tabs.
        if (!Current() || !host.CanList || selection.Roots.Any(root => TryRestoreNativeWorkspace(host, rpc, root)))
            throw NativeHistoryUnavailable();
        var query = new ListSessionsRequest { Cwd = cwd, Cursor = cursor };
        var result = await rpc.SendRequestAsync(AcpMethods.Agent.SessionList, AcpJson.ToNode(query), ct);
        if (!Current() || result is not JsonObject obj || obj["sessions"] is not JsonArray sessions)
            throw NativeHistoryUnavailable();
        var next = obj["nextCursor"] is null ? null : (string)obj["nextCursor"]!;
        if (next is not null && next == cursor) throw NativeHistoryUnavailable();
        var page = new ListSessionsResponse { NextCursor = next };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in sessions)
        {
            if (item is not JsonObject row || UpdateMetadata.Text(row["sessionId"]) is not { } id ||
                !selection.Contains(id) || RootOfSubagent(id) is not null ||
                row["_meta"]?[GorynychProtocol.MetaParentSessionId] is not null) continue;
            if (!seen.Add(id) || AcpJson.FromNode<SessionInfo>(row) is not { } info ||
                !Path.IsPathFullyQualified(info.Cwd)) throw NativeHistoryUnavailable();
            info.Cwd = FolderPath.Normalize(info.Cwd);
            if (cwd is not null && !string.Equals(info.Cwd, FolderPath.Normalize(cwd),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            var meta = info.Meta ??= [];
            meta.Remove(GorynychProtocol.MetaSessionState);
            meta.Remove(GorynychProtocol.MetaAttributes);
            meta[GorynychProtocol.MetaAgent] = selection.Adapter;
            DescribeNativeViewer(meta);
            page.Sessions.Add(info);
        }
        return page;
    }

    // A bridge can resume before the new service has seen any list. Resolve
    // only this selected root on one connection. Bound a faulty adapter's
    // cursor sequence and propagate page errors instead of guessing its cwd.
    async Task<SessionRecord> FindNativeRootAsync(NativeDiscovery selection, string root, CancellationToken ct)
    {
        if (!selection.Contains(root) || RootOfSubagent(root) is not null ||
            !agents.TryGetValue(selection.Adapter, out var host)) throw NativeHistoryUnavailable();
        bool Owns(SessionRecord record) => record.Agent == selection.Adapter && record.Listed &&
            record.ParentSessionId is null && !record.SwitchedOpenPending;
        SessionRecord? Existing()
        {
            if (store.Get(root) is not { } known) return null;
            if (!Owns(known) || RootOfSubagent(root) is not null) throw NativeHistoryUnavailable();
            return Path.IsPathFullyQualified(known.Cwd) ? known : null;
        }
        if (Existing() is { } current) return current;
        var gate = selection.Gate(root);
        await gate.WaitAsync(ct);
        try { return Existing() ?? await DiscoverAsync(); }
        finally { gate.Release(); }

        async Task<SessionRecord> DiscoverAsync()
        {
            using var operation = RegisterAgentOperation(host.Name);
            var rpc = await host.GetAsync(ct);
            if (TryRestoreNativeWorkspace(host, rpc, root))
                return Existing() ?? throw NativeHistoryUnavailable();
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < 256; index++)
            {
                var page = await NativePageAsync(host, rpc, selection, null, cursor, ct);
                if (page.Sessions.Find(s => s.SessionId == root) is { } info)
                {
                    ct.ThrowIfCancellationRequested();
                    return store.Update(root, host.Name, record =>
                    {
                        if (!Owns(record)) throw NativeHistoryUnavailable();
                        record.Cwd = info.Cwd;
                    }) ?? throw NotFound(root);
                }
                cursor = page.NextCursor;
                if (cursor is null) throw NotFound(root);
                if (!seen.Add(cursor)) throw NativeHistoryUnavailable();
            }
            throw NativeHistoryUnavailable();
        }
    }
}
