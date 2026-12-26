using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    internal sealed partial class NativeWriter
    {
        // One owner in RunAsync. Start only from a proved host cut on a fresh
        // scope. A replacement writer cannot infer continuity from an old cursor.
        SessionFeed.DialogueProgress? progress;

        internal Task<bool> ArmDialogueAsync(SessionFeed feed, CancellationToken ct)
        {
            if (feed.SessionId != scope.Root || !Current() || link.NativeConnectionId is not Guid connection ||
                host.PublicationRoute(scope.Root, link.Rpc, connection) is not { } route)
                return Task.FromResult(false);
            return feed.ArmDialogueAsync(route, connection, ct);
        }

        async Task<NativeCommitResult?> PullDialogueAsync(SessionFeed feed, CancellationToken ct)
        {
            if (!Current() || feed.SessionId != scope.Root) return null;
            NativeCommitResult result;
            if (progress is null)
            {
                if (bound.ReadCheckpoint(scope) != null) return NativeCommitResult.Conflict;
                var start = new NativeIngress.Cursor(link.NativeConnectionId!.Value, scope.Root, 0);
                var cut = await NativeHostRead.CaptureAsync(host, link, start, ct);
                if (!Current()) return null;
                if (cut?.Proof is null) return NativeCommitResult.Gap;
                ct.ThrowIfCancellationRequested();
                result = store.InstallBase(scope, token, null, cut, link.HostId!);
                if (result != NativeCommitResult.Committed) return result;
                progress = new(cut.End, cut.Proof.Digest, store.ReadDialogueData(scope)?.Digest);
            }
            else
            {
                var after = progress.Checkpoint;
                var batch = await NativeHostRead.ReadAsync(host, link, scope.Root, after, ct);
                if (!Current() || batch is null) return null;
                if (batch.Gap || batch.Proof is null) return NativeCommitResult.Gap;
                ct.ThrowIfCancellationRequested();
                result = bound.TryCommit(scope, after, batch, link.HostId!);
                if (result == NativeCommitResult.Committed)
                {
                    progress.Checkpoint = batch.Next;
                    progress.Chain = batch.Proof.Extend(progress.Chain);
                    if (batch.Updates.Count != 0) progress.Boundary = batch.Next;
                }
                else if (result != NativeCommitResult.Unchanged) return result;
            }

            // Publication can lag a committed batch. Retry on unchanged pulls
            // too, without reading the full history or driving the provider.
            await feed.CheckpointInputsAsync(scope, store, token, () => Published(feed, scope), progress, ct);
            return result;
        }
    }
}

internal sealed partial class SessionFeed
{
    // A provider can publish its first state only after the first prompt.
    // Position zero is a predecessor, never evidence of a complete base.
    internal async Task<bool> ArmDialogueAsync(object route, Guid connection, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (Retired || nativeDiscontinuous) return false;
            nativeFrontier ??= new(route, new(0, new(connection, SessionId, 0)));
            return ReferenceEquals(nativeFrontier.Route, route) && nativeFrontier.Step.Next.Connection == connection;
        }
        finally { gate.Release(); }
    }

    internal sealed class DialogueProgress(NativeIngress.Cursor start, string chain, string? expected)
    {
        internal NativeIngress.Cursor Checkpoint = start, Boundary = start;
        internal string Chain = chain;
        internal string? Expected = expected;
        internal PublishedInput[]? FrozenFrom;
        internal long ReceiptVersion;
        internal string? Json;
        internal string? SavedChain;
    }

    // The receipt may be committed after its visible input with no new
    // native frame. Invalidate once instead of rereading the sidecar on idle.
    long nativeReceiptVersion;
    internal void NativeReceiptChanged() => Interlocked.Increment(ref nativeReceiptVersion);

    static string ChainDigest(NativeScope scope, string chain, string json) =>
        "v2/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.Adapter}/{chain}/{json}")));

    internal async Task CheckpointInputsAsync(NativeScope scope, SqliteNativeIngressStore store, Guid token,
        Func<NativeIngress.Cursor?> published, DialogueProgress progress, CancellationToken ct)
    {
        var inputs = nativeInputs;
        if (inputs.Length == 0 || inputs.Any(x => !x.Steer && x.NativeId is null)) return;
        var revision = Interlocked.Read(ref nativeReceiptVersion);
        if (!ReferenceEquals(inputs, progress.FrozenFrom) || revision != progress.ReceiptVersion)
        {
            var frozen = FreezeInputs(scope, inputs);
            if (frozen is null) return;
            progress.Json = JsonSerializer.Serialize(frozen, DialogueJson.Default.PublishedInputArray);
            progress.FrozenFrom = inputs;
            progress.ReceiptVersion = revision;
            progress.SavedChain = null;
        }
        else if (progress.SavedChain == progress.Chain) return;
        var json = progress.Json!;
        var digest = ChainDigest(scope, progress.Chain, json);
        if (digest == progress.Expected)
        {
            progress.SavedChain = progress.Chain;
            return;
        }
        if (await CommitInputsAsync(scope, store, token, published, ct, inputs, progress.Checkpoint,
            progress.Boundary, progress.Expected, new(json, digest)))
        {
            progress.Expected = digest;
            progress.SavedChain = progress.Chain;
        }
    }
}
