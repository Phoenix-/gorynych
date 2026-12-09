using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class MailboxStore
{
    internal string? AssignmentParentNoticeDisposition(string id, string generation, string outcome, string? summary)
    {
        lock (gate) return assignments[id]?["parentNotice"] is JsonObject notice &&
            (string?)notice["generation"] == generation && (string?)notice["state"] == "sent" &&
            (string?)notice["outcome"] == outcome && (string?)notice["summary"] == summary
            ? (string?)notice["disposition"] : null;
    }

    internal JsonObject[] PendingAssignmentParentNotices()
    {
        lock (gate) return assignments.Where(p => p.Value?["parentNotice"]?["state"]?.GetValue<string>() == "pending")
            .Select(p => new JsonObject { ["assignmentId"] = p.Key, ["parent"] = p.Value?["parent"]?.DeepClone(),
                ["child"] = p.Value?["child"]?.DeepClone(), ["notice"] = p.Value?["parentNotice"]?.DeepClone() }).ToArray();
    }

    internal bool ResolveAssignmentParentNotice(string id, string generation, string disposition,
        string? expectedOutcome = null, string? expectedSummary = null)
    {
        lock (gate)
        {
            if (assignments[id]?["parentNotice"] is not JsonObject pending || (string?)pending["state"] != "pending" ||
                (string?)pending["generation"] != generation || expectedOutcome is not null &&
                ((string?)pending["outcome"] != expectedOutcome || (string?)pending["summary"] != expectedSummary)) return false;
            var copy = assignments.DeepClone().AsObject(); var item = copy[id]!.AsObject();
            var notice = item["parentNotice"]!.AsObject(); var sequence = next;
            if (disposition == "notice")
            {
                var previousStatus = item["status"]?.DeepClone(); var previousSummary = item["summary"]?.DeepClone();
                item["status"] = notice["outcome"]?.DeepClone(); item["summary"] = notice["summary"]?.DeepClone();
                SetCoordinatorNotice(id, item, ++sequence, (string?)notice["outcome"] == "blocked" ? "blocked" : "outcome");
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "\n" + generation))).ToLowerInvariant();
                item["coordinatorNotice"]!["id"] = "assignment-outcome-" + key;
                item["status"] = previousStatus; item["summary"] = previousSummary;
            }
            notice["state"] = "sent"; notice["disposition"] = disposition;
            Save(entries.DeepClone().AsArray(), sequence, assigned: copy);
            return true;
        }
    }
}
