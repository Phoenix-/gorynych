using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    static string NoticeKey(string generation, long? revision) => revision is null ? generation :
        generation + ":" + revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    static JsonObject? AssignmentNotice(JsonObject item, string generation, long? revision) =>
        revision is null ? item["parentNotice"] as JsonObject : item["parentNotices"]?[NoticeKey(generation, revision)] as JsonObject;

    internal string? AssignmentParentNoticeDisposition(string id, string generation, string outcome, string? summary, long? revision = null)
    {
        lock (gate) return assignments[id] is JsonObject item && AssignmentNotice(item, generation, revision) is { } notice &&
            (string?)notice["generation"] == generation && (string?)notice["state"] == "sent" &&
            (string?)notice["outcome"] == outcome && (string?)notice["summary"] == summary
            ? (string?)notice["disposition"] : null;
    }

    internal JsonObject[] PendingAssignmentParentNotices()
    {
        lock (gate) return assignments.SelectMany(p =>
            ((p.Value?["parentNotices"] as JsonObject)?.Select(n => n.Value).OfType<JsonObject>() ?? [])
                .Concat(p.Value?["parentNotice"] is JsonObject legacy ? [legacy] : [])
                .Where(n => (string?)n["state"] == "pending")
                .Select(n => new JsonObject { ["assignmentId"] = p.Key, ["parent"] = p.Value?["parent"]?.DeepClone(),
                    ["child"] = p.Value?["child"]?.DeepClone(), ["notice"] = n.DeepClone() })).ToArray();
    }

    internal bool ResolveAssignmentParentNotice(string id, string generation, string disposition,
        string? expectedOutcome = null, string? expectedSummary = null, long? revision = null)
    {
        lock (gate)
        {
            if (assignments[id] is not JsonObject current || AssignmentNotice(current, generation, revision) is not { } pending ||
                (string?)pending["state"] != "pending" || (string?)pending["generation"] != generation || expectedOutcome is not null &&
                ((string?)pending["outcome"] != expectedOutcome || (string?)pending["summary"] != expectedSummary)) return false;
            var copy = assignments.DeepClone().AsObject(); var item = copy[id]!.AsObject();
            var notice = AssignmentNotice(item, generation, revision)!; var sequence = next; var trimmed = trimmedThrough;
            var messages = entries.DeepClone().AsArray();
            if (disposition == "notice")
            {
                var keyInput = id + "\n" + generation + (revision is null ? "" : "\n" + revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant();
                var noticeId = "assignment-outcome-" + key;
                if (!messages.OfType<JsonObject>().Any(m => (string?)m["id"] == noticeId))
                {
                    while (messages.Count >= capacity)
                    {
                        var evict = messages.OfType<JsonObject>().FirstOrDefault(PeerTurnEvictable) ?? throw new InvalidOperationException("Mailbox storage is full");
                        trimmed = Math.Max(trimmed, (long)evict["sequence"]!); messages.Remove(evict);
                    }
                    var child = (string)item["child"]!; var outcome = (string)notice["outcome"]!;
                    messages.Add((JsonNode)new JsonObject { ["id"] = noticeId, ["sequence"] = ++sequence, ["sender"] = "service", ["recipient"] = (string)item["parent"]!,
                        ["text"] = $"[Assignment outcome · child session {child} · assignment {id} · generation {generation}] {outcome}: {notice["summary"]}",
                        ["delivered"] = false, ["delivery"] = "queue", ["assignmentOutcomeNotice"] = new JsonObject { ["assignmentId"] = id,
                            ["source"] = "delegation", ["generation"] = generation, ["child"] = child, ["outcome"] = outcome } });
                }
            }
            notice["state"] = "sent"; notice["disposition"] = disposition;
            Save(messages, sequence, trimmed, assigned: copy);
            return true;
        }
    }
}
