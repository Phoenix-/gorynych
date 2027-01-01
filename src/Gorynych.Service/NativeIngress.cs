using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal readonly record struct NativeScope(string Adapter, string Root);
internal enum NativeCommitResult { Committed, Unchanged, Conflict, Gap }

internal interface INativeIngressStore
{
    NativeIngress.Cursor? ReadCheckpoint(NativeScope scope);

    // Compare expected and commit the entire batch with Next atomically.
    // A conflict invalidates the batch. A gap requires an independent base.
    NativeCommitResult TryCommit(NativeScope scope, NativeIngress.Cursor? expected,
        NativeIngress.Batch batch, string hostId);
}

/// <summary>One adapter connection, before compatibility conversion. A cursor
/// only describes this retained window. It cannot acknowledge durable delivery.</summary>
internal sealed partial class NativeIngress
{
    internal readonly record struct Cursor(Guid Connection, string Root, long Position);
    internal sealed record Batch(Cursor Next, bool Gap, IReadOnlyList<NativeSessionUpdate> Updates);
    // Only the transcript returned by a successful resume from start. This is
    // not an installable snapshot of live sessions or service-owned evidence.
    internal sealed record ReplaySlice(Cursor End, IReadOnlyList<NativeSessionUpdate> History);
    sealed record Entry(string Session, string? Owner, bool History, Guid? Interval, byte[]? Json, int Bytes)
    {
        internal bool AcceptedReplay;
        internal bool RestrictsInput { get; init; }
        internal bool PeerReset { get; init; }
        internal bool? PeerQuiet { get; init; }
        internal NativeSessionUpdate Decode() => new(Session, Owner, JsonNode.Parse(Json!)!.AsObject())
            { History = this.History, ForegroundInterval = Interval, PeerReset = this.PeerReset };
    }

    int claimed;
    internal NativeIngress Claim()
    {
        if (Interlocked.Exchange(ref claimed, 1) != 0)
            throw new InvalidOperationException("Native retention belongs to one upstream connection.");
        return this;
    }

    readonly object gate = new();
    readonly Guid connection = Guid.NewGuid();
    readonly Queue<Entry> retained = new();
    readonly int maxEntries, maxBytes;
    long position, bytes;

    internal bool FullCatalog { get; }
    // A bounded number of simultaneous transfers is independent of the number
    // of sessions in the directory and how many tabs have been opened before.
    internal int ConcurrentOpenings => FullCatalog ? 64 : NativeDiscovery.Limit;

    internal NativeIngress(int maxEntries, int maxBytes, bool fullCatalog = false)
    {
        FullCatalog = fullCatalog;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        this.maxEntries = maxEntries;
        this.maxBytes = maxBytes;
    }

    internal void Append(NativeSessionUpdate update)
    {
        // Freeze before the projection can mutate the patch. No external callbacks or I/O.
        // The window accounts for UTF-8 bytes. Retain the same bytes
        // through decoding, including explicit nulls in partial updates.
        byte[] json;
        try { json = JsonSerializer.SerializeToUtf8Bytes(update.Update, Acp.V2.AcpV2JsonContext.Default.JsonObject); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            lock (gate) Discontinue();
            return;
        }
        var restrictsInput = !update.History && update.OwnerSessionId is null &&
            UpdateMetadata.Text(update.Update["sessionUpdate"]) == "session_info_update" &&
            update.Update["_meta"] is JsonObject meta &&
            UpdateMetadata.Text(meta[GorynychProtocol.MetaInteractivity]) == GorynychProtocol.InteractivityReadOnly;
        Retain(update, json, restrictsInput);
    }

    // A close and reopen can reuse every entity ID on the same connection.
    internal void Forget(string root) => Retain(new(root, null, new()), null);

    // The marker consumes a position and shares the window's eviction budget.
    // Success can arrive after live updates. Mark the original start, never
    // the position at which the RPC response happened to be processed.
    internal Action BeginReplay(string root) => BeginReplay(root, out _);

