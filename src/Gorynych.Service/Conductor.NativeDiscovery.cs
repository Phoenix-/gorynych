using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

// Listing supplies paths on an exact upstream connection. Only a later
// successful opening supplies an input stream. Isolated pilots have a
// fixed set of eligible roots, ordinary operation resolves them on demand.
internal sealed partial class NativeDiscovery(string adapter, IReadOnlyList<string> viewers,
    IReadOnlyList<string>? writers = null, bool fullCatalog = false)
{
    internal const int Limit = 8;
    internal const string CatalogScope = "native-sessions";
    internal bool FullCatalog => fullCatalog;
    internal static NativeDiscovery Catalog(string fallback) => new(fallback, [], [], fullCatalog: true);
    internal string Adapter => adapter;
    internal bool Pilot => writers is not null;
    internal NativePeerApprovals? Peers { get; init; }
    internal IReadOnlyList<string> Viewers => viewers;
    internal IReadOnlyList<string> Writers => writers ?? [];
    volatile string[] roots = [.. viewers, .. writers ?? []];
    internal IReadOnlyList<string> Roots => roots;
    internal bool Contains(string root) => roots.Contains(root, StringComparer.Ordinal);
    internal bool CanWrite(string root) => Pilot && Contains(root) && !Viewers.Contains(root, StringComparer.Ordinal);

    // All reads of the published set see a single immutable snapshot.
    // Unknown, locally refused and not-yet-answered creations are invisible.
    // A failed answer cannot give the same ID to a later creator.
    readonly Lock creationGate = new();
    readonly HashSet<string> unpublished = new(StringComparer.Ordinal);

    // A surviving host may attest creations only for the same selection.
    // Order on the command line does not matter. The two roles do.
    internal string Scope { get; } = fullCatalog ? CatalogScope :
        writers is null ? "" : new JsonArray(Names(viewers), Names(writers ?? [])).ToJsonString();
    static JsonArray Names(IReadOnlyList<string> values) =>
        new(values.Order(StringComparer.Ordinal).Select(v => (JsonNode)v).ToArray());

    internal void RestorePublished(JsonObject state)
    {
        if (FullCatalog || !Pilot || UpdateMetadata.Text(state["scope"]) != Scope ||
            state["published"] is not JsonArray { Count: > 0 and <= Limit } ids) return;
        lock (creationGate)
        {
            var restored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in ids)
                if (UpdateMetadata.Text(value) is not { } id || string.IsNullOrWhiteSpace(id) ||
                    Viewers.Contains(id, StringComparer.Ordinal) || Writers.Contains(id, StringComparer.Ordinal) ||
                    unpublished.Contains(id) || !restored.Add(id)) return;
            restored.ExceptWith(roots);
            if (roots.Length + unpublished.Count + restored.Count <= Limit)
                roots = [.. roots, .. restored];
        }
    }

    internal bool HasRoom
    {
        get { lock (creationGate) return Pilot && (FullCatalog || roots.Length + unpublished.Count < Limit); }
    }

    internal bool Reserved(string id)
    {
        lock (creationGate) return Contains(id) || unpublished.Contains(id);
    }

    // The existing service routes by native ID. If two adapters ever issue
    // the same ID, never redirect an open or an input to the other adapter.
    // This map is populated only for opened / returning tabs, never per list.
    readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);

    internal string? OwnerOf(string id)
    {
        lock (creationGate) return owners.GetValueOrDefault(id);
    }

    internal bool CanResolve(string id, string agent)
    {
        lock (creationGate) return FullCatalog
            ? !unpublished.Contains(id) && (!owners.TryGetValue(id, out var owner) || owner == agent)
            : agent == Adapter && Contains(id);
    }

    internal bool Located(string id, string agent)
    {
        lock (creationGate)
        {
            if (!CanResolve(id, agent)) return false;
            if (FullCatalog && owners.TryAdd(id, agent)) roots = [.. roots, id];
            return true;
        }
    }

    internal bool ReserveCreated(string id, string agent)
    {
        lock (creationGate)
        {
            if (!HasRoom || Contains(id) || !unpublished.Add(id)) return false;
            if (FullCatalog) owners.Add(id, agent);
            return true;
        }
    }

    internal bool PublishCreated(string id)
    {
        lock (creationGate)
        {
            if (!unpublished.Remove(id)) return false;
            roots = [.. roots, id];
            return true;
        }
    }

    // Share cold directory walks on one connection. Release before resume,
    // including the first tab, which can immediately occupy the adapter.
    sealed class DirectoryHints
    {
        internal readonly SemaphoreSlim Search = new(1, 1);
        internal readonly Dictionary<string, string> Paths = new(StringComparer.Ordinal);
        internal string[]? Returning;
    }

    readonly ConditionalWeakTable<JsonRpcConnection, DirectoryHints> locations = new();
    DirectoryHints Hints(JsonRpcConnection rpc) => locations.GetValue(rpc, static _ => new());
    internal SemaphoreSlim SearchOn(JsonRpcConnection rpc) => Hints(rpc).Search;

    // The host sends its replay snapshot before the new service has
    // validated its inventory. Stage only busy IDs on this exact RPC.
    // Apply them once, after publication, and only to selected roots.
    internal void StageBackgrounds(JsonRpcConnection rpc, JsonObject activities)
    {
        var hints = Hints(rpc);
        lock (hints)
            hints.Returning = activities.Where(p => NativeHostRead.HasBackground(p.Value))
                .Select(p => p.Key).ToArray();
    }

    internal void ApplyBackgrounds(JsonRpcConnection rpc, Func<string, SessionFeed> feed)
    {
        if (!Pilot) return;
        var hints = Hints(rpc);
        lock (hints)
        {
            if (hints.Returning is not { } returning) return;
            foreach (var id in returning)
                if (Contains(id)) feed(id).ExpectNativeBackground(rpc);
            hints.Returning = null;
        }
    }

    internal void Remember(JsonRpcConnection rpc, ListSessionsRequest request, ListSessionsResponse page)
    {
        var listed = Hints(rpc).Paths;
        lock (listed)
        {
            if (request.Cursor is null)
            {
                if (request.Cwd is null) listed.Clear();
                else foreach (var id in listed.Where(p => SameWorkspace(p.Value, request.Cwd)).Select(p => p.Key).ToArray())
                    listed.Remove(id);
            }
            foreach (var info in page.Sessions) listed[info.SessionId] = info.Cwd;
        }
    }

    internal string? ListedWorkspace(JsonRpcConnection rpc, string root)
    {
        if (!locations.TryGetValue(rpc, out var hints)) return null;
        lock (hints.Paths) return hints.Paths.GetValueOrDefault(root);
    }

    internal static bool SameWorkspace(string normalized, string query) =>
        string.Equals(normalized, FolderPath.Normalize(query),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed partial class Conductor
{
    // One session/list on the client connection corresponds to one native
    // page. In particular an empty filtered page can have a next cursor,
    // and "" is a valid opaque cursor. Listing never registers ownership.
    async Task<ListSessionsResponse> ListNativePageAsync(NativeDiscovery selection, ListSessionsRequest request,
        string? scope, bool includeArchived, CancellationToken ct)
    {
        var name = scope ?? selection.Adapter;
        if (!selection.FullCatalog && name != selection.Adapter || !agents.TryGetValue(name, out var host))
            throw NativeHistoryUnavailable();
        using var operation = RegisterAgentOperation(host.Name);
        var rpc = await host.GetAsync(ct);
        selection.ApplyBackgrounds(rpc, Feed);
        // A second editor can refresh while an adapter has created a
        // session but has yet to answer its creator. Wait for the ID to be
        // reserved before reading this adapter's page. Existing streams
        // and the other adapter do not pass through this gate.
        var search = selection.FullCatalog ? selection.SearchOn(rpc) : null;
        if (search is not null) await search.WaitAsync(ct);
        try
        {
            var page = await NativePageAsync(host, rpc, selection, request.Cwd, request.Cursor, ct);
            selection.Remember(rpc, request, page);
            ProjectNativeArchive(name, page, includeArchived);
            return page;
        }
        finally { search?.Release(); }
    }

    async Task<ListSessionsResponse> NativePageAsync(AgentHost host, JsonRpcConnection rpc, NativeDiscovery selection,
        string? cwd, string? cursor, CancellationToken ct)
    {
        bool Current() => !rpc.IsClosed && host.OptionsLink is { NativeRead: true } link && link.Rpc == rpc;
        // A selected test inventory can be served entirely from a returning
        // host. The full catalog is always supplied by session/list, even
        // during work. An upstream failure must never become an empty page.
        if (!Current() || !host.CanList || !selection.FullCatalog &&
            selection.Roots.Any(root => TryRestoreNativeWorkspace(host, rpc, root)))
            throw NativeHistoryUnavailable();
        var query = new ListSessionsRequest { Cwd = cwd, Cursor = cursor };
        if (selection.Pilot) query.Meta = new JsonObject { [NativeHostRead.Key] = "pilot" };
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
                string.IsNullOrWhiteSpace(id))
            {
                if (selection.FullCatalog) throw NativeHistoryUnavailable();
                continue;
            }
            if (RootOfSubagent(id) is not null || row["_meta"]?[GorynychProtocol.MetaParentSessionId] is not null)
                continue;
            // Preserve a colliding provider's own listing. Neither a feed
            // nor permission from the first provider applies to this row.
            // FindNativeRootAsync rejects a conflicting open separately.
            var conflict = selection.FullCatalog && selection.OwnerOf(id) is { } owner && owner != host.Name;
            if (!conflict && !selection.CanResolve(id, host.Name)) continue;
            if (!seen.Add(id) || AcpJson.FromNode<SessionInfo>(row) is not { } info ||
                !Path.IsPathFullyQualified(info.Cwd)) throw NativeHistoryUnavailable();
            info.Cwd = FolderPath.Normalize(info.Cwd);
            if (cwd is not null && !NativeDiscovery.SameWorkspace(info.Cwd, cwd)) continue;
            var meta = info.Meta ??= [];
            meta.Remove(GorynychProtocol.MetaSessionState);
            meta.Remove(GorynychProtocol.MetaAttributes);
            meta[GorynychProtocol.MetaAgent] = host.Name;
            if (conflict || NativeViewerByDefault(id)) DescribeNativeViewer(meta);
            else if (feeds.TryGetValue(id, out var feed) && feed.NativeRestriction is { } restriction)
                DescribeNativeViewer(meta, restriction);
            page.Sessions.Add(info);
        }
        return page;
    }

    // A bridge can resume before the new service has seen any list.
    // Resolve the selected workspaces together before the first resume.
    // Only the requested root gets a service record or an opening.
    async Task<SessionRecord> FindNativeRootAsync(NativeDiscovery selection, string root, CancellationToken ct,
        string? scope = null)
    {
        var name = scope ?? selection.OwnerOf(root) ?? selection.Adapter;
        if (!selection.CanResolve(root, name) || RootOfSubagent(root) is not null ||
            !agents.TryGetValue(name, out var host)) throw NativeHistoryUnavailable();
        bool Owns(SessionRecord record) => record.Agent == name && record.Listed &&
            record.ParentSessionId is null && !record.SwitchedOpenPending;
        SessionRecord? Existing()
        {
            if (store.Get(root) is not { } known) return null;
            if (!Owns(known) || RootOfSubagent(root) is not null) throw NativeHistoryUnavailable();
            return Path.IsPathFullyQualified(known.Cwd) ? known : null;
        }
        if (Existing() is { } current)
        {
            await RefreshReturningWorkAsync(host, root, ct);
            return current;
        }

        using var operation = RegisterAgentOperation(host.Name);
        var rpc = await host.GetAsync(ct);
        selection.ApplyBackgrounds(rpc, Feed);
        await RefreshReturningWorkAsync(host, root, ct);
        if (TryRestoreNativeWorkspace(host, rpc, root))
            return Existing() ?? throw NativeHistoryUnavailable();

        SessionRecord Located(string cwd)
        {
            ct.ThrowIfCancellationRequested();
            if (rpc.IsClosed || host.OptionsLink is not { NativeRead: true } link || link.Rpc != rpc ||
                RootOfSubagent(root) is not null || !selection.Located(root, name)) throw NativeHistoryUnavailable();
            return store.Update(root, host.Name, record =>
            {
                if (!Owns(record)) throw NativeHistoryUnavailable();
                record.Cwd = cwd;
            }) ?? throw NotFound(root);
        }

        // A quiet tab can skip a blocked list using its own previous
        // workspace only while the same host still owns both routes.
        // The pilot separately validates its original opening on retake.
        if ((PilotNeighbor(host, root) is not null || selection.Roots.Any(id => id != root &&
                feeds.TryGetValue(id, out var sibling) && sibling.HasNativeBackgroundOn(rpc) && host.RouteOf(id)?.Rpc == rpc)) &&
            host.OnCurrentRoute(root, rpc, link => ReportedWorkspace(link, root), null) is { } prior)
            return Located(FolderPath.Normalize(prior));

        var search = selection.SearchOn(rpc);
        await search.WaitAsync(ct);
        try
        {
            if (Existing() is { } known) return known;
            if (selection.ListedWorkspace(rpc, root) is { } listed) return Located(listed);
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var found = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                ListSessionsResponse page;
                try { page = await NativePageAsync(host, rpc, selection, null, cursor, ct); }
                catch (JsonRpcException) when (found.Contains(root))
                {
                    // Only an optional sibling lookup failed. Its open
                    // still needs positive evidence on this connection.
                    break;
                }
                selection.Remember(rpc, new() { Cursor = cursor }, page);
                foreach (var info in page.Sessions) found.Add(info.SessionId);
                if (selection.FullCatalog ? found.Contains(root) : found.Count == selection.Roots.Count) break;
                cursor = page.NextCursor;
                if (cursor is null)
                {
                    if (!found.Contains(root)) throw NotFound(root);
                    break;
                }
                if (!seen.Add(cursor)) break;
            }
            if (!found.Contains(root) || selection.ListedWorkspace(rpc, root) is not { } target)
                throw NativeHistoryUnavailable();
            return Located(target);
        }
        finally { search.Release(); }
    }
}
