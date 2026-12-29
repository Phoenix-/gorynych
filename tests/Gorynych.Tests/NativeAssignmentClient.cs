using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

// One existing, independently authorized parent and immediate child. The
// fixture acts as the authenticated tools caller. Neither role comes from
// a terminal event, a client-supplied header or an ACP subagent link.
internal sealed class NativeAssignmentClient(MailboxStore store, ReportStore reports, NativeMailRoute pair)
{
    internal JsonObject Delegate(NativeMailAddress actor, string id, string body)
    {
        if (actor != pair.Sender || !pair.LocalTo(actor.Machine))
            throw new UnauthorizedAccessException("Expected the enrolled parent.");
        if (id.StartsWith("report-", StringComparison.Ordinal))
            throw new InvalidOperationException("Reserved notice ID.");
        return store.Accept(id, pair.Sender.Participant, pair.Target.Participant, body, delegation: true);
    }

    internal MailboxStore.AcpAssignment Current(string id)
    {
        var parent = pair.Sender.Participant;
        if (store.FindAssignment(id, parent) is not { } item || (string?)item["source"] != "delegation" ||
            (string?)item["parent"] != parent || (string?)item["child"] != pair.Target.Participant)
            throw new InvalidOperationException("Unknown delegation for this pair.");
        return new(id, (string)item["generation"]!, (long)item["revision"]!, parent, pair.Target.Participant);
    }

    ReportIdentity ResultOf(MailboxStore.AcpClaim attempt)
    {
        if (attempt.Assignment is not { } task || attempt.Agent != pair.Target.Agent ||
            store.Find(attempt.Id) is not { } row || !pair.Owns(row) || MailboxStore.AcpClaimOf(row) != attempt ||
            (bool?)row["delivered"] != true || row["error"] is not null || row["handoffUncertain"] is not null ||
            (string?)row["acpSubmission"]?["messageId"] is not { Length: > 0 } ||
            Current(task.Id).Generation != task.Generation)
            throw new InvalidOperationException("No observed delegation for this attempt.");
        return new ReportIdentity(attempt.Key, task.Child, task.Parent, ReportCause.Delegation,
            PromptId: attempt.Key, AssignmentId: task.Id, MessageId: attempt.Id, AssignmentGeneration: task.Generation);
    }

    // The test producer explicitly supplies a short, complete turn result.
    // Reconcile an identical spool or publication without running another turn.
    internal string Publish(NativeMailAddress actor, MailboxStore.AcpClaim attempt, string nativeId, string text)
    {
        if (actor != pair.Target) throw new UnauthorizedAccessException("Expected the enrolled child.");
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 16384)
            throw new ArgumentException("Expected one bounded result.");
        var identity = ResultOf(attempt);
        if ((string?)store.Find(attempt.Id)!["acpSubmission"]?["messageId"] != nativeId)
            throw new InvalidOperationException("Wrong input for this result.");
        var reservation = reports.ReserveAcpReportForTests(identity, () => store.CanPublishAcpReportForTests(attempt));
        var id = reservation.ReportId;
        store.PinAcpReportForTests(attempt, id);
        if (reservation.Status == "reserved")
        {
            using var capture = reports.OpenCapture(id);
            if (Encoding.UTF8.GetByteCount(text) > capture.BodyLimit) throw new ArgumentException("Oversized result.");
            var saved = capture.Snapshot();
            if (saved.IncompleteReason is not null || saved.Error is not null ||
                saved.Sealed && saved.Outcome != "ended" || (saved.HasText || saved.Sealed) && saved.Text != text)
                throw new InvalidOperationException("Conflicting capture.");
            if (!saved.HasText) capture.Append(text);
            if (!saved.Sealed) capture.Seal("ended");
            reports.Commit(id, capture);
        }
        var result = reports.Read(id, actor.Participant, limit: 16384);
        if (result.Identity != identity || result.Outcome != "ended" || result.Error is not null ||
            result.IncompleteReason is not null || result.NextCursor is not null || result.Text != text)
            throw new InvalidOperationException("Conflicting result.");
        reports.AcknowledgeProducer(id);
        return id;
    }

    static string Notice(string report) =>
        $"A turn report is available. Use read_report with report_id {report} to read the retained result.";

    internal void ReconcileNotice(MailboxStore.AcpClaim attempt, string report)
    {
        var expected = ResultOf(attempt);
        try
        {
            if (reports.Read(report, expected.Child).Identity != expected)
                throw new InvalidOperationException("Report does not belong to this attempt.");
        }
        catch (KeyNotFoundException)
        {
            // Eviction may have won after the report disposition committed
            // but before releasing the already settled source.
            if (!store.ReleaseAcpReportForTests(attempt, report)) throw;
            return;
        }
        var retained = reports.TransferAcpNoticeForTests(report, expected, () =>
        {
            var entry = store.Accept("report-" + report, expected.Child, expected.Parent!, Notice(report), attempt.Id);
            if (entry["started"] is not null || (bool?)entry["delivered"] == true)
                throw new InvalidOperationException("Notice already dispatched before transfer.");
            return (long)entry["sequence"]!;
        }, sequence => store.SettleAcpNoticeForTests(attempt, report, sequence, pair.Sender.Agent));
        if (retained && !store.ReleaseAcpReportForTests(attempt, report))
            throw new InvalidOperationException("Missing settlement receipt.");
    }

    internal bool Ready(NativeMailRoute route, string report, JsonObject notice)
    {
        if (pair.Sender != route.Target || pair.Target != route.Sender || !route.Owns(notice) ||
            (string?)notice["id"] != "report-" + report || (string?)notice["text"] != Notice(report) ||
            (string?)notice["replyTo"] is not { } id || store.Find(id) is not { } task ||
            MailboxStore.AcpClaimOf(task) is not { } claim)
            return false;
        var expected = ResultOf(claim);
        return (long?)notice["sequence"] is { } sequence && reports.OwnsAcpNoticeForTests(report, expected, sequence) &&
            reports.Read(report, expected.Parent!).Identity == expected;
    }

    internal JsonObject Complete(NativeMailAddress actor, MailboxStore.AcpClaim attempt, string report,
        string operation, string summary)
    {
        if (actor != pair.Target) throw new UnauthorizedAccessException("Expected the enrolled child.");
        var expected = ResultOf(attempt);
        var task = attempt.Assignment!;
        if (reports.GetReport(report) is not { ProducerAck: true } info || info.Identity != expected)
            throw new InvalidOperationException("Wrong result for completion.");
        return reports.WithAssignmentReport(report, actor.Participant, task.Parent, task.Child,
            task.Id, task.Generation, ReportCause.Delegation, () =>
                store.TransitionAssignment(task.Id, actor.Participant, task.Revision, operation, "completed",
                    summary, report, task.Generation));
    }
}
