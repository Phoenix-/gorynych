using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    readonly Lock nativeParentNoticeGate = new();

    // A published local-native capture was sealed before publication. Recover its producer
    // ACK before deciding whether an assignment needs a fallback wake. The producer lease
    // prevents stealing an active capture; on failure the obligation remains pending.
    ReportInfo RecoverPublishedLocalNative(ReportInfo report)
    {
        if (report.ProducerAck || report.Status == "reserved" || report.Identity.Cause != ReportCause.Native ||
            !report.Identity.TurnKey.StartsWith("native:local:", StringComparison.Ordinal)) return report;
        reports.AcknowledgeProducer(report.ReportId);
        var recovered = reports.GetReport(report.ReportId);
        if (recovered.Status == "pending") QueueReportDelivery(recovered.ReportId);
        return recovered;
    }

    bool RetainReportWhenNoticeAlreadyQueued(ReportInfo report)
    {
        var identity = report.Identity;
        if (!(identity.Cause == ReportCause.Native || identity.Cause == ReportCause.Spawn &&
              identity.TurnKey.StartsWith("shared-peer:", StringComparison.Ordinal)) || identity.AssignmentOutcome is null ||
            identity.AssignmentId is not { } assignment || identity.AssignmentGeneration is not { } generation) return false;
        lock (nativeParentNoticeGate)
        {
            var spawn = store.Get(identity.Child)?.SpawnAssignment;
            string? disposition;
            if ((string?)spawn?["assignmentId"] == assignment)
            {
                var noticeKey = identity.AssignmentRevision is null ? generation : generation + ":" + identity.AssignmentRevision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var notice = spawn?["parentNotices"]?[noticeKey];
                disposition = (string?)notice?["outcome"] == identity.AssignmentOutcome && (string?)notice?["summary"] == identity.AssignmentSummary
                    ? (string?)notice?["disposition"] : null;
                if (disposition is null) store.CompleteSpawnParentNotice(identity.Child, assignment, generation, "report", identity.AssignmentOutcome, identity.AssignmentSummary, identity.AssignmentRevision);
            }
            else
            {
                disposition = mailbox.AssignmentParentNoticeDisposition(assignment, generation, identity.AssignmentOutcome, identity.AssignmentSummary, identity.AssignmentRevision);
                if (disposition is null) mailbox.ResolveAssignmentParentNotice(assignment, generation, "report", identity.AssignmentOutcome, identity.AssignmentSummary, identity.AssignmentRevision);
            }
            if (disposition != "notice") return false;
            reports.SetDisposition(report.ReportId, "retained", "Assignment outcome notice already queued");
            return true;
        }
    }

    internal void ReconcileSpawnParentNotices(string? parent = null)
    {
        lock (nativeParentNoticeGate)
        {
            foreach (var child in store.All())
            {
                if (child.Deleted || child.SpawnAssignment?["parentNotices"] is not JsonObject notices) continue;
                foreach (var (noticeKey, value) in notices)
                {
                    if (value is not JsonObject notice || (string?)notice["state"] != "pending" ||
                        (string?)notice["assignmentId"] is not { } assignment || (string?)notice["parent"] is not { } target ||
                        parent is not null && parent != target || (string?)notice["outcome"] is not { } outcome ||
                        (string?)notice["summary"] is not { } summary) continue;
                    var generation = (string?)notice["generation"] ?? noticeKey; var revision = (long?)notice["revision"];
                    if (localNativeReports.TryGetValue(child.SessionId, out var active) && active.Assignment == assignment && active.Generation == generation) continue;
                    try
                    {
                        var latest = reports.LatestAssignmentReport(assignment, generation, target, child.SessionId, "spawn", outcome, summary, revision);
                        if (latest is not null && RecoverPublishedLocalNative(reports.GetReport(latest)) is { ProducerAck: true } published && published.Identity is { } recorded &&
                            recorded.AssignmentOutcome == outcome && recorded.AssignmentSummary == summary)
                        {
                            store.CompleteSpawnParentNotice(child.SessionId, assignment, generation, "report", revision: revision);
                            continue;
                        }
                        var keyInput = assignment + "\n" + generation + (revision is null ? "" : "\n" + revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant();
                        var text = $"[Assignment outcome · child session {child.SessionId} · assignment {assignment} · generation {generation}] {outcome}: {summary}";
                        mailbox.Accept("assignment-outcome-" + key, "service", target, text, assignmentOutcomeNotice: new JsonObject {
                            ["source"] = "spawn", ["assignmentId"] = assignment, ["generation"] = generation, ["child"] = child.SessionId, ["outcome"] = outcome });
                        store.CompleteSpawnParentNotice(child.SessionId, assignment, generation, "notice", revision: revision);
                        QueueMailbox(target);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                    { ServiceLog.Warn($"assignment notice for {child.SessionId} waits: {e.Message}"); }
                }
            }
            foreach (var item in mailbox.PendingAssignmentParentNotices())
            {
                if ((string?)item["assignmentId"] is not { } assignment || (string?)item["parent"] is not { } target ||
                    parent is not null && parent != target || (string?)item["child"] is not { } child ||
                    (string?)item["notice"]?["generation"] is not { } generation || (string?)item["notice"]?["outcome"] is not { } outcome ||
                    (string?)item["notice"]?["summary"] is not { } summary) continue;
                var revision = (long?)item["notice"]?["revision"];
                if (localNativeReports.TryGetValue(child, out var active) && active.Assignment == assignment && active.Generation == generation) continue;
                try
                {
                    var latest = reports.LatestAssignmentReport(assignment, generation, target, child, "delegation", outcome, summary, revision);
                    var carried = latest is not null && RecoverPublishedLocalNative(reports.GetReport(latest)) is { ProducerAck: true } published && published.Identity is { } recorded &&
                        recorded.AssignmentOutcome == outcome && recorded.AssignmentSummary == summary;
                    if (mailbox.ResolveAssignmentParentNotice(assignment, generation, carried ? "report" : "notice", revision: revision) && !carried)
                        QueueMailbox(target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                { ServiceLog.Warn($"assignment notice for {child} waits: {e.Message}"); }
            }
        }
    }
}
