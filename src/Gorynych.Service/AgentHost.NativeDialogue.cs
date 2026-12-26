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
            var previous = progress;
            NativeIngress.HostCut? cut = null;
            NativeIngress.Batch? batch = null;
            SessionFeed.DialogueProgress? candidate;
            if (previous is null)
            {
                if (bound.ReadCheckpoint(scope) != null) return NativeCommitResult.Conflict;
                var start = new NativeIngress.Cursor(link.NativeConnectionId!.Value, scope.Root, 0);
                cut = await NativeHostRead.CaptureAsync(host, link, start, ct);
                if (!Current()) return null;
                if (cut?.Proof is null) return NativeCommitResult.Gap;
                candidate = await feed.PrepareDialogueAsync(scope, null, cut.End, cut.End, cut.Proof.Digest,
                    cut.Rows, () => Published(feed, scope), ct);
            }
            else
            {
                var after = previous.Checkpoint;
                batch = await NativeHostRead.ReadAsync(host, link, scope.Root, after, ct);
                if (!Current() || batch is null) return null;
                if (batch.Gap || batch.DiagnosticAfter != null || batch.Proof is null) return NativeCommitResult.Gap;
                var chain = batch.Next == after ? previous.Chain : batch.Proof.Extend(previous.Chain);
                var boundary = batch.Updates.Count == 0 ? previous.Boundary : batch.Next;
                candidate = await feed.PrepareDialogueAsync(scope, previous, batch.Next, boundary, chain,
                    batch.Updates, () => Published(feed, scope), ct);
            }

            // Publication or a binding can lag the pull. Keep the last complete
            // prefix and repull from its cursor, never from a staged candidate.
            ct.ThrowIfCancellationRequested();
            if (!Current()) return null;
            if (candidate is null) return NativeCommitResult.Unchanged;
            var result = cut != null
                ? store.InstallDialogue(scope, token, null, cut, link.HostId!, null, candidate.Data)
                : store.CommitDialogue(scope, token, previous!.Checkpoint, batch!, link.HostId!,
                    previous.Data?.Digest, candidate.Data);
            if (result is NativeCommitResult.Committed or NativeCommitResult.Unchanged)
                progress = candidate;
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

    internal sealed record DialogueProgress(NativeIngress.Cursor Checkpoint, NativeIngress.Cursor Boundary,
        string Chain, PublishedInput[] Source, long ReceiptVersion, PublishedInput[] Frozen,
        HashSet<string> Echoes, SqliteNativeIngressStore.DialogueData? Data);

    // The receipt may be committed after its visible input with no new
    // native frame. Invalidate once instead of rereading the sidecar on idle.
    long nativeReceiptVersion;
    internal void NativeReceiptChanged() => Interlocked.Increment(ref nativeReceiptVersion);

    static string ChainDigest(NativeScope scope, string chain, string json) =>
        "v2/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.Adapter}/{chain}/{json}")));

    internal async Task<DialogueProgress?> PrepareDialogueAsync(NativeScope scope, DialogueProgress? previous,
        NativeIngress.Cursor checkpoint, NativeIngress.Cursor boundary, string chain,
        IReadOnlyList<NativeSessionUpdate> rows, Func<NativeIngress.Cursor?> published, CancellationToken ct)
    {
        var inputs = nativeInputs;
        var revision = Interlocked.Read(ref nativeReceiptVersion);
        var reuse = previous != null && ReferenceEquals(previous.Source, inputs) && revision == previous.ReceiptVersion;
        if (inputs.Any(x => !x.Steer && x.NativeId is null)) return null;
        var frozen = reuse ? previous!.Frozen : inputs.Length == 0 ? inputs : FreezeInputs(scope, inputs);
        if (frozen is null || !reuse && previous != null && previous.Frozen.Any(old => old.NativeId != null &&
            !frozen.Any(x => x.Id == old.Id && x.NativeId == old.NativeId))) return null;

        var seen = previous?.Echoes ?? [];
        if (rows.Any(r => r.SessionId == scope.Root &&
            UpdateMetadata.Text(r.Update["sessionUpdate"]) is "user_message" or "user_message_chunk"))
        {
            // A partial echo can straddle two polls. Re-read the complete
            // range once the binding and all blocks have reached the feed.
            var matches = new Dictionary<PublishedInput, (string Native, int Count)>();
            var ids = SteerIds(frozen);
            foreach (var row in rows)
                if (row.SessionId == scope.Root &&
                    UpdateMetadata.Text(row.Update["sessionUpdate"]) is "user_message" or "user_message_chunk" &&
                    !MatchEcho(row, frozen, ids, matches)) return null;
            seen = new(seen, StringComparer.Ordinal);
            foreach (var (input, match) in matches)
                if (match.Count != input.Blocks.Length || !seen.Add(match.Native)) return null;
        }

        SqliteNativeIngressStore.DialogueData? data = null;
        if (inputs.Length != 0)
        {
            if (reuse && previous!.Chain == chain) data = previous.Data;
            else
            {
                var json = reuse ? previous!.Data!.Json :
                    JsonSerializer.Serialize(frozen, DialogueJson.Default.PublishedInputArray);
                data = new(json, ChainDigest(scope, chain, json));
            }
        }
        // No SQLite, sidecar reads or JSON work while publication is blocked.
        await gate.WaitAsync(ct);
        try
        {
            if (Retired || !ReferenceEquals(inputs, nativeInputs) || revision != Interlocked.Read(ref nativeReceiptVersion) ||
                published() is not { } cursor || cursor != checkpoint && cursor != boundary) return null;
            return new(checkpoint, boundary, chain, inputs, revision, frozen, seen, data);
        }
        finally { gate.Release(); }
    }
}
