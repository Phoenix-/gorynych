using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>A bounded last-known directory, refreshed on each connection and invalidation.</summary>
internal sealed class PeerDirectory(string name, CancellationToken stopping, TimeSpan? requestTimeout = null, TimeSpan? retryDelay = null)
{
    readonly object gate = new();
    JsonRpcConnection? connection;
    JsonArray sessions = [];
    DateTimeOffset since = DateTimeOffset.UtcNow;
    bool stale = true;
    bool fetching;
    long revision;
    public string Name => name;
    public JsonRpcConnection? Connection { get { lock (gate) return connection is { IsClosed: false } rpc ? rpc : null; } }

    public void Bind(JsonRpcConnection rpc)
    {
        lock (gate)
        {
            connection = rpc; since = DateTimeOffset.UtcNow; stale = true; revision++;
            StartFetch();
        }
    }

    public void Unbind(JsonRpcConnection rpc)
    {
        lock (gate)
            if (ReferenceEquals(connection, rpc)) { connection = null; since = DateTimeOffset.UtcNow; stale = true; revision++; }
    }

    public void Changed(JsonRpcConnection rpc)
    {
        lock (gate)
            if (ReferenceEquals(connection, rpc)) { stale = true; revision++; StartFetch(); }
    }

    void StartFetch()
    {
        if (fetching) return;
        fetching = true;
        _ = Task.Run(FetchAsync);
    }

    async Task FetchAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            JsonRpcConnection? rpc;
            long start;
            lock (gate)
            {
                rpc = connection; start = revision;
                if (rpc is null) { fetching = false; return; }
            }
            try
            {
                var rows = new JsonArray();
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                for (var page = 0; ; page++)
                {
                    if (page >= 200) throw new IOException("Peer directory exceeds 200 pages");
                    using var pageTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    pageTimeout.CancelAfter(requestTimeout ?? TimeSpan.FromSeconds(15));
                    JsonNode? result;
                    try
                    {
                        result = await rpc.SendRequestAsync("_gorynych/peer/sessions", new JsonObject { ["cursor"] = cursor }, pageTimeout.Token)
                            .WaitAsync(pageTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested && pageTimeout.IsCancellationRequested)
                    {
                        // The write itself may be blocked. Closing the link releases the writer,
                        // ends pending requests, and lets the dialer establish a fresh connection.
                        ServiceLog.Warn($"peer {name}: directory request timed out; closing connection");
                        _ = rpc.DisposeAsync();
                        throw;
                    }
                    if (result?["sessions"] is not JsonArray pageRows) throw new IOException("Invalid peer directory page");
                    foreach (var node in pageRows)
                    {
                        if (node is not JsonObject row || row["session_id"] is not JsonValue id || !id.TryGetValue<string>(out var sessionId) || string.IsNullOrEmpty(sessionId) ||
                            (bool?)row["archived"] == true) throw new IOException("Invalid peer directory entry");
                        if (rows.Count >= 10000) throw new IOException("Peer directory exceeds 10000 sessions");
                        var copy = row.DeepClone().AsObject(); copy["machine"] = name; rows.Add((JsonNode)copy);
                    }
                    cursor = (string?)result["nextCursor"];
                    if (cursor is null) break;
                    if (!cursors.Add(cursor)) throw new IOException("Peer directory cursor repeated");
                }
                lock (gate)
                {
                    if (!ReferenceEquals(connection, rpc) || revision != start) continue;
                    sessions = rows; stale = false; fetching = false; return;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { lock (gate) fetching = false; return; }
            catch (Exception e)
            {
                ServiceLog.Warn($"peer {name}: directory refresh failed: {e.Message}");
                lock (gate) { if (ReferenceEquals(connection, rpc)) stale = true; }
                try { await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(1), stopping); }
                catch (OperationCanceledException) { lock (gate) fetching = false; return; }
            }
        }
        lock (gate) fetching = false;
    }

    public JsonObject Snapshot()
    {
        lock (gate) return new JsonObject { ["machine"] = name, ["connected"] = connection is not null,
            ["since"] = since.ToString("O"), ["stale"] = stale || connection is null, ["sessions"] = sessions.DeepClone() };
    }

    public async Task NotifyAsync()
    {
        JsonRpcConnection? rpc;
        lock (gate) rpc = connection;
        if (rpc is null) return;
        try { await rpc.SendNotificationAsync("_gorynych/peer/sessions_changed", new JsonObject()); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }
}
