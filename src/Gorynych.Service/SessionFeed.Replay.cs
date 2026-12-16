using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using OpenPhase = Gorynych.Service.SessionOpenTiming.Phase;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    sealed record ReplayRow(JsonNode Update, JsonObject? Model, bool History, bool NonIdleOnly);
    readonly Dictionary<ClientConnection, List<ReplayRow>> replayTails = []; // under clientsGate

    // A reopening watcher can still answer requests. Its updates are delivered in the tail.
    ClientConnection[] PublishingClients()
    {
        lock (clientsGate) return clients.Where(c => !c.Rpc.IsClosed && !replayTails.ContainsKey(c)).ToArray();
    }

    bool HasReplayTails()
    {
        lock (clientsGate) return replayTails.Count > 0;
    }

    // Publishers run under the feed gate. Retain the actual rows, since compaction or history
    // replacement can remove a newly published row before the replaying client catches up.
    void BufferReplayTail(JsonNode update, JsonObject? model, bool history = false, ClientConnection? except = null,
        bool? v2 = null, bool nonIdleOnly = false, Func<ClientConnection, bool>? noticeTo = null)
    {
        lock (clientsGate)
        {
            if (replayTails.Count == 0) return;
            var row = new ReplayRow(history ? WithoutHistoricalState(update).DeepClone() : update.DeepClone(),
                model?.DeepClone().AsObject(), history, nonIdleOnly);
            foreach (var (client, tail) in replayTails)
                if ((v2 is null || client.IsV2 == v2) && (client.IsV2 || !ReferenceEquals(client, except)) &&
                    (noticeTo is null || clients.Contains(client) && noticeTo(client)))
                    tail.Add(row);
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
        var tail = new List<ReplayRow>();
        try
        {
            using var phase = timing.Measure(OpenPhase.Journal);
            if (Retired) return Journal.LastPosition;
            snapshot = Journal.CaptureReplay();
            lock (clientsGate) replayTails.Add(client, tail);
        }
        finally { gate.Release(); }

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
                        if (!await ReplayV2HistoryAsync(client, snapshot.Model(), replayed, ct, batch)) return snapshot.Position;
                    }
                    else
                        foreach (var row in snapshot.Model().Where(row => SubagentRouting.Announcement(row) is not null))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (Retired) return snapshot.Position;
                            if (!await SendV2UpdateAsync(client, row, history: true, batch: batch)) return snapshot.Position;
                        }
                }
                else
                {
                    if (fullLoad || after is not null || client.TakesSubagents)
                    {
                        var rows = snapshot.V1();
                        if (!fullLoad && client.TakesSubagents && !await ReplayV1AssociationsAsync(client, rows, batch, ct))
                            return snapshot.Position;
                        foreach (var update in rows)
                        {
                            ct.ThrowIfCancellationRequested();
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

            using (timing.Measure(OpenPhase.Queue)) await gate.WaitAsync(ct);
            using var finish = timing.Measure(OpenPhase.Journal);
            try
            {
                if (Retired || client.Rpc.IsClosed) return snapshot.Position;
                var position = Journal.LastPosition;
                // End historical replay before sending the updates that arrived live.
                if (v2Replay && !await SendReplayCompleteAsync(client, replayed)) return position;
                foreach (var row in tail)
                {
                    if (Retired) return position;
                    if ((!row.NonIdleOnly || client.HasNonIdleV2State(SessionId)) &&
                        !await SendUpdateAsync(client, row.Update, row.Model, history: row.History && client.IsV2, batch: batch))
                        return position;
                }
                if (!await WriteClientAsync(client, batch.FlushAsync())) return position;

                if (client.IsV2)
                {
                    foreach (var (update, observedFrom) in subagentStates.Values)
                        if (ReferenceEquals(observedFrom, source) && !await SendV2UpdateAsync(client, update)) return position;
                    if (!await SendV2UpdateAsync(client, CurrentV2State(), snapshot: true)) return position;
                    if (client.IsV2Bridge)
                    {
                        if (!await SendV2UpdateAsync(client, V2ClientProjection.ConfigurationUpdate(State()))) return position;
                        if (commands is { } list && !await SendUpdateAsync(client, list)) return position;
                    }
                }
                else if ((commands?.DeepClone() ?? journaledCommands) is { } list &&
                    !await SendAsync(client, AcpMethods.Client.SessionUpdate, Notification(list))) return position;

                Attach(client);
                return position;
            }
            finally
            {
                lock (clientsGate) replayTails.Remove(client);
                gate.Release();
            }
        }
        finally
        {
            lock (clientsGate) replayTails.Remove(client);
        }
    }

    async Task<bool> ReplayV1AssociationsAsync(ClientConnection client, IEnumerable<JsonNode> rows,
        JsonRpcConnection.NotificationBatch batch, CancellationToken ct)
    {
        foreach (var update in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (Retired) return false;
            if (SubagentRouting.Announcement(update) is not { } child || client.Subagents.RootOf(child) is not null) continue;
            var association = update.DeepClone().AsObject();
            association.Remove("state");
            association.Remove("capabilities");
            if (!await SendUpdateAsync(client, association, batch: batch)) return false;
        }
        return true;
    }

    async Task<bool> SendReplayCompleteAsync(ClientConnection client, HashSet<string> targets)
    {
        foreach (var target in targets)
            if (!await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" }, target: target)) return false;
        return await SendV2UpdateAsync(client, new JsonObject { ["sessionUpdate"] = "replay_complete" });
    }
}
