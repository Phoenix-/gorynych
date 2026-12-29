namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal sealed partial class NativeStream
    {
        bool paced;

        // Only the background pump may yield to a reader. Input, close
        // and route checks can still pull immediately. A host that cannot
        // slow its producer must keep getting polls at the normal rate.
        async ValueTask YieldToReaderAsync()
        {
            NativeReader? slow = null;
            TaskCompletionSource ready;
            long at;
            lock (feed.clientsGate)
            {
                if (!paced || Frames.Count < NativeIngress.PageRows * 2 && bufferedBytes < NativeIngress.PageBytes * 2)
                    return;
                foreach (var reader in Readers.Values)
                {
                    if (!reader.Active || reader.Paused || !reader.CurrentUnderGate || reader.Next == reader.StalledAt ||
                        reader.Next >= End || slow is not null && slow.Next <= reader.Next) continue;
                    if (End - reader.Next >= NativeIngress.PageRows * 2 ||
                        reader.Next == offset && bufferedBytes >= NativeIngress.PageBytes * 2)
                        slow = reader;
                }
                if (slow is null) return;
                at = slow.Next;
                slow.CatchUpTo = End;
                ready = slow.CaughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            try { await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(250), lifetime.Token); }
            catch (TimeoutException)
            {
                // A stopped reader gets one grace period per position.
                // Keep serving its peers. The normal lag limit applies.
                lock (feed.clientsGate) slow.StalledAt = at;
            }
            finally { lock (feed.clientsGate) slow.CaughtUp = null; }
        }
    }
}