    // The full read begins immediately after this particular opening. Any
    // intervening reopen or forget invalidates it through Read's gap check.
    internal Action BeginReplay(string root, out Cursor? after, bool follow = false)
    {
        Entry? marker;
        lock (gate)
        {
            marker = Retain(new(root, null, new()), null);
            after = marker is null ? null : new(connection, root, position);
            if (follow && after is { } start && marker is not null)
            {
                if (follows.Count >= ConcurrentOpenings) after = null;
                else follows.Add(root, new(start, marker));
            }
        }
        return () =>
        {
            if (marker is not null)
                lock (gate) marker.AcceptedReplay = true;
        };
    }

    internal ReplaySlice? ReadReplay(string root)
    {
        Entry[] rows;
        long floor;
        int start;
        lock (gate)
        {
            rows = retained.ToArray();
            floor = position - rows.Length;
            start = Array.FindLastIndex(rows, e => e.Session == root && e.Json is null);
            if (start < 0 || !rows[start].AcceptedReplay) return null;
        }
        var history = new List<NativeSessionUpdate>();
        for (var i = start + 1; i < rows.Length; i++)
        {
            var entry = rows[i];
            if ((entry.Owner ?? entry.Session) != root) continue;
            if (entry.Owner is not null || entry.Json is null) return null;
            var row = entry.Decode();
            var kind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
            if (kind == "replay_complete")
                return history.Count == 0 ? null : new(new(connection, root, floor + i + 1), history);
            if (!row.History || string.IsNullOrWhiteSpace(kind) || kind == "state_update" ||
                SubagentRouting.Announcement(row.Update) is not null) return null;
            history.Add(row);
        }
        return null;
    }

    Entry? Retain(NativeSessionUpdate update, byte[]? json, bool restrictsInput = false)
    {
        var size = (json?.LongLength ?? 0) + Encoding.UTF8.GetByteCount(update.SessionId)
            + Encoding.UTF8.GetByteCount(update.OwnerSessionId ?? "");
        lock (gate)
        {
            if (size > maxBytes)
            {
                Discontinue();
                return null;
            }
            while (retained.Count >= maxEntries || bytes + size > maxBytes)
            {
                var old = retained.Dequeue();
                bytes -= old.Bytes;
                Evicted(old, position - retained.Count);
            }
            var entry = new Entry(update.SessionId, update.OwnerSessionId, update.History,
                update.ForegroundInterval, json, (int)size)
            {
                RestrictsInput = restrictsInput || update.PeerReset, PeerReset = update.PeerReset,
                PeerQuiet = FullCatalog && !update.History && update.OwnerSessionId is null
                    ? UpdateMetadata.Text(update.Update["sessionUpdate"]) switch
                    {
                        "state_update" => UpdateMetadata.Text(update.Update["state"]) == "idle" &&
                            update.Update["background"] is JsonArray { Count: 0 },
                        "user_message" or "user_message_chunk" => false,
                        _ => null,
                    } : null,
            };
            retained.Enqueue(entry);
            bytes += size;
            position++;
            Changed(entry);
            return entry;
        }
    }

    void Discontinue()
    {
        retained.Clear();
        bytes = 0;
        position++;
        Changed(null);
    }

    internal Batch Read(string root, Cursor? after = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Entry[] rows;
        Cursor next;
        lock (gate)
        {
            next = new(connection, root, position);
            var start = after.GetValueOrDefault(new(connection, root, 0));
            var floor = position - retained.Count;
            // An evicted patch might have belonged to any route. Never return an
            // orphaned suffix as a base. The caller needs a fresh snapshot at Next.
            if (start.Connection != connection || start.Root != root ||
                start.Position < floor || start.Position > position)
                return new(next, true, []);
            rows = retained.Skip((int)(start.Position - floor))
                .Where(e => (e.Owner ?? e.Session) == root).ToArray();
        }
        if (rows.Any(e => e.Json is null)) return new(next, true, []);
        return new(next, false, rows.Select(e => e.Decode()).ToArray());
    }
}
