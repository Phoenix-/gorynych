using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal JsonRpcConnection? MachineConnection(string name) => machinePeers.Connection(name);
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
        var source = store.Get(sender) ?? throw new JsonRpcException(JsonRpcException.ResourceNotFound, "Sending session no longer exists");
        var safeTitle = source.Title is null ? null : new string(source.Title.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        var args = new JsonObject { ["sessionId"] = target, ["text"] = text,
            ["from"] = new JsonObject { ["sessionId"] = sender, ["agent"] = source.Agent, ["title"] = safeTitle, ["machine"] = MachineName },
            ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = requestId } };
        try
        {
            var response = await rpc.SendRequestAsync("_gorynych/peer/send", args, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (response?["messageId"] is not JsonValue id || !id.TryGetValue<string>(out var messageId) || string.IsNullOrWhiteSpace(messageId))
                throw new IOException("Invalid peer acceptance");
            return new JsonObject { ["messageId"] = messageId, ["status"] = "accepted", ["machine"] = canonical };
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException)
        {
            throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Delivery to machine \"{canonical}\" is unknown: the message may have been accepted. Check with the recipient before sending again; the user can relay it by hand.");
        }
    }

    internal async Task<JsonNode?> ReceiveMachineMessageAsync(string peer, JsonRpcRequest request, CancellationToken ct)
    {
        if (Draining) throw Restarting();
        var target = RequiredMailboxText(request.Params, "sessionId");
        var text = RequiredMailboxText(request.Params, "text");
        var key = RequiredMailboxText(request.Params?["_meta"], "gorynych/idempotencyKey");
        var from = request.Params?["from"] as JsonObject ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "from is required");
        var fromSession = RequiredMailboxText(from, "sessionId");
        var agent = RequiredMailboxText(from, "agent");
        var fromMachine = RequiredMailboxText(from, "machine");
        if (!string.Equals(peer, fromMachine, StringComparison.OrdinalIgnoreCase)) throw new JsonRpcException(JsonRpcException.InvalidParams, "Sender machine does not match the peer connection");
        if (request.Params?["inReplyTo"] is not null) throw new JsonRpcException(JsonRpcException.InvalidParams, "Remote replies are not available yet");
        var title = (string?)from["title"];
        if (fromSession.Length > 512 || agent.Length > 128 || title?.Length > 512 || fromSession.Any(char.IsControl) || agent.Any(char.IsControl) || (title?.Any(char.IsControl) ?? false))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid sender identity");
        var origin = new JsonObject { ["sessionId"] = fromSession, ["agent"] = agent, ["title"] = title, ["machine"] = peer };
        try
        {
            if (mailbox.FindMachineReceipt(peer, key, target, text, origin) is { } existing)
                return new JsonObject { ["messageId"] = existing };
        }
        catch (InvalidOperationException e) { throw MailboxInputError(e); }

        if (store.Get(target) is not { Deleted: false, Archived: false } record)
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"session_id {target} on machine \"{MachineName}\" is archived or no longer exists. Check list_agents.");
        using var use = await UseAsync(target, ct);
        await EnsureLiveAsync(record, ct);
        if (use.Feed.ReadOnly is { } readOnly) throw new JsonRpcException(JsonRpcException.InvalidRequest, readOnly.Reason);
        await archiveGate.WaitAsync(ct);
        try
        {
            if (store.Get(target) is not { Deleted: false, Archived: false })
                throw new JsonRpcException(JsonRpcException.ResourceNotFound, $"session_id {target} on machine \"{MachineName}\" is archived or no longer exists. Check list_agents.");
            // The remote sender's mode cannot be verified locally; no cross-machine approval exists.
            if (InFullAccess(target)) throw new JsonRpcException(JsonRpcException.InvalidRequest, $"session_id {target} on machine \"{MachineName}\" runs in full access; cross-machine approval is not available.");
            Promote(use.Record);
            string messageId;
            try { messageId = mailbox.AcceptMachine(peer, key, target, text, origin); }
            catch (InvalidOperationException e) when (e.Message == "Machine peer deduplication store is full")
            { throw new JsonRpcException(JsonRpcException.InvalidRequest, $"Machine \"{MachineName}\" cannot accept the message because its peer deduplication store is full. The message was not accepted. Try again later or ask the user to relay it by hand."); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { throw MailboxInputError(e); }
            QueueMailbox(target);
            return new JsonObject { ["messageId"] = messageId };
        }
        finally { archiveGate.Release(); }
    }
}
