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
            var inputs = attachment.HasValue ? nativeInputs : [];
            var receipts = Interlocked.Read(ref nativeReceiptVersion);
            var view = attachment is { } token ? store.ReadVerifiedView(scope, token) : store.ReadVerifiedView(scope);
            if (view?.Base is not { } cut || NativeIngress.RestoreProjection(cut, view.Tail) is not { } rows ||
                attachment.HasValue && inputs.Length == 0 && rows.Any(row => row.SessionId == scope.Root &&
                    UpdateMetadata.Text(row.Update["sessionUpdate"]) is "user_message" or "user_message_chunk") ||
                !PrepareNativeHistory(scope, rows, inputs, Journal.ReadSteerEvidence(scope, rows)
                    .ToDictionary(p => p.Key, p => p.Value.MessageId), out var history)) return false;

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
                    accepted = view.CoversPublication(published(scope)) &&
                        (!attachment.HasValue || SameNativeInputs(inputs, receipts));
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

    static bool MatchEcho(NativeSessionUpdate row, PublishedInput[] inputs,
        IReadOnlyDictionary<string, string> receipts,
        Dictionary<PublishedInput, (string Native, int Count)> echoes)
    {
        var sourceKind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
        if (row.OwnerSessionId != null || UpdateMetadata.Text(row.Update["messageId"]) is not { Length: > 0 } native)
            return false;
        var prompt = Array.Find(inputs, x => !x.Steer && x.NativeId == native);
        var input = receipts.TryGetValue(native, out var proof)
            ? Array.Find(inputs, x => x.Steer && x.Id == proof) : prompt;
        if (input is null || prompt != null && prompt != input ||
            inputs.Any(x => x != input && x.Id == native)) return false;
        echoes.TryGetValue(input, out var seen);
        if (seen.Native != null && seen.Native != native) return false;
        var count = seen.Count;
        bool Match(JsonNode? block) => count < input.Blocks.Length &&
            JsonNode.DeepEquals(block, JsonNode.Parse(input.Blocks[count++])!["content"]);
        if (sourceKind == "user_message")
        {
            if (count != 0 || row.Update["content"] is not JsonArray full ||
                full.Count != input.Blocks.Length || !full.All(Match)) return false;
        }
        else if (!Match(row.Update["content"])) return false;
        echoes[input] = (native, count);
        return true;
    }

    static bool PrepareNativeHistory(NativeScope scope, IReadOnlyList<NativeSessionUpdate> rows,
        PublishedInput[] inputs, IReadOnlyDictionary<string, string> receipts,
        out List<(string Target, JsonObject Patch)> history)
    {
        history = [];
        var root = scope.Root;
        // Keep the live service identity for a proven root steer. A collision
        // with another visible message must not collapse two independent rows.
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var initialized = new HashSet<(string Session, string Kind, string Id)>();
        var echoes = new Dictionary<PublishedInput, (string Native, int Count)>();
        var inputIndex = 0;
        var entityIndex = 0;
        for (var i = 0; i <= rows.Count; i++)
        {
            while (inputIndex < inputs.Length && inputs[inputIndex].After == entityIndex)
            {
                var input = inputs[inputIndex++];
                history.Add((root, new JsonObject
                {
                    ["sessionUpdate"] = "user_message", ["messageId"] = input.Id, ["content"] = new JsonArray(),
                }));
                foreach (var block in input.Blocks)
                    history.Add((root, JsonNode.Parse(block)!.AsObject()));
            }
            if (i == rows.Count) break;
            var row = rows[i];
            var sourceKind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
            if (inputs.Length != 0 && row.SessionId == root && sourceKind is "user_message" or "user_message_chunk")
            {
                if (!MatchEcho(row, inputs, receipts, echoes)) return false;
                continue;
            }
            if (sourceKind is not ("state_update" or "session_info_update" or "usage_update" or "available_commands_update")) entityIndex++;
            if (row.OwnerSessionId != (row.SessionId == root ? null : root)) return false;
            if (V2ClientProjection.Update(row, history: true) is not { } patch) continue;
            var kind = UpdateMetadata.Text(patch["sessionUpdate"]);
            var (initial, key, field) = NativeIngress.ReplayFields(kind);
            if (initial is not null)
            {
                if (UpdateMetadata.Text(patch[key!]) is not { Length: > 0 } id) return false;
                if (row.SessionId == root && key == "messageId")
                {
                    var visible = receipts.TryGetValue(id, out var receipt) ? receipt : id;
                    if (inputs.Any(input => input.Id == id || input.Id == visible || input.NativeId == id)) return false;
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
        return inputIndex == inputs.Length && history.Count != 0 && echoes.All(e => e.Value.Count == e.Key.Blocks.Length);
    }
}
