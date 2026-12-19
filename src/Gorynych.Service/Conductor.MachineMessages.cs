using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal JsonRpcConnection? MachineConnection(string name) => machinePeers.Connection(name);

    async Task PumpMachineHoldNoticesAsync(string recipient)
    {
        try
        {
            while (!cleanupStop.IsCancellationRequested && !Draining)
            {
                var item = mailbox.Read(recipient, 0, 1, pendingOnly: true).FirstOrDefault();
                if (item is null) break;
                if (item["holdMachine"] is not JsonObject route || (string?)route["machine"] is not { } machine ||
                    (string?)route["sessionId"] is not { } remoteSession || (string?)item["holdSession"] is not { } source ||
                    (string?)item["holdOriginal"] is not { } original || (string?)item["id"] is not { } id)
                    throw new InvalidDataException("Invalid machine hold notice");
                var rpc = machinePeers?.Connection(machine);
                if (rpc is null) { await Task.Delay(TimeSpan.FromSeconds(5), cleanupStop.Token); continue; }
                var origin = new JsonObject { ["sessionId"] = source, ["agent"] = "service",
                    ["title"] = null, ["machine"] = MachineName, ["fullAccess"] = false };
                var args = new JsonObject { ["sessionId"] = remoteSession, ["text"] = (string?)item["text"], ["from"] = origin,
                    ["inReplyTo"] = original, ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = id,
                        ["gorynych/originMessageId"] = id, ["gorynych/holdNotice"] = true } };
                try
                {
                    await SendMachineWireAsync(machine, rpc, args, cleanupStop.Token);
                    mailbox.MarkDelivered(id, recipient);
                }
                catch (JsonRpcException e) when (e.Code is JsonRpcException.InvalidParams or JsonRpcException.ResourceNotFound)
                {
                    mailbox.MarkFailed(id, recipient, e.Message);
                    ServiceLog.Warn($"peer {machine}: hold notice refused: {e.Message}");
                }
                catch (Exception e) when (e is IOException or JsonRpcException or InvalidOperationException or UnauthorizedAccessException)
                {
                    ServiceLog.Warn($"peer {machine}: hold notice waits: {e.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5), cleanupStop.Token);
                }
            }
        }
        catch (OperationCanceledException) when (cleanupStop.IsCancellationRequested) { }
        catch (Exception e)
        {
            ServiceLog.Warn($"machine hold notice {recipient}: {e.Message}");
            try { await Task.Delay(TimeSpan.FromSeconds(5), cleanupStop.Token); } catch (OperationCanceledException) { }
        }
        finally
        {
            lock (mailboxGate)
            {
                mailboxWorkers.Remove(recipient);
                if (!cleanupStop.IsCancellationRequested && !Draining && mailbox.Read(recipient, 0, 1, pendingOnly: true).Count > 0)
                    QueueMailbox(recipient);
            }
        }
    }

    internal async Task<JsonNode?> SendMachineReplyAsync(string sender, string originalId, string text, string requestId, CancellationToken ct)
    {
        var original = mailbox.Find(originalId);
        if (original?["machineOrigin"] is not JsonObject route || (string?)original["recipient"] != sender) return null;
        if (!Guid.TryParseExact(requestId, "N", out _) || requestId != requestId.ToLowerInvariant())
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid remote message request ID");
        var machine = (string)route["machine"]!;
        var target = (string)route["sessionId"]!;
        var rpc = MachineConnection(machine);
        if (rpc is null)
        {
            ServiceLog.Warn($"peer {machine}: reply to {originalId} was not sent because the link is down");
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Machine \"{machine}\" has been unreachable since {(string?)machinePeers.Directory(machine)?["since"] ?? "unknown"}. The message was not sent. The user can relay it by hand.");
        }
        var source = store.Get(sender) ?? throw new JsonRpcException(JsonRpcException.ResourceNotFound, "Sending session no longer exists");
        var title = source.Title is null ? null : new string(source.Title.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        var origin = new JsonObject { ["sessionId"] = sender, ["agent"] = source.Agent, ["title"] = title, ["machine"] = MachineName, ["fullAccess"] = InFullAccess(sender) };
        try { origin = mailbox.ReserveMachineOutbound(requestId, machine, sender, target, text, origin, originalId)["origin"]!.DeepClone().AsObject(); }
        catch (InvalidOperationException e) { throw MailboxInputError(e); }
        var args = new JsonObject { ["sessionId"] = target, ["text"] = text, ["from"] = origin, ["inReplyTo"] = originalId,
            ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = requestId, ["gorynych/originMessageId"] = requestId } };
        var accepted = await SendMachineWireAsync(machine, rpc, args, ct);
        try { mailbox.RecordMachineReplyAcceptance(originalId, sender, (string)accepted["messageId"]!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new JsonRpcException(JsonRpcException.InternalError, $"The reply was accepted by machine \"{machine}\", but its local confirmation could not be saved. Do not send it again; check with the recipient.");
        }
        accepted["delivery"] = "queue";
        accepted["queueReason"] = (string?)accepted["status"] == "held" ? "hold" : "forced";
        if ((string?)accepted["status"] == "held") accepted["session_id"] = target;
        return accepted;
    }

    async Task SendMachineTurnResultAsync(PeerTurnIdentity turn, JsonObject route, string text, CancellationToken ct)
    {
        void Log(string text) { ServiceLog.Warn(text); options.MachineResultLogForTests?.Invoke(text); }
        var machine = (string)route["machine"]!;
        var target = (string)route["sessionId"]!;
        var rpc = MachineConnection(machine);
        if (rpc is null) { Log($"peer {machine}: turn result for {turn.MessageId} dropped because the link is down"); return; }
        var source = store.Get(turn.Recipient);
        if (source is null) { Log($"peer {machine}: turn result for {turn.MessageId} dropped because the session is gone"); return; }
        var title = source.Title is null ? null : new string(source.Title.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        var key = Guid.NewGuid().ToString("N");
        try
        {
            var origin = new JsonObject { ["sessionId"] = turn.Recipient, ["agent"] = source.Agent, ["title"] = title, ["machine"] = MachineName, ["fullAccess"] = InFullAccess(turn.Recipient) };
            origin = mailbox.ReserveMachineOutbound(key, machine, turn.Recipient, target, text, origin, turn.MessageId)["origin"]!.DeepClone().AsObject();
            var args = new JsonObject { ["sessionId"] = target, ["text"] = text, ["inReplyTo"] = turn.MessageId, ["from"] = origin,
                ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = key, ["gorynych/originMessageId"] = key, ["gorynych/turnResult"] = true } };
            var accepted = await SendMachineWireAsync(machine, rpc, args, ct);
            mailbox.AssociateMachineOutbound(key, (string)accepted["messageId"]!);
        }
        catch (Exception e) when (e is IOException or JsonRpcException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
        { Log($"peer {machine}: turn result for {turn.MessageId} dropped: {e.Message}"); }
    }
    internal async Task<JsonNode?> SendMachineMessageAsync(string sender, string target, string text, string requestId, string? selectedMachine, CancellationToken ct)
    {
        var local = store.Get(target) is { Deleted: false };
        var remotes = machinePeers.Locations(target);
        var locations = remotes.Concat(local ? [MachineName] : Array.Empty<string>()).ToArray();
        if (selectedMachine is null)
        {
            if (locations.Length > 1)
                throw new JsonRpcException(JsonRpcException.InvalidParams, $"session_id {target} exists on multiple machines: {string.Join(", ", locations)}. Pass machine to select one.");
            if (locations.Length == 0 || (local && locations.Length == 1)) return null;
            selectedMachine = locations[0];
        }
        else if (string.Equals(selectedMachine, MachineName, StringComparison.OrdinalIgnoreCase))
            return null;

        var directory = machinePeers.Directory(selectedMachine);
        if (directory is null)
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"No reachable session_id {target} on machine \"{selectedMachine}\". Check list_agents.");
        var canonical = (string)directory["machine"]!;
        var rpc = machinePeers.Connection(canonical);
        if (rpc is null)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Machine \"{canonical}\" has been unreachable since {(string?)directory["since"] ?? "unknown"}. The message was not sent. The user can relay it by hand.");
        if (!remotes.Contains(selectedMachine, StringComparer.OrdinalIgnoreCase))
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"No reachable session_id {target} on machine \"{canonical}\". Check list_agents.");
        if (!Guid.TryParseExact(requestId, "N", out _) || requestId != requestId.ToLowerInvariant())
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid remote message request ID");
        var source = store.Get(sender) ?? throw new JsonRpcException(JsonRpcException.ResourceNotFound, "Sending session no longer exists");
        var safeTitle = source.Title is null ? null : new string(source.Title.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        var origin = new JsonObject { ["sessionId"] = sender, ["agent"] = source.Agent, ["title"] = safeTitle, ["machine"] = MachineName, ["fullAccess"] = InFullAccess(sender) };
        try { origin = mailbox.ReserveMachineOutbound(requestId, canonical, sender, target, text, origin)["origin"]!.DeepClone().AsObject(); }
        catch (InvalidOperationException e) { throw MailboxInputError(e); }
        var args = new JsonObject { ["sessionId"] = target, ["text"] = text, ["from"] = origin,
            ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = requestId, ["gorynych/originMessageId"] = requestId } };
        var receipt = await SendMachineWireAsync(canonical, rpc, args, ct);
        try { mailbox.AssociateMachineOutbound(requestId, (string)receipt["messageId"]!); }
        catch (InvalidOperationException e) { throw MailboxInputError(e); }
        receipt["machine"] = canonical; receipt["delivery"] = "queue";
        receipt["queueReason"] = (string?)receipt["status"] == "held" ? "hold" : "forced";
        if ((string?)receipt["status"] == "held") receipt["session_id"] = target;
        return receipt;
    }

    async Task<JsonObject> SendMachineWireAsync(string machine, JsonRpcConnection first, JsonObject args, CancellationToken ct)
    {
        var rpc = first;
        var deadline = long.MaxValue;
        while (true)
        {
            try
            {
                var remaining = deadline == long.MaxValue ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(Math.Max(1, deadline - Environment.TickCount64));
                var method = (bool?)args["_meta"]?["gorynych/holdNotice"] == true ? "_gorynych/peer/hold_notice" : "_gorynych/peer/send";
                var response = await rpc.SendRequestAsync(method, args.DeepClone(), ct).WaitAsync(remaining, ct);
                if (response?["messageId"] is not JsonValue id || !id.TryGetValue<string>(out var messageId) ||
                    !Guid.TryParseExact(messageId, "N", out _) || messageId != messageId.ToLowerInvariant())
                    throw new IOException("Invalid peer acceptance");
                var heldBy = (string?)response?["heldBy"];
                var held = (string?)response?["status"] == "held" && heldBy is "user" or "parent";
                if (!held && response?["status"] is not null && (string?)response["status"] != "accepted")
                    throw new IOException("Invalid peer acceptance status");
                var receipt = new JsonObject { ["messageId"] = messageId, ["status"] = held ? "held" : "accepted" };
                if (held) receipt["heldBy"] = heldBy;
                return receipt;
            }
            catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (deadline == long.MaxValue) deadline = Environment.TickCount64 + (long)options.MachineRetryWindow.TotalMilliseconds;
                while (Environment.TickCount64 < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    var next = machinePeers.Connection(machine);
                    if (next is not null && !ReferenceEquals(next, rpc)) { rpc = next; break; }
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(100, Math.Max(1, deadline - Environment.TickCount64))), ct);
                }
                if (ReferenceEquals(rpc, first) && machinePeers.Connection(machine) == rpc || Environment.TickCount64 >= deadline)
                    throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Delivery to machine \"{machine}\" is unknown: the message may have been accepted. Check with the recipient before sending again; the user can relay it by hand.");
            }
        }
    }

    internal async Task<JsonNode?> ReceiveMachineMessageAsync(string peer, JsonRpcRequest request, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        var target = RequiredMailboxText(request.Params, "sessionId");
        JsonObject Receipt(string id)
        {
            var item = mailbox.Find(id);
            var heldBy = item is not null && (bool?)item["delivered"] != true ? store.Get(target)?.Hold?.Owner : null;
            return new JsonObject { ["messageId"] = id, ["status"] = heldBy is "user" or "parent" ? "held" : "accepted", ["heldBy"] = heldBy };
        }
        var text = RequiredMailboxText(request.Params, "text");
        var key = RequiredMailboxText(request.Params?["_meta"], "gorynych/idempotencyKey");
        var from = request.Params?["from"] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "from is required");
        var fromSession = RequiredMailboxText(from, "sessionId");
        var agent = RequiredMailboxText(from, "agent");
        var fromMachine = RequiredMailboxText(from, "machine");
        if (!string.Equals(peer, fromMachine, StringComparison.OrdinalIgnoreCase)) throw new JsonRpcException(JsonRpcException.InvalidParams, "Sender machine does not match the peer connection");
        if (from["fullAccess"] is not null && (from["fullAccess"] is not JsonValue access || !access.TryGetValue<bool>(out _)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid sender permission attestation");
        var senderFullAccess = (bool?)from["fullAccess"] == true;
        var inReplyTo = (string?)request.Params?["inReplyTo"];
        var automatic = (bool?)request.Params?["_meta"]?["gorynych/turnResult"] == true;
        var holdNotice = request.Method == "_gorynych/peer/hold_notice";
        var proposedId = (string?)request.Params?["_meta"]?["gorynych/originMessageId"];
        if (automatic && inReplyTo is null || proposedId is not null && (proposedId != key || !Guid.TryParseExact(proposedId, "N", out _)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid reply correlation or proposed message ID");
        var title = (string?)from["title"];
        if (fromSession.Length > 512 || agent.Length > 128 || title?.Length > 512 || fromSession.Any(char.IsControl) || agent.Any(char.IsControl) || (title?.Any(char.IsControl) ?? false))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid sender identity");
        var origin = new JsonObject { ["sessionId"] = fromSession, ["agent"] = agent, ["title"] = title, ["machine"] = peer, ["fullAccess"] = senderFullAccess };
        if (holdNotice && (automatic || inReplyTo is null ||
            text != $"Your waiting messages to session_id {fromSession} are held because the user stopped that session. They will be delivered when the user prompts it again; do not resend." &&
            text != $"Your waiting messages to session_id {fromSession} are held because its parent stopped that session. They will be delivered when the parent or the user resumes it; do not resend."))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid hold notice correlation");
        try
        {
            lock (holdAdmissionGate)
            {
            if (mailbox.FindMachineReceipt(peer, key, target, text, origin, inReplyTo, automatic, proposedId, holdNotice) is { } existing)
            {
                QueueMailbox(target);
                return Receipt(existing);
            }
            }
        }
        catch (InvalidOperationException e) { throw MailboxInputError(e); }

        if (holdNotice && !mailbox.IsMachineReplyRoute(peer, inReplyTo, target, fromSession))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid hold notice correlation");

        void CheckTarget()
        {
            var current = store.Get(target);
            if (holdNotice && current is { Deleted: false, Archived: true })
                throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"session_id {target} on machine \"{MachineName}\" is archived; the hold notice was not delivered.");
            if (current is not { Deleted: false, Archived: false })
                throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"session_id {target} on machine \"{MachineName}\" is archived or no longer exists. Check list_agents.");
            if (current.PendingSpawn) throw PendingSpawnError(target);
        }
        CheckTarget();
        if (BeforeMachineMessageUseForTests is { } beforeUse) await beforeUse();
        using var use = await UseAsync(target, ct);
        await EnsureLiveAsync(use.Record, ct);
        if (use.Feed.ReadOnly is { } readOnly) throw new JsonRpcException(JsonRpcException.InvalidRequest, readOnly.Reason);
        await archiveGate.WaitAsync(ct);
        try
        {
            JsonObject receipt;
            lock (holdAdmissionGate)
            {
            CheckTarget();
            if (InFullAccess(target) && !senderFullAccess && !holdNotice)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"session_id {target} on machine \"{MachineName}\" runs in full access and the sending session does not. Cross-machine approval is unavailable; the user can relay the message by hand.");
            Promote(use.Record);
            string messageId;
            try { messageId = mailbox.AcceptMachine(peer, key, target, text, origin, inReplyTo, automatic, proposedId, holdNotice); }
            catch (InvalidOperationException e) when (e.Message == "Machine peer deduplication store is full")
            { throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Machine \"{MachineName}\" cannot accept the message because its peer deduplication store is full. The message was not accepted. Try again later or ask the user to relay it by hand."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Save may have published and reconciled despite reporting an error. Wake any
                // recovered pending entry, even before the sender has a chance to retry.
                try
                {
                    if (mailbox.FindMachineReceipt(peer, key, target, text, origin, inReplyTo, automatic, proposedId, holdNotice) is { } recovered)
                    {
                        QueueMailbox(target);
                        return Receipt(recovered);
                    }
                }
                catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException or InvalidOperationException)
                { ServiceLog.Warn($"peer {peer}: cannot reconcile accepted message: {recovery.Message}"); }
                throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Delivery to machine \"{MachineName}\" is unknown: the message may have been accepted. Check with the recipient before sending again; the user can relay it by hand.");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { throw MailboxInputError(e); }
            QueueMailbox(target);
            receipt = Receipt(messageId);
            }
            if (options.MachineAcceptedForTests is { } accepted) await accepted();
            return receipt;
        }
        finally { archiveGate.Release(); }
    }
}
