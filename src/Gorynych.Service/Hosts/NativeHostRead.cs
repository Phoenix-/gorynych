using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service.Hosts;

/// <summary>Pull on the private host link. Only the consumer advances the cursor,
/// after accepting the entire batch. A lost response changes no host state.</summary>
internal static class NativeHostRead
{
    internal const string Key = "gorynych/nativeRead";
    internal const string ConnectionKey = "gorynych/nativeConnectionId";

    internal static Guid? ConnectionId(JsonObject? meta) =>
        meta?[Key] is JsonValue flag && flag.TryGetValue<bool>(out var supported) && supported &&
        Guid.TryParseExact(UpdateMetadata.Text(meta[ConnectionKey]), "D", out var id) && id != Guid.Empty
            ? id : null;

    // One attempt. A retry after conflict, cancellation or uncertain I/O starts
    // here again and reads a new batch from the durable checkpoint.
    internal static async Task<NativeCommitResult?> ReceiveAsync(AgentHost host, string root,
        INativeIngressStore store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (host.RouteOf(root) is not { NativeRead: true, HostId: { Length: > 0 } hostId } link) return null;
        var scope = new NativeScope(host.Name, root);
        var expected = store.ReadCheckpoint(scope);
        var batch = await ReadAsync(host, link, root, expected, ct);
        if (batch is null) return null;
        if (batch.Gap || batch.DiagnosticAfter != null) return NativeCommitResult.Gap;
        ct.ThrowIfCancellationRequested();
        return store.TryCommit(scope, expected, batch, hostId);
    }

    internal static Task<NativeIngress.Batch?> ReadAsync(AgentHost host, string root,
        NativeIngress.Cursor? after, CancellationToken ct) =>
        host.RouteOf(root) is { NativeRead: true } link ? ReadAsync(host, link, root, after, ct)
            : Task.FromResult<NativeIngress.Batch?>(null);

