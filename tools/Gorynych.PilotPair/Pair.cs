using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Microsoft.Win32.SafeHandles;

namespace Gorynych.PilotPair;

// A single generation of two local peer connections. A lost opening
// revokes both grants. Reconnecting always requires new pins and a review
// of the previous mailbox by the operator.
internal sealed partial class Pair : IAsyncDisposable
{
    readonly PairOptions options;
    readonly MailboxStore mailbox;
    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    readonly string inbox = "gyn207-tools-" + Guid.NewGuid().ToString("N");
    readonly Peer[] peers;
    readonly Task[] listeners;
    readonly Task[] senders;
    string state = "prepared";
    string? failure;

    internal Pair(PairOptions options, MailboxStore mailbox)
    {
        this.options = options;
        this.mailbox = mailbox;
        peers = [new(this, options.First), new(this, options.Second)];
        listeners = [ListenAsync(), ListenAsync()];
        senders = [DispatchAsync(peers[0]), DispatchAsync(peers[1])];
    }

    bool Connected => peers.All(p => p.Connected);
    bool Ready => state == "ready" && Connected && !stop.IsCancellationRequested;

    internal JsonObject Status(string? error = null, bool prepared = false)
    {
        lock (gate)
        {
            if (state is "bound" or "ready" && !Connected) Fail("connection_lost");
            var letters = peers.SelectMany(p => p.Queue).ToArray();
            int pending = letters.Count(l => !l.Claimed);
            int abandoned = stop.IsCancellationRequested ? letters.Length - pending : 0;
            var result = new JsonObject
            {
                ["ok"] = error is null && state != "faulted", ["state"] = state,
                ["error"] = error ?? failure,
                ["attached"] = peers.Count(p => p.Connected),
                ["pending"] = pending, ["uncertain"] = abandoned + acceptanceUnknown,
                ["inFlight"] = letters.Length - pending - abandoned,
                ["delivered"] = delivered,
                ["roots"] = new JsonArray(peers.Select(p => p.Describe()).ToArray()),
            };
            if (prepared && state == "prepared") result["pins"] = new JsonArray(peers[0].Pin, peers[1].Pin);
            return result;
        }
    }

