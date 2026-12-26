using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Gorynych.Service;

// Diagnostic wrapper only: the semaphore's cancellation and ownership semantics are unchanged.
internal sealed class FeedGate(string sessionId)
{
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(1);
    readonly SemaphoreSlim semaphore = new(1, 1);
    long acquired;
    TimeSpan waited;
    string operation = "";

    internal bool TryEnter([CallerMemberName] string caller = "")
    {
        if (!semaphore.Wait(0)) return false;
        waited = TimeSpan.Zero;
        operation = caller;
        acquired = Stopwatch.GetTimestamp();
        return true;
    }

    internal async Task WaitAsync(CancellationToken cancellationToken = default,
        [CallerMemberName] string caller = "")
    {
        var start = Stopwatch.GetTimestamp();
        try { await semaphore.WaitAsync(cancellationToken); }
        catch
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed >= Slow) ServiceLog.Warn($"SessionFeed gate wait interrupted: session={ServiceLog.Field(sessionId)} operation={caller} elapsedMs={elapsed.TotalMilliseconds:F0}");
            throw;
        }
        waited = Stopwatch.GetElapsedTime(start);
        operation = caller;
        acquired = Stopwatch.GetTimestamp();
    }

    internal void Release()
    {
        var elapsed = Stopwatch.GetElapsedTime(acquired);
        var wait = waited;
        var caller = operation;
        semaphore.Release();
        if (wait >= Slow || elapsed >= Slow)
            ServiceLog.Warn($"SessionFeed gate: session={ServiceLog.Field(sessionId)} operation={caller} waitMs={wait.TotalMilliseconds:F0} holdMs={elapsed.TotalMilliseconds:F0}");
    }
}
