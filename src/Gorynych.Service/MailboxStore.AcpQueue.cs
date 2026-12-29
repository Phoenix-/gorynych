using System.Text.Json.Nodes;

namespace Gorynych.Service;

// Private coordination experiment. Only the separate ACP client in the
// tests creates these claims. The normal worker and Session Runtime never do.
internal sealed partial class MailboxStore
{
    internal sealed record AcpAssignment(string Id, string Generation, long Revision, string Parent, string Child);
    internal sealed record AcpClaim(string Id, long Sequence, string Recipient, string Agent, string Key,
        AcpAssignment? Assignment = null);

    static bool AcpReportPinned(JsonObject row) => row["acpSubmission"] is JsonObject attempt &&
        (attempt["reservingReport"] is not null || attempt["pendingReport"] is not null);

    // The message and assignment have independent retention limits. Keep
    // the same generation resolvable even if its outcome is already final.
    bool AcpReportNeedsAssignment(string id, long sequence) =>
        sqlitePositions.TryGetValue(id, out var index) && entries[index] is JsonObject source &&
        (long?)source["sequence"] == sequence && (string?)source["assignmentId"] == id && AcpReportPinned(source);

    internal static AcpClaim? AcpClaimOf(JsonObject row)
    {
        if (row["acpSubmission"] is not JsonObject submission || (bool?)row["started"] != true ||
            (string?)submission["agent"] is not { Length: > 0 } agent || (string?)submission["key"] is not { Length: > 0 } key)
            return null;
        var id = (string)row["id"]!;
        var recipient = (string)row["recipient"]!;
        AcpAssignment? assignment = null;
        if (row["assignmentId"] is not null || submission["revision"] is not null)
        {
            if ((string?)row["assignmentId"] != id || (bool?)row["delegation"] != true ||
                (string?)row["assignmentGeneration"] is not { Length: > 0 } generation ||
                (long?)submission["revision"] is not { } revision) return null;
            assignment = new(id, generation, revision, (string)row["sender"]!, recipient);
        }
        return new(id, (long)row["sequence"]!, recipient, agent, key, assignment);
    }

    // The test coordinator supplies the authorized parent-child pair.
    // A letter or ordinary send permission cannot establish that relationship.
    internal bool AcpAssignmentCurrentForTests(AcpAssignment task, long sequence, bool started = false)
    {
        lock (gate)
            return SqliteEntry(task.Id, task.Child) is { } row && IsPending(row) &&
                (long?)row["sequence"] == sequence && (string?)row["sender"] == task.Parent &&
                (bool?)row["delegation"] == true && (bool?)row["spawnAssignment"] != true &&
                (string?)row["assignmentId"] == task.Id && (string?)row["assignmentGeneration"] == task.Generation &&
                assignments[task.Id] is JsonObject item && (string?)item["source"] == "delegation" &&
                (bool?)item["coordinatorLifecycle"] != true && (long?)item["sequence"] == sequence &&
                (string?)item["parent"] == task.Parent && (string?)item["child"] == task.Child &&
                (string?)item["generation"] == task.Generation && (long?)item["revision"] == task.Revision &&
                (string?)item["status"] == "open" && (string?)item["delivery"] == (started ? "started" : "queued");
    }

    // Only the queue head. A delegation or a report notice also needs
    // the corresponding grant from the separate coordinator.
    internal AcpClaim? ClaimAcpHeadForTests(string recipient, string agent, long sequence,
        AcpAssignment? task = null, string? notice = null, bool steer = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        lock (gate)
        {
            var head = PendingSqliteRows(recipient).FirstOrDefault();
            if (head is null || (long?)head["sequence"] != sequence || (string?)head["delivery"] != (steer ? "steer" : "queue") ||
                steer && (task is not null || notice is not null) ||
                (bool?)head["started"] == true || head["queueReason"] is not null ||
                head["acpSubmission"] is not null || head["machineOrigin"] is not null ||
                head["assignmentOutcomeNotice"] is not null ||
                (bool?)head["parentMessage"] == true || (bool?)head["approvedFullAccess"] == true ||
                (bool?)head["forcedQueue"] == true || IsCoordinatorNotice(head) ||
                (string?)head["sender"] is not { Length: > 0 } sender || sender == "service" ||
                sender.StartsWith("outside:", StringComparison.Ordinal))
                return null;

            var id = (string)head["id"]!;
            if (task is null
                ? head["assignmentId"] is not null || (bool?)head["delegation"] == true
                : task.Id != id || task.Child != recipient || !AcpAssignmentCurrentForTests(task, sequence))
                return null;

            if (notice is null)
            {
                if (id.StartsWith("report-", StringComparison.Ordinal)) return null;
            }
            else if (task is not null || id != "report-" + notice || (string?)head["replyTo"] is not { } original ||
                SqliteEntry(original, sender) is not { } source || (string?)source["sender"] != recipient ||
                (string?)source["acpSubmission"]?["pendingReport"] != notice ||
                source["acpSubmission"]?["reportId"] is not null) return null;

            var claim = new AcpClaim(id, sequence, recipient, agent, Guid.NewGuid().ToString(), task);
            var submission = new JsonObject { ["agent"] = agent, ["key"] = claim.Key };
            if (task is not null) submission["revision"] = task.Revision;
            if (notice is not null) submission["pendingReport"] = notice;
            return TryMarkStartedSqlite(id, recipient, sequence, null, true, null, null, 0, null, submission) ? claim : null;
        }
    }

