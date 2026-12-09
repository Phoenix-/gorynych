using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    readonly Lock nativeParentNoticeGate = new();

    bool RetainNativeReportWhenNoticeAlreadyQueued(ReportInfo report)
    {
        var identity = report.Identity;
        if (identity.Cause != ReportCause.Native || identity.AssignmentOutcome is null ||
            identity.AssignmentId is not { } assignment || identity.AssignmentGeneration is not { } generation) return false;
        lock (nativeParentNoticeGate)
        {
            var spawn = store.Get(identity.Child)?.SpawnAssignment;
            string? disposition;
            if ((string?)spawn?["assignmentId"] == assignment)
            {
                var notice = spawn?["parentNotices"]?[generation];
                disposition = (string?)notice?["outcome"] == identity.AssignmentOutcome && (string?)notice?["summary"] == identity.AssignmentSummary
                    ? (string?)notice?["disposition"] : null;
                if (disposition is null) store.CompleteSpawnParentNotice(identity.Child, assignment, generation, "report", identity.AssignmentOutcome, identity.AssignmentSummary);
            }
            else
            {
                disposition = mailbox.AssignmentParentNoticeDisposition(assignment, generation, identity.AssignmentOutcome, identity.AssignmentSummary);
                if (disposition is null) mailbox.ResolveAssignmentParentNotice(assignment, generation, "report", identity.AssignmentOutcome, identity.AssignmentSummary);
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
                foreach (var (generation, value) in notices)
                {
                    if (value is not JsonObject notice || (string?)notice["state"] != "pending" ||
                        (string?)notice["assignmentId"] is not { } assignment || (string?)notice["parent"] is not { } target ||
                        parent is not null && parent != target || (string?)notice["outcome"] is not { } outcome ||
                        (string?)notice["summary"] is not { } summary) continue;
                    if (localNativeReports.TryGetValue(child.SessionId, out var active) && active.Assignment == assignment && active.Generation == generation) continue;
                    try
                    {
                        var latest = reports.LatestAssignmentReport(assignment, generation, target, child.SessionId, "spawn", outcome, summary);
                        if (latest is not null && reports.GetReport(latest) is { ProducerAck: true } published && published.Identity is { } recorded &&
                            recorded.AssignmentOutcome == outcome && recorded.AssignmentSummary == summary)
                        {
                            store.CompleteSpawnParentNotice(child.SessionId, assignment, generation, "report");
                            continue;
                        }
                        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(assignment + "\n" + generation))).ToLowerInvariant();
                        var text = $"[Assignment outcome · child session {child.SessionId} · assignment {assignment} · generation {generation}] {outcome}: {summary}";
                        mailbox.Accept("assignment-outcome-" + key, "service", target, text, assignmentOutcomeNotice: new JsonObject {
                            ["assignmentId"] = assignment, ["generation"] = generation, ["child"] = child.SessionId, ["outcome"] = outcome });
                        store.CompleteSpawnParentNotice(child.SessionId, assignment, generation, "notice");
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
                if (localNativeReports.TryGetValue(child, out var active) && active.Assignment == assignment && active.Generation == generation) continue;
                try
                {
                    var latest = reports.LatestAssignmentReport(assignment, generation, target, child, "delegation", outcome, summary);
                    var carried = latest is not null && reports.GetReport(latest) is { ProducerAck: true } published && published.Identity is { } recorded &&
                        recorded.AssignmentOutcome == outcome && recorded.AssignmentSummary == summary;
                    if (mailbox.ResolveAssignmentParentNotice(assignment, generation, carried ? "report" : "notice") && !carried)
                        QueueMailbox(target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                { ServiceLog.Warn($"assignment notice for {child} waits: {e.Message}"); }
            }
        }
    }
}
