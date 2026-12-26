using Gorynych.Service.Hosts;
using Cursor = Gorynych.Service.NativeIngress.Cursor;
using HybridPrefix = Gorynych.Service.SqliteNativeIngressStore.HybridPrefix;
using HybridTurn = Gorynych.Service.SqliteNativeIngressStore.HybridTurn;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    internal sealed partial class NativeWriter
    {
        // The ordinary journal subscriber is already open. Observing it
        // confers no right to replay, attach a client or dispatch a prompt.
        internal async Task<bool> ObservePrefixAsync(SessionFeed feed, CancellationToken ct)
        {
            if (!CaptureHybrid || scope.Adapter != "codex-acp" || scope.Root != feed.SessionId ||
                !Current() || store.ReadHybridPrefix(scope) is not { } saved ||
                await NativeHostRead.SampleAsync(host, link, scope.Root, ct) is not { } sample ||
                !NativeHybridPreview.MatchesRestart(saved, sample)) return false;
            var preview = new Preview(saved.Preview.Previous, sample);
            if (await ExtensionAsync(preview, ct) is not { Rows.Length: 0 } check || check.End != sample.Next)
                return false;
            ct.ThrowIfCancellationRequested();
            return Admit(preview, link.Rpc, () => !ct.IsCancellationRequested &&
                feed.ObservePrefix(this, saved, preview));
        }

        internal async Task<NativeCommitResult> AppendTurnAsync(SessionFeed feed, CancellationToken ct)
        {
            if (!CaptureHybrid || scope.Root != feed.SessionId || !Current() ||
                feed.Clients().Where(c => c.Hybrid is { } candidate && candidate.Owner == this && candidate.Feed == feed).ToArray()
                    is not [var client] || client.Hybrid is not { } capture || capture.Owner != this || capture.Feed != feed)
                return NativeCommitResult.Conflict;
            return await capture.AppendAsync(client, store, scope, token, ct);
        }
    }
}

internal sealed partial class SessionFeed
{
    internal bool ObservePrefix(Writer writer, HybridPrefix saved, Writer.Preview preview)
    {
        if (!gate.TryEnter()) return false;
        try
        {
            lock (clientsGate)
            {
                if (retired || HasSuccessorInput || AgentTurnRunning || TurnGate.CurrentCount != 1 ||
                    Asking != 0 || PendingRequests != 0 || replayTails.Count != 0 ||
                    clients.Count != 1 || clients.First() is not { IsV2: true, Hybrid: null } client ||
                    client.Rpc.IsClosed || !client.Held.Contains(SessionId) || !writer.Owns(preview.Sample.Next))
                    return false;
                client.Hybrid = new HybridCapture(this, writer, preview, null)
                    { Predecessor = saved.Digest, PreviousEnd = saved.Turns[^1].End };
                return true;
            }
        }
        finally { gate.Release(); }
    }

    internal sealed partial class HybridCapture
    {
        internal string? Predecessor { get; set; }
        internal Cursor? PreviousEnd { get; set; }
        readonly SemaphoreSlim append = new(1, 1);
        NativeRangeProof? committed;
        Cursor? end;

        // Explicit diagnostic step between completed turns. Keep the same
        // predecessor on uncertain I/O. Never rebase a stale observation.
        internal async Task<NativeCommitResult> AppendAsync(ClientConnection client, SqliteNativeIngressStore store,
            NativeScope scope, Guid token, CancellationToken ct)
        {
            if (!await append.WaitAsync(0, ct)) return NativeCommitResult.Conflict;
            try
            {
                var start = Preview.Sample.Next;
                if (await Owner.ExtensionAsync(Preview, ct) is not { } extension)
                    return NativeCommitResult.Gap;
                var after = end ?? start;
                int skip = committed?.Count ?? 0;
                if (committed != null && NativeRangeProof.Create(start.Position, after,
                        extension.Rows.Take(skip).ToArray()) != committed) return NativeCommitResult.Gap;

                // Only the first overlapping turn was drained before attachment.
                var initial = end == null ? First : null;
                HybridTurn? turn;
                await Feed.gate.WaitAsync(ct);
                try
                {
                    if (Feed.Retired || client.Rpc.IsClosed || client.Hybrid != this ||
                        !Feed.Clients().Contains(client) || Interlocked.Read(ref Feed.nativeReceiptVersion) != 0 ||
                        !Owner.Owns(extension.End)) return NativeCommitResult.Conflict;
                    turn = initial ?? Snapshot(extension, after, skip);
                }
                finally { Feed.gate.Release(); }

                if (turn == null || turn.End != extension.End ||
                    !NativeHybridPreview.Covers(after, turn.Source, turn.Wire, turn.Binding))
                    return NativeCommitResult.Conflict;
                var proof = NativeRangeProof.Create(start.Position, extension.End, extension.Rows);
                if (initial != null && proof != NativeRangeProof.Create(start.Position, turn.End, turn.Source))
                    return NativeCommitResult.Conflict;

                ct.ThrowIfCancellationRequested();
                var result = PreviousEnd is { } previous
                    ? store.AppendHybridSegment(scope, token, Preview, Predecessor!, previous, turn)
                    : store.AppendHybrid(scope, token, Preview, Predecessor, turn);
                if (result is not (NativeCommitResult.Committed or NativeCommitResult.Unchanged)) return result;

                // Read back the actual head digest. Another advance, even a
                // valid one, cannot authorize this collector to skip a turn.
                if (store.ReadHybridPrefix(scope) is not { } saved || saved.Turns[^1].End != turn.End ||
                    !saved.LatestPreview.SameAs(Preview)) return NativeCommitResult.Conflict;
                lock (frames)
                {
                    if (initial == null)
                    {
                        if (frames.Count != turn.Wire.Length || binding != turn.Binding) invalid = true;
                        frames.Clear();
                        binding = null;
                        remaining = ReplayTailMaxBytes;
                    }
                    Predecessor = saved.Digest;
                    PreviousEnd = null;
                    committed = proof;
                    end = turn.End;
                }
                return result;
            }
            finally { append.Release(); }
        }
    }
}