    internal static async Task<NativeIngress.Batch?> ReadAsync(AgentHost host, HostLink link, string root,
        NativeIngress.Cursor? after, CancellationToken ct)
    {
        if (after is { } cursor && cursor.Root != root) throw new ArgumentException("Wrong cursor route", nameof(after));
        var request = new JsonObject { ["root"] = root };
        if (after is { } previous)
        {
            request["connection"] = previous.Connection.ToString("D");
            request["position"] = previous.Position;
        }
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
            Envelope(request), ct);
        if (!ReferenceEquals(host.RouteOf(root), link)) return null;
        var batch = Decode(result, root, after);
        return link.NativeConnectionId is { } source && batch?.Next.Connection != source ? null : batch;
    }

    // Never interpret a normal pull from an older host as a base.
    // A diagnostic pair only. Neither half can be decoded as a normal pull or a base.
    const string ReplayKey = "gorynych/nativeReplayWindow";
    const string SuffixKey = "gorynych/nativeReplaySuffix";
    internal const long ReplayDomain = -2;

    internal sealed record ResumeSample(NativeIngress.ReplaySlice Replay, NativeIngress.Cursor Next,
        IReadOnlyList<NativeSessionUpdate> Tail);

    internal static async Task<ResumeSample?> SampleAsync(AgentHost host, HostLink link, string root,
        CancellationToken ct)
    {
        if (link.NativeConnectionId is not Guid source || host.RouteOf(root) != link) return null;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
            Envelope(new() { ["root"] = root, ["sampleResume"] = true }), ct);
        if (host.RouteOf(root) != link ||
            Decode(result, root, null, ReplayKey) is not { Proof: not null, Updates.Count: > 0 } replay ||
            replay.Next.Connection != source ||
            Decode(result, root, replay.Next, SuffixKey) is not { Proof: not null } suffix) return null;
        // The host checked the per-session boundaries before encoding the two
        // ranges. Keep all live rows in wire order, including early child state.
        var history = new List<NativeSessionUpdate>();
        var live = new List<NativeSessionUpdate>();
        foreach (var row in replay.Updates.Concat(suffix.Updates))
        {
            if (UpdateMetadata.Text(row.Update["sessionUpdate"]) == "replay_complete") continue;
            (row.History ? history : live).Add(row);
        }
        return history.Count == 0 ? null : new(new(replay.Next, history), suffix.Next, live);
    }

    const string BaseKey = "gorynych/nativeBase";

    internal static async Task<NativeIngress.HostCut?> CaptureAsync(AgentHost host, HostLink link,
        NativeIngress.Cursor gap, CancellationToken ct)
    {
        if (link.NativeConnectionId != gap.Connection || !ReferenceEquals(host.RouteOf(gap.Root), link))
            return null;
        var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState,
            Envelope(new() { ["root"] = gap.Root, ["capture"] = true }), ct);
        return ReferenceEquals(host.RouteOf(gap.Root), link) ? DecodeBase(result, gap) : null;
    }

    internal static NativeIngress.HostCut? DecodeBase(JsonNode? result, NativeIngress.Cursor gap)
    {
        var batch = Decode(result, gap.Root, null, BaseKey);
        if (batch is not { Gap: false } || batch.Next.Connection != gap.Connection ||
            batch.Next.Position < gap.Position || !NativeIngress.ValidBase(gap.Root, batch.Updates))
            return null;
        return new(batch.Next, batch.Updates) { Proof = batch.Proof };
    }

    static JsonObject Envelope(JsonObject value, string key = Key) =>
        new() { ["_meta"] = new JsonObject { [key] = value } };

    internal static JsonObject Reply(NativeIngress ingress, string root, JsonObject request, Action<string>? log = null)
    {
        if (request.TryGetPropertyValue("sampleResume", out var sample))
        {
            if (request.Count != 2 || sample is not JsonValue option ||
                !option.TryGetValue<bool>(out var enabledSample) || !enabledSample ||
                ingress.ReadResumeWindow(root) is not { } window) return new();
            var (opening, tail) = window;
            var pair = Encode(opening with
                { Proof = NativeRangeProof.Create(ReplayDomain, opening.Next, opening.Updates) }, ReplayKey);
            pair["_meta"]![SuffixKey] = Payload(tail with {
                Proof = NativeRangeProof.Create(opening.Next.Position, tail.Next, tail.Updates) }, clone: false);
            return pair;
        }
        if (request.TryGetPropertyValue("capture", out var capture))
        {
            if (capture is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled) || !enabled ||
                request.ContainsKey("connection") || request.ContainsKey("position") ||
                ingress.Capture(root) is not { } cut) return new();
            return EncodeBase(cut with { Proof = NativeRangeProof.Create(NativeRangeProof.Base, cut.End, cut.Rows) });
        }
        NativeIngress.Cursor? after = null;
        if (request.ContainsKey("connection") || request.ContainsKey("position"))
        {
            if (!Guid.TryParseExact(UpdateMetadata.Text(request["connection"]), "D", out var connection) ||
                request["position"] is not JsonValue value || !value.TryGetValue<long>(out var position) ||
                position < 0) return new();
            after = new(connection, root, position);
        }
        var batch = ingress.Read(root, after);
        if (batch.Gap && log != null)
            log($"native capture {SessionJournal.FileNameFor(root)} gap {batch.GapReason} after {after?.Position ?? 0} through {batch.Next.Position}");
        if (!batch.Gap && batch.DiagnosticAfter == null)
            batch = batch with { Proof = NativeRangeProof.Create(after?.Position ?? 0, batch.Next, batch.Updates) };
        return Encode(batch, Key);
    }

    internal static JsonObject EncodeBase(NativeIngress.HostCut cut)
    {
        if (cut.Rows.Any(row => row.OwnerSessionId != (row.SessionId == cut.End.Root ? null : cut.End.Root)))
            throw new ArgumentException("Wrong snapshot owner", nameof(cut));
        return Encode(new(cut.End, false, cut.Rows) { Proof = cut.Proof }, BaseKey);
    }

    static JsonObject Encode(NativeIngress.Batch batch, string key) =>
        Envelope(Payload(batch, clone: key == BaseKey), key);

    static JsonObject Payload(NativeIngress.Batch batch, bool clone)
    {
        var payload = new JsonObject
        {
            ["root"] = batch.Next.Root, ["connection"] = batch.Next.Connection.ToString("D"),
            ["position"] = batch.Next.Position, ["gap"] = batch.Gap, ["rows"] = EncodeRows(batch, clone),
        };
        if (batch.Proof is { } proof)
            payload["rangeV1"] = new JsonObject
            {
                ["after"] = proof.After, ["count"] = proof.Count, ["sha256"] = proof.Digest
            };
        if (batch.DiagnosticAfter is long start) payload["diagnosticAfter"] = start;
        if (batch.ResumePending && batch.Gap) payload["resumePending"] = true;
        return payload;
    }

    internal static string EncodeSuffix(NativeIngress.Batch batch) =>
        Envelope(Payload(batch, clone: true), SuffixKey).ToJsonString();

    internal static NativeIngress.Batch? DecodeSuffix(JsonNode? value, NativeIngress.Cursor marker) =>
        Decode(value, marker.Root, marker, SuffixKey);

    internal static JsonArray EncodeRows(NativeIngress.Batch batch, bool clone = false)
    {
        var rows = new JsonArray();
        foreach (var row in batch.Updates)
            rows.Add((JsonNode)new JsonObject
            {
                ["sessionId"] = row.SessionId, ["history"] = row.History,
                ["interval"] = row.ForegroundInterval?.ToString("D"), ["update"] = clone ? row.Update.DeepClone() : row.Update,
            });
        return rows;
    }

    internal static NativeIngress.Batch? Decode(JsonNode? result, string root, NativeIngress.Cursor? after) =>
        Decode(result, root, after, Key);

    static NativeIngress.Batch? Decode(JsonNode? result, string root, NativeIngress.Cursor? after, string key)
    {
        if (result is not JsonObject obj || obj["_meta"] is not JsonObject meta ||
            meta[key] is not JsonObject payload || UpdateMetadata.Text(payload["root"]) != root ||
            !Guid.TryParseExact(UpdateMetadata.Text(payload["connection"]), "D", out var connection) ||
            connection == Guid.Empty || payload["position"] is not JsonValue number ||
            !number.TryGetValue<long>(out var position) || position < 0 ||
            payload["gap"] is not JsonValue flag || !flag.TryGetValue<bool>(out var gap) ||
            payload["rows"] is not JsonArray rows) return null;
        if (key != Key && (payload.ContainsKey("diagnosticAfter") || payload.ContainsKey("resumePending")))
            return null;
        var next = new NativeIngress.Cursor(connection, root, position);
        long? start = null;
        if (payload.ContainsKey("diagnosticAfter"))
        {
            if (payload["diagnosticAfter"] is not JsonValue boundary ||
                !boundary.TryGetValue<long>(out var at) || at <= 0 || at > position) return null;
            start = at;
        }
        var pending = payload["resumePending"] is JsonValue pendingFlag &&
            pendingFlag.TryGetValue<bool>(out var waiting) && waiting;
        if (pending && (!gap || start != null)) return null;
        if (gap) return rows.Count == 0 ? new(next, true, [])
            { DiagnosticAfter = start, ResumePending = pending } : null;
        if (after is { } previous && (previous.Connection != connection || previous.Root != root) ||
            position - (after?.Position ?? 0) < rows.Count) return null;
        var updates = new List<NativeSessionUpdate>(rows.Count);
        foreach (var item in rows)
        {
            if (item is not JsonObject row || UpdateMetadata.Text(row["sessionId"]) is not { Length: > 0 } id ||
                row["history"] is not JsonValue h || !h.TryGetValue<bool>(out var history) ||
                row["update"] is not JsonObject patch || UpdateMetadata.Text(patch["sessionUpdate"]) is not { Length: > 0 })
                return null;
            Guid? interval = null;
            if (row["interval"] is not null)
            {
                if (!Guid.TryParseExact(UpdateMetadata.Text(row["interval"]), "D", out var parsed)) return null;
                interval = parsed;
            }
            updates.Add(new(id, id == root ? null : root, patch.DeepClone().AsObject())
                { History = history, ForegroundInterval = interval });
        }
        NativeRangeProof? proof = null;
        if (payload.TryGetPropertyValue("rangeV1", out var evidence))
        {
            if (start != null || evidence is not JsonObject fields ||
                fields["after"] is not JsonValue lower || !lower.TryGetValue<long>(out var from) ||
                from != (key == ReplayKey ? ReplayDomain : key == BaseKey ? NativeRangeProof.Base : after?.Position ?? 0) ||
                fields["count"] is not JsonValue size || !size.TryGetValue<int>(out var count) ||
                count != updates.Count) return null;
            proof = NativeRangeProof.Create(from, next, updates);
            if (UpdateMetadata.Text(fields["sha256"]) != proof.Digest) return null;
        }
        return new(next, false, updates) { DiagnosticAfter = start, Proof = proof };
    }
}
