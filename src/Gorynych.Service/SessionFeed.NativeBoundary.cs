namespace Gorynych.Service;

public sealed partial class AgentHost
{
    internal sealed partial class NativeWriter
    {
        internal Task<SessionFeed.ContinuationBoundary> ProbeContinuationAsync(
            SessionFeed feed, Observation expected, CancellationToken ct) =>
            expected.Attachment == token && expected.Next.Connection == link.NativeConnectionId && Current()
                ? feed.ProbeContinuationAsync(scope, store, expected, () => Published(feed, scope), ct)
                : Task.FromResult(SessionFeed.ContinuationBoundary.Unavailable);
    }
}

internal sealed partial class SessionFeed
{
    // Inputs are copy-on-write. A separately committed receipt can change
    // echo matching without replacing the input array or moving the cursor.
    bool SameNativeInputs(PublishedInput[] inputs, long receipts) =>
        ReferenceEquals(inputs, nativeInputs) && receipts == Interlocked.Read(ref nativeReceiptVersion);

    // Under gate. The latch survives loss of the native publication chain.
    // A replacement observer has no proof covering local inputs on this feed.
    bool serviceInputAppended;
    internal bool HasSuccessorInput => serviceInputAppended || Interlocked.Read(ref nativeReceiptVersion) != 0;

    internal enum ContinuationBoundary { Unavailable, Untracked, CursorMismatch, ServiceInput, Aligned }

    // Diagnostic only. No registration, delivery or fallback decision escapes
    // this check. A later registration would need to repeat it under the gate.
    internal async Task<ContinuationBoundary> ProbeContinuationAsync(NativeScope scope,
        SqliteNativeIngressStore store, AgentHost.NativeWriter.Observation expected,
        Func<NativeIngress.Cursor?> published, CancellationToken ct, Func<Task>? afterRead = null)
    {
        ct.ThrowIfCancellationRequested();
        if (scope.Root != SessionId || store.ReadContinuation(scope, expected) is not { } saved)
            return ContinuationBoundary.Unavailable;
        if (afterRead != null) await afterRead();
        await gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Retired) return ContinuationBoundary.Unavailable;
            if (nativeDiscontinuous || published() is not { } cursor)
                return ContinuationBoundary.Untracked;
            if (cursor != saved.End) return ContinuationBoundary.CursorMismatch;
            // Only the predecessor has saved service inputs. Even a stable
            // input on the successor is outside the verified native suffix.
            return HasSuccessorInput
                ? ContinuationBoundary.ServiceInput : ContinuationBoundary.Aligned;
        }
        finally { gate.Release(); }
    }
}
