using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // One claim, one adapter write. Use the same input fence, foreground
    // interval and insertion acknowledgement as the editor. A revoked
    // coordinator must not dispatch a new request or withdraw a human turn.
    internal sealed class NativeDispatch(SessionFeed feed, NativeSessionPeers target,
        SessionFeed.NativeReader reader, NativePeerInput input, Func<bool> permitted, CancellationToken ct)
    {
        internal bool Withdrawn() => ct.IsCancellationRequested || feed.CurrentAutomatic() != target ||
            feed.ActiveNativeReader(reader.Client) != reader || !permitted();

        internal bool Commit() => !Withdrawn() && input.TryCommit() && !Withdrawn();
    }

    async Task<string?> SubmitNativePeerAsync(SessionFeed feed, NativeSessionPeers target,
        NativePeerInput input, CancellationToken ct)
    {
        var root = feed.SessionId;
        if (Draining || feed.BorrowNativeReader(target) is not { } reader ||
            store.Get(root) is not { Listed: true } record || IsStopping(record.Agent)) return null;

        var sender = input.Sender;
        NativeSessionPeers? Source() => feeds.TryGetValue(sender.Root, out var from) &&
            from.CurrentAutomatic() is { } grant && grant.Agent == sender.Agent && grant.IsSenderOf(input) ? grant : null;
        var source = Source();
        bool approved = false;
        bool Changing() => target.Changing || source?.Changing == true;
        bool Permitted() => !Changing() && (!target.FullAccess || source is not null &&
            source == Source() && (source.FullAccess || approved));
        if (Changing()) return null;

        if (!Permitted())
        {
            if (source is null || !feeds.TryGetValue(sender.Root, out var from)) return null;
            var decision = await AskNativePeerAsync(from, source, record, input.Text, ct);
            if (decision is SelectedPermissionOutcome { OptionId: "decline" } && source == Source() &&
                target == feed.CurrentAutomatic() && !ct.IsCancellationRequested)
                input.Reject?.Invoke();
            if (decision is not SelectedPermissionOutcome { OptionId: "ask" }) return null;
            approved = true;
        }

        var dispatch = new NativeDispatch(feed, target, reader, input, Permitted, ct);
        if (dispatch.Withdrawn()) return null;
        var parameters = new JsonObject
        {
            ["sessionId"] = root,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = input.Text }),
        };
        if (input.Steer)
        {
            parameters["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = AcpSteering.PromptRequiredIdle },
            };
            var steer = new JsonRpcRequest(JsonValue.Create(0)!, GorynychProtocol.MethodSteering, parameters);
            var result = await SteerNativeAsync(reader.Client, steer, returnId: true, ct, dispatch);
            return UpdateMetadata.Text(result["_meta"]?[GorynychProtocol.MetaSteeringMessageId]);
        }
        var request = new JsonRpcRequest(JsonValue.Create(0)!, AcpMethods.Agent.SessionPrompt, parameters);
        var insertion = new SessionFeed.V2Insertion();
        var turn = SendNativePromptAsync(feed, reader.Client, request, insertion, ct, dispatch);
        await AwaitV2InsertionAsync(reader.Client, turn, insertion);
        await RestoreNativeAfterInputAsync(root);
        return insertion.MessageId;
    }

    // Use the ordinary ACP permission request on the sender. A refusal is
    // conclusive, a lost permission card or a vanished reader is not.
    Task<RequestPermissionOutcome> AskNativePeerAsync(SessionFeed from, NativeSessionPeers sender,
        SessionRecord recipient, string body, CancellationToken ct)
    {
        var ask = new RequestPermissionRequest
        {
            SessionId = from.SessionId,
            ToolCall = new ToolCallUpdate
            {
                ToolCallId = "gorynych-confirm-" + Interlocked.Increment(ref spawnCount),
                Title = $"Send a message to {Who(recipient)} with full access",
                Kind = ToolKind.Other,
                Status = ToolCallStatus.Pending,
                RawInput = new JsonObject { ["session_id"] = recipient.SessionId, ["text"] = body },
            },
            Options =
            [
                new PermissionOption { OptionId = "ask", Name = "Send once", Kind = PermissionOptionKind.AllowOnce },
                new PermissionOption { OptionId = "decline", Name = "Decline", Kind = PermissionOptionKind.RejectOnce },
            ],
        };
        return from.AskClientsAsync<RequestPermissionOutcome>(AcpMethods.Client.SessionRequestPermission, async (client, token) =>
        {
            if (!client.IsV2 || from.CurrentAutomatic() != sender || from.ActiveNativeReader(client) is not { } reader)
                throw NativeHistoryUnavailable();
            var card = AcpJson.ToNode(ask)!.AsObject();
            V2ClientProjection.Permission(card);
            var reply = await client.SendClientRequestAsync(AcpMethods.Client.SessionRequestPermission, card, token);
            if (from.CurrentAutomatic() != sender || from.ActiveNativeReader(client) != reader)
                throw NativeHistoryUnavailable();
            return AcpJson.FromNode<RequestPermissionResponse>(reply ?? new JsonObject())?.Outcome
                ?? throw NativeHistoryUnavailable();
        }, ct);
    }
}
