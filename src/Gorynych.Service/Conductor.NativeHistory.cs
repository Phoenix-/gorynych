using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal static JsonRpcException NativeHistoryUnavailable() => new(JsonRpcException.InternalError,
        "A current, complete replay from the adapter is unavailable for this reader.");

    bool NativeViewerByDefault(string root) => NativeRuntime &&
        !NativeCatalog && (options.NativeContinueAdapterForTests is null || options.NativeSelection?.CanWrite(root) == false);

    // An adapter willing to take input cannot grant the viewer that right.
    // Keep an upstream refusal and its reason when already present.
    internal static readonly SessionFeed.ReadOnlyState NativeViewer = new("This connection is for viewing native history only.", null);

    internal static void DescribeNativeViewer(JsonObject meta, SessionFeed.ReadOnlyState? restriction = null)
    {
        if (ReadOnlyOf(meta) is null)
            PutInteractivity(meta, restriction ?? NativeViewer);
    }

    static string? ReportedWorkspace(HostLink link, string root) =>
        link.NativeRead && link.ReturningWorkspaces?[root] is JsonValue entry &&
        entry.TryGetValue<string>(out var value) && Path.IsPathFullyQualified(value) ? value : null;

    // A lost reader or a restart can leave no stream to observe completion.
    // Recheck the exact host before attempting a full replay.
    async Task RefreshReturningWorkAsync(AgentHost host, string root, CancellationToken ct)
    {
        if (!NativeCatalog || host.RouteOf(root) is not { NativeRead: true } link) return;
        List<(SessionFeed Feed, SessionFeed.NativeUse Hold)> pending = [];
        foreach (var id in host.SessionsOf(link))
            if (feeds.TryGetValue(id, out var feed) && feed.UnobservedUse is { } hold && hold.Source == link.Rpc)
                pending.Add((feed, hold));
        if (pending.Count == 0) return;

        var report = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, new JsonObject(), ct);
        if (report is not JsonObject || report["sessionActivities"] is not JsonObject activities ||
            report["sessions"] is not JsonArray sessions || report["turns"] is not JsonArray turns ||
            report["requests"] is not JsonValue requests || !requests.TryGetValue<int>(out var count) || count < 0 ||
            count > 0 && !(host.Name == "codex-acp" && report["_meta"] is JsonObject meta &&
                meta[GorynychProtocol.MetaHost] is JsonObject details && details["onlyAsyncForms"] is JsonValue flag &&
                flag.TryGetValue<bool>(out var onlyForms) && onlyForms))
            return;
        foreach (var (feed, hold) in pending)
        {
            var id = feed.SessionId;
            if (activities[id] is not JsonObject activity ||
                activity["background"] is not JsonArray { Count: 0 } || NativeHostRead.HasBackground(activity) ||
                activity["upstreamForeground"] is not JsonObject foreground ||
                UpdateMetadata.Text(foreground["state"]) != "idle" ||
                !sessions.Any(item => UpdateMetadata.Text(item) == id) ||
                turns.Any(turn => turn is not JsonObject t || UpdateMetadata.Text(t["sessionId"]) is not { Length: > 0 } session || session == id)) continue;
            host.OnCurrentRoute(id, link.Rpc, current => current == link && feed.ConfirmReturningIdle(hold), false);
        }
    }

    // A surviving host may be blocked inside a permission request or a job.
    // Do not put session/list ahead of the only client able to answer. Use
    // the workspace of its previous follow on this connection only. A
    // separate retake still has to prove the exact opening and its coverage.
    bool TryRestoreNativeWorkspace(AgentHost host, JsonRpcConnection rpc, string root)
    {
        if (!NativeRuntime || !SelectedNativeRoot(root) || !feeds.TryGetValue(root, out var feed)) return false;
        // A newer build can list through a different host. Only the RPC
        // still owning this root may vouch for a non-blocking question.
        if (feed.Adopted is null && !feed.HasNativeWork &&
            feed.QuestionsAllowReplay(host.RouteOf(root)?.Rpc)) return false;
        if (store.Get(root) is { Listed: true } known && known.Agent == host.Name &&
            host.OnCurrentRoute(root, rpc, link => link.NativeRead, false)) return true;

        var cwd = host.OnCurrentRoute<string?>(root, rpc, link =>
            feed.Adopted?.NativeOwner == rpc || feed.ReturningNativeBackground == rpc
                ? ReportedWorkspace(link, root) : null, null);
        if (cwd is null) throw NativeHistoryUnavailable();
        if (store.Get(root) is null)
            store.Update(root, host.Name, r => r.Cwd = FolderPath.Normalize(cwd));
        return true;
    }

    // A resumed bridge can ask for quiet tabs before a question or job
    // that occupies the adapter. The host verifies both openings again
    // at read time, including the original turn or background boundary.
    (string Root, HostLink Link, SessionFeed.AdoptedTurn? Turn)? PilotNeighbor(AgentHost host, string root)
    {
        if (!NativePilot || options.NativeSelection is not { } selection ||
            host.RouteOf(root) is not { NativeRead: true } link || ReportedWorkspace(link, root) is null)
            return null;
        foreach (var id in selection.Roots)
        {
            if (id == root || !selection.CanWrite(id) || !feeds.TryGetValue(id, out var other) ||
                host.RouteOf(id) != link) continue;
            if (other.Adopted is { HostTurn: > 0, PromptId.Length: > 0 } held &&
                held.Agent == host.Name && held.NativeOwner == link.Rpc && held.HostId == link.HostId)
                return (id, link, held);
            if (other.HasNativeBackgroundOn(link.Rpc)) return (id, link, null);
        }
        return null;
    }

    // The test root can be read once or followed. Readers following the
    // same opening share its source, never their downstream writes.
    async Task<JsonObject> OpenNativeHistoryAsync(ClientConnection client, SessionUse use,
        SessionOpenTiming timing, Action<Func<Task>> afterAnswer, CancellationToken ct, NativePeerApprovals.Offer? peer)
    {
        if (NativePilot) await use.Feed.NativeResume.WaitAsync(ct);
        try { return await OpenNativeReaderAsync(client, use, timing, afterAnswer, ct, peer); }
        finally { if (NativePilot) use.Feed.NativeResume.Release(); }
    }

    async Task<JsonObject> OpenNativeReaderAsync(ClientConnection client, SessionUse use,
        SessionOpenTiming timing, Action<Func<Task>> afterAnswer, CancellationToken ct, NativePeerApprovals.Offer? peer)
    {
        var feed = use.Feed;
        var record = use.Record;
        var root = record.SessionId;
        // The catalog can become visible before creation has registered
        // its reader. Do not start a competing upstream resume in that gap.
        if (root == nativeNewRoot && !openingNative.IsEmpty) throw NativeHistoryUnavailable();
        var host = HostOf(record);
        bool Ready() => !feed.AgentTurnRunning && !feed.HasBackgroundWork && !feed.HasNativeWork &&
            feed.QuestionsAllowReplay(host.RouteOf(root)?.Rpc) && CanStart();
        bool CanStart() => !feed.Retired && feed.Clients().Length == 0 &&
            store.Get(root) is { Listed: true, ParentSessionId: null, SwitchedOpenPending: false,
                HostPrompts: null or { Count: 0 } } current && current.Agent == record.Agent;

        await host.AwaitHostOfAsync(record, ct);
        if (NativePilot) await feed.DrainRefetchTerminalAsync(client, ct, peer is not null);
        bool follow = options.FollowNativeHistory;
        SessionFeed.NativeReader? reader = null;
        (HostLink Link, NativeIngress.Cursor Start)? opening = null;
        SessionFeed.NativeStream? previous = null;
        (JsonObject Answer, List<JsonObject> Rows, Func<bool> Current)? once = null;
        using (timing.Measure(SessionOpenTiming.Phase.Queue)) await feed.OpenGate.WaitAsync(ct);
        try
        {
            var neighbor = feed.Adopted is null && feed.ReturningNativeBackground is null ? PilotNeighbor(host, root) : null;
            previous = follow && NativePilot ? feed.RefetchFor(client, peer is not null) : null;
            if (peer is not null && previous is null) throw NativeHistoryUnavailable();
            if (previous is not null)
            {
                if (neighbor is not null || !previous.OnRoute() || feed.HasNativeWork || feed.AgentTurnRunning ||
                    feed.Adopted is not null || !feed.QuestionsAllowReplay(previous.Link.Rpc, previous) ||
                    previous.ForegroundActive != false || !feed.TurnGate.Wait(0)) throw NativeHistoryUnavailable();
                try { feed.Relaying = true; }
                finally { feed.TurnGate.Release(); }
            }
            else if (follow && feed.JoinNativeAsync(client, ct) is { } join) reader = await join;
            else if (follow && NativeRuntime &&
                (feed.Adopted is not null || feed.ReturningNativeBackground is not null || neighbor is not null))
            {
                // A host waiting for the user's answer or running a job
                // cannot be asked to start another resume. Retake only the
                // opening it held on this link. This grants no key rights.
                var held = feed.Adopted;
                var epoch = feed.RouteEvidenceEpoch;
                if (!(root == options.NativeHistoryRootForTests || options.NativeSelection?.Contains(root) == true) ||
                    !options.ReplayNativeWork || !CanStart() ||
                    host.RouteOf(root) is not { NativeRead: true } link)
                    throw NativeHistoryUnavailable();
                (long, string)? attempt = null;
                if (held is not null)
                {
                    if (NativeViewerByDefault(root) || ContinueAdapter(root) != host.Name || held.HostTurn is not > 0 ||
                        held.PromptId is not { Length: > 0 } prompt || held.Agent != record.Agent ||
                        held.NativeOwner != link.Rpc || held.HostId != link.HostId)
                        throw NativeHistoryUnavailable();
                    attempt = (held.HostTurn.Value, prompt);
                }
                else if (neighbor is { } other)
                {
                    if (other.Link != link || !Ready()) throw NativeHistoryUnavailable();
                    if (other.Turn is { HostTurn: { } turn, PromptId: { } id })
                        attempt = (turn, id);
                }
                else if (feed.ReturningNativeBackground != link.Rpc) throw NativeHistoryUnavailable();
                var (answer, through, creation) = await NativeHostRead.RetakeAsync(link, root, attempt, ct, neighbor?.Root);
                if (creation && !NativePilot) throw NativeHistoryUnavailable();
                var start = TakeNativeHistoryStart(root, answer, creation);
                if (through < start.Position || through == start.Position && !creation || !ReferenceEquals(feed.Adopted, held))
                    throw NativeHistoryUnavailable();
                reader = await feed.StartNativeAsync(client, link, epoch, start, answer, work: true, ct, through, creation);
            }
            else
            {
                if (!Ready() || !feed.TurnGate.Wait(0)) throw NativeHistoryUnavailable();
                try
                {
                    if (follow && NativePilot) feed.Relaying = true;
                    else await OpenAsync();
                }
                finally { feed.TurnGate.Release(); }
            }
        }
        finally
        {
            feed.OpenGate.Release();
            if (opening is { } rejected) await NativeHostRead.DiscardOpeningAsync(rejected.Link, rejected.Start);
        }

        // Do not hold an open, turn or routing lock across downstream I/O.
        if (feed.Relaying)
        {
            try
            {
                reader = await StreamNativeAsync(client, use, host, previous, timing,
                    () => previous?.OnRoute() ?? Ready(), ct, peer);
            }
            finally { feed.Relaying = false; }
        }
        timing.FirstHistory = "native replay from start";
        if (reader is not null)
        {
            var result = await reader.ReplayAsync(afterAnswer, ct, peer);
            if (NativeCatalog) afterAnswer(() =>
            {
                PublishAutomatic(feed, client, record);
                return Task.CompletedTask;
            });
            if (NativePilot || client.NativeSteeringIds)
                (result["_meta"] ??= new JsonObject())[GorynychProtocol.MetaSessionSteering] =
                    !feed.NativeViewOnly && SteeringAdapter(client, root, reader) is not null && NativeSteerSupported(reader.Link);
            if (feed.NativeRestriction is { } restriction)
                PutInteractivity((result["_meta"] ??= new JsonObject()).AsObject(), restriction);
            else if (result["_meta"] is JsonObject meta && ReadOnlyOf(meta) is not null)
                PutInteractivity(meta, null); // a later explicit full update on this stream
            return result;
        }
        var snapshot = once ?? throw NativeHistoryUnavailable();
        await feed.SendNativeHistoryAsync(client, snapshot.Rows, snapshot.Current, ct);
        return snapshot.Answer;

        async Task OpenAsync()
        {
            var epoch = feed.RouteEvidenceEpoch;
            var on = host.RouteOf(root);
            var rpc = on?.Rpc ?? await host.OpenTargetAsync(root, ct, timing);
            try
            {
                if (host.Links.FirstOrDefault(l => l.Rpc == rpc) is not { NativeRead: true } link ||
                    !host.CanLoad || !host.ApplyOpenState(root, rpc, () => feed.RouteEvidenceEpoch == epoch))
                    throw NativeHistoryUnavailable();
                var load = new LoadSessionRequest
                {
                    SessionId = root, Cwd = record.Cwd, McpServers = [],
                    Meta = new() { [NativeHostRead.Key] = follow ? "follow" : true },
                };
                // The bridge translates load into a native resume from start.
                // The private position never leaves the host link.
                var opened = await SendOpenRequestAsync(host, rpc, AcpMethods.Agent.SessionLoad,
                    AcpJson.ToNode(load), ct, null, timing) as JsonObject ?? throw NativeHistoryUnavailable();
                var start = TakeNativeHistoryStart(root, opened);
                if (follow) opening = (link, start);
                if (!host.ApplyOpenState(root, rpc, () =>
                    feed.RouteEvidenceEpoch == epoch && host.MarkLiveFromOpen(root, rpc)) || !Ready())
                    throw NativeHistoryUnavailable();
                if (follow)
                {
                    reader = await feed.StartNativeAsync(client, link, epoch, start, opened, options.ReplayNativeWork, ct);
                    opening = null;
                    return;
                }
                bool Current() => host.OnCurrentRoute(root, link.Rpc,
                    current => current == link && feed.RouteEvidenceEpoch == epoch, false);
                var batch = await NativeHostRead.ReadAsync(host, root, start, ct);
                if (batch is not { Gap: false } || !Current() || !Ready()) throw NativeHistoryUnavailable();
                once = (opened, NativeHistoryRows(root, batch.Updates), Current);
            }
            finally { if (on is null) host.DoneOpening(rpc); }
        }
    }

    static NativeIngress.Cursor TakeNativeHistoryStart(string root, JsonObject result, bool creation = false)
    {
        if (result["_meta"] is not JsonObject meta ||
            !meta.Remove(NativeHostRead.Key, out var value) || value is not JsonObject start ||
            !Guid.TryParseExact(UpdateMetadata.Text(start["connection"]), "D", out var connection) ||
            connection == Guid.Empty || start["position"] is not JsonValue position ||
            !position.TryGetValue<long>(out var after) || after < 0 || after == 0 && !creation)
            throw NativeHistoryUnavailable();
        if (meta.Count == 0) result.Remove("_meta");
        return new(connection, root, after);
    }

    // Verify the whole bounded response before sending even the first frame.
    // Keep resets and appends in wire order. Neither a local text match nor a
    // service receipt licenses changing a native ID or filling in missing text.
    internal static List<JsonObject> NativeHistoryRows(string root, IReadOnlyList<NativeSessionUpdate> updates)
    {
        var result = new List<JsonObject>(updates.Count);
        var transcript = new NativeTranscript(root, follow: false);
        foreach (var item in updates)
            if (transcript.Project(item) is { } frame) result.Add(frame.Value);
        transcript.ValidateOpening();
        return result;
    }
}

