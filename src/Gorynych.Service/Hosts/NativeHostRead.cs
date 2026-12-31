using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service.Hosts;

/// <summary>Pull on the private host link. Only the consumer advances a durable
/// checkpoint. A paged opening is transient and must restart on a lost page.</summary>
internal static partial class NativeHostRead
{
    internal const string Key = "gorynych/nativeRead";

    // The host and conductor must classify outstanding questions identically.
    internal static bool IsAsyncForm(string agent, string? method, JsonObject p) =>
        agent == "codex-acp" && UpdateMetadata.Text(p["sessionId"]) is { Length: > 0 } &&
            method == AcpMethods.Client.ElicitationCreate && UpdateMetadata.Text(p["mode"]) == "form" &&
            p["requestedSchema"] is JsonObject && p["toolCallId"] is null && p["requestId"] is null &&
            p["_meta"] is JsonObject meta && meta["codex"] is JsonObject codex &&
            UpdateMetadata.Text(codex["delivery"]) == "async";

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
        if (batch.Gap) return NativeCommitResult.Gap;
        ct.ThrowIfCancellationRequested();
        return store.TryCommit(scope, expected, batch, hostId);
    }

    internal static Task<NativeIngress.Batch?> ReadAsync(AgentHost host, string root,
        NativeIngress.Cursor? after, CancellationToken ct) =>
        host.RouteOf(root) is { NativeRead: true } link ? ReadAsync(host, link, root, after, ct)
            : Task.FromResult<NativeIngress.Batch?>(null);

    static async Task<NativeIngress.Batch?> ReadAsync(AgentHost host, HostLink link, string root,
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
        return Decode(result, root, after);
    }

    static JsonObject Envelope(JsonObject value) =>
        new() { ["_meta"] = new JsonObject { [Key] = value } };

    internal static JsonObject Reply(NativeIngress ingress, string root, JsonObject request) =>
        Reply(ingress, root, request, out _);

    internal static JsonObject Reply(NativeIngress ingress, string root, JsonObject request, out Task<bool>? changed,
        CancellationToken lost = default)
    {
        changed = null;
        NativeIngress.Cursor? after = null;
        if (request.ContainsKey("connection") || request.ContainsKey("position"))
        {
            if (!Guid.TryParseExact(UpdateMetadata.Text(request["connection"]), "D", out var connection) ||
                request["position"] is not JsonValue value || !value.TryGetValue<long>(out var position) ||
                position < 0) return new();
            after = new(connection, root, position);
        }
        if (request.ContainsKey("discardOpening"))
        {
            if (after is { } start && request.Count == 4 && request["discardOpening"] is JsonValue flag &&
                flag.TryGetValue<bool>(out var discard) && discard)
                ingress.DiscardOpening(start);
            return new();
        }
        NativeIngress.Page? page = null;
        if (request["follow"] is JsonValue follow && follow.TryGetValue<bool>(out var on) && on)
        {
            if (after is null) return new();
            long? through = null;
            if (request.ContainsKey("through"))
            {
                if (request["through"] is not JsonValue end || !end.TryGetValue<long>(out var n)) return new();
                through = n;
            }
            bool pace = request["paceLive"] is JsonValue desired && desired.TryGetValue<bool>(out var requested) && requested;
            page = ingress.Follow(after.Value, through, pace ? lost : null);
            changed = page.Changed;
        }
        var batch = page?.Batch ?? ingress.Read(root, after);
        var payload = new JsonObject
        {
            ["root"] = root, ["connection"] = batch.Next.Connection.ToString("D"),
            ["position"] = batch.Next.Position, ["gap"] = batch.Gap, ["rows"] = EncodeRows(batch.Updates),
        };
        if (page is not null)
        {
            payload["through"] = page.Through;
            if (page.Paced) payload["paceLive"] = true;
            payload["guardPrompt"] = true;
            payload["guardViewerClose"] = true;
        }
        return Envelope(payload);
    }

    internal static NativeIngress.Batch? Decode(JsonNode? result, string root, NativeIngress.Cursor? after)
    {
        if (result is not JsonObject obj || obj["_meta"] is not JsonObject meta ||
            meta[Key] is not JsonObject payload || UpdateMetadata.Text(payload["root"]) != root ||
            !Guid.TryParseExact(UpdateMetadata.Text(payload["connection"]), "D", out var connection) ||
            connection == Guid.Empty || payload["position"] is not JsonValue number ||
            !number.TryGetValue<long>(out var position) || position < 0 ||
            payload["gap"] is not JsonValue flag || !flag.TryGetValue<bool>(out var gap) ||
            payload["rows"] is not JsonArray rows) return null;
        var next = new NativeIngress.Cursor(connection, root, position);
        if (gap) return rows.Count == 0 ? new(next, true, []) : null;
        if (after is { } previous && (previous.Connection != connection || previous.Root != root) ||
            position - (after?.Position ?? 0) < rows.Count) return null;
        return DecodeRows(rows, root) is { } entries ? new(next, false, entries) : null;
    }

    static JsonArray EncodeRows(IEnumerable<NativeSessionUpdate> updates)
    {
        var rows = new JsonArray();
        foreach (var row in updates)
        {
            var envelope = new JsonObject
            {
                ["sessionId"] = row.SessionId, ["history"] = row.History,
                ["position"] = row.Position,
                ["interval"] = row.ForegroundInterval?.ToString("D"), ["update"] = row.Update,
            };
            if (row.PeerReset) envelope["peerReset"] = true;
            rows.Add((JsonNode)envelope);
        }
        return rows;
    }

    static List<NativeSessionUpdate>? DecodeRows(JsonArray rows, string root)
    {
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
            long at = 0;
            if (row.ContainsKey("position") && (row["position"] is not JsonValue n ||
                !n.TryGetValue<long>(out at) || at < 0)) return null;
            var reset = row.ContainsKey("peerReset");
            if (reset && (id != root || history || row["peerReset"] is not JsonValue flag ||
                !flag.TryGetValue<bool>(out var marked) || !marked || UpdateMetadata.Text(patch["sessionUpdate"]) != "state_update" ||
                UpdateMetadata.Text(patch["state"]) != "unknown")) return null;
            updates.Add(new(id, id == root ? null : root, patch.DeepClone().AsObject())
                { History = history, ForegroundInterval = interval, Position = at, PeerReset = reset });
        }
        return updates;
    }
}
