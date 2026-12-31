using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.PilotPair;

internal sealed partial class Pair
{
    // One claim per letter. Keep IDs for the whole grant even after the
    // mailbox has evicted a delivered item. No request can become new again.
    sealed record Letter(string Id, long Sequence, bool Steer, long Turn)
    {
        internal bool Claimed;
        internal readonly TaskCompletionSource<bool> Inserted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly HashSet<string> accepted = new(StringComparer.Ordinal);
    int delivered, acceptanceUnknown;

    static JsonRpcException Denied(string code = "pilot_denied") =>
        new(JsonRpcException.InvalidParams, code);

    // Stock peers opens one short-lived local ACP connection per tool call.
    // The pair of listeners permits a simultaneous call in either direction.
    async Task ListenAsync()
    {
        try
        {
            using var endpoint = PipeListener.KeepUnixEndpoint(inbox);
            while (!stop.IsCancellationRequested)
            {
                await using var port = PipeListener.Create(inbox);
                await port.WaitForConnectionAsync(stop.Token);
                await using var rpc = new JsonRpcConnection(port, port, "pair mailbox");
                int initialized = 0;
                rpc.RequestHandler = (req, ct) =>
                {
                    if (req.Method == AcpMethods.Agent.Initialize && Interlocked.Exchange(ref initialized, 1) == 0)
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["protocolVersion"] = AcpMethods.ProtocolVersion, ["agentCapabilities"] = new JsonObject(),
                        });
                    if (Volatile.Read(ref initialized) == 0 || req.Params is not JsonObject args) throw Denied();
                    return RequestAsync(req.Method, args, ct);
                };
                rpc.Start();
                await rpc.Completion.WaitAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch { Fail("tool_listener_failed"); }
    }

    async Task<JsonNode?> RequestAsync(string method, JsonObject args, CancellationToken ct)
    {
        try
        {
            bool list = method == GorynychProtocol.MethodPeers;
            bool reply = method == GorynychProtocol.MethodReplyMessage;
            if (!list && !reply && method != GorynychProtocol.MethodSendMessage) throw Denied();
            string? token = list ? Text(args["token"]) : Text(args["_meta"]?[GorynychProtocol.MetaPeerToken]);
            var sender = peers.SingleOrDefault(p => p.Token == token) ?? throw Denied();
            var recipient = peers.Single(p => p != sender);
            Task<bool>? wait = null;
            lock (gate)
            {
                // Tool enumeration during adapter setup conveys no authority.
                if (list && (bool?)args["offeredOnly"] == true)
                    return new JsonObject { ["offeredAgents"] = new JsonArray() };
                if (!Ready) throw Denied("pair_not_ready");
                if (list) return ListPeer(sender, recipient, args);
                if (reply && Text(args["messageId"]) is { } original && sender.Queue.TryPeek(out var incoming) &&
                    incoming.Id == original && incoming.Claimed)
                    wait = incoming.Inserted.Task;
            }
            // The recipient may be fast enough to call reply_message before
            // this independent observer has received both the ID and echo.
            if (wait is not null && !await wait.WaitAsync(TimeSpan.FromSeconds(15), ct)) throw Denied("unconfirmed_letter");
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!Ready) throw Denied("pair_not_ready");
                return Accept(sender, recipient, args, reply);
            }
        }
        catch (JsonRpcException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException) { throw Denied("unconfirmed_letter"); }
        catch { throw Denied(); }
    }

    static JsonObject ListPeer(Peer caller, Peer other, JsonObject args)
    {
        if (args.Any(k => k.Key is not ("token" or "paged" or "query" or "includeArchived")) ||
            args["query"] is not null && Text(args["query"]) is null) throw Denied();
        string query = Text(args["query"]) ?? "";
        var rows = new JsonArray();
        if (other.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            other.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            rows.Add(new JsonObject
            {
                ["session_id"] = other.Id, ["agent"] = Target.Agent,
                ["status"] = other.Held ? "held (stopped by the user)" : "open",
                ["title"] = other.Title, ["cwd"] = other.Endpoint.Cwd,
            });
        return new JsonObject { ["caller"] = caller.Id, ["sessions"] = rows, ["paged"] = true, ["filtered"] = query.Length > 0 };
    }

    JsonObject Accept(Peer sender, Peer recipient, JsonObject args, bool reply)
    {
        string address = reply ? "messageId" : "sessionId";
        if (args.Any(k => k.Key != address && k.Key is not ("_meta" or "text" or "delivery" or "machine")) ||
            args["_meta"] is not JsonObject meta || meta.Count != 2 ||
            Text(meta[GorynychProtocol.MetaMessageRequestId]) is not { } id ||
            !Guid.TryParseExact(id, "N", out var requestId) || requestId == Guid.Empty || requestId.ToString("N") != id ||
            Text(args["text"]) is not { Length: > 0 and <= MailboxStore.MaxTextLength } text || string.IsNullOrWhiteSpace(text) ||
            args.ContainsKey("machine") && (reply || !string.Equals(Text(args["machine"]), Environment.MachineName,
                StringComparison.OrdinalIgnoreCase)) ||
            Text(args[address]) is not { Length: > 0 } destination ||
            !reply && destination != recipient.Id) throw Denied("invalid_letter");
        var from = sender.Endpoint.Address;
        var to = recipient.Endpoint.Address;
        string? link = reply ? destination : null;
        var delivery = Conductor.MailboxDelivery(args["delivery"]);
        if (accepted.Contains(id))
        {
            var existing = mailbox.Find(id);
            if (existing is null || Text(existing["sender"]) != from || Text(existing["recipient"]) != to ||
                Text(existing["text"]) != text || Text(existing["replyTo"]) != link ||
                delivery is not null && Text(existing["delivery"]) != delivery) throw Denied("request_conflict");
            return Receipt(id, Text(existing["delivery"])!);
        }
        if (link is not null && (mailbox.Find(link) is not { } prior || Text(prior["sender"]) != to ||
            Text(prior["recipient"]) != from || (bool?)prior["delivered"] != true))
            throw Denied("unconfirmed_letter");

        // Explicit Steer is never converted into a new turn. A reply
        // without a delivery preference joins running work when possible.
        delivery ??= reply && recipient.Running && recipient.Queue.Count == 0 ? "steer" : "queue";
        if (recipient.Held) throw Denied("recipient_stopped");
        bool steer = delivery == "steer";
        if (steer && (!recipient.Running || recipient.Queue.Count != 0)) throw Denied("no_current_turn");
        if (!recipient.AcceptsQueue || recipient.Queue.Count >= 32 || accepted.Count >= 4096)
            throw Denied("recipient_unavailable");
        JsonObject row;
        try { row = mailbox.Accept(id, from, to, text, link, delivery: delivery); }
        catch
        {
            // A failed return from SQLite cannot prove a rollback.
            // Keep the unresolved acceptance visible even without a row.
            acceptanceUnknown++;
            Fail("mailbox_error");
            throw Denied("acceptance_unknown");
        }
        var letter = new Letter(id, (long)row["sequence"]!, steer, recipient.Revision);
        accepted.Add(id);
        recipient.Queue.Enqueue(letter);
        recipient.Changed.Writer.TryWrite(true);
        return Receipt(id, delivery);
    }

    static JsonObject Receipt(string id, string delivery) => new()
    {
        ["status"] = "accepted", ["messageId"] = id, ["delivery"] = delivery,
    };
}
