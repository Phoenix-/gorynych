using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // Explicit experiment for an authorized v2 observer. The route owner must
    // supply the exact native frontier represented by this feed under its gate.
    // A storage checkpoint or a host high-water mark alone cannot supply it.
    internal async Task<bool> TryReplayNativeAsync(ClientConnection client, NativeScope scope,
        SqliteNativeIngressStore store, Func<NativeScope, NativeIngress.Cursor?> published,
        JsonRpcConnection? source, SessionOpenTiming timing, CancellationToken ct, Guid? attachment = null)
    {
        if (!client.IsV2 || scope.Root != SessionId) return false;
        var lifecycle = client.SessionLifecycle(SessionId);
        await lifecycle.WaitAsync(ct);
        try
        {
            if (!Clients().Contains(client)) return false;
            // The unbound overload is for synthetic replay fixtures only.
            var view = attachment is { } token ? store.ReadVerifiedView(scope, token) : store.ReadVerifiedView(scope);
            if (view?.Base is not { } cut || NativeIngress.RestoreProjection(cut, view.Tail) is not { } rows ||
                !PrepareNativeHistory(scope, rows, out var history)) return false;

            ct.ThrowIfCancellationRequested();
            var tail = new ReplayTail();
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (Retired || !Clients().Contains(client)) return false;
                // Tentatively register before validating the route. No fanout
                // can enter under this gate. Roll back on refusal or exception.
                lock (clientsGate) replayTails.Add(client, tail);
                var accepted = false;
                try
                {
                    accepted = view.CoversPublication(published(scope));
                    if (!accepted) return false;
                }
                finally
                {
                    if (!accepted) lock (clientsGate) replayTails.Remove(client);
                }
            }
            finally { gate.Release(); }

            // After registration the observer is excluded from normal fanout.
            // Finish the handoff even if the request is cancelled. Only a
            // preflight rejection may fall back to another history source.
            var attached = false;
            try
            {
                var batch = new JsonRpcConnection.NotificationBatch(client.Rpc, timing.CountFrame, autoFlush: false);
                HashSet<string> replayed = [];
                foreach (var (target, patch) in history)
                {
                    tail.Check();
                    if (Retired || target != SessionId && client.Subagents.RootOf(target) != SessionId ||
                        !await SendProjectedV2Async(client, patch, target, history: true, snapshot: false, batch, native: true))
                        throw new IOException("Native history delivery failed.");
                    if (SubagentRouting.Announcement(patch) is { } child) replayed.Add(child);
                    if (batch.IsFull && !await FlushSnapshotAsync(client, batch))
                        throw new IOException("Native history write failed.");
                }
                if (!await FlushSnapshotAsync(client, batch)) throw new IOException("Native history write failed.");
                using var timeout = new CancellationTokenSource(SendTimeout, ReplayClock);
                if (await DrainReplayAsync(client, tail, replayed, source, null, timeout.Token, timeout.Token, timing) is null)
                    throw new IOException("Native replay handoff failed.");
                attached = true;
                return true;
            }
            finally
            {
                if (!attached)
                {
                    Detach(client);
                    client.Release(SessionId);
                }
                lock (clientsGate) replayTails.Remove(client);
            }
        }
        finally { lifecycle.Release(); }
    }

    bool PrepareNativeHistory(NativeScope scope, IReadOnlyList<NativeSessionUpdate> rows,
        out List<(string Target, JsonObject Patch)> history)
    {
        history = [];
        var receipts = Journal.ReadSteerEvidence(scope, rows);
        // Keep the live service identity for a proven root steer. A collision
        // with another visible message must not collapse two independent rows.
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var initialized = new HashSet<(string Session, string Kind, string Id)>();
        foreach (var row in rows)
        {
            if (row.OwnerSessionId != (row.SessionId == SessionId ? null : SessionId)) return false;
            if (V2ClientProjection.Update(row, history: true) is not { } patch) continue;
            var kind = UpdateMetadata.Text(patch["sessionUpdate"]);
            var (initial, key, field) = NativeIngress.ReplayFields(kind);
            if (initial is not null)
            {
                if (UpdateMetadata.Text(patch[key!]) is not { Length: > 0 } id) return false;
                if (row.SessionId == SessionId && key == "messageId")
                {
                    var visible = receipts.TryGetValue(id, out var receipt) ? receipt.MessageId : id;
                    if (!identities.TryAdd(visible, id) && identities[visible] != id) return false;
                    patch[key] = visible;
                    id = visible;
                }
                // A complete from-creation stream can start with chunks. ACP
                // replay first clears that field on the receiving client.
                var entity = (row.SessionId, initial, id);
                if (kind == initial)
                {
                    if (patch[field!] is not null) initialized.Add(entity);
                }
                else if (initialized.Add(entity))
                    history.Add((row.SessionId, new JsonObject
                    {
                        ["sessionUpdate"] = initial, [key!] = id,
                        [field!] = field == "output" ? new JsonObject { ["data"] = "" } : new JsonArray(),
                    }));
            }
            history.Add((row.SessionId, patch));
        }
        return history.Count != 0;
    }
}