internal sealed partial class SessionFeed
{
    internal bool NativeViewerByDefault { get; init; }

    // A viewer observes someone else's work. An adapter's temporary
    // restriction on new input does not by itself change turn ownership.
    bool NativeViewerUnderGate => NativeViewerByDefault &&
        (native is { Created: true } first
            ? first.AwaitingCreator || first.InputRetired
            : NativeSelection?.CanWrite(SessionId) != true);

    internal bool NativeViewOnly => NativeRestriction is not null;
    internal ReadOnlyState? NativeRestriction
    {
        get
        {
            lock (clientsGate)
            {
                if (native?.Restriction is { } upstream) return upstream;
                return NativeViewerUnderGate ? Conductor.NativeViewer : null;
            }
        }
    }

    internal async Task SendNativeHistoryAsync(ClientConnection client, List<JsonObject> rows,
        Func<bool> current, CancellationToken ct)
    {
        foreach (var row in rows) await SendNativeRowAsync(client, row, current, ct);
        if (Retired || !current()) throw new IOException("The native history route closed during replay.");
    }

    // One writer can be queued behind a different operation on this RPC.
    // Recheck the opening inside the JSON-RPC write gate, without host I/O.
    async Task SendNativeRowAsync(ClientConnection client, JsonNode row, Func<bool> current, CancellationToken ct,
        string? session = null)
    {
        ct.ThrowIfCancellationRequested();
        if ((session is null || session == SessionId) && UpdateMetadata.Text(row["sessionUpdate"]) == "session_info_update" &&
            row["_meta"] is JsonObject meta && meta.ContainsKey(GorynychProtocol.MetaInteractivity) &&
            NativeRestriction is { } restriction)
            Conductor.DescribeNativeViewer(meta, restriction);
        var write = client.Rpc.SendGuardedNotificationAsync(AcpMethods.Client.SessionUpdate, Notification(row, session),
            () => !ct.IsCancellationRequested && !Retired && current());
        if (await WriteClientAsync(client, write) && await write) return;
        ct.ThrowIfCancellationRequested();
        throw new IOException("The native history route closed during publication.");
    }
}
