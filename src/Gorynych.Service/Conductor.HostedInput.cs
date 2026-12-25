using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal sealed record HostedDispatch(InputClaim Claim, InsertResult? Steering);

    // Experiment only. The caller authorizes the actor and chat incarnation and
    // selects a revision. No face or startup recovery loop dispatches these rows.
    internal async Task<HostedDispatch?> TryDispatchHostedAsync(SqliteInputQueue queue, InputChat chat,
        long revision, InputKind kind, string actor, ClientConnection client, long sequence,
        CancellationToken ct, string? retryDigest = null, string? retryAfter = null)
    {
        if (Draining) throw Restarting();
        if (chat.Root != chat.Session || !client.IsV2 || client.Rpc.IsClosed) return null;
        ct.ThrowIfCancellationRequested();
        using var dispatch = queue.EnterDispatch(chat);
        if (dispatch == null) return null;
        var input = queue.Read(chat).SingleOrDefault(r => r.Revision == revision);
        if (input is not { State: InputState.Editable } || input.Actor != actor ||
            input.Kind != kind || input.RetryAfter != retryAfter) return null;

        // Validate the stored ACP payload before taking ownership. The experimental
        // subset has no caller-controlled routing, prompt IDs or delivery metadata.
        if (JsonNode.Parse(input.Envelope) is not JsonObject payload ||
            payload.Any(p => p.Key is not ("sessionId" or "prompt")) ||
            AcpJson.FromNode<PromptRequest>(payload) is not { Prompt.Count: > 0 } prompt ||
            prompt.SessionId != chat.Session)
            throw new InvalidDataException("Expected a hosted ACP prompt for this session.");
        ValidatePromptMediaSize(prompt.Prompt);
        using var use = await UseClientSessionAsync(client, chat.Session, null, ct);
        if (!use.Feed.Clients().Contains(client) || use.Feed.OpenedReadOnly) return null;
        var host = HostOf(use.Record);
        var route = host.RouteOf(chat.Session);
        if (route is null || route.Rpc.IsClosed) return null;
        AgentHost.SteeringSource? source = null;
        if (kind == InputKind.Steering && options.HostedSteeringQueue is { } owner)
        {
            if (!ReferenceEquals(queue, owner) || !host.IsUpstreamV2(route.Rpc)) return null;
            source = host.BindSteeringRoute(chat, route);
            if (source is null) return null;
        }
        ct.ThrowIfCancellationRequested();

        // Revision is immutable. A concurrent edit, removal, stale retry token or
        // competing claim prevents this send. Never dispatch a claim from Read.
        if (queue.TryClaim(chat, revision, kind, retryDigest, retryAfter)?.Claim is not { } claim)
            return null;

        if (kind == InputKind.Queued)
        {
            var request = new JsonRpcRequest(JsonValue.Create(0)!, AcpMethods.Agent.SessionPrompt, payload)
                { Sequence = sequence };
            // Wait for the actual handoff, not just journal append. Keep SQLite
            // outside ForwardGate and bypass the public prompt receipt path.
            SessionJournal.PromptReceiptState? handed = null;
            var insertion = new SessionFeed.V2Insertion(commitReceipt: state => handed = state);
            await InsertV2PromptAsync(client, request, claim.ServiceMessageId, insertion, ct);
            if (handed == SessionJournal.PromptReceiptState.Handed)
                Record(InputState.Handed);
            else if (handed == SessionJournal.PromptReceiptState.Cancelled)
                Record(InputState.Dropped);
            return new(claim, null);
        }

        var admitted = false;
        InsertResult result;
        try
        {
            if (source != null && !queue.BindSource(chat, claim.Attempt, claim.ServiceMessageId, source.Token))
                throw new IOException("Hosted steering attempt could not bind its source.");
            result = await InsertMessageCoreAsync(new InsertRequest(chat.Session, prompt.Prompt,
                claim.ServiceMessageId, new RuntimeInsertOrigin(source?.Token, claim.Attempt), InsertIdleBehavior.PromptRequired),
                use, route.Rpc, ct, canForward: () => admitted = source is null ||
                    host.AdmitSteering(chat.Session, route.Rpc, route.HostId!, source.Token) == source);
        }
        catch when (!admitted)
        {
            Release();
            throw;
        }

        // Even a negative reply must come from the same route before it
        // can release a reservation. The source cannot be rebound after I/O.
        if (admitted && source != null &&
            host.AdmitSteering(chat.Session, route.Rpc, route.HostId!, source.Token) != source)
            return new(claim, new(InsertOutcome.Uncertain, claim.ServiceMessageId));

        if (result.Outcome is InsertOutcome.Injected or InsertOutcome.StartedNewTurn)
        {
            if (source is null) Record(InputState.Handed, result.Native?.MessageId);
            else if (Guid.TryParseExact(result.Native?.MessageId, "D", out var native) && native != Guid.Empty)
            {
                if (!queue.HandedFrom(chat, claim.Attempt, claim.ServiceMessageId, source.Token, native))
                    throw new IOException("Hosted steering binding conflicts with its source.");
            }
            else Record(InputState.Handed);
        }
        else if (!admitted || result.Outcome is InsertOutcome.PromptRequired or InsertOutcome.Refused)
            Release();
        // Ambiguous handoff stays Claimed, including a lost or failed settlement.
        return new(claim, result);

        void Record(InputState state, string? nativeId = null)
        {
            var saved = state == InputState.Dropped ? queue.Drop(chat, claim.Attempt) :
                queue.Handed(chat, claim.Attempt, nativeId);
            if (!saved)
                throw new IOException("Hosted input evidence conflicts with its dispatch attempt.");
        }

        void Release()
        {
            if (!queue.PromptRequired(chat, claim.Attempt))
                throw new IOException("Hosted steering attempt could not be released.");
        }
    }
}
