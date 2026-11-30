using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Machine links owned by one conductor. Configuration is read once at startup.</summary>
internal sealed class MachinePeers : IAsyncDisposable
{
    readonly string machine;
    readonly object gate = new();
    readonly Dictionary<string, Incoming> incoming = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Outgoing> outgoing = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource stopping = new();
    bool disposed;

    sealed class Incoming(string name, ClientConnection connection)
    {
        public string Name = name;
        public ClientConnection? Connection = connection;
        public DateTimeOffset Since = DateTimeOffset.UtcNow;
    }

    public MachinePeers(string machine, IEnumerable<PeerEntry> entries)
    {
        this.machine = machine;
        foreach (var entry in entries) outgoing.Add(entry.Name, new Outgoing(entry, machine, stopping.Token));
    }

    public void Start() { foreach (var peer in outgoing.Values) peer.Start(); }

    // A replacement owns the slot before the old connection is closed. Its eventual cleanup
    // cannot erase the replacement, even if it completes after the new handshake.
    public string? Accept(string name, ClientConnection connection)
    {
        ClientConnection? previous;
        lock (gate)
        {
            if (disposed) return "Service is shutting down";
            if (string.Equals(name, machine, StringComparison.OrdinalIgnoreCase)) return $"Peer machine '{name}' is this machine";
            if (outgoing.ContainsKey(name)) return $"Peer machine '{name}' is configured for outgoing dialing here; configure only one side to dial";
            previous = incoming.TryGetValue(name, out var old) ? old.Connection : null;
            incoming[name] = new Incoming(name, connection);
        }
        if (previous is not null)
        {
            ServiceLog.Info($"peer {name}: replacing the previous incoming connection");
            _ = previous.Rpc.DisposeAsync().AsTask();
        }
        return null;
    }

    public void Disconnected(string name, ClientConnection connection)
    {
        lock (gate)
            if (incoming.TryGetValue(name, out var row) && ReferenceEquals(row.Connection, connection))
            { row.Connection = null; row.Since = DateTimeOffset.UtcNow; }
    }

    public JsonArray Status()
    {
        lock (gate)
        {
            var rows = new JsonArray();
            foreach (var row in incoming.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                rows.Add((JsonNode)new JsonObject { ["name"] = row.Name, ["direction"] = "incoming",
                    ["connected"] = row.Connection is not null, ["since"] = row.Since.ToString("O"), ["lastError"] = null });
            foreach (var peer in outgoing.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) rows.Add((JsonNode)peer.Status());
            return rows;
        }
    }

    public async ValueTask DisposeAsync()
    {
        ClientConnection[] active;
        lock (gate) { disposed = true; active = incoming.Values.Select(v => v.Connection).OfType<ClientConnection>().ToArray(); }
        stopping.Cancel();
        await Task.WhenAll(outgoing.Values.Select(p => p.StopAsync()));
        await Task.WhenAll(active.Select(p => p.Rpc.DisposeAsync().AsTask()));
        stopping.Dispose();
    }

    sealed class Outgoing(PeerEntry entry, string machine, CancellationToken stopping)
    {
        readonly object gate = new();
        bool connected;
        DateTimeOffset since = DateTimeOffset.UtcNow;
        string? lastError;
        int? processId;
        Task? run;
        public string Name => entry.Name;
        public void Start() => run = Task.Run(RunAsync);
        public async Task StopAsync() { if (run is not null) await run; }
        public JsonObject Status()
        {
            lock (gate) return new JsonObject { ["name"] = Name, ["direction"] = "outgoing", ["connected"] = connected,
                ["since"] = since.ToString("O"), ["lastError"] = lastError, ["processId"] = processId };
        }
        void State(bool value, string? error = null, int? pid = null)
        {
            lock (gate)
            {
                if (connected != value) since = DateTimeOffset.UtcNow;
                connected = value; if (value || error is not null) lastError = error; processId = pid;
            }
        }
        async Task RunAsync()
        {
            var attempt = 0;
            while (!stopping.IsCancellationRequested)
            {
                DateTimeOffset? connectedAt = null;
                try
                {
                    using var process = new Process { StartInfo = new ProcessStartInfo(entry.Command)
                    { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        UseShellExecute = false, CreateNoWindow = true } };
                    foreach (var arg in entry.Args) process.StartInfo.ArgumentList.Add(arg);
                    foreach (var (name, value) in entry.Env) process.StartInfo.Environment[name] = value;
                    if (!process.Start()) throw new IOException("Peer command did not start");
                    State(false, null, process.Id);
                    var stderr = LogStderrAsync(process, stopping);
                    try
                    {
                        await using var rpc = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, $"peer {Name}");
                        rpc.RequestHandler = (request, _) => throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
                        rpc.Start();
                        var answer = await rpc.SendRequestAsync("initialize", new JsonObject
                        {
                            ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                            ["clientInfo"] = new JsonObject { ["name"] = "gorynych-peer", ["version"] = AgentHost.Version },
                            ["_meta"] = new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = machine },
                        }, stopping).WaitAsync(TimeSpan.FromSeconds(90), stopping);
                        var meta = answer?["_meta"];
                        if ((bool?)meta?["gorynych/peer"] != true || !string.Equals((string?)meta?["gorynych/machine"], Name, StringComparison.OrdinalIgnoreCase))
                            throw new IOException($"Peer identity mismatch: expected '{Name}', received '{(string?)meta?["gorynych/machine"] ?? "missing"}'");
                        connectedAt = DateTimeOffset.UtcNow;
                        State(true, null, process.Id);
                        ServiceLog.Info($"peer {Name}: connected");
                        await rpc.Completion.WaitAsync(stopping);
                        throw new IOException("Connection closed");
                    }
                    finally
                    {
                        try { if (!process.HasExited) process.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { ServiceLog.Warn($"peer {Name}: cannot stop child: {e.Message}"); }
                        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
                        try { await stderr.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException) { }
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { State(false, "Service stopped"); return; }
                catch (Exception e) { State(false, e.Message); ServiceLog.Warn($"peer {Name}: {e.Message}"); }
                if (connectedAt is { } at && DateTimeOffset.UtcNow - at >= TimeSpan.FromMinutes(1)) attempt = 0;
                var seconds = Math.Min(60, Math.Pow(2, Math.Min(attempt++, 6)));
                var delay = TimeSpan.FromSeconds(Math.Min(60, seconds * (0.8 + Random.Shared.NextDouble() * 0.4)));
                try { await Task.Delay(delay, stopping); } catch (OperationCanceledException) { return; }
            }
        }

        async Task LogStderrAsync(Process process, CancellationToken ct)
        {
            var next = DateTimeOffset.MinValue;
            var suppressed = 0;
            try
            {
                while (await process.StandardError.ReadLineAsync(ct) is { } line)
                {
                    if (DateTimeOffset.UtcNow < next) { suppressed++; continue; }
                    ServiceLog.Warn($"peer {Name} stderr: {(line.Length > 500 ? line[..500] : line)}" + (suppressed > 0 ? $" ({suppressed} lines suppressed)" : ""));
                    suppressed = 0; next = DateTimeOffset.UtcNow.AddSeconds(5);
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }
}