    internal async Task<string?> AttachAsync(int pid)
    {
        lock (gate)
        {
            if (state != "prepared") return "already_used";
            state = "attaching";
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            var ct = timeout.Token;
            using var process = Process.GetProcessById(pid);
            var path = process.MainModule?.FileName;
            if (path is null || !string.Equals(path, options.Service,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new PairError("wrong_service");
            foreach (var peer in peers)
                await peer.ConnectAsync(pid, ct);

            // Validate both addresses and workspaces before sending either
            // declaration. An empty filtered page can have a successor.
            await CheckCatalogAsync(peers[0].Rpc!, ct);
            foreach (var peer in peers)
                await peer.BindAsync(path, ct);

            lock (gate)
            {
                if (state != "attaching" || !Connected || process.HasExited ||
                    !peers.All(p => p.Quiet)) throw new PairError("pair_not_quiet");
                state = "bound";
                return null;
            }
        }
        catch (Exception ex)
        {
            Fail(ex switch
            {
                PairError e => e.Code, OperationCanceledException => "attach_interrupted",
                ArgumentException => "wrong_service", JsonRpcException => "opening_refused",
                _ => "attach_failed",
            });
            return failure;
        }
    }

    internal void InterruptOpening()
    {
        lock (gate) if (state == "attaching") Fail("attach_interrupted");
    }

    internal string? Enable()
    {
        lock (gate)
        {
            if (state != "bound" || !Connected) return "not_bound";
            if (!peers.All(p => p.Quiet)) return "pair_not_quiet";
            state = "ready";
            return null;
        }
    }

    async Task CheckCatalogAsync(JsonRpcConnection rpc, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var query = new JsonObject();
            if (cursor is not null) query["cursor"] = cursor;
            var result = await rpc.SendRequestAsync("session/list", query, ct);
            if (result?["sessions"] is not JsonArray page) throw new PairError("invalid_catalog");
            foreach (var entry in page)
            {
                var root = Text(entry?["sessionId"]);
                var peer = peers.SingleOrDefault(p => p.Id == root);
                if (peer is null || !seen.Add(peer.Id) || entry is not JsonObject row ||
                    Text(row["cwd"]) is not { } cwd || !Path.IsPathFullyQualified(cwd) ||
                    !NativeDiscovery.SameWorkspace(FolderPath.Normalize(cwd), peer.Endpoint.Cwd) ||
                    Text(row["_meta"]?[GorynychProtocol.MetaAgent]) != Target.Agent ||
                    row["_meta"]?[GorynychProtocol.MetaParentSessionId] is not null || Restricted(row))
                    throw new PairError("catalog_mismatch");
                peer.Title = Text(row["title"]);
            }
            cursor = result["nextCursor"] is null ? null : Text(result["nextCursor"]) ?? throw new PairError("invalid_cursor");
            if (cursor is not null && !cursors.Add(cursor)) throw new PairError("repeated_cursor");
        } while (cursor is not null);
        if (seen.Count != 2) throw new PairError("missing_root");
    }

    internal void Fail(string reason)
    {
        lock (gate)
        {
            if (state is "stopped" or "faulted") return;
            failure = reason;
            state = "faulted";
            _ = stop.CancelAsync();
        }
    }

    internal async Task CloseAsync()
    {
        lock (gate)
        {
            if (state == "stopped") return;
            state = "stopped";
        }
        await stop.CancelAsync();
        await Task.WhenAll(peers.Select(p => p.Lifetime));
        await Task.WhenAll(listeners);
        await Task.WhenAll(senders);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        stop.Dispose();
    }

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool Restricted(JsonObject row) => row["_meta"] is { } meta &&
        (meta is not JsonObject obj || obj.ContainsKey(GorynychProtocol.MetaInteractivity) &&
            Text(obj[GorynychProtocol.MetaInteractivity]) != GorynychProtocol.InteractivityFull);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    sealed partial class Peer(Pair pair, Target target)
    {
        internal readonly Target Endpoint = target;
        internal string Id => Endpoint.Root;
        internal string? Title;
        internal readonly string Token = Guid.NewGuid().ToString("N");
        readonly string name = "pair_" + Guid.NewGuid().ToString("N")[..10];
        internal string Pin => NativePeerApprovals.Fingerprint(Target.Agent, Id, name, pair.inbox, Token);
        internal JsonRpcConnection? Rpc { get; private set; }
        internal Task Lifetime { get; private set; } = Task.CompletedTask;
        internal bool Connected => bound && Rpc is { IsClosed: false } && !pair.stop.IsCancellationRequested;

        internal async Task ConnectAsync(int pid, CancellationToken ct)
        {
            var pipe = await ServicePipe.ConnectAsync(pair.options.Pipe, TimeSpan.FromSeconds(10), ct)
                ?? throw new PairError("service_unavailable");
            if (OperatingSystem.IsWindows() && (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual) || actual != pid))
            {
                await pipe.DisposeAsync();
                throw new PairError("pipe_pid_mismatch");
            }
            Rpc = new JsonRpcConnection(pipe, pipe, "pilot pair reader") { NotificationHandler = Observe };
            Rpc.Start();
            Lifetime = MonitorAsync(Rpc);
            var init = await Rpc.SendRequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 2,
                ["info"] = new JsonObject { ["name"] = "pilot-pair", ["version"] = "1" },
                ["capabilities"] = new JsonObject
                {
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteeringMessageId] = true },
                },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = Target.Agent, [GorynychProtocol.MetaRequests] = false },
            }, ct);
            if ((int?)init?["protocolVersion"] != 2 ||
                init?["_meta"]?[GorynychProtocol.MetaAgents] is not JsonArray { Count: 1 } agents ||
                Text(agents[0]?["name"]) != Target.Agent || init["_meta"]?[GorynychProtocol.MetaArchive] is not null ||
                (bool?)init["_meta"]?[GorynychProtocol.MetaSteeringMessageId] != true ||
                init["capabilities"]?["_meta"]?[GorynychProtocol.CapPromptReceipt] is not null)
                throw new PairError("wrong_profile");
            var status = await Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            if ((int?)status?["processId"] != pid) throw new PairError("wrong_service");
        }

        async Task MonitorAsync(JsonRpcConnection rpc)
        {
            try
            {
                await rpc.Completion.WaitAsync(pair.stop.Token);
                pair.Fail("connection_lost");
            }
            catch (OperationCanceledException) when (pair.stop.IsCancellationRequested) { }
            finally { await rpc.DisposeAsync(); }
        }

        internal async Task BindAsync(string service, CancellationToken ct)
        {
            var request = new JsonObject
            {
                ["sessionId"] = Id, ["replayFrom"] = new JsonObject { ["type"] = "start" },
                ["mcpServers"] = new JsonArray(new JsonObject
                {
                    ["type"] = "stdio", ["name"] = name, ["command"] = service,
                    ["args"] = new JsonArray("peers", "--pipe", pair.inbox, "--token", Token), ["env"] = new JsonArray(),
                }),
            };
            await await Rpc!.StartRequestWithResultObserverAsync("session/resume", request, answer =>
            {
                lock (pair.gate)
                    bound = answer is JsonObject result && Text(result["sessionId"]) == Id &&
                        !Restricted(result) && (bool?)result["_meta"]?[GorynychProtocol.MetaSessionSteering] == true &&
                        complete && markers.SetEquals(children) && Quiet;
            }, ct);
            lock (pair.gate) if (!Connected) throw new PairError("unconfirmed_opening");
        }
    }
}
