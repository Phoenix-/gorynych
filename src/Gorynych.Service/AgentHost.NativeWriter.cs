using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    // Experimental, allocated only by an explicit diagnostic owner. One reservation
    // per attachment, including the interval while the connection probe is in flight.
    Dictionary<string, NativeWriter>? nativeWriters;

    void InvalidateRouteLocked(string root, HostLink link)
    {
        if (nativeWriters?.Remove(root, out var writer) == true) writer.End();
        conductor.InvalidateBackgroundEvidence(root, link.Rpc);
    }

    internal sealed class NativeWriter : IAsyncDisposable
    {
        readonly AgentHost host;
        readonly NativeScope scope;
        readonly HostLink link;
        readonly SqliteNativeIngressStore store;
        readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        INativeIngressStore bound = null!;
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
            Func<Task>? afterRegistration = null)
        {
            ct.ThrowIfCancellationRequested();
            NativeWriter writer;
            lock (host.linksGate)
            {
                if (host.RouteOf(root) is not { NativeRead: true, HostId.Length: > 0 } link) return null;
                writer = new(host, root, link, store);
                if (!(host.nativeWriters ??= []).TryAdd(root, writer)) return null;
            }

            var published = false;
            try
            {
                // A separate probe establishes identity only. Discard its rows
                // and position even when the host reports a gap.
                var probe = await NativeHostRead.ReadAsync(host, writer.link, root, null, ct);
                ct.ThrowIfCancellationRequested();
                if (probe is null || !writer.Current()) return null;
                var change = new NativeRouteChange(writer.scope, predecessor, probe.Next.Connection);
                // Even if the route ends during SQLite I/O, cleanup must
                // run strictly after registration, including an uncertain commit.
                try
                {
                    if (store.ChangeRoute(change) == NativeCommitResult.Conflict) return null;
                }
                finally { writer.Completion = writer.RevokeAsync(change.Token); }
                if (afterRegistration != null) await afterRegistration();
                ct.ThrowIfCancellationRequested();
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

        internal async Task<NativeCommitResult?> ReceiveAsync(CancellationToken ct,
            Func<Task>? beforeCommit = null)
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) return null;
            var expected = bound.ReadCheckpoint(scope);
            var batch = await NativeHostRead.ReadAsync(host, link, scope.Root, expected, ct);
            if (batch is null || !Current()) return null;
            if (batch.Gap) return NativeCommitResult.Gap;
            if (beforeCommit != null) await beforeCommit();
            ct.ThrowIfCancellationRequested();
            return bound.TryCommit(scope, expected, batch, link.HostId!);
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
