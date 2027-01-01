using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

// Only the isolated clean-restart experiment sets VerifyHostJournalForTests.
// Never infer a journal gap from a difference between two host sequence numbers.
internal sealed partial class SessionFeed
{
    internal sealed record JournalRepair(HostJournalCheckpoint Prior, string? ObservedFile);
    internal volatile JournalRepair? PendingJournalRepair;
    long invalidThrough;

    internal void CheckHostJournal(SessionRecord? saved)
    {
        if (saved is null) return;
        var prior = saved.JournalCheckpoint;
        if (prior is null && saved.HostSeen is null && saved.OtherHostSeen is not { Count: > 0 }) return;
        prior ??= HostJournalCheckpoint.Unknown;
        invalidThrough = prior.InvalidThrough;
        string? actual = null;
        try { actual = Journal.HostFileDigest(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ServiceLog.Warn($"{SessionId}: could not check the journal ({e.GetType().Name})"); }
        if (actual is not null && actual == prior.FileDigest) return;
        PendingJournalRepair = new(prior, actual);
    }

    internal HostJournalCheckpoint CheckpointForRestart(HostJournalCheckpoint? previous)
    {
        // An unsuccessful or as yet unattempted recovery must never bless the suspect file.
        if (PendingJournalRepair is { } pending) return pending.Prior;
        try
        {
            var next = Journal.Checkpoint(Interlocked.Read(ref invalidThrough), previous);
            // Without a position advance there is no evidence for a new file.
            // Keep the last known boundary so the next open detects the loss.
            if (previous is not null && next.Position <= previous.Position && next.FileDigest != previous.FileDigest)
                return previous;
            return next;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ServiceLog.Warn($"{SessionId}: could not checkpoint the journal ({e.GetType().Name})");
            return HostJournalCheckpoint.Unknown;
        }
    }

    internal static JsonRpcException RecoveryUnavailable() => new(JsonRpcException.InternalError,
        "Cannot verify the cached history against a full replay from the adapter.");

    internal void CheckJournalPosition(long? after)
    {
        if (after is > 0 && (PendingJournalRepair is not null || after <= Interlocked.Read(ref invalidThrough)))
            throw new JsonRpcException(JsonRpcException.InvalidParams,
                "This replay position belongs to an earlier journal. Request history from the start.");
    }

    internal async Task RebuildJournalAsync(JournalRepair repair, (List<JsonObject> Rows, string Digest) plan,
        DateTimeOffset now, Func<bool> current, Func<HostJournalCheckpoint, bool> save, CancellationToken ct)
    {
        await gate.WaitAsync(ct, "RebuildJournal");
        try
        {
            bool Ready() => !Retired && !AgentTurnRunning && !HasBackgroundWork && Asking == 0 &&
                PendingRequests == 0 && Clients().Length == 0 && !HasReplayTails() && !Journal.Trimmed &&
                !Journal.ReplayGap && PendingJournalRepair == repair && current();
            if (!Ready()) throw RecoveryUnavailable();
            // The file can be ahead too, e.g. after a previous replacement
            // whose SQLite commit failed. Retire both old position ranges.
            var floor = Math.Max(repair.Prior.Position, Journal.LastPosition);
            Journal.RebuildFromReplay(plan.Rows, now, floor, repair.ObservedFile!);
            // The file is already published at fresh positions. A crash or failed
            // write here leaves the old digest in force on restart.
            var next = Journal.Checkpoint(floor);
            if (next.TextDigest != plan.Digest || next.Position <= next.InvalidThrough || !Ready() || !save(next))
                throw RecoveryUnavailable();
            Interlocked.Exchange(ref invalidThrough, next.InvalidThrough);
            PendingJournalRepair = null;
        }
        finally { gate.Release(); }
    }
}

public sealed partial class SessionStore
{
    // Do not publish the new position range in memory until SQLite acknowledges
    // it. A normal best-effort Update retains its changes on failure.
    internal bool CommitJournalRepair(SessionRecord observed, HostJournalCheckpoint expected,
        HostJournalCheckpoint next, string? seen, List<string>? others)
    {
        lock (writeGate)
        lock (gate)
        {
            sqlite.EnsureCertain();
            if (!records.TryGetValue(observed.SessionId, out var current) || current.Deleted ||
                current.Agent != observed.Agent || current.JournalCheckpoint != expected ||
                current.SwitchedOpenPending || current.HostPrompts is { Count: > 0 }) return false;
            var candidate = Clone(current);
            candidate.JournalCheckpoint = next;
            candidate.HostSeen = seen;
            candidate.OtherHostSeen = others;
            CommitRecordChange(current, candidate);
            return true;
        }
    }
}

public sealed partial class Conductor
{
    // The host and the clean stop can agree about what was taken even when
    // the file at restart is different. Only acknowledge that exact boundary
    // with the feed already fenced against serving the damaged copy.
    bool CanRecoverUnloaded(SessionRecord record, string stamp, string digest)
    {
        if (record.HostSeen != stamp || record.SwitchedOpenPending || record.HostPrompts is { Count: > 0 } ||
            record.JournalCheckpoint is not { TextDigest: { Length: 64 }, Messages: > 0 } prior ||
            prior.Position <= prior.InvalidThrough || prior.FileDigest != digest) return false;
        var feed = Feed(record.SessionId);
        return !feed.Retired && feed.PendingJournalRepair is { ObservedFile: not null } repair &&
            repair.Prior == prior && !feed.Journal.Trimmed && !feed.Journal.ReplayGap;
    }

