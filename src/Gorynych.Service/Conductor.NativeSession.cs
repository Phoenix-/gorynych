using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // The single-creation profiles never infer key ownership from a resume.
    // The multi-session pilot has a separate publication per created root.
    internal bool NativePilot => NativeRuntime && options.NativeSelection is { Pilot: true };
    internal bool NativeCatalog => options.NativeSelection is { FullCatalog: true };

    string? ContinueAdapter(string root) => NativeCatalog
        ? options.NativeSelection!.OwnerOf(root) : options.NativeContinueAdapterForTests;

    internal void RestoreNativeRoots(string adapter, HostLink link, IReadOnlyCollection<string> sessions)
    {
        if (options.NativeSelection is not { FullCatalog: true } catalog ||
            link.ReturningWorkspaces is null || !link.NativeRead) return;
        // A returning host may be blocked on a question. Reserve only the
        // roots of genuine prior openings on this host. A later retake
        // still needs to establish the exact opening and complete range.
        foreach (var id in sessions)
            if (ReportedWorkspace(link, id) is not null && !catalog.Located(id, adapter))
                throw NativeHistoryUnavailable();
    }

    internal void RestorePilot(string adapter, JsonObject grants)
    {
        if (NativePilot && options.NativeSelection is { } selection && selection.Adapter == adapter)
            selection.RestorePublished(grants);
    }

    // A reconnecting bridge can name a tab created on its previous RPC
    // before any list call. Only wait for an existing host to return.
    internal async Task AwaitPilotHostAsync(string root, CancellationToken ct)
    {
        if (!NativePilot || options.NativeSelection is not { FullCatalog: false } selection || selection.Contains(root) ||
            !agents.TryGetValue(selection.Adapter, out var host) || host.OptionsLink is not null) return;
        await host.AwaitHostOfAsync(new SessionRecord { SessionId = root, Agent = host.Name }, ct);
    }

    volatile string? nativeNewRoot;
    volatile bool nativeCreationPublished;
    bool NativeCreationHidden =>
        NativeRuntime && !NativePilot && options.NativeNewAdapterForTests is not null && !nativeCreationPublished;

    // Apply the same selection to unsolicited list changes and diagnostics.
    // A surviving host may still know roots outside this process's scope.
    internal bool VisibleSession(string root) =>
        !NativeRuntime || !NativeCreationHidden && SelectedNativeRoot(root);

    readonly System.Collections.Concurrent.ConcurrentDictionary<JsonRpcConnection, byte> openingNative = new();
    int nativeNewStarted;

    async Task<NewSessionResponse> NewNativeAsync(AgentHost host, ClientConnection client,
        NewSessionRequest request, Action<Func<Task>> afterAnswer, CancellationToken ct)
    {
        var pilot = NativePilot ? options.NativeSelection : null;
        if (pilot is not null && (options.NativePromptKeysForTests || !pilot.HasRoom))
            throw NativeHistoryUnavailable();
        if (NativeCatalog)
            return await CreateNativeRootAsync(host, client, request, afterAnswer, pilot, ct);
        if (Interlocked.Exchange(ref nativeNewStarted, 1) != 0)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "Another creation owns this test host.");
        try { return await CreateNativeRootAsync(host, client, request, afterAnswer, pilot, ct); }
        finally { if (pilot is not null) Volatile.Write(ref nativeNewStarted, 0); }
    }

    async Task<NewSessionResponse> CreateNativeRootAsync(AgentHost host, ClientConnection client,
        NewSessionRequest request, Action<Func<Task>> afterAnswer, NativeDiscovery? pilot, CancellationToken ct)
    {
        // A volatile catalog cannot exclude old service-owned receipts
        // in a reused directory. Refuse delegation without opening a store.
        var keys = options.NativePromptKeysForTests;
        bool OldCatalog() => keys && NativeRuntime && SessionStorage.HasLegacyCatalogForTests(options.DataDirectory);
        if (OldCatalog()) throw NativeHistoryUnavailable();
        var rpc = await host.OpenTargetAsync(null, ct);
        NativeHostRead.NewStart? reserved = null;
        NativeSessionPeers? offered = null;
        SemaphoreSlim? directory = null;
        bool creating = false;
        try
        {
            if (pilot is { FullCatalog: true })
            {
                var search = pilot.SearchOn(rpc);
                await search.WaitAsync(ct);
                directory = search;
            }
            if (host.Links.FirstOrDefault(l => l.Rpc == rpc) is not { NativeRead: true } link ||
                !host.AllowsNativeCreation(link, pilot) || !UpstreamV2Projection.ReportsPromptAcceptance(link.Info.Meta))
                throw NativeHistoryUnavailable();

            if (!openingNative.TryAdd(rpc, 0)) throw NativeHistoryUnavailable();
            creating = true;
            if (keys && host.Name is not ("codex-acp" or "claude-acp")) throw NativeHistoryUnavailable();
            var start = await NativeHostRead.BeforeNewAsync(link, ct, keys);
            reserved = start;
            if (start.KeyOpening is { } opening)
                (request.Meta ??= new())[NativeHostRead.Key] = NativeHostRead.Creation(opening, start.Connection, start.Position);
            else if (pilot is not null)
                (request.Meta ??= new())[NativeHostRead.Key] = NativeHostRead.PilotCreation(start, pilot.Scope);
            if (IsStopping(host.Name) || !host.AllowsNativeCreation(link, pilot)) throw NativeHistoryUnavailable();
            offered = OfferAutomatic(host.Name, null);
            if (offered is not null) request.McpServers = [offered.Server];
            var response = await rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(
                AcpMethods.Agent.SessionNew, request, ct);
            if (keys)
            {
                if (response.Meta is not { } meta || !meta.Remove(NativeHostRead.Key, out var bound) ||
                    NativeHostRead.Id(bound) != start.KeyOpening) throw NativeHistoryUnavailable();
                if (meta.Count == 0) response.Meta = null;
            }
            else if (pilot is not null)
            {
                if (response.Meta is not { } meta ||
                    NativeHostRead.PilotReply(meta, start.Connection, start.Position) is not { } through)
                    throw NativeHistoryUnavailable();
                start = start with { PilotThrough = through };
                meta[GorynychProtocol.MetaSessionSteering] = NativeSteerSupported(link) && ReadOnlyOf(meta) is null;
                meta.Remove(NativeHostRead.Key);
                if (meta.Count == 0) response.Meta = null;
            }
            var id = response.SessionId;
            if (string.IsNullOrWhiteSpace(id) || removed.ContainsKey(id) || feeds.ContainsKey(id) ||
                store.Get(id) is not null || !host.AllowsNativeCreation(link, pilot) ||
                pilot is not null && (RootOfSubagent(id) is not null || !pilot.ReserveCreated(id, host.Name)))
                throw NativeHistoryUnavailable();

            // The embedded test needs the ID to select the native feed.
            // In the isolated process every feed is already native.
            if (!NativeRuntime) nativeNewRoot = id;
            var feed = Feed(id);
            if (!feed.NativeHistoryOnly || OldCatalog() || keys && SessionStorage.HasLegacyInputFilesForTests(JournalPath(id)) ||
                !host.MarkLiveFromOpen(id, rpc)) throw NativeHistoryUnavailable();
            // Never reap this root as an unprompted draft. The standalone
            // runtime rebuilds its catalog from the adapter on restart.
            if (store.Update(id, host.Name, r => { r.Cwd = FolderPath.Normalize(request.Cwd); r.Draft = false; },
                    durable: !NativeRuntime) is not { Deleted: false } record || record.Agent != host.Name)
                throw NativeHistoryUnavailable();
            var initial = offered is not null || NativeCatalog && response.ConfigOptions is not null
                ? AcpJson.ToNode(response)!.AsObject() : null;
            offered?.Configuration(initial!);
            await feed.AttachNewNativeAsync(client, link, start, ct, afterAnswer, options.ReplayNativeWork,
                ReadOnlyOf(response.Meta), offered, initial?["configOptions"] as JsonArray);
            offered = null; // the validated native stream owns the grant
            if (options.Answering is { } hold) await hold(id);
            if (NativeRuntime)
            {
                // The creator may send immediately after the response delimiter.
                // Its ordered request waits for activation on this connection.
                // Discovering the root from another client needs the completed write.
                if (pilot is null) nativeNewRoot = id;
                afterAnswer(async () =>
                {
                    if (pilot is not null && (!feed.HasNativeSubscription(client, link) ||
                        !await NativeHostRead.PublishPilotAsync(link, id, pilot.Scope))) return;
                    bool published = false;
                    if (feed.HasNativeSubscription(client, link))
                        store.Inspect(id, row =>
                        {
                            if (row is not { Listed: true } || row.Agent != host.Name) return;
                            if (pilot is null) nativeCreationPublished = true;
                            else if (!pilot.PublishCreated(id)) return;
                            AnnounceList(id, host.Name, "added");
                            published = true;
                        });
                    if (published) PublishAutomatic(feed, client, record);
                });
            }
            return response;
        }
        catch
        {
            // An upstream session/new can succeed before a local veto or
            // cancellation. Revoke by opening even if we never got the ID.
            if (reserved?.KeyOpening is { } rejected)
                await NativeHostRead.RevokeKeysAsync(reserved.Link, rejected);
            throw;
        }
        finally
        {
            offered?.Dispose();
            if (creating) openingNative.TryRemove(rpc, out _);
            directory?.Release();
            host.DoneOpening(rpc);
        }
    }

    async Task SendNativePromptAsync(SessionFeed feed, ClientConnection client, JsonRpcRequest request,
        SessionFeed.V2Insertion insertion, CancellationToken ct, NativeDispatch? dispatch = null)
    {
        var root = feed.SessionId;
        if (Draining) throw Restarting();
        var prompt = request.ParamsAs<PromptRequest>();
        ValidatePromptMediaSize(prompt.Prompt);
        if (prompt.SessionId != root || !NativeCatalog && (prompt.Prompt is not [TextContent { Text: var text }] ||
            string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/')))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected one plain text block.");

        var sender = feed.ActiveNativeReader(client) ?? throw NativeHistoryUnavailable();
        var continued = options.ReplayNativeWork &&
            (options.NativeSelection?.CanWrite(root) == true ||
                options.NativeHistoryRootForTests == root && options.NativeNewAdapterForTests is null);
        string? adapter = sender.Created && nativeNewRoot == root ? options.NativeNewAdapterForTests :
            continued ? ContinueAdapter(root) : null;
        if (adapter is null || feed.NativeViewOnly)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "This native history subscription is read-only.");

        Func<bool> cancelled = dispatch is null ? client.PromptCancellation(root, request.Sequence) : dispatch.Withdrawn;
        using var use = await UseAsync(root, ct, nativeStart: true);
        var host = HostOf(use.Record);
        var link = sender.Link;
        if (use.Feed != feed || use.Record.Agent != adapter || !link.NativeRead ||
            !UpstreamV2Projection.ReportsPromptAcceptance(link.Info.Meta) || host.RouteOf(root) != link)
            throw NativeHistoryUnavailable();

        if (NativeCatalog)
        {
            var caps = host.PromptCapabilitiesFor(link.Rpc);
            if (prompt.Prompt.All(block => block is TextContent t && string.IsNullOrWhiteSpace(t.Text)) ||
                prompt.Prompt.Any(block => block switch
                {
                    TextContent { Text: not null } => false,
                    ResourceLink resource => string.IsNullOrWhiteSpace(resource.Uri),
                    ImageContent image => caps?.Image != true || string.IsNullOrWhiteSpace(image.Data),
                    EmbeddedResource resource => caps?.EmbeddedContext != true || resource.Resource is not { } data ||
                        string.IsNullOrWhiteSpace(data.Uri) || (data.Text is null) == (data.Blob is null) ||
                        data.Blob is { } blob && (!System.Buffers.Text.Base64.IsValid(blob.AsSpan(), out var bytes) ||
                            bytes > MaxPromptMediaBytes),
                    _ => true,
                }))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Empty or unsupported prompt content for this adapter.");
        }
        // This token pairs a host frame with an in-flight call. It never
        // becomes a message ID and is stripped before reaching the adapter.
        var attempt = Guid.NewGuid().ToString("N");
        var parameters = new JsonObject
        {
            ["sessionId"] = root,
            ["prompt"] = request.Params!["prompt"]!.DeepClone(),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = attempt },
        };
        bool Withdrawn() => cancelled() || Draining || feed.Relaying || feed.NativeViewOnly || feed.ActiveNativeReader(client) != sender;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool completed = false;
        await feed.TurnGate.WaitAsync(ct);
        try
        {
            // A resumed reader may have waited behind a different client's
            // turn. Detect a gap in its source before submitting new work.
            if ((!sender.Created || NativePilot) && !Withdrawn()) await sender.RefreshAsync(ct);
            if (Withdrawn()) throw new JsonRpcException(JsonRpcException.RequestCancelled, "No active submission.");
            parameters["_meta"]![NativeHostRead.Key] = NativeHostRead.PromptCursor(sender.InputCursor());
            var pending = new SessionFeed.AdapterPrompt(attempt, link, insertion) { NativeTurn = ended.Task };
            feed.PendingAdapterPrompt = pending;
            Task<JsonNode?> turn;
            await feed.ForwardGate.WaitAsync(ct);
            try
            {
                turn = await ForwardForInsertionAsync(host, feed, pending, client,
                    request with { Params = parameters }, Withdrawn, ct, dispatch);
            }
            finally { feed.ForwardGate.Release(); }
            await turn;
            if (NativeRuntime) await sender.ReadUnattendedEndAsync();
            completed = true;
        }
        finally
        {
            sender.EndPrompt(insertion.ForwardedForAcceptance && !completed, ended);
        }
    }

    static void AcceptNativePrompt(AgentHost host, SessionFeed feed, JsonRpcConnection? source,
        string? sourceHostId, JsonObject update, JsonNode receipt)
    {
        var pending = feed.PendingAdapterPrompt;
        if (pending is null || sourceHostId is null || sourceHostId != pending.Route.HostId ||
            UpdateMetadata.Text(update["messageId"]) is not { } id || string.IsNullOrWhiteSpace(id) ||
            UpdateMetadata.Text(update["sessionUpdate"]) != "user_message_chunk" ||
            !AcceptsInsertionFrame(host, feed, source, sourceHostId, false, pending,
                UpdateMetadata.Text(update["_meta"]?[GorynychProtocol.MetaHostSeq]), update, receipt)) return;

        // Only the numbered reply from this attempt acknowledges insertion.
        // The native stream independently supplies the actual message body.
        host.OnCurrentRoute(feed.SessionId, source, link =>
        {
            if (link != pending.Route || pending.Revoked || !ReferenceEquals(feed.PendingAdapterPrompt, pending) ||
                pending.Insertion.Acknowledged.Task.IsCompleted) return false;
            pending.Insertion.MessageId = id;
            return pending.Insertion.Acknowledged.TrySetResult();
        }, false);
    }
}
