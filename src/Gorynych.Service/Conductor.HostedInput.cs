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
        var route = HostOf(use.Record).RouteOf(chat.Session);
        if (route is null || route.Rpc.IsClosed) return null;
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
            result = await InsertMessageCoreAsync(new InsertRequest(chat.Session, prompt.Prompt,
                claim.ServiceMessageId, new RuntimeInsertOrigin(), InsertIdleBehavior.PromptRequired),
                use, route.Rpc, ct, canForward: () => admitted = true);
        }
        catch when (!admitted)
        {
            Release();
            throw;
        }

        if (result.Outcome is InsertOutcome.Injected or InsertOutcome.StartedNewTurn)
            Record(InputState.Handed, result.Native?.MessageId);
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
