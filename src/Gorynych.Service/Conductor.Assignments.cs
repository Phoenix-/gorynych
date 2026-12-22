using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    JsonObject PublicAssignment(JsonObject state, bool includeDiagnostic = false)
    {
        var result = new JsonObject
        {
            ["source"] = state["source"]?.DeepClone(), ["assignmentId"] = state["assignmentId"]?.DeepClone(),
            ["parent"] = state["parent"]?.DeepClone(), ["child"] = state["child"]?.DeepClone(),
            ["generation"] = state["generation"]?.DeepClone(), ["status"] = state["status"]?.DeepClone(), ["revision"] = state["revision"]?.DeepClone(),
            ["delivery"] = state["delivery"]?.DeepClone(), ["summary"] = state["summary"]?.DeepClone(),
            ["outcomeReportId"] = state["outcomeReportId"]?.DeepClone(),
        };
        if ((string?)state["child"] is { } heldChild && store.Get(heldChild)?.Hold?.Owner == "user")
            result["childStatus"] = "held (stopped by the user)";
        else if ((string?)state["child"] is { } parentHeldChild && store.Get(parentHeldChild)?.Hold?.Owner == "parent")
            result["childStatus"] = "held (stopped by its parent)";
        if (includeDiagnostic)
        {
            result["diagnostic"] = AssignmentDiagnostic(state);
            result["latestReportId"] = reports.LatestAssignmentReport((string)state["assignmentId"]!, (string)state["generation"]!,
                (string)state["parent"]!, (string)state["child"]!, (string)state["source"]!);
            if (state["coordinatorNotice"] is JsonObject notice)
                result["outcomeNotification"] = new JsonObject {
                    ["kind"] = notice["kind"]?.DeepClone(),
                    ["delivery"] = notice["delivery"]?.DeepClone() ?? JsonValue.Create(
                        (bool?)notice["delivered"] == true ? "delivered" : (bool?)notice["started"] == true ? "uncertain" : "queued") };
        }
        return result;
    }

    string? VisibleCoordinatorReport(string? reportId, string? assignment, string? generation, string? parent, string? child)
    {
        if (reportId is null || assignment is null || generation is null || parent is null || child is null) return null;
        try
        {
            var report = reports.GetReport(reportId); var identity = report.Identity;
            return report.ProducerAck && (identity.Cause == ReportCause.Delegation || identity.Cause == ReportCause.Reply &&
                identity.ReplyWaitId is not null && identity.ReplyWaitSequence is > 0 && identity.ReplyMessageSequence is > 0) && !identity.LegacyCapture &&
                identity.AssignmentId == assignment && identity.AssignmentGeneration == generation &&
                identity.Parent == parent && identity.Child == child ? reportId : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or System.Text.Json.JsonException) { return null; }
    }


    // This is a read-only projection, not a scheduler and not a claim about task success.
    JsonObject AssignmentDiagnostic(JsonObject assignment)
    {
        var status = (string?)assignment["status"]; var delivery = (string?)assignment["delivery"];
        var reason = status switch
        {
            "completed" => "terminal_completed", "failed" => "terminal_failed", "cancelled" => "terminal_cancelled",
            "blocked" => "explicit_blocked", _ => null,
        };
        if (reason is null && status != "open") reason = "assignment_status_unknown";
        reason ??= delivery switch
        {
            "queued" => "assignment_queued", "started" or "uncertain" => "assignment_handoff_unconfirmed",
            "failed" or "not_started" or "suppressed" => "assignment_delivery_failed", "delivered" => null,
            _ => "assignment_delivery_unknown",
        };
        // Session activity is deliberately separate: it may be an unrelated turn or job.
        // An idle default is not authoritative evidence that this assignment was abandoned.
        var observed = new JsonObject { ["route"] = "unavailable", ["state"] = "unknown", ["background"] = "unknown",
            ["scope"] = "session_only", ["freshness"] = "unverified" };
        if ((string?)assignment["child"] is { } child && store.Get(child) is { Deleted: false } record &&
            agents.TryGetValue(record.Agent, out var host) && host.RouteOf(child) is not null && feeds.TryGetValue(child, out var feed))
        {
            var activity = feed.Activity.Snapshot(); var state = (string?)activity["state"];
            observed["route"] = "connected";
            if (state is "running" or "requires_action") observed["state"] = state;
            if (activity["background"] is JsonArray full && full.Count > 0 || activity["backgroundKnown"] is JsonArray partial && partial.Count > 0)
                observed["background"] = "present";
        }
        if ((string?)assignment["child"] is { } recipient)
            observed["continuation"] = ObserveContinuation(recipient).Diagnostic();
        // Read both ephemeral facts together while route publication/removal is excluded.
        // The assignment itself remains the participant-scoped durable snapshot read above.
        (bool Terminal, bool LoadedIdle) proof = (false, false);
        if ((string?)assignment["source"] == "delegation" && delivery == "delivered" &&
            (string?)assignment["assignmentId"] is { } assignmentId && (string?)assignment["generation"] is { } generation &&
            (string?)assignment["child"] is { } session && store.Get(session) is { Deleted: false } owner &&
            agents.TryGetValue(owner.Agent, out var agent) && feeds.TryGetValue(session, out var assignmentFeed))
            proof = agent.OnCurrentRoute(session, null, link => link.HostId is null ? (false, false) :
                assignmentFeed.InitialAssignmentEvidence(link.Rpc, assignmentId, generation), (false, false));
        var initialTurn = proof.Terminal ? "terminal_observed" : "unknown";
        var foregroundIdle = proof.LoadedIdle ? "loaded_idle_observed" : "unknown";
        return new JsonObject { ["reasonCode"] = reason ?? "no_correlated_execution", ["execution"] = "unknown",
            ["initialTurn"] = initialTurn, ["foregroundIdle"] = foregroundIdle, ["sessionActivity"] = observed };
    }

    static JsonObject AssignmentParams(JsonRpcRequest request, params string[] allowed)
    {
        if (request.Params is not JsonObject args || args.Any(p => p.Key != "_meta" && !allowed.Contains(p.Key, StringComparer.Ordinal)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid assignment parameters");
        return args;
    }

    static (string Source, string Id) AssignmentIdentity(JsonObject args)
    {
        var source = RequiredMailboxText(args, "source"); var id = RequiredMailboxText(args, "assignmentId");
        if (source is not ("spawn" or "delegation") || id.Length > 256)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "source must be spawn or delegation and assignmentId must be bounded");
        return (source, id);
    }

    JsonObject? AssignmentFor(string source, string id, string actor) => source == "spawn"
        ? store.FindSpawnAssignment(id, actor) : mailbox.FindAssignment(id, actor);

    internal JsonObject ReadAssignment(JsonRpcRequest request)
    {
        var actor = MailboxPeer(request); var args = AssignmentParams(request, "source", "assignmentId");
        var (source, id) = AssignmentIdentity(args);
        var item = AssignmentFor(source, id, actor) ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Assignment unavailable or not accessible");
        return PublicAssignment(item, includeDiagnostic: true);
    }

    internal JsonObject ListAssignments(JsonRpcRequest request)
    {
        var actor = MailboxPeer(request); var args = AssignmentParams(request, "cursor", "limit");
        var limit = 50;
        if (args.TryGetPropertyValue("limit", out var n) && (n is not JsonValue v || !v.TryGetValue<int>(out limit) || limit is < 1 or > 100))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "limit must be 1..100");
        string? afterSource = null, afterId = null;
        if (args.TryGetPropertyValue("cursor", out var raw))
        {
            try
            {
                if (raw is not JsonValue cv || !cv.TryGetValue<string>(out var cursor) || cursor.Length > 4096) throw new FormatException();
                var node = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(cursor))) as JsonObject ?? throw new FormatException();
                if ((string?)node["actor"] != actor || (string?)node["source"] is not ("spawn" or "delegation") ||
                    (string?)node["id"] is not { Length: > 0 and <= 256 }) throw new FormatException();
                afterSource = (string)node["source"]!; afterId = (string)node["id"]!;
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException)
            { throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid assignment cursor"); }
        }
        var items = store.SpawnAssignmentViews(actor).Concat(mailbox.AssignmentViews(actor))
            .Where(a => afterSource is null || string.CompareOrdinal((string?)a["source"], afterSource) > 0 ||
                ((string?)a["source"] == afterSource && string.CompareOrdinal((string?)a["assignmentId"], afterId) > 0))
            .OrderBy(a => (string?)a["source"], StringComparer.Ordinal).ThenBy(a => (string?)a["assignmentId"], StringComparer.Ordinal)
            .Take(limit + 1).ToArray();
        string? next = null;
        if (items.Length > limit)
        {
            var last = items[limit - 1];
            next = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JsonObject { ["actor"] = actor,
                ["source"] = (string?)last["source"], ["id"] = (string?)last["assignmentId"] }.ToJsonString()));
        }
        return new JsonObject { ["items"] = new JsonArray(items.Take(limit).Select(a => (JsonNode)PublicAssignment(a, includeDiagnostic: true)).ToArray()), ["nextCursor"] = next };
    }

    internal JsonObject UpdateAssignment(JsonRpcRequest request)
    {
        if (Draining) throw Restarting();
        var actor = MailboxPeer(request);
        var args = AssignmentParams(request, "source", "assignmentId", "expectedRevision", "operationId", "outcome", "summary", "reportId", "generation");
        var (source, id) = AssignmentIdentity(args);
        var operation = RequiredMailboxText(args, "operationId"); var outcome = RequiredMailboxText(args, "outcome");
        var itemForRevision = AssignmentFor(source, id, actor) ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Assignment unavailable or not accessible");
        var generation = args.ContainsKey("generation") ? RequiredMailboxText(args, "generation") :
            source == "spawn" ? store.SpawnOperationGeneration((string)itemForRevision["child"]!, id, actor, operation) ?? (string)itemForRevision["generation"]! :
            (string)itemForRevision["generation"]!;
        if (!Guid.TryParseExact(generation, "N", out _)) throw new JsonRpcException(JsonRpcException.InvalidParams, "generation must be the exact assignment generation");
        if (operation.Length > 256 || outcome is not ("completed" or "blocked" or "failed" or "open" or "cancelled"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid assignment operation");

        long revision;
        if (!args.ContainsKey("expectedRevision"))
        {
            var prior = source == "spawn"
                ? store.SpawnOperationRevision((string)itemForRevision["child"]!, id, actor, operation)
                : mailbox.AssignmentOperationRevision(id, actor, operation);
            revision = prior ?? (long)itemForRevision["revision"]!;
        }
        else if (args["expectedRevision"] is not JsonValue rev || !(rev.TryGetValue<long>(out revision) ||
            rev.TryGetValue<int>(out var small) && (revision = small) >= 0) || revision < 1)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "expectedRevision must be a positive integer");
        var summary = "";
        if (args.TryGetPropertyValue("summary", out var sm) && (sm is not JsonValue sv || !sv.TryGetValue<string>(out summary)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "summary must be text");
        if (summary.Length > 4096 || (outcome != "open" && string.IsNullOrWhiteSpace(summary)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "A bounded summary is required for this outcome");
        string? reportId = null;
        if (args.TryGetPropertyValue("reportId", out var r) && (r is not JsonValue rv || !rv.TryGetValue<string>(out reportId) ||
            string.IsNullOrWhiteSpace(reportId) || reportId.Length > 256 || outcome != "completed"))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "reportId is permitted only for completion");
        try
        {
            var item = AssignmentFor(source, id, actor) ?? throw new InvalidOperationException("Assignment unavailable or not accessible");
            var parent = (string)item["parent"]!; var child = (string)item["child"]!;
            JsonObject? retry = source == "spawn" ? store.RetrySpawnTransition(child, id, actor, revision, operation, outcome, summary, reportId, generation)
                : mailbox.RetryAssignmentTransition(id, actor, revision, operation, outcome, summary, reportId, generation);
            if (retry is not null)
            {
                if (source == "delegation") Track(Task.Run(() => QueueMailbox(parent)));
                return PublicAssignment(retry);
            }
            var changed = true;
            JsonObject Commit()
            {
                if (source == "spawn") return store.TransitionSpawnAssignment(child, id, actor, revision, operation, outcome, summary, reportId, generation, outcome == "cancelled" ? mailbox.LastSequence : null,
                    parentNotice: actor == child && store.Get(child) is { ReportToParent: true } owner && owner.ParentSessionId == parent && Feed(child).TurnGate.CurrentCount != 0);
                var transition = mailbox.TransitionAssignmentWithChange(id, actor, revision, operation, outcome, summary, reportId, generation,
                    parentNotice: actor == child && store.Get(child) is { ReportToParent: true } delegationOwner && delegationOwner.ParentSessionId == parent && Feed(child).TurnGate.CurrentCount != 0);
                changed = transition.Changed;
                return transition.Result;
            }
            var result = reportId is null ? Commit() : reports.WithAssignmentReport(reportId, actor, parent, child, id,
                generation, source == "spawn" ? ReportCause.Spawn : ReportCause.Delegation, Commit);
            if (changed && actor == child) ObserveNativeAssignmentOutcome(actor, id, generation, outcome, summary, (long)result["revision"]!);
            if (changed) ReconcileSpawnParentNotices(parent);
            if (source == "delegation" && changed) Track(Task.Run(() => QueueMailbox(parent)));
            return PublicAssignment(result);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            // Another identical caller can commit while this caller is acquiring the report
            // lock; if retention then evicts the report, its durable receipt still wins.
            if (reportId is not null)
            {
                try
                {
                    var current = AssignmentFor(source, id, actor);
                    if (current is not null)
                    {
                        var retry = source == "spawn" ? store.RetrySpawnTransition((string)current["child"]!, id, actor, revision, operation, outcome, summary, reportId, generation)
                            : mailbox.RetryAssignmentTransition(id, actor, revision, operation, outcome, summary, reportId, generation);
                        if (retry is not null)
                        {
                            if (source == "delegation") Track(Task.Run(() => QueueMailbox((string)current["parent"]!)));
                            return PublicAssignment(retry);
                        }
                    }
                }
                catch (InvalidOperationException) { }
            }
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Assignment transition unavailable: " + e.Message);
        }
    }
}
