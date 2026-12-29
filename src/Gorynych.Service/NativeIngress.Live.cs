namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    internal TimeProvider LiveTime { get; init; } = TimeProvider.System;

    // One pilot follower per root on the private host link. Count only
    // positions produced since it subscribed. Its delivery cursor has
    // no effect on input, retention or who can open the session.
    sealed class LiveWindow(long through, CancellationToken owner)
    {
        internal readonly CancellationToken Owner = owner;
        long pulled = through;
        long rows, bytes;
        internal TaskCompletionSource? Waiting;

        internal void Produced(Entry row)
        {
            rows++;
            bytes += row.Bytes;
        }

        internal bool Full => rows >= PageRows || bytes >= PageBytes;

        internal void Consumed(long end, List<(long At, Entry Row)> selected)
        {
            if (end <= pulled) return;
            foreach (var (position, row) in selected)
            {
                if (position <= pulled) continue;
                rows--;
                bytes -= row.Bytes;
            }
            pulled = end;
            if (!Full) Resume();
        }

        internal void Resume()
        {
            Waiting?.TrySetResult();
            Waiting = null;
        }
    }

    bool PaceLiveUnderGate(FollowState? state, CancellationToken? consumer, long end,
        List<(long At, Entry Row)> selected)
    {
        if (state is null || state.Pending is not null ||
            consumer is not { IsCancellationRequested: false } owner) return false;
        if (state.Window is not { } window || window.Owner != owner)
        {
            state.Window?.Resume();
            state.Window = new(position, owner);
        }
        else window.Consumed(end, selected);
        return true;
    }

    // Append first. It wakes the consumer, whose next pull runs on the
    // independent host control connection. Never hold gate while waiting.
    ValueTask<bool> AfterLiveAppendUnderGate(string root)
    {
        if (!follows.TryGetValue(root, out var state) || state.Window is not { Full: true } window)
            return ValueTask.FromResult(false);
        var ready = window.Waiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return WaitForPullAsync(state, window, ready);
    }

    async ValueTask<bool> WaitForPullAsync(FollowState state, LiveWindow window, TaskCompletionSource ready)
    {
        // A service may have no remaining subscribers or be shutting
        // down. One missed pull releases the adapter for all later rows.
        // Another confirmed follow can establish a fresh window.
        try { await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(750), LiveTime, window.Owner); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (gate)
                if (state.Window == window && window.Waiting == ready)
                {
                    window.Resume();
                    state.Window = null;
                }
        }
        return false;
    }
}
