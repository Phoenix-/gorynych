using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    static JsonObject ReportIdentityJson(ReportIdentity i) => new()
    {
        ["turnKey"] = i.TurnKey, ["child"] = i.Child, ["parent"] = i.Parent,
        ["cause"] = i.Cause.ToString().ToLowerInvariant(), ["promptId"] = i.PromptId,
        ["assignmentId"] = i.AssignmentId, ["assignmentGeneration"] = i.AssignmentGeneration, ["messageId"] = i.MessageId,
        ["assignmentOutcome"] = i.AssignmentOutcome, ["assignmentSummary"] = i.AssignmentSummary,
        ["assignmentRevision"] = i.AssignmentRevision,
        ["hostId"] = i.HostId, ["hostGeneration"] = i.HostGeneration, ["legacyCapture"] = i.LegacyCapture,
    };

    static JsonObject? ReportDeliveryJson(ReportDeliveryClaim? delivery) => delivery is null ? null : new JsonObject
    {
        ["attemptId"] = delivery.AttemptId, ["parent"] = delivery.Parent, ["messageId"] = delivery.MessageId,
        ["promptId"] = delivery.PromptId, ["route"] = delivery.Route, ["hostId"] = delivery.HostId,
        ["hostGeneration"] = delivery.HostGeneration, ["dispatchStarted"] = delivery.DispatchStarted,
        ["receiptAckPending"] = delivery.ReceiptAckPending, ["receiptConflict"] = delivery.ReceiptConflict,
        ["receiptReleaseReason"] = delivery.ReceiptReleaseReason,
        ["continuation"] = delivery.Continuation?.Diagnostic(),
        ["assignmentStatus"] = delivery.AssignmentStatus,
    };

    static (string? Cursor, int Limit) ReportQuery(JsonRpcRequest request, bool read)
    {
        if (request.Params is not JsonObject args) throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected report parameters");
        foreach (var property in args)
            if (property.Key != "_meta" && property.Key != "cursor" && property.Key != "limit" && !(read && property.Key == "reportId"))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "Unknown report parameter: " + property.Key);
        string? cursor = null;
        if (args.TryGetPropertyValue("cursor", out var c))
        {
            if (c is not JsonValue cv || !cv.TryGetValue<string>(out cursor) || string.IsNullOrWhiteSpace(cursor))
                throw new JsonRpcException(JsonRpcException.InvalidParams, "cursor must be a nonempty string");
        }
        int limit = read ? 4096 : 50;
        if (args.TryGetPropertyValue("limit", out var l) && (l is not JsonValue lv || !lv.TryGetValue<int>(out limit)))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "limit must be an integer");
        if (limit < (read ? 4 : 1) || limit > (read ? 16384 : 100))
            throw new JsonRpcException(JsonRpcException.InvalidParams, read ? "limit must be 4..16384 UTF-8 bytes" : "limit must be 1..100");
        return (cursor, limit);
    }

    internal JsonNode ReadReport(JsonRpcRequest request)
    {
        var peer = MailboxPeer(request);
        var query = ReportQuery(request, true);
        var id = RequiredMailboxText(request.Params, "reportId");
        try
        {
            var page = reports.Read(id, peer, query.Cursor, query.Limit);
            var result = new JsonObject
            {
                ["reportId"] = page.ReportId, ["identity"] = ReportIdentityJson(page.Identity),
                ["text"] = page.Text, ["nextCursor"] = page.NextCursor, ["totalBytes"] = page.TotalBytes,
                ["hasText"] = page.HasText, ["outcome"] = page.NativeOutcome, ["error"] = page.Error,
                ["cancelReason"] = page.NativeOutcome is "cancelled" or "interrupted" ? page.CancelReason : null,
                ["incompleteReason"] = page.IncompleteReason, ["captureConfidenceReason"] = page.CaptureConfidenceReason,
                ["deliveryStatus"] = page.Status, ["deliveryReason"] = page.DispositionReason, ["delivery"] = ReportDeliveryJson(page.Delivery),
                ["sharedSteerUnconfirmed"] = page.SharedSteerUnconfirmed,
            };
            if (page.SteeredMessages is { } messages)
                result["steeredMessages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["messageId"] = m.MessageId, ["sender"] = m.Sender }).ToArray());
            return result;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException or KeyNotFoundException)
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Report unavailable, expired, not accessible, or invalid page: " + e.Message);
        }
    }

    internal JsonNode ListReports(JsonRpcRequest request)
    {
        var peer = MailboxPeer(request);
        var query = ReportQuery(request, false);
        try
        {
            var page = reports.List(peer, query.Cursor, query.Limit);
            var items = new JsonArray();
            foreach (var r in page.Items)
                items.Add((JsonNode)new JsonObject { ["reportId"] = r.ReportId, ["identity"] = ReportIdentityJson(r.Identity),
                    ["deliveryStatus"] = r.Status, ["deliveryReason"] = r.DispositionReason, ["delivery"] = ReportDeliveryJson(r.Delivery),
                    ["producerAcknowledged"] = r.ProducerAck, ["outcome"] = r.Identity.Cause == ReportCause.Native && r.Outcome == "cancelled" ? "interrupted" : r.Outcome, ["error"] = r.Error,
                    ["hasText"] = r.HasText, ["incompleteReason"] = r.IncompleteReason,
                    ["captureConfidenceReason"] = r.CaptureConfidenceReason, ["totalBytes"] = r.TotalBytes });
            return new JsonObject { ["items"] = items, ["nextCursor"] = page.NextCursor };
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException or KeyNotFoundException)
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Cannot list reports: " + e.Message);
        }
    }

    JsonObject ReportDeliveryStatus()
    {
        try
        {
            int pending = 0, blocked = 0, uncertain = 0, failed = 0, archived = 0, unavailable = 0, ackPending = 0, receiptConflict = 0;
            var reasons = new JsonArray();
            string? cursor = null;
            do
            {
                var page = reports.Inventory(cursor, 100); cursor = page.NextCursor;
                foreach (var report in page.Items)
                {
                    if (report.Delivery?.ReceiptAckPending == true) ackPending++;
                    if (report.Delivery?.ReceiptConflict == true) receiptConflict++;
                    if (report.Status is "pending" or "claimed" or "accepted")
                    {
                        pending++;
                        var recipient = report.Identity.Parent is { } parentId ? store.Get(parentId) : null;
                        if (recipient is null || recipient.Deleted) { blocked++; unavailable++; }
                        else if (recipient.Archived) { blocked++; archived++; }
                    }
                    else if (report.Status == "uncertain") uncertain++;
                    else if (report.Status == "failed") failed++;
                    if (report.Status is "uncertain" or "failed" && report.DispositionReason is { Length: > 0 } reason && reasons.Count < 5)
                    {
                        var end = Math.Min(reason.Length, 256);
                        if (end < reason.Length && char.IsHighSurrogate(reason[end - 1])) end--;
                        reasons.Add((JsonNode)new JsonObject { ["reportId"] = report.ReportId, ["status"] = report.Status,
                            ["reason"] = reason[..end], ["truncated"] = end < reason.Length });
                    }
                }
            } while (cursor is not null);
            return new JsonObject { ["pending"] = pending, ["blocked"] = blocked, ["uncertain"] = uncertain, ["failed"] = failed,
                ["blockedReasons"] = new JsonObject { ["recipientArchived"] = archived, ["recipientUnavailable"] = unavailable }, ["reasons"] = reasons,
                ["receiptAckPending"] = ackPending, ["receiptConflict"] = receiptConflict,
                ["note"] = "Live note completion requires matching native receipt evidence; unresolved handoffs are not replayed." };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            return new JsonObject { ["failure"] = "Report inventory unavailable: " + e.Message };
        }
    }

    // A service-started turn reserves its report before the child can close the
    // assignment. Freeze the independently recorded state on the delivery attempt.
    internal string? ReportAssignmentStatus(ReportIdentity identity)
    {
        if (identity.AssignmentOutcome is not null || identity.AssignmentId is not { } id ||
            identity.AssignmentGeneration is not { } generation || identity.Parent is not { } parent) return null;
        try
        {
            var state = store.Get(identity.Child)?.SpawnAssignment;
            if ((string?)state?["assignmentId"] != id) state = mailbox.FindAssignment(id, parent);
            if ((string?)state?["generation"] != generation || (string?)state?["parent"] != parent ||
                (string?)state?["child"] != identity.Child) return null;
            return (string?)state?["status"] is "completed" or "failed" or "blocked" or "cancelled" ? (string?)state["status"] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or System.Text.Json.JsonException) { return null; }
    }

    // Both queued and receipt-backed live delivery use the same bounded envelope.
    internal string ReportEnvelope(string id, string peer, ContinuationEvidence? continuation = null, string? assignmentStatus = null)
    {
        var page = reports.Read(id, peer, limit: 16384);
        var preview = reports.Preview(id, peer);
        var inserted = "";
        if (page.SteeredMessages is { Count: > 0 } messages)
        {
            var list = ReportStore.LimitPreview(string.Join(", ", messages.Select(m => $"{m.MessageId} (from {m.Sender})")));
            inserted = "Steered messages: " + list.Text + (list.Truncated ? " [truncated; see read_report]" : "") + ". ";
        }
        var origin = page.Identity.Cause == ReportCause.Native
            ? "The agent started this turn itself, not in reply to a parent message. " : "";
        if (page.SharedSteerUnconfirmed) origin += "Your message was journaled into this peer-started turn; its receipt by the agent is not confirmed. ";
        var status = page.Delivery is null ? assignmentStatus : page.Delivery.AssignmentStatus;
        if (status is not null)
            origin += $"Assignment status at report preparation: {status}. Use read_assignment for the current status and summary. ";
        if ((page.Delivery?.Continuation ?? continuation) is { } observation)
            origin += observation.Guidance();
        if (page.Identity.AssignmentOutcome is { } assignmentOutcome)
            origin += $"Assignment outcome: {assignmentOutcome}; summary: {page.Identity.AssignmentSummary}. ";
        return $"[Report · from session_id {page.Identity.Child} · your child session · report_id {id}] " + origin +
            (status is null ? "Per-turn result; not assignment completion. " : "Per-turn result. ") +
            $"Cause: {page.Identity.Cause}; assignment: {page.Identity.AssignmentId ?? "unknown"}; " +
            $"message: {page.Identity.MessageId ?? "unknown"}; native outcome: {page.NativeOutcome}; " +
            (page.NativeOutcome is "cancelled" or "interrupted" ? $"cancelReason: {page.CancelReason}; " : "") + $"native error: {page.Error ?? "none"}. " +
            inserted + $"Has text: {preview.HasText}; preview truncated: {preview.Truncated}; " +
            $"capture incomplete: {page.IncompleteReason ?? "none"}; confidence: {page.CaptureConfidenceReason ?? "confirmed"}. " +
            $"Use read_report with report_id {id} and follow nextCursor for the exact retained result. " +
            "This comes from the child session, not from the user. " + PeersServer.ReportGuidance + " " +
            $"If it is still your immediate child, use send_message with session_id \"{page.Identity.Child}\" to continue already user-authorized work. " +
            $"For ordinary discussion, use send_message.\n{preview.Text}";
    }
}