    // A replacement coordinator can invalidate the writer while its
    // successful COMMIT is still returning. Never use that stale cache
    // to authorize transport, even if the cached task still looks open.
    internal bool AcpClaimCurrentForTests(AcpClaim claim)
    {
        lock (gate)
            return sqlite.IsCurrent() && SqliteEntry(claim.Id, claim.Recipient) is { } row &&
                IsPending(row) && AcpClaimOf(row) == claim && row["acpSubmission"]!["messageId"] is null &&
                (claim.Assignment is null || AcpAssignmentCurrentForTests(claim.Assignment, claim.Sequence, started: true));
    }

    // The report manifest lock is held by the caller. A terminal notice
    // releases the body to ordinary retention only after the source attempt
    // remembers the exact report. Evicting that body cannot renew publication.
    internal bool BeginAcpReportForTests(AcpClaim attempt)
    {
        lock (gate)
        {
            if (!sqlite.IsCurrent() || AcpReportSource(attempt) is not { } source) return false;
            var submission = source["acpSubmission"]!;
            if (submission["reportId"] is not null || submission["pendingReport"] is not null) return false;
            if ((bool?)submission["reservingReport"] == true) return true;
            // Keep the exact task across the gap between the two stores.
            // A retry can bind the original reservation by the attempt key.
            var changes = PrepareEntryChanges();
            changes.Edit(source)["acpSubmission"]!["reservingReport"] = true;
            SaveSqliteChanges(changes, next, trimmedThrough);
            return sqlite.IsCurrent();
        }
    }

    JsonObject? AcpReportSource(AcpClaim attempt) =>
        attempt.Assignment is not null && SqliteEntry(attempt.Id, attempt.Recipient) is { } source &&
        AcpClaimOf(source) == attempt && (bool?)source["delivered"] == true &&
        source["error"] is null && source["handoffUncertain"] is null &&
        (string?)source["acpSubmission"]?["messageId"] is { Length: > 0 } ? source : null;

    // Until the report owner records the terminal disposition the source
    // remains the only proof linking this input to its report reservation.
    internal void PinAcpReportForTests(AcpClaim attempt, string report)
    {
        lock (gate)
        {
            if (!sqlite.IsCurrent() || AcpReportSource(attempt) is not { } source)
                throw new InvalidOperationException("Missing current delegation.");
            var submission = source["acpSubmission"]!;
            if ((string?)(submission["pendingReport"] ?? submission["reportId"]) is { } bound)
            {
                if (bound != report) throw new InvalidOperationException("Conflicting report reservation.");
                return;
            }
            if ((bool?)submission["reservingReport"] != true)
                throw new InvalidOperationException("Missing source for this reservation.");
            var changes = PrepareEntryChanges();
            var pin = changes.Edit(source)["acpSubmission"]!.AsObject();
            pin.Remove("reservingReport");
            pin["pendingReport"] = report;
            SaveSqliteChanges(changes, next, trimmedThrough);
        }
    }

    // Only the durable receipt can release this pin. A lost body or a
    // successful replay by itself is insufficient.
    internal bool ReleaseAcpReportForTests(AcpClaim attempt, string report)
    {
        lock (gate)
        {
            if (!sqlite.IsCurrent() || AcpReportSource(attempt) is not { } source ||
                (string?)source["acpSubmission"]!["reportId"] != report) return false;
            if (source["acpSubmission"]!["pendingReport"] is null) return true;
            if ((string?)source["acpSubmission"]!["pendingReport"] != report) return false;
            var changes = PrepareEntryChanges();
            changes.Edit(source)["acpSubmission"]!.AsObject().Remove("pendingReport");
            SaveSqliteChanges(changes, next, trimmedThrough);
            return true;
        }
    }

