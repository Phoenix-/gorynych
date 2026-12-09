using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal const string StopSessionRule = "stop_session can only stop your own immediate child started with spawn_session. Use list_agents to find your child, or ask the user to stop another session.";

    internal async Task<JsonNode?> StopSessionAsync(JsonRpcRequest request, CancellationToken ct)
    {
        string parent;
        try { parent = MailboxPeer(request); }
        catch (JsonRpcException) { throw new JsonRpcException(JsonRpcException.InvalidRequest, StopSessionRule); }
        var target = RequiredMailboxText(request.Params, "sessionId");
        if (target.Length > 512 || request.Params is not JsonObject args ||
            args.Any(p => p.Key is not ("sessionId" or "reason" or "_meta")))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Use stop_session with session_id and optional reason.");
        string? reason = null;
        if (args["reason"] is { } value)
        {
            if (value is not JsonValue v || !v.TryGetValue<string>(out reason) || reason.Length > 2048)
                throw new JsonRpcException(JsonRpcException.InvalidParams, "reason must be text of at most 2048 characters.");
            if (string.IsNullOrWhiteSpace(reason)) reason = null;
        }
        if (store.Get(target) is not { Deleted: false } child || child.ParentSessionId != parent)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, StopSessionRule);
        var feed = Feed(target);
        var requested = false; var running = false; var persisted = true; string? cancelError = null;
        var status = "held";
        await feed.ForwardGate.WaitAsync(ct);
        try
        {
            if (store.Get(target) is not { Deleted: false } current || current.ParentSessionId != parent)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, StopSessionRule);
            if (current.Hold?.Owner == "user")
                return new JsonObject { ["session_id"] = target, ["status"] = "held_by_user", ["heldBy"] = "user", ["cancelRequested"] = false };
            running = feed.TurnRunning;
            var host = HostOf(current);
            if (running && (host.RouteOf(target)?.Rpc ?? host.Running) is { } rpc)
            {
                var parameters = new JsonObject { ["sessionId"] = target };
                if (options.Hosts is null) CancelLocalNativeReport(target, "parent");
                if (host.RouteOf(target) is not null)
                    parameters["_meta"] = new JsonObject { ["gorynych/cancelOrigin"] = "parent" };
                try { await rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, parameters); requested = true; }
                catch (Exception e) when (e is IOException or JsonRpcException or InvalidOperationException or OperationCanceledException)
                { cancelError = e.Message; ServiceLog.Warn($"{target}: parent cancel did not reach the agent: {e.Message}"); }
            }
            else if (running) cancelError = "The agent is not connected; the running turn could not be cancelled.";
            try
            {
                lock (holdAdmissionGate)
                {
                    if (current.Hold?.Owner == "parent") status = "already_held";
                    var sequence = mailbox.LastSequence;
                    var targets = current.Hold is null ? mailbox.HoldNoticeTargets(target, sequence) : new JsonArray();
                    store.Update(target, current.Agent, r =>
                    {
                        if (r.Hold?.Owner == "parent") return;
                        r.Hold = new SessionHold { Owner = "parent", Parent = parent, Reason = reason,
                            Since = DateTimeOffset.UtcNow, Sequence = sequence, NoticesCaptured = true };
                        if (targets.Count > 0)
                        {
                            r.HoldNoticeBacklog ??= [];
                            r.HoldNoticeBacklog.Add((JsonNode)new JsonObject { ["id"] = Guid.NewGuid().ToString("N"),
                                ["owner"] = "parent", ["since"] = r.Hold.Since.ToString("O"),
                                ["sequence"] = sequence, ["targets"] = targets.DeepClone() });
                        }
                        if ((string?)r.SpawnAssignment?["delivery"] == "queued" && r.SpawnAssignment?["initialPrompt"] is JsonValue)
                            r.SpawnAssignment!["heldBeforeClaim"] = true;
                    }, durable: true);
                    QueueHoldNotices(target);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { persisted = false; ServiceLog.Warn($"{target}: parent hold could not be saved: {e.Message}"); QueueHoldNotices(target); }
        }
        finally { feed.ForwardGate.Release(); }
        await CompletionAfterCancelAsync(target);
        var result = new JsonObject { ["session_id"] = target, ["status"] = status, ["heldBy"] = "parent",
            ["turnRunning"] = running, ["cancelRequested"] = requested, ["holdPersisted"] = persisted };
        if (cancelError is not null) result["cancelError"] = cancelError;
        return result;
    }
}
