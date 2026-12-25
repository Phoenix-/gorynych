using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
internal sealed class NativeIngress
{
    internal readonly record struct Cursor(Guid Connection, string Root, long Position);
    internal sealed record Batch(Cursor Next, bool Gap, IReadOnlyList<NativeSessionUpdate> Updates);
    sealed record Entry(string Session, string? Owner, bool History, Guid? Interval, string? Json, int Bytes);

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

    internal NativeIngress(int maxEntries, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        this.maxEntries = maxEntries;
        this.maxBytes = maxBytes;
    }

    internal void Append(NativeSessionUpdate update)
    {
        // Freeze before the projection can mutate the patch. No external callbacks or I/O.
        string json;
        try { json = update.Update.ToJsonString(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            lock (gate) Discontinue();
            return;
        }
        Retain(update, json);
    }

    // A close and reopen can reuse every entity ID on the same connection.
    internal void Forget(string root) => Retain(new(root, null, new()), null);

    void Retain(NativeSessionUpdate update, string? json)
    {
        var size = (long)Encoding.UTF8.GetByteCount(json ?? "") + Encoding.UTF8.GetByteCount(update.SessionId)
            + Encoding.UTF8.GetByteCount(update.OwnerSessionId ?? "");
        lock (gate)
        {
            if (size > maxBytes)
            {
                Discontinue();
                return;
            }
            while (retained.Count >= maxEntries || bytes + size > maxBytes)
                bytes -= retained.Dequeue().Bytes;
            retained.Enqueue(new(update.SessionId, update.OwnerSessionId, update.History,
                update.ForegroundInterval, json, (int)size));
            bytes += size;
            position++;
        }
    }

    void Discontinue()
    {
        retained.Clear();
        bytes = 0;
        position++;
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
        return new(next, false, rows.Select(e => new NativeSessionUpdate(e.Session, e.Owner,
            JsonNode.Parse(e.Json!)!.AsObject()) { History = e.History, ForegroundInterval = e.Interval }).ToArray());
    }
}
