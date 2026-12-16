using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using OpenPhase = Gorynych.Service.SessionOpenTiming.Phase;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal const int ReplayTailMaxBytes = 8 * 1024 * 1024;
    const int ReplayTailMaxRows = 4096;

    sealed record ReplayRow(string Update, string? Model, bool History, bool NonIdleOnly)
    {
        public long Bytes => sizeof(char) * ((long)Update.Length + (ReferenceEquals(Update, Model) ? 0 : Model?.Length ?? 0));
    }

    sealed class ReplayTail
    {
        readonly Queue<ReplayRow> rows = new();
        long bytes;
        public volatile bool Overflowed;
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
        bool? v2 = null, bool nonIdleOnly = false, Func<ClientConnection, bool>? noticeTo = null)
    {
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
                        history, nonIdleOnly);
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

    public async Task<long> ResumeAndAttachAsync(ClientConnection client, long? after, JsonRpcConnection source,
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
        using (timing.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct);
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
            var batch = new JsonRpcConnection.NotificationBatch(client.Rpc, timing.CountFrame);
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
                        }
                }
                else
                {
                    if (fullLoad || after is not null || client.TakesSubagents)
                    {
                        var rows = snapshot.V1();
                        if (!fullLoad && client.TakesSubagents && !await ReplayV1AssociationsAsync(client, rows, batch, ct, tail))
                            return snapshot.Position;
                        foreach (var update in rows)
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
                            if (!await SendUpdateAsync(client, update, batch: batch)) return snapshot.Position;
                        }
                    }
                }
                if (Retired || !await WriteClientAsync(client, batch.FlushAsync())) return snapshot.Position;
            }

            // Replay completion precedes every live frame, including those captured while
            // the history was being sent.
            ct.ThrowIfCancellationRequested();
            tail.Check();
            if (Retired) return snapshot.Position;
            using (timing.Measure(OpenPhase.Journal))
                if (v2Replay && !await SendReplayCompleteAsync(client, replayed, ct)) return snapshot.Position;

            batch = new JsonRpcConnection.NotificationBatch(client.Rpc, timing.CountFrame, autoFlush: false);
            var finalState = new JsonRpcConnection.NotificationBatch(client.Rpc, autoFlush: false);
            var sentState = false;
            JsonNode? sentCommands = null;
            var drainStarted = Stopwatch.GetTimestamp();
            while (true)
            {
                using (timing.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct);
                try
                {
                    using var phase = timing.Measure(OpenPhase.Journal);
                    ct.ThrowIfCancellationRequested();
                    tail.Check();
                    if (Retired || client.Rpc.IsClosed) return snapshot.Position;
                    if (!tail.IsEmpty && Stopwatch.GetElapsedTime(drainStarted) >= SendTimeout)
                        throw new JsonRpcException(JsonRpcException.InternalError,
                            "The replay could not catch up with live updates. Open the session again to catch up.");

                    // Project a chunk under the gate, where the subagent and foreground
                    // state are stable. The deferred batch cannot write to the pipe here.
                    while (!tail.IsEmpty && !batch.IsFull)
                    {
                        var row = tail.Take();
                        if (row.NonIdleOnly && !client.HasNonIdleV2State(SessionId)) continue;
                        await SendUpdateAsync(client, JsonNode.Parse(row.Update)!,
                            row.Model is null ? null : JsonNode.Parse(row.Model)!.AsObject(),
                            history: row.History && client.IsV2, batch: batch);
                    }

                    if (tail.IsEmpty && !batch.IsFull)
                    {
                        if (client.IsV2 && !sentState)
                        {
                            await QueueResumeStateAsync(client, source, finalState);
                            sentState = true;
                        }
                        if (!client.IsV2 || client.IsV2Bridge || tail.CommandsChanged)
                        {
                            var list = commands ?? journaledCommands;
                            if (list is not null && !ReferenceEquals(sentCommands, list))
                            {
                                await SendUpdateAsync(client, list, batch: finalState);
                                sentCommands = list;
                            }
                        }
                    }

                    // A round with nothing to flush commits attachment atomically with the
                    // last tail check. Any later update goes through ordinary live fan-out.
                    if (batch.IsEmpty && finalState.IsEmpty)
                    {
                        var position = Journal.LastPosition;
                        ct.ThrowIfCancellationRequested();
                        Attach(client);
                        lock (clientsGate) replayTails.Remove(client);
                        attached = true;
                        return position;
                    }
                }
                finally { gate.Release(); }

                using (timing.Measure(OpenPhase.Journal))
                {
                    if (!await WriteClientAsync(client, batch.FlushAsync())) return snapshot.Position;
                    ct.ThrowIfCancellationRequested();
                    if (!await WriteClientAsync(client, finalState.FlushAsync())) return snapshot.Position;
                }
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

    async Task QueueResumeStateAsync(ClientConnection client, JsonRpcConnection? source, JsonRpcConnection.NotificationBatch batch)
    {
        foreach (var (update, observedFrom) in subagentStates.Values)
            if (ReferenceEquals(observedFrom, source)) await SendV2UpdateAsync(client, update, batch: batch);
        await SendV2UpdateAsync(client, CurrentV2State(), snapshot: true, batch: batch);
        if (client.IsV2Bridge)
            await SendV2UpdateAsync(client, V2ClientProjection.ConfigurationUpdate(State()), batch: batch);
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
        }
        return true;
    }

    async Task<bool> SendReplayCompleteAsync(ClientConnection client, HashSet<string> targets, CancellationToken ct)
    {
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" }, target: target)) return false;
        }
        ct.ThrowIfCancellationRequested();
        return await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" });
    }
}