    // One recovery for competing readers. Never wait for a running turn, move a
    // session, take a writer away from an active owner or send input to recover.
    async Task<(JsonRpcConnection Rpc, JsonObject? Opened)?> RecoverHostJournalAsync(SessionRecord record,
        SessionFeed feed, List<McpServer>? servers, SessionOpenTiming timing, CancellationToken ct)
    {
        var host = HostOf(record);
        await host.AwaitHostOfAsync(record, ct);
        await feed.OpenGate.WaitAsync(ct);
        try
        {
            if (feed.PendingJournalRepair is not { } repair) return null;
            if (repair.ObservedFile is null || repair.Prior.TextDigest is null ||
                repair.Prior.Position <= repair.Prior.InvalidThrough || repair.Prior.Messages <= 0 ||
                feed.Retired || feed.TurnRunning || feed.HasBackgroundWork || feed.Asking > 0 || feed.PendingRequests > 0 ||
                feed.Clients().Length != 0 || feed.Journal.Trimmed || feed.Journal.ReplayGap ||
                record.SwitchedOpenPending || record.HostPrompts is { Count: > 0 } || !feed.TurnGate.Wait(0))
                throw SessionFeed.RecoveryUnavailable();
            try
            {
                var on = host.RouteOf(record.SessionId);
                var rpc = on?.Rpc ?? await host.OpenTargetAsync(record.SessionId, ct, timing);
                try
                {
                    if (!host.IsUpstreamV2(rpc) || !host.CanLoad || !host.ApplyOpenState(record.SessionId, rpc, () => true))
                        throw SessionFeed.RecoveryUnavailable();
                    var import = new HostHistoryImport(repair);
                    var opened = await OpenAsync(host, rpc, record, ct, servers, forceLoad: true, timing: timing, import: import);
                    if (import.Staged is not { } plan) throw SessionFeed.RecoveryUnavailable();
                    bool Current() => !rpc.IsClosed && host.RouteOf(record.SessionId)?.Rpc == rpc;
                    bool Save(HostJournalCheckpoint next)
                    {
                        var seen = feed.LastTakenFromHost ?? record.HostSeen;
                        return store.CommitJournalRepair(record, repair.Prior, next, seen, feed.OtherHostCursors(seen));
                    }
                    await feed.RebuildJournalAsync(repair, plan, options.Time.GetUtcNow(), Current, Save, ct);
                    if (!Current()) throw SessionFeed.RecoveryUnavailable();
                    return (rpc, opened);
                }
                finally { if (on is null) host.DoneOpening(rpc); }
            }
            finally { feed.TurnGate.Release(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ServiceLog.Warn($"{record.SessionId}: journal recovery failed ({e.GetType().Name})");
            throw SessionFeed.RecoveryUnavailable();
        }
        finally { feed.OpenGate.Release(); }
    }

    // Only the explicit recovery call can stage a replacement. A parallel
    // ordinary load must never fall back to aligning against the damaged copy.
    sealed class HostHistoryImport(SessionFeed.JournalRepair repair)
    {
        public SessionFeed.JournalRepair Repair => repair;
        public (List<JsonObject> Rows, string Digest)? Staged { get; private set; }

        public void Stage(List<JsonObject> updates, bool dropped, string displayName)
        {
            if (dropped || HostJournalCheckpoint.Text(updates, repair.Prior).Digest is not { } digest)
                throw SessionFeed.RecoveryUnavailable();
            var plan = HistoryCatchUp.Make([], updates, HistoryCatchUp.Replayed.All, displayName);
            if (plan.Kind != HistoryCatchUp.Kind.Append || plan.Trimmed ||
                HostJournalCheckpoint.Text(plan.Updates).Digest != digest)
                throw SessionFeed.RecoveryUnavailable();
            Staged = (plan.Updates, digest);
        }
    }
}
