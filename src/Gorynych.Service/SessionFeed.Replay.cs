using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using OpenPhase = Gorynych.Service.SessionOpenTiming.Phase;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal const int ReplayTailMaxBytes = 8 * 1024 * 1024;
    const int ReplayTailMaxRows = 4096;
    internal TimeProvider ReplayClock { get; init; } = TimeProvider.System;

    static JsonRpcException ReplayDrainExpired() => new(JsonRpcException.InternalError,
        "The replay handoff timed out. Open the session again to catch up.");

    sealed record ReplayRow(string Update, string? Model, bool History, bool NonIdleOnly, string? NativeTarget)
    {
        public long Bytes => sizeof(char) * ((long)Update.Length + (NativeTarget?.Length ?? 0) + (ReferenceEquals(Update, Model) ? 0 : Model?.Length ?? 0));
    }

    sealed class ReplayTail
    {
        readonly Queue<ReplayRow> rows = new();
        long bytes;
        public volatile bool Overflowed;
        public (Guid Connection, string Service, string Native)? Binding;
        public bool CommandsChanged { get; set; }
        public bool IsEmpty => rows.Count == 0;

        public void Add(ReplayRow row)
        {
            if (rows.Count >= ReplayTailMaxRows || bytes + row.Bytes > ReplayTailMaxBytes)
            {
                Overflowed = true;
                rows.Clear();
                bytes = 0;
                return;
            }
            rows.Enqueue(row);
            bytes += row.Bytes;
        }

        public ReplayRow Take()
        {
            var row = rows.Dequeue();
            bytes -= row.Bytes;
            return row;
        }

        public void Check()
        {
            if (Overflowed)
                throw new JsonRpcException(JsonRpcException.InternalError,
                    "Updates arrived too quickly to finish replaying this session. Open it again to catch up.");
        }
    }

    readonly Dictionary<ClientConnection, ReplayTail> replayTails = []; // under clientsGate

    // A reopening watcher can still answer requests. Its updates are delivered in the tail.
    ClientConnection[] PublishingClients()
    {
        lock (clientsGate) return clients.Where(c => !c.Rpc.IsClosed && !replayTails.ContainsKey(c)).ToArray();
    }

    bool HasReplayTails()
    {
        lock (clientsGate) return replayTails.Count > 0;
    }

    void MarkReplayCommandsChanged()
    {
        lock (clientsGate)
            foreach (var tail in replayTails.Values)
                tail.CommandsChanged = true;
    }

    // Retain the published rows because a later compaction or replacement can remove
    // them from disk. Store bounded JSON text once, shared by the interested replays.
    void BufferReplayTail(JsonNode update, JsonObject? model, bool history = false, ClientConnection? except = null,
        bool? v2 = null, bool nonIdleOnly = false, Func<ClientConnection, bool>? noticeTo = null, string? nativeTarget = null,
        bool represented = false)
    {
        // A service-owned input or an imported compatibility row cannot
        // be reconstructed from the native stream alone.
        if (!represented && nativeTarget is null && v2 != false && (history || v2 is null && noticeTo is null))
            BreakPublication();
        lock (clientsGate)
        {
            ReplayRow? row = null;
            foreach (var (client, tail) in replayTails)
            {
                if (tail.Overflowed || (v2 is not null && client.IsV2 != v2) ||
                    (!client.IsV2 && ReferenceEquals(client, except)) ||
                    (noticeTo is not null && (!clients.Contains(client) || !noticeTo(client)))) continue;

                if (row is null)
                {
                    var visible = history ? WithoutHistoricalState(update) : update;
                    var text = visible.ToJsonString(AcpJson.TextOptions);
                    row = new(text, ReferenceEquals(visible, model) ? text : model?.ToJsonString(AcpJson.TextOptions),
                        history, nonIdleOnly, nativeTarget);
                }
                tail.Add(row);
            }
        }
    }

    public async Task<long> ReplayAndAttachAsync(ClientConnection client, bool codex, CancellationToken ct, SessionOpenTiming timing)
    {
        // V2 resume already holds this gate in ClientConnection. Serialize V1 opens for the
        // same client and session too, so two snapshots cannot mix on one connection.
        var lifecycle = client.SessionLifecycle(SessionId);
        using (timing.Measure(OpenPhase.Queue)) await lifecycle.WaitAsync(ct);
        try { return await ReplayClientAsync(client, codex, fullLoad: true, after: null, source: null, ct, timing); }
        finally { lifecycle.Release(); }
    }

    public async Task<long> ResumeAndAttachAsync(ClientConnection client, long? after, JsonRpcConnection? source,
        bool codex, CancellationToken ct, SessionOpenTiming timing)
    {
        if (client.IsV2) return await ReplayClientAsync(client, codex, fullLoad: false, after, source, ct, timing);
        var lifecycle = client.SessionLifecycle(SessionId);
        using (timing.Measure(OpenPhase.Queue)) await lifecycle.WaitAsync(ct);
        try { return await ReplayClientAsync(client, codex, fullLoad: false, after, source, ct, timing); }
        finally { lifecycle.Release(); }
    }

    async Task<long> ReplayClientAsync(ClientConnection client, bool codex, bool fullLoad, long? after,
        JsonRpcConnection? source, CancellationToken ct, SessionOpenTiming timing)
    {
        using (timing.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct, "ReplaySnapshot");
        SessionJournal.ReplaySnapshot snapshot;
        var tail = new ReplayTail();
        bool wasAttached;
        try
        {
            using var phase = timing.Measure(OpenPhase.Journal);
            ct.ThrowIfCancellationRequested();
            if (Retired) return Journal.LastPosition;
            snapshot = Journal.CaptureReplay();
            lock (clientsGate)
            {
                ct.ThrowIfCancellationRequested();
                wasAttached = clients.Contains(client);
                replayTails.Add(client, tail);
            }
        }
        finally { gate.Release(); }

        // The existing watcher has committed to the replay now. Finish its handoff even if
        // the request is cancelled, so it never returns to live delivery with a gap.
        if (wasAttached) ct = CancellationToken.None;
        bool attached = false;
        try
        {
            var batch = new JsonRpcConnection.NotificationBatch(client.Rpc, timing.CountFrame, autoFlush: false);
            JsonNode? journaledCommands = null;
            HashSet<string> replayed = [];
            bool v2Replay = client.IsV2 && after is not null;
            using (timing.Measure(OpenPhase.Journal))
            {
                if (client.IsV2)
                {
                    if (v2Replay)
                    {
                        if (!await ReplayV2HistoryAsync(client, snapshot.Model(), replayed, ct, batch, tail)) return snapshot.Position;
                    }
                    else
                        foreach (var row in snapshot.Model().Where(row => SubagentRouting.Announcement(row) is not null))
                        {
                            ct.ThrowIfCancellationRequested();
                            tail.Check();
                            if (Retired) return snapshot.Position;
                            if (!await SendV2UpdateAsync(client, row, history: true, batch: batch)) return snapshot.Position;
                            if (batch.IsFull && !await FlushSnapshotAsync(client, batch)) return snapshot.Position;
                        }
                }
                else
                {
                    var terminalBase = fullLoad || after == 0 ? new ReplayTerminalBase() : null;
                    if (fullLoad || after is not null || client.TakesSubagents)
                    {
                        if (!fullLoad && client.TakesSubagents && !await ReplayV1AssociationsAsync(client, snapshot.V1(), batch, ct, tail))
                            return snapshot.Position;
                        foreach (var update in snapshot.V1())
                        {
                            ct.ThrowIfCancellationRequested();
                            tail.Check();
                            if (Retired) return snapshot.Position;
                            if (SessionJournal.IsCommands(update))
                            {
                                if (fullLoad && !SubagentRouting.IsPreview(update)) journaledCommands = update;
                                if (!fullLoad || !SubagentRouting.IsPreview(update)) continue;
                            }
                            if (!fullLoad && (after is null || SessionJournal.PositionOf(update) <= after.Value)) continue;
                            if (codex) RemoveLegacyCodexCommandLocation(update);
                            var replayUpdate = terminalBase?.Apply(update, v2: false) ?? update;
                            if (!await SendUpdateAsync(client, replayUpdate, batch: batch)) return snapshot.Position;
                            if (batch.IsFull && !await FlushSnapshotAsync(client, batch)) return snapshot.Position;
                        }
                    }
                }
                if (Retired || !await FlushSnapshotAsync(client, batch)) return snapshot.Position;
            }

            // The deadline covers the entire handoff, including replay_complete, snapshots,
            // and rounds with no journal rows. Only an in-flight write ignores request cancel.
            using var timeout = new CancellationTokenSource(SendTimeout, ReplayClock);
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                var position = await DrainReplayAsync(client, tail, v2Replay ? replayed : null,
                    source, journaledCommands, drain.Token, timeout.Token, timing);
                attached = position is not null;
                return position ?? snapshot.Position;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw ReplayDrainExpired();
            }
        }
        finally
        {
            if (wasAttached && !attached)
            {
                Detach(client);
                client.Release(SessionId);
            }
            lock (clientsGate) replayTails.Remove(client);
        }
    }

    async Task<long?> DrainReplayAsync(ClientConnection client, ReplayTail tail, HashSet<string>? replayed,
        JsonRpcConnection? source, JsonNode? journaledCommands, CancellationToken ct, CancellationToken timeout, SessionOpenTiming timing)
    {
        var stateBatch = new JsonRpcConnection.NotificationBatch(client.Rpc, autoFlush: false);
        ct.ThrowIfCancellationRequested();
        tail.Check();
        if (Retired) return null;
        if (replayed is not null)
        {
            // Historical replay ends before there is any live delivery.
            using var phase = timing.Measure(OpenPhase.Journal);
            foreach (var target in replayed.Append(SessionId))
            {
                ct.ThrowIfCancellationRequested();
                await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" }, target: target, batch: stateBatch);
                if (stateBatch.IsFull && !await FlushReplayAsync(client, stateBatch, timeout)) return null;
            }
            if (!await FlushReplayAsync(client, stateBatch, timeout)) return null;
        }

        var batch = new JsonRpcConnection.NotificationBatch(client.Rpc, timing.CountFrame, autoFlush: false);
        var sentChildren = !client.IsV2;
        var sentState = !client.IsV2;
        JsonNode? preparedCommands = null;
        JsonRpcConnection.NotificationBatch? commandFrame = null;
        while (true)
        {
            JsonObject[]? children = null;
            JsonObject? foreground = null;
            JsonObject? configuration = null;
            JsonNode? prepareCommands = null;
            bool rebuildCommands = false;
            using (timing.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct, "ReplayHandoff");
            try
            {
                using var phase = timing.Measure(OpenPhase.Journal);
                ct.ThrowIfCancellationRequested();
                tail.Check();
                if (Retired || client.Rpc.IsClosed) return null;

                // Prepare one chunk under the gate, where the subagent and foreground
                // state are stable. None of these writes touches the pipe.
                while (!tail.IsEmpty && !batch.IsFull)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = tail.Take();
                    if (row.NonIdleOnly && !client.HasNonIdleV2State(SessionId)) continue;
                    if (row.NativeTarget is { } target)
                    {
                        if (target != SessionId && client.Subagents.RootOf(target) != SessionId) continue;
                        await SendProjectedV2Async(client, JsonNode.Parse(row.Update)!.AsObject(), target,
                            history: false, snapshot: false, batch, native: true, replayed);
                        continue;
                    }
                    await SendUpdateAsync(client, JsonNode.Parse(row.Update)!,
                        row.Model is null ? null : JsonNode.Parse(row.Model)!.AsObject(),
                        history: row.History && client.IsV2, batch: batch, replayed: replayed);
                }

                if (batch.IsEmpty)
                {
                    if (!sentChildren)
                    {
                        // Stored snapshots are owned by the feed and replaced as whole objects.
                        children = subagentStates.Values.Where(state => ReferenceEquals(state.Source, source))
                            .Select(state => state.Update).ToArray();
                        sentChildren = true;
                    }
                    else if (!sentState)
                    {
                        foreground = CurrentV2State();
                        CompleteV2State(foreground);
                        FilterV2Background(client, foreground);
                        client.RememberV2State(SessionId, foreground);
                        v2StateChanged.TrySetResult();
                        v2StateChanged = NewSignal();
                        if (client.IsV2Bridge) configuration = State();
                        sentState = true;
                    }
                    else
                    {
                        var latest = !client.IsV2 || client.IsV2Bridge || tail.CommandsChanged
                            ? commands ?? journaledCommands : null;
                        if (!ReferenceEquals(preparedCommands, latest))
                        {
                            prepareCommands = latest;
                            rebuildCommands = true;
                        }
                        else
                        {
                            // The last tail write has flushed. Send the one current commands
                            // frame and attach before another publisher can enter the gate.
                            if (commandFrame is not null && !await FlushReplayAsync(client, commandFrame, timeout))
                                return null;
                            var position = Journal.LastPosition;
                            ct.ThrowIfCancellationRequested();
                            Attach(client);
                            lock (clientsGate) replayTails.Remove(client);
                            return position;
                        }
                    }
                }
            }
            finally { gate.Release(); }

            using (timing.Measure(OpenPhase.Journal))
            {
                ct.ThrowIfCancellationRequested();
                if (!await FlushReplayAsync(client, batch, timeout)) return null;
                if (children is not null)
                    foreach (var child in children)
                    {
                        ct.ThrowIfCancellationRequested();
                        await SendV2UpdateAsync(client, child, snapshot: true, batch: stateBatch, replayed: replayed);
                        if (stateBatch.IsFull && !await FlushReplayAsync(client, stateBatch, timeout)) return null;
                    }
                if (foreground is not null)
                {
                    foreach (var header in BackgroundTerminalHeaders(foreground))
                    {
                        await stateBatch.AddAsync(AcpMethods.Client.SessionUpdate, Notification(header));
                        if (stateBatch.IsFull && !await FlushReplayAsync(client, stateBatch, timeout)) return null;
                    }
                    await stateBatch.AddAsync(AcpMethods.Client.SessionUpdate, Notification(foreground));
                    if (stateBatch.IsFull && !await FlushReplayAsync(client, stateBatch, timeout)) return null;
                    if (configuration is not null)
                        await SendV2UpdateAsync(client, V2ClientProjection.ConfigurationUpdate(configuration), batch: stateBatch);
                }
                if (!await FlushReplayAsync(client, stateBatch, timeout)) return null;
                if (rebuildCommands)
                {
                    commandFrame = null;
                    if (prepareCommands is not null)
                    {
                        commandFrame = new JsonRpcConnection.NotificationBatch(client.Rpc, autoFlush: false);
                        await SendUpdateAsync(client, prepareCommands, batch: commandFrame);
                    }
                    preparedCommands = prepareCommands;
                }
            }
        }
    }

    async Task<bool> FlushSnapshotAsync(ClientConnection client, JsonRpcConnection.NotificationBatch batch)
    {
        if (batch.IsEmpty) return true;
        using var timeout = new CancellationTokenSource(SendTimeout, ReplayClock);
        return await FlushReplayAsync(client, batch, timeout.Token);
    }

    async Task<bool> FlushReplayAsync(ClientConnection client, JsonRpcConnection.NotificationBatch batch, CancellationToken timeout)
    {
        if (timeout.IsCancellationRequested) throw ReplayDrainExpired();
        if (batch.IsEmpty) return true;
        try
        {
            await batch.FlushAsync(timeout);
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw ReplayDrainExpired();
        }
        catch (IOException error) { return ClientWriteFailed(client, error); }
    }

    async Task<bool> ReplayV1AssociationsAsync(ClientConnection client, IEnumerable<JsonNode> rows,
        JsonRpcConnection.NotificationBatch batch, CancellationToken ct, ReplayTail tail)
    {
        foreach (var update in rows)
        {
            ct.ThrowIfCancellationRequested();
            tail.Check();
            if (Retired) return false;
            if (SubagentRouting.Announcement(update) is not { } child || client.Subagents.RootOf(child) is not null) continue;
            var association = update.DeepClone().AsObject();
            association.Remove("state");
            association.Remove("capabilities");
            if (!await SendUpdateAsync(client, association, batch: batch)) return false;
            if (batch.IsFull && !await FlushSnapshotAsync(client, batch)) return false;
        }
        return true;
    }
}
