using System.Security.Cryptography;
using System.Text;
using Gorynych.Acp;

namespace Gorynych.Service;

// Service execution targeted at dispatch. The producer may acknowledge an
// insertion without proving which native step, if any, consumed it.
internal sealed record DispatchExecution(Guid ExecutionId, string PromptId, string PromptMessageId);

internal sealed record NativeSteerId(string Adapter, string SessionId, string MessageId);
internal sealed record SteerConsumption(string Source, string EvidenceId);

public sealed partial class Conductor
{
    internal Func<Task>? BeforeInsertReceiptForTests { get; set; }

    internal sealed record RuntimeInsertOrigin(Guid? Source = null, string? Attempt = null) : InsertOrigin;

    /// <summary>
    /// Insert into an attached session without permission to start a turn. Keys are
    /// scoped to this session and operation for the existing receipt retention window.
    /// A pending receipt is deliberately inconclusive, even after a change of host.
    /// </summary>
    internal async Task<InsertResult> SubmitInsertOnlyAsync(string sessionId, List<ContentBlock> blocks,
        string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (blocks.Count == 0) throw new ArgumentException("Expected input blocks.", nameof(blocks));
        if (Draining) throw Restarting();
        ValidatePromptMediaSize(blocks);
        using var use = await UseAsync(sessionId, ct);
        var feed = use.Feed;
        // Ordinary prompt receipts use bare hex. Their handoff is not evidence
        // that an insert-only request reached a running execution.
        var receiptKey = "steer:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        ct.ThrowIfCancellationRequested();
        var receipt = feed.Journal.ReservePromptReceipt(receiptKey, options.Time.GetUtcNow());
        var id = receipt.MessageId;
        if (receipt.Existing)
            return receipt.State == SessionJournal.PromptReceiptState.Handed
                ? new(InsertOutcome.Injected, id, Dispatch: receipt.Dispatch, Native: receipt.Native, Consumption: receipt.Consumption)
                : new(InsertOutcome.Uncertain, id, Error: UncertainSteering(
                    new IOException("An earlier insertion with this key is unresolved.")));

        var route = HostOf(use.Record).RouteOf(sessionId);
        if (route is null)
        {
            feed.Journal.AbandonPromptReceipt(receiptKey, id);
            return new(InsertOutcome.RouteChanged, id);
        }
        // The admission callback runs under ForwardGate immediately before the
        // write. From that point a failed call can have reached the producer.
        var admitted = false;
        InsertResult result;
        try
        {
            result = await InsertMessageCoreAsync(new InsertRequest(sessionId, blocks, id,
                new RuntimeInsertOrigin(), InsertIdleBehavior.PromptRequired, IdempotencyKey: receiptKey),
                use, route.Rpc, ct, canForward: () => admitted = true);
        }
        catch when (!admitted)
        {
            feed.Journal.AbandonPromptReceipt(receiptKey, id);
            throw;
        }
        if (!admitted && result.Outcome == InsertOutcome.Uncertain)
        {
            feed.Journal.AbandonPromptReceipt(receiptKey, id);
            ct.ThrowIfCancellationRequested();
            return new(InsertOutcome.RouteChanged, id);
        }
        if (result.Outcome == InsertOutcome.Injected)
        {
            if (BeforeInsertReceiptForTests is { } before) await before();
            feed.Journal.UpdatePromptReceipt(receiptKey, id, options.Time.GetUtcNow(), SessionJournal.PromptReceiptState.Handed, result.Dispatch, result.Native);
            if (result.Native != null) feed.NativeReceiptChanged();
        }
        else if (result.Outcome is InsertOutcome.RouteChanged or InsertOutcome.Refused or InsertOutcome.PromptRequired)
            feed.Journal.AbandonPromptReceipt(receiptKey, id);
        return result;
    }
}