    internal bool SettleAcpNoticeForTests(AcpClaim attempt, string report, long sequence, string agent)
    {
        lock (gate)
        {
            if (!sqlite.IsCurrent() || AcpReportSource(attempt) is not { } source)
                throw new InvalidOperationException("Missing current delegation.");
            if ((string?)source["acpSubmission"]!["reportId"] is { } bound)
            {
                if (bound != report) throw new InvalidOperationException("Conflicting report.");
                return true;
            }

            var notice = SqliteEntry("report-" + report, attempt.Assignment!.Parent);
            if (notice is null || (long?)notice["sequence"] != sequence ||
                (string?)notice["sender"] != attempt.Recipient || (string?)notice["replyTo"] != attempt.Id ||
                (bool?)notice["delivered"] != true || AcpClaimOf(notice) is not { Assignment: null } sent ||
                (string?)source["acpSubmission"]!["pendingReport"] != report ||
                (string?)notice["acpSubmission"]?["pendingReport"] != report || sent.Agent != agent) return false;

            var changes = PrepareEntryChanges();
            changes.Edit(source)["acpSubmission"]!["reportId"] = report;
            changes.Edit(notice)["acpSubmission"]!.AsObject().Remove("pendingReport");
            SaveSqliteChanges(changes, next, trimmedThrough);
            return sqlite.IsCurrent() && (string?)AcpReportSource(attempt)?["acpSubmission"]?["reportId"] == report;
        }
    }

    // Called only after the previous writer has stopped. A missing reply
    // cannot justify a resend, even when the question appears in replay.
    internal bool InterruptAcpClaimForTests(AcpClaim claim)
    {
        lock (gate)
        {
            var row = SqliteEntry(claim.Id, claim.Recipient);
            if (row is null || AcpClaimOf(row) != claim || row["acpSubmission"]!["messageId"] is not null)
                return false;
            return MarkFailedSqlite(claim.Id, claim.Recipient, "ACP insertion is uncertain after interruption.",
                (string)row["sender"]!, true, claim.Sequence, false);
        }
    }

    // A reply binds one user ID. Complete only after observing that ID in
    // the addressed transcript. A lost write acknowledgement may be retried
    // against exactly the same claim without calling the agent again.
    internal bool RecordAcpReplyForTests(AcpClaim claim, string messageId) =>
        UpdateAcpClaim(claim, messageId, observed: false);

    internal bool ConfirmAcpInsertionForTests(AcpClaim claim, string messageId) =>
        UpdateAcpClaim(claim, messageId, observed: true);

    bool UpdateAcpClaim(AcpClaim claim, string messageId, bool observed)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return false;
        lock (gate)
        {
            var row = SqliteEntry(claim.Id, claim.Recipient);
            if (row is null || AcpClaimOf(row) != claim || row["error"] is not null) return false;
            var recorded = (string?)row["acpSubmission"]!["messageId"];
            if (observed && recorded is null || recorded is not null && recorded != messageId) return false;
            if (!IsPending(row)) return recorded == messageId;
            if (!observed && recorded is not null) return true;
            // Each plain letter gets its own submission. Refuse an ID
            // already bound to another retained letter on this address.
            if (!observed && entries.OfType<JsonObject>().Any(other =>
                    (string?)other["recipient"] == claim.Recipient &&
                    (string?)other["acpSubmission"]?["agent"] == claim.Agent &&
                    (string?)other["acpSubmission"]?["messageId"] == messageId)) return false;
            var changes = PrepareEntryChanges();
            var copy = changes.Edit(row);
            if (observed) copy["delivered"] = true;
            else copy["acpSubmission"]!["messageId"] = messageId;
            // Observation settles the insertion without changing the outcome.
            // A cancellation after dispatch can coexist with an observed input.
            if (claim.Assignment is { } task && (assignments[task.Id] is not JsonObject item ||
                (string?)item["generation"] != task.Generation || (long?)item["sequence"] != claim.Sequence ||
                (string?)item["parent"] != task.Parent || (string?)item["child"] != task.Child ||
                (string?)item["delivery"] != "started")) return false;
            SaveSqliteChanges(changes, next, trimmedThrough,
                observed && claim.Assignment is not null ? WithAssignmentDelivery(claim.Id, "delivered") : null);
            return true;
        }
    }
}
