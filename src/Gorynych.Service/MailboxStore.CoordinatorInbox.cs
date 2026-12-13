using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    static bool IsPending(JsonObject item) => (bool?)item["delivered"] != true;

    internal static bool IsCoordinatorNotice(JsonObject item) => (bool?)item["coordinatorNotice"] == true;

    internal static bool IsCoordinatorItem(JsonObject item) => IsCoordinatorNotice(item);

    IEnumerable<JsonObject> CoordinatorNotices(JsonObject? snapshot = null) => (snapshot ?? assignments)
        .SelectMany(pair => new[] { pair.Value?["coordinatorPreviousNotice"], pair.Value?["coordinatorNotice"] }.OfType<JsonObject>());

    static JsonObject? NoticeForSequence(JsonObject? assignment, long? sequence) =>
        new[] { assignment?["coordinatorPreviousNotice"], assignment?["coordinatorNotice"] }
            .OfType<JsonObject>().FirstOrDefault(notice => (long?)notice["sequence"] == sequence);


    internal IReadOnlyList<JsonObject> ReadManagedQueue(string recipient, int limit, bool includeNotices = true)
    {
        lock (gate)
        {
            if (sqlite is not null)
                return MergeMailboxRows(PendingSqliteRows(recipient), includeNotices ? CoordinatorSqliteRows(recipient) : [])
                    .Where(item => includeNotices || item["assignmentOutcomeNotice"] is null)
                    .Take(limit).Select(item => item.DeepClone().AsObject()).ToArray();
            return entries.OfType<JsonObject>().Concat(includeNotices ? CoordinatorNotices() : [])
                .Where(item => (string?)item["recipient"] == recipient && IsPending(item) &&
                    (includeNotices || item["assignmentOutcomeNotice"] is null))
                .OrderBy(item => (long)item["sequence"]!).Take(limit)
                .Select(item => item.DeepClone().AsObject()).ToArray();
        }
    }

    static IEnumerable<JsonObject> MergeMailboxRows(IEnumerable<JsonObject> left, IEnumerable<JsonObject> right)
    {
        using var a = left.GetEnumerator(); using var b = right.GetEnumerator();
        var hasA = a.MoveNext(); var hasB = b.MoveNext();
        while (hasA || hasB)
        {
            if (!hasB || hasA && (long)a.Current["sequence"]! <= (long)b.Current["sequence"]!)
            { yield return a.Current; hasA = a.MoveNext(); }
            else { yield return b.Current; hasB = b.MoveNext(); }
        }
    }

    internal JsonObject? PendingParentStopLift(string recipient, string parent, long after)
    {
        lock (gate) return (sqlite is null ? entries.OfType<JsonObject>() : PendingSqliteRows(recipient)).FirstOrDefault(item =>
            (string?)item["recipient"] == recipient && (string?)item["sender"] == parent &&
            (long?)item["sequence"] > after && IsPending(item) &&
            ((bool?)item["parentMessage"] == true || (bool?)item["spawnAssignment"] == true) &&
            item["replyTo"] is null)?.DeepClone().AsObject();
    }

    static void SetCoordinatorNotice(string assignmentId, JsonObject assignment, long sequence, string kind)
    {
        var generation = (string)assignment["generation"]!;
        if (assignment["coordinatorNotice"] is JsonObject current && IsPending(current) && (bool?)current["started"] == true)
        {
            if (assignment["coordinatorPreviousNotice"] is JsonObject previous && IsPending(previous))
                throw new InvalidOperationException("Previous coordinator handoff is unresolved");
            assignment["coordinatorPreviousNotice"] = current.DeepClone();
        }
        assignment["coordinatorNotice"] = new JsonObject
        {
            ["id"] = $"assignment-{generation}-{sequence}", ["sequence"] = sequence,
            ["sender"] = "service", ["recipient"] = (string?)assignment["parent"],
            ["assignmentId"] = assignmentId, ["assignmentGeneration"] = generation,
            ["assignmentRevision"] = (long?)assignment["revision"], ["assignee"] = (string?)assignment["child"],
            ["coordinatorNotice"] = true, ["kind"] = kind, ["status"] = (string?)assignment["status"],
            ["text"] = kind is "outcome" or "blocked" ? (string?)assignment["summary"] : null,
            ["reportId"] = (string?)assignment["outcomeReportId"] ?? (string?)assignment["latestReportId"],
            ["delivered"] = false, ["delivery"] = "queued",
        };
    }

    // Producer acknowledgement proves only the retained report, not the hosted
    // prompt boundary or the current route. The normal terminal path records those.
    internal bool RecordCoordinatorReport(string id, string generation, string child, string parent, string reportId,
        bool terminalNotEnded = false)
    {
        lock (gate)
        {
            if (assignments[id] is not JsonObject current || (bool?)current["coordinatorLifecycle"] != true ||
                (string?)current["generation"] != generation || (string?)current["child"] != child ||
                (string?)current["parent"] != parent) return false;
            if ((string?)current["latestReportId"] == reportId && (bool?)current["coordinatorReportObserved"] == true &&
                (!terminalNotEnded || (bool?)current["coordinatorFallbackIssued"] == true || !StillNeedsOutcome(current))) return true;
            var copy = PrepareMap(assignments); var item = copy[id]!.AsObject();
            var latest = (string?)item["latestReportId"];
            // Never let a delayed ACK replace a later allocation. A foreign or
            // unorderable incarnation is not authority to rewrite this pointer.
            var advance = latest is null || latest == reportId ||
                ReportStore.TryCompareReportOrder(reportId, latest, out var order) && order > 0;
            if (advance) item["latestReportId"] = reportId;
            item["coordinatorReportObserved"] = true;
            var sequence = next;
            if (terminalNotEnded && StillNeedsOutcome(item) && item["coordinatorNotice"] is null &&
                (bool?)item["coordinatorFallbackIssued"] != true)
            {
                SetCoordinatorNotice(id, item, ++sequence, "report_only"); item["coordinatorFallbackIssued"] = true;
            }
            else if (advance && item["coordinatorNotice"] is JsonObject notice && IsPending(notice) && (bool?)notice["started"] != true &&
                item["outcomeReportId"] is null) notice["reportId"] = reportId;
            Save(PrepareEntryChanges(), sequence, assigned: copy);
            return true;
        }
    }

    // Used only on service restart, when a retained report outlived the exact
    // in-memory terminal boundary. It is not evidence of a successful turn.
    internal bool RecoverCoordinatorReportWithoutBoundary(string id, string generation, string child, string parent)
    {
        lock (gate)
        {
            if (assignments[id] is not JsonObject item || (bool?)item["coordinatorLifecycle"] != true ||
                (string?)item["generation"] != generation || (string?)item["child"] != child || (string?)item["parent"] != parent ||
                (bool?)item["coordinatorReportObserved"] != true || (bool?)item["coordinatorInitialTurnSettled"] == true ||
                (bool?)item["coordinatorFallbackIssued"] == true ||
                item["coordinatorNotice"] is not null || !StillNeedsOutcome(item)) return false;
            var copy = PrepareMap(assignments); var updated = copy[id]!.AsObject();
            SetCoordinatorNotice(id, updated, next + 1, "report_only"); updated["coordinatorFallbackIssued"] = true;
            Save(PrepareEntryChanges(), next + 1, assigned: copy); return true;
        }
    }

    internal bool RecordCoordinatorUnsupervisedTurn(string id, string generation, string child, string parent) =>
        RecordCoordinatorInitialTurn(id, generation, child, parent, supervision: false);

    internal bool RecordCoordinatorInitialTurn(string id, string generation, string child, string parent, bool supervision, string? hostId = null, string? hostGeneration = null, long? routeEpoch = null, bool fallbackAllowed = true)
    {
        lock (gate)
        {
            if (assignments[id] is not JsonObject current || (bool?)current["coordinatorLifecycle"] != true ||
                (string?)current["generation"] != generation || (string?)current["child"] != child ||
                (string?)current["parent"] != parent) return false;
            var issue = fallbackAllowed && (bool?)current["coordinatorImplicitNoticeOptOut"] != true && !supervision && StillNeedsOutcome(current) && current["coordinatorNotice"] is null &&
                (bool?)current["coordinatorFallbackIssued"] != true;
            var upgradesLegacyMarker = supervision && routeEpoch is not null && (long?)current["coordinatorRouteEpoch"] is null;
            if (!issue && !upgradesLegacyMarker && (bool?)current["coordinatorInitialTurnSettled"] == true) return false;
            var copy = PrepareMap(assignments); var item = copy[id]!.AsObject();
            item["coordinatorInitialTurnSettled"] = true;
            if (!fallbackAllowed) item["coordinatorImplicitNoticeOptOut"] = true;
            if (supervision) { item["coordinatorHostId"] = hostId; item["coordinatorHostGeneration"] = hostGeneration; item["coordinatorRouteEpoch"] = routeEpoch; }
            var sequence = next;
            if (issue)
            {
                SetCoordinatorNotice(id, item, ++sequence, "unsupervised");
                item["coordinatorFallbackIssued"] = true;
            }
            Save(PrepareEntryChanges(), sequence, assigned: copy);
            return issue;
        }
    }

    // A stable, capacity-bounded inventory. Callers recheck exact identity under gate.
    internal JsonObject[] CoordinatorSupervisionInventory(bool includeReportOnly = false)
    {
        lock (gate)
            return assignments.Where(p => p.Value is JsonObject item && (bool?)item["coordinatorLifecycle"] == true &&
                    ((bool?)item["coordinatorInitialTurnSettled"] == true || includeReportOnly && (bool?)item["coordinatorReportObserved"] == true) &&
                    (bool?)item["coordinatorFallbackIssued"] != true && (bool?)item["coordinatorImplicitNoticeOptOut"] != true &&
                    StillNeedsOutcome(item))
                .Select(p => { var item = p.Value!.DeepClone().AsObject(); item["assignmentId"] = p.Key; return item; }).ToArray();
    }

    static bool StillNeedsOutcome(JsonObject item) => (string?)item["status"] == "open";

    static void RemoveUnstartedCoordinatorEscalation(JsonObject item)
    {
        if (item["coordinatorNotice"] is JsonObject notice && (string?)notice["kind"] is not ("outcome" or "blocked") &&
            IsPending(notice) && (bool?)notice["started"] != true)
            item.Remove("coordinatorNotice");
    }

    // Every member of the batch is claimed in the same mailbox publication. A lost reply
    // or restart after the claim leaves every member uncertain and ineligible for replay.
    internal bool TryStartCoordinatorBatch(IReadOnlyList<JsonObject> batch) => WriteCoordinatorBatch(batch, "handoff_started");

    internal void CompleteCoordinatorBatch(IReadOnlyList<JsonObject> batch) => WriteCoordinatorBatch(batch, "delivered");

    bool WriteCoordinatorBatch(IReadOnlyList<JsonObject> batch, string disposition)
    {
        lock (gate)
        {
            var starting = disposition == "handoff_started";
            var entryCopy = PrepareEntryChanges();
            var assignmentCopy = PrepareMap(assignments);
            var changed = false;
            foreach (var expected in batch)
            {
                var id = (string)expected["id"]!;
                var item = IsCoordinatorNotice(expected)
                    ? NoticeForSequence(assignmentCopy[(string)expected["assignmentId"]!] as JsonObject, (long?)expected["sequence"])
                    : entryCopy.Find(id);
                if (item is null || (long?)item["sequence"] != (long?)expected["sequence"] ||
                    (string?)item["recipient"] != (string?)expected["recipient"] || !IsPending(item) ||
                    starting && (!JsonNode.DeepEquals(item, expected) || (bool?)item["started"] == true))
                {
                    if (starting) return false;
                    continue; // an in-flight notice can be superseded by a newer assignment outcome
                }

                if (!IsCoordinatorNotice(expected)) item = entryCopy.Edit(item);
                item[starting ? "started" : "delivered"] = true;
                if (IsCoordinatorNotice(item)) item["delivery"] = disposition;
                changed = true;
            }
            if (changed) Save(entryCopy, next, assigned: assignmentCopy);
            return changed;
        }
    }

    internal void FailCoordinatorNotice(JsonObject expected, string reason, bool uncertain)
    {
        lock (gate)
        {
            var id = (string)expected["assignmentId"]!;
            if (NoticeForSequence(assignments[id] as JsonObject, (long?)expected["sequence"]) is not { } item || !IsPending(item)) return;
            var copy = PrepareMap(assignments);
            var notice = NoticeForSequence(copy[id] as JsonObject, (long?)expected["sequence"])!;
            notice["error"] = reason.Length <= 1024 ? reason : reason[..1024];
            notice["delivery"] = uncertain && (bool?)notice["started"] == true ? "uncertain" : "failed";
            notice["delivered"] = true;
            Save(PrepareEntryChanges(), next, assigned: copy);
        }
    }
}
