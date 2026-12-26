using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    // Experimental, allocated only by an explicit diagnostic owner. One reservation
    // per attachment, including the interval while registration is in flight.
    Dictionary<string, NativeWriter>? nativeWriters;

    void InvalidateRouteLocked(string root, HostLink link)
    {
        publicationRoutes?.Remove(root);
        steeringSources?.Remove(root);
        captureAttempts?.Remove(root);
        if (nativeWriters?.Remove(root, out var writer) == true) writer.End();
        conductor.InvalidateBackgroundEvidence(root, link.Rpc);
    }

    internal sealed partial class NativeWriter : IAsyncDisposable
    {
        readonly AgentHost host;
        readonly NativeScope scope;
        readonly HostLink link;
        readonly SqliteNativeIngressStore store;
        readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        INativeIngressStore bound = null!;
        Guid token;
        // Only the single background loop uses these. Strict ReceiveAsync
        // always starts at the durable recovery checkpoint.
        NativeIngress.Cursor? tail;
        long? tailEnd;
        internal Task Completion { get; private set; } = Task.CompletedTask;

        NativeWriter(AgentHost host, string root, HostLink link, SqliteNativeIngressStore store)
        {
            this.host = host;
            scope = new(host.Name, root);
            this.link = link;
            this.store = store;
        }

        internal void End() => ended.TrySetResult();

        bool Current()
        {
            lock (host.linksGate)
                return !ended.Task.IsCompleted && !link.Rpc.IsClosed &&
                    host.nativeWriters!.GetValueOrDefault(scope.Root) == this;
        }

        // The owner supplies the predecessor for this decision. Never adopt a
        // different predecessor after an await, including after a lost response.
        internal static async Task<NativeWriter?> OpenAsync(AgentHost host, string root,
            SqliteNativeIngressStore store, Guid? predecessor, CancellationToken ct,
            Func<Task>? afterRegistration = null, object? captureAttempt = null)
        {
            ct.ThrowIfCancellationRequested();
            NativeWriter writer;
            Guid connection;
            lock (host.linksGate)
            {
                if (captureAttempt != null && host.captureAttempts?.GetValueOrDefault(root) != captureAttempt) return null;
                if (host.RouteOf(root) is not { NativeRead: true, HostId.Length: > 0 } link) return null;
                if (link.NativeConnectionId is not Guid id || id == Guid.Empty) return null;
                connection = id;
                writer = new(host, root, link, store);
                if (!(host.nativeWriters ??= []).TryAdd(root, writer)) return null;
            }

            var published = false;
            try
            {
                var change = new NativeRouteChange(writer.scope, predecessor, connection);
                // Even if the route ends during SQLite I/O, cleanup must
                // run strictly after registration, including an uncertain commit.
                try
                {
                    if (store.ChangeRoute(change) == NativeCommitResult.Conflict) return null;
                }
                finally { writer.Completion = writer.RevokeAsync(change.Token); }
                if (afterRegistration != null) await afterRegistration();
                ct.ThrowIfCancellationRequested();
                writer.token = change.Token;
                writer.bound = store.Bind(writer.scope, change.Token);
                published = writer.Current();
                return published ? writer : null;
            }
            finally
            {
                if (!published) await writer.DisposeAsync();
            }
        }

        async Task RevokeAsync(Guid token)
        {
            await ended.Task.ConfigureAwait(false);
            store.ChangeRoute(new(scope, token, null));
        }

        // Only used by the isolated runtime experiment. Read no SQLite data
        // inside either lock. Revalidate the local writer at tail registration.
        internal Task<bool> TryReplayAsync(SessionFeed feed, ClientConnection target, SessionOpenTiming timing,
            CancellationToken ct) => feed.TryReplayNativeAsync(target, scope, store, s => Published(feed, s), link.Rpc, timing, ct, token);

        internal Task<bool> SaveDialogueAsync(SessionFeed feed, CancellationToken ct) =>
            feed.SaveDialogueAsync(scope, store, token, () => Published(feed, scope), ct);

        NativeIngress.Cursor? Published(SessionFeed feed, NativeScope requested)
        {
            lock (host.linksGate)
            {
                if (requested != scope || !Current() || host.RouteOf(scope.Root) != link ||
                    host.publicationRoutes?.GetValueOrDefault(scope.Root) is not { } identity)
                    return null;
                var cursor = feed.PublishedOn(identity);
                return cursor?.Connection == link.NativeConnectionId ? cursor : null;
            }
        }

        // Explicit experiment only. The diagnostic loop has no installer.
        internal delegate NativeCommitResult InstallBase(NativeScope scope, Guid attachment,
            NativeIngress.Cursor? expected, NativeIngress.HostCut snapshot, string hostId);

        internal Task<NativeCommitResult?> ReceiveAsync(CancellationToken ct,
            Func<Task>? beforeCommit = null, InstallBase? install = null) => PullAsync(ct, false, beforeCommit, install);

        async Task<NativeCommitResult?> PullAsync(CancellationToken ct, bool diagnostic,
            Func<Task>? beforeCommit = null, InstallBase? install = null)
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) return null;
            var expected = diagnostic && tail is { } segment
                ? segment with { Position = tailEnd ?? segment.Position }
                : bound.ReadCheckpoint(scope);
            while (true)
            {
                var batch = await NativeHostRead.ReadAsync(host, link, scope.Root, expected, ct);
                if (batch is null || !Current()) return null;
                if (!batch.Gap)
                {
                    if (beforeCommit != null) await beforeCommit();
                    ct.ThrowIfCancellationRequested();
                    if (!diagnostic || tail is not { } boundary)
                        return bound.TryCommit(scope, expected, batch, link.HostId!);
                    var result = store.AppendTail(scope, token, boundary, tailEnd, batch, link.HostId!);
                    if (result == NativeCommitResult.Committed) tailEnd = batch.Next.Position;
                    return result;
                }
                if (!diagnostic)
                {
                    if (install is null || batch.ResumePending || batch.DiagnosticAfter is not null)
                        return NativeCommitResult.Gap;
                    var snapshot = await NativeHostRead.CaptureAsync(host, link, batch.Next, ct);
                    if (!Current()) return null;
                    if (snapshot is null) return NativeCommitResult.Gap;
                    ct.ThrowIfCancellationRequested();
                    return install(scope, token, expected, snapshot, link.HostId!);
                }
                // A pull can race the resume response. Wait only within the
                // current attempt timeout. No successful response, no segment.
                if (batch.ResumePending)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                    if (!Current()) return null;
                    continue;
                }
                if (batch.DiagnosticAfter is not long start ||
                    expected is { } prior && prior.Connection == batch.Next.Connection && prior.Position >= start)
                    return NativeCommitResult.Gap;
                var origin = new NativeIngress.Cursor(batch.Next.Connection, scope.Root, start);
                tailEnd = store.ReadTailEnd(scope, origin);
                tail = origin;
                expected = origin with { Position = tailEnd ?? start };
                ServiceLog.Info($"native capture {host.Name} {SessionJournal.FileNameFor(scope.Root)} incomplete tail after {start}");
                // Repull from replay_complete, never from the gap high-water mark.
            }
        }

        internal enum Stop { Cancelled, Detached, InvalidResponse, Gap, Conflict, Capacity, Timeout }
        int started;

        // Transfer ownership of this attachment to one worker. Never schedule
        // a new pull while another is outstanding or retry a stale decision.
        internal Task<Stop> RunAsync(TimeSpan interval, TimeSpan timeout, CancellationToken ct, TimeSpan? idleLimit = null, SessionFeed? dialogue = null) =>
            RunWorkerAsync(interval, timeout, ct, idleLimit, token => dialogue is null
                ? PullAsync(token, true) : PullDialogueAsync(dialogue, token));

        Task<Stop> RunWorkerAsync(TimeSpan interval, TimeSpan timeout, CancellationToken ct,
            TimeSpan? idleLimit, Func<CancellationToken, Task<NativeCommitResult?>> pull)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, TimeSpan.FromMilliseconds(int.MaxValue));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue));
            var ceiling = idleLimit ?? interval;
            ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, interval);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ceiling, TimeSpan.FromMilliseconds(int.MaxValue));
            if (Interlocked.Exchange(ref started, 1) != 0)
                throw new InvalidOperationException("Native diagnostic worker already started");
            // Even pre-cancelled owners must release their reservation.
            return Task.Run(async () =>
            {
                try
                {
                    var wait = interval;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        attempt.CancelAfter(timeout);
                        NativeCommitResult? result;
                        try
                        {
                            result = await pull(attempt.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt.IsCancellationRequested)
                        {
                            return Stop.Timeout;
                        }
                        switch (result)
                        {
                            case NativeCommitResult.Gap: return Stop.Gap;
                            case NativeCommitResult.Conflict: return Stop.Conflict;
                            case null: return Current() ? Stop.InvalidResponse : Stop.Detached;
                            case NativeCommitResult.Committed:
                                wait = interval;
                                break;
                            case NativeCommitResult.Unchanged:
                                wait = TimeSpan.FromTicks(Math.Min(ceiling.Ticks, wait.Ticks * 2));
                                break;
                            default: throw new InvalidDataException("Unexpected native commit result");
                        }
                        attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                        using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var delay = Task.Delay(wait, pause.Token);
                        if (await Task.WhenAny(ended.Task, delay) == ended.Task)
                        {
                            pause.Cancel();
                            return Stop.Detached;
                        }
                    }
                }
                catch (SqliteNativeIngressStore.CapacityExceededException) { return Stop.Capacity; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Stop.Cancelled; }
                finally { await DisposeAsync(); }
            });
        }

        public ValueTask DisposeAsync()
        {
            lock (host.linksGate)
            {
                if (host.nativeWriters!.GetValueOrDefault(scope.Root) == this)
                    host.nativeWriters!.Remove(scope.Root);
                End();
            }
            return new(Completion);
        }
    }
}
