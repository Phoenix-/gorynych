using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class NativeCoordinator
{
    const int QueueLimit = 32;

    static JsonRpcException Denied(string reason = "peer_unavailable") => new(JsonRpcException.InvalidParams, reason);
    static bool RequestId(string? value) => Guid.TryParseExact(value, "N", out var id) &&
        id != Guid.Empty && id.ToString("N") == value;

    async Task ListenAsync()
    {
        try
        {
            using var endpoint = PipeListener.KeepUnixEndpoint(pipe);
            while (!stop.IsCancellationRequested)
            {
                await using var port = PipeListener.Create(pipe);
                try { await port.WaitForConnectionAsync(stop.Token); }
                catch (IOException) { continue; }
                await using var rpc = new JsonRpcConnection(port, port, "native peer");
                await ServeToolAsync(rpc);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch { Fail(); }
    }

    // Each MCP tool opens its own short-lived RPC. A client suspended before
    // initialize or between requests must not permanently occupy a listener.
    // Time only the idle pipe, never the opening or a call awaiting insertion.
    static readonly TimeSpan PipeIdle = TimeSpan.FromSeconds(15);

    async Task ServeToolAsync(JsonRpcConnection rpc)
    {
        using var idle = new CancellationTokenSource(PipeIdle, time);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, idle.Token);
        var sync = new Lock();
        int initialized = 0, handling = 0;
        bool done = false;
        rpc.RequestHandler = async (req, ct) =>
        {
            lock (sync)
            {
                if (done || end.IsCancellationRequested) throw Denied();
                if (++handling == 1) idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            try
            {
                if (req.Method == AcpMethods.Agent.Initialize && Interlocked.Exchange(ref initialized, 1) == 0)
                    return new JsonObject
                    {
                        ["protocolVersion"] = AcpMethods.ProtocolVersion, ["agentCapabilities"] = new JsonObject(),
                    };
                if (Volatile.Read(ref initialized) == 0 || req.Params is not JsonObject args) throw Denied();
                return await RequestAsync(req.Method, args, ct);
            }
            finally
            {
                // A write to a client that no longer reads is bounded too.
                lock (sync) if (!done && --handling == 0) idle.CancelAfter(PipeIdle);
            }
        };
        rpc.Start();
        try { await rpc.Completion.WaitAsync(end.Token); }
        catch (OperationCanceledException) when (idle.IsCancellationRequested) { }
        finally { lock (sync) done = true; }
    }

    internal async Task<JsonNode?> RequestAsync(string method, JsonObject args, CancellationToken ct)
    {
        try
        {
            bool list = method == GorynychProtocol.MethodPeers;
            bool reply = method == GorynychProtocol.MethodReplyMessage;
            if (!list && !reply && method != GorynychProtocol.MethodSendMessage) throw Denied();
            string? token = list ? Text(args["token"]) : Text(args["_meta"]?[GorynychProtocol.MetaPeerToken]);
            Opening sender;
            Task<bool>? wait = null;
            lock (gate)
            {
                if (!Available || token is null || !offers.TryGetValue(token, out sender!)) throw Denied();
                // Setup may enumerate tools before the creator gets its answer.
                if (list && (bool?)args["offeredOnly"] == true)
                    return new JsonObject { ["offeredAgents"] = new JsonArray() };
                if (!sender.Current) throw Denied();
                if (list) return List(sender, args);
                if (reply && Head(sender.Key) is { Active: true } incoming && incoming.Id == Text(args["messageId"]))
                    wait = incoming.Inserted.Task;
            }
            if (wait is not null && !await wait.WaitAsync(TimeSpan.FromSeconds(15), ct)) throw Denied("unconfirmed_letter");
            lock (admission) return Accept(sender, args, reply, ct);
        }
        catch (JsonRpcException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException) { throw Denied("unconfirmed_letter"); }
        catch { throw Denied(); }
    }

    JsonObject List(Opening caller, JsonObject args)
    {
        if (args.Any(p => p.Key is not ("token" or "paged" or "query" or "cursor" or "includeArchived")) ||
            args["query"] is not null && Text(args["query"]) is null ||
            args["cursor"] is not null && Text(args["cursor"]) is null) throw Denied("invalid_listing");
        bool include = (bool?)args["includeArchived"] == true;
        var rows = new JsonArray();
        int hidden = 0;
        foreach (var target in published.Values)
        {
            if (target == caller || !Unique(target)) continue;
            bool archived = archive?.IsArchived(target.Key.Agent, target.Key.Root) == true;
            if (archived && !include) { hidden++; continue; }
            var item = new JsonObject
            {
                ["session_id"] = target.Key.Root, ["agent"] = target.Key.Agent,
                ["status"] = holds.HeldBy(target.Key) switch
                {
                    "user" => "held (stopped by the user)", "parent" => "held (stopped by its parent)", _ => "open",
                },
                ["title"] = target.Title, ["cwd"] = target.Cwd,
                ["updated_at"] = target.Updated.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (include) item["archived"] = archived;
            rows.Add((JsonNode)item);
        }
        return PeerListing.Page(new JsonObject
        {
            ["caller"] = caller.Key.Root, ["sessions"] = rows, ["hiddenArchived"] = hidden,
        }, Text(args["query"]), Text(args["cursor"]), include);
    }

    // Native tools address a root by its raw session ID. Never pick an
    // adapter by iteration order when that ID has two possible owners.
    bool Unique(Opening opening) => !published.Values.Any(other => other != opening && other.Key.Root == opening.Key.Root);

    JsonObject Accept(Opening sender, JsonObject args, bool reply, CancellationToken ct)
    {
        string address = reply ? "messageId" : "sessionId";
        if (args.Any(p => p.Key != address && p.Key is not ("_meta" or "text" or "delivery" or "machine")) ||
            args["_meta"] is not JsonObject { Count: 2 } meta ||
            Text(meta[GorynychProtocol.MetaMessageRequestId]) is not { } id || !RequestId(id) ||
            Text(args["text"]) is not { Length: > 0 and <= MailboxStore.MaxTextLength } text || string.IsNullOrWhiteSpace(text) ||
            args.ContainsKey("machine") && (reply || !string.Equals(Text(args["machine"]), Environment.MachineName,
                StringComparison.OrdinalIgnoreCase)) || Text(args[address]) is not { Length: > 0 } destination)
            throw Denied("invalid_letter");
        var delivery = Conductor.MailboxDelivery(args["delivery"]);
        var link = reply ? destination : null;
        var existing = mailbox.Find(id);
        var original = reply ? mailbox.Find(destination) : null;
        Opening target;
        long turn;
        string? held;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!sender.Current || !Unique(sender)) throw Denied();
            if (existing is not null)
            {
                if (Text(existing["sender"]) != sender.Address || Text(existing["recipient"]) is not { } recipient ||
                    Text(existing["text"]) != text || Text(existing["replyTo"]) != link ||
                    !reply && Address(recipient).Root != destination ||
                    delivery is not null && Text(existing["delivery"]) != delivery)
                    throw Denied("request_conflict");
                if (existing["error"] is not null) throw Denied("delivery_failed");
                return Receipt(id, Text(existing["delivery"])!, (bool?)existing["delivered"] == true ? null :
                    holds.HeldBy(Address(recipient)));
            }
            if (sender.Requests.Contains(id)) throw Denied("request_expired");
            if (reply)
            {
                if (original is null || Text(original["recipient"]) != sender.Address ||
                    Text(original["sender"]) is not { } source || (bool?)original["delivered"] != true ||
                    original["error"] is not null || original["handoffUncertain"] is not null ||
                    Text(original["acpSubmission"]?["messageId"]) is not { Length: > 0 } ||
                    !published.TryGetValue(Address(source), out target!) || target.Address != source)
                    throw Denied("unconfirmed_letter");
            }
            else target = published.Values.FirstOrDefault(o => o.Key.Root == destination) ?? throw Denied();
            if (target == sender || !Unique(target)) throw Denied();
            var head = Head(target.Key);
            if (head is not null && (head.Uncertain || head.Recipient != target.Address ||
                queues[target.Key].Count >= QueueLimit)) throw Denied("recipient_unavailable");
            held = holds.HeldBy(target.Key);
            // Select a default before acceptance. An explicit Steer must never
            // become a new turn or be claimed on a route without insertion IDs.
            delivery ??= reply && target.SupportsSteer && target.Running && head is null ? "steer" : "queue";
            if (delivery == "steer" && !target.SupportsSteer) throw Denied("steer_not_supported");
            if (delivery == "steer" && (!target.Running || head is not null)) throw Denied("no_current_turn");
            turn = target.Revision;
            if (sender.Requests.Count >= 8192) throw Denied("reopen_sender");
            sender.Requests.Add(id);
            accepting++;
        }

        // Serialize admission, but do not hold the observation lock across
        // COMMIT. A concurrent cancellation, receipt, or unload takes effect
        // immediately, before the next dispatch.
        try
        {
            var row = mailbox.Accept(id, sender.Address, target.Address, text, link, delivery: delivery);
            var letter = new Letter(row, target.Generation, turn);
            lock (gate)
            {
                if (!queues.TryGetValue(target.Key, out var queue)) queues.Add(target.Key, queue = new());
                queue.Enqueue(letter);
                if (published.TryGetValue(target.Key, out var current)) Wake(current);
                else if (letter.Steer && Available) StartWorker(letter, () => RetireSteer(target, letter));
            }
            return Receipt(id, delivery, held);
        }
        catch
        {
            Fail();
            throw Denied("acceptance_unknown");
        }
        finally { lock (gate) accepting--; }
    }

    static JsonObject Receipt(string id, string delivery, string? held)
    {
        var row = new JsonObject
        {
            ["status"] = held is null ? "accepted" : "held", ["messageId"] = id, ["delivery"] = delivery,
        };
        if (held is not null) row["heldBy"] = held;
        return row;
    }
}
