using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// Read both inputs before ModelReader can synthesize missing facts. This checks
// the paired v1 -> v2 capture contract, not arbitrary independently written files.
internal sealed class JournalFactCheck(bool freshReplay = false)
{
    internal sealed record Summary(int Checked, int Unpaired, int States, int GeneratedIds,
        int Insertions, int WithEvidence, int SessionMessages, string? Error)
    {
        internal string Status => Error is not null ? "mismatch" : Unpaired > 0 ? "partial" :
            Checked == 0 ? "no-v2" : Insertions > WithEvidence ? "missing-evidence" : "checked";
    }

    readonly Dictionary<long, Expected> primary = [];
    sealed record Expected(string Kind, string? Legacy, JsonObject? State, bool Standalone,
        bool Generated, string? Id, bool Steered, string? Sender, string? Recipient,
        Dictionary<int, (string Path, string Operation)>? Diffs);

    int count, unpaired, states, generated, insertions, evidence, messages;
    bool started = freshReplay;
    string? error;
    internal Summary Result => new(count, unpaired, states, generated, insertions, evidence, messages, error);

    static string? Text(JsonNode? n) => UpdateMetadata.Text(n);
    static bool True(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    internal void Primary(long position, JsonObject row)
    {
        if (row.ContainsKey(JournalUpdateFormat.Marker)) return;
        var kind = Text(row["sessionUpdate"])!;
        var meta = row["_meta"] as JsonObject ?? new JsonObject();
        var mark = Text(meta[GorynychProtocol.MetaAgentTurn]);
        bool steered = True(meta[GorynychProtocol.MetaSteered]);
        JsonObject? state = null;
        if (mark == "ended")
        {
            state = new() { ["sessionUpdate"] = "state_update", ["state"] = "idle" };
            var fault = meta[GorynychProtocol.MetaError] as JsonObject;
            var reason = Text(meta[GorynychProtocol.MetaStopReason]);
            if (string.IsNullOrEmpty(reason)) reason = fault is null ? null : "error";
            if (reason is not null) state["stopReason"] = reason;
            if (reason == "error" && fault is not null) state["error"] = fault.DeepClone();
        }
        else if (mark == "started" || (kind == "user_message_chunk" && !steered &&
                 Text(meta[GorynychProtocol.MetaPromptId]) is { Length: > 0 }))
            state = new() { ["sessionUpdate"] = "state_update", ["state"] = "running" };

        bool standalone = state is not null && kind == "session_info_update" &&
            row.All(p => p.Key is "sessionUpdate" or "_meta");
        var wire = standalone ? "state_update" : kind switch
        {
            "tool_call" => "tool_call_update",
            "plan" when row["entries"] is JsonArray => "plan_update",
            _ => kind
        };
        var legacy = standalone || kind is "tool_call" or "tool_call_update" or "plan" or "plan_update" ? kind : null;
        var id = Text(row["messageId"]);
        bool synthetic = SessionJournal.IsChunkKind(kind) && string.IsNullOrEmpty(id);
        Dictionary<int, (string, string)>? diffs = null;
        if (wire == "tool_call_update" && row["content"] is JsonArray content)
            for (int i = 0; i < content.Count; i++)
                if (content[i] is JsonObject diff && Text(diff["type"]) == "diff" &&
                    Text(diff["path"]) is { Length: > 0 } path)
                    (diffs ??= [])[i] = (path, diff["oldText"] is null ? "add" : "modify");
        primary.Add(position, new(wire, legacy, state, standalone, synthetic, id,
            steered && kind == "user_message_chunk", Text(row["senderSessionId"]), Text(row["recipientSessionId"]), diffs));
    }

    internal void Shadow(long position, JsonObject row)
    {
        void Fail(string field) => error ??= $"Invalid v2 {field} at position {position}.";
        if (row[JournalUpdateFormat.Marker] is not JsonObject format)
        {
            if (started) Fail("record marker");
            return;
        }
        started = true;
        if (!primary.TryGetValue(position, out var expected)) { unpaired++; return; }
        count++;
        if (Text(row["sessionUpdate"]) != expected.Kind || Text(format["v1Kind"]) != expected.Legacy)
            Fail("update kind");
        if (expected.Legacy == "plan" && expected.Kind == "plan_update" &&
            (row["plan"] is not JsonObject plan || plan.Count != 3 || Text(plan["type"]) != "items" ||
             Text(plan["planId"]) != "gorynych-legacy-plan" || plan["entries"] is not JsonArray))
            Fail("plan");
        // Superseded content can disappear from one side during compaction.
        // Validate every surviving changes array even when its v1 copy was dropped.
        if (expected.Kind == "tool_call_update" && row["content"] is JsonArray blocks)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is not JsonObject diff || Text(diff["type"]) != "diff") continue;
                if (expected.Diffs?.TryGetValue(i, out var change) != true)
                {
                    if ((diff["_meta"] as JsonObject)?["gorynych/v1Diff"] is not JsonObject original ||
                        Text(original["path"]) is not { Length: > 0 } path) continue;
                    change = (path, original["oldText"] is null ? "add" : "modify");
                }
                if (diff["changes"] is not JsonArray { Count: 1 } changes || changes[0] is not JsonObject entry ||
                    Text(entry["operation"]) != change.Operation || Text(entry["path"]) != change.Path)
                    Fail("diff");
            }
        }
        if (expected.State is not null) states++;
        if (expected.Standalone)
        {
            if (format.ContainsKey("turnState") ||
                !JsonNode.DeepEquals(row["state"], expected.State!["state"]) ||
                !JsonNode.DeepEquals(row["stopReason"], expected.State["stopReason"]) ||
                !JsonNode.DeepEquals(row["error"], expected.State["error"])) Fail("state");
        }
        else if (!JsonNode.DeepEquals(format["turnState"], expected.State) ||
                 (expected.State is null && format.ContainsKey("turnState"))) Fail("companion state");

        var id = Text(row["messageId"]);
        if (expected.Generated)
        {
            generated++;
            if (!True(format["generatedMessageId"]) ||
                id != "gorynych-legacy-position-" + SessionJournal.FormatPosition(position)) Fail("generated ID");
        }
        else if (format.ContainsKey("generatedMessageId") || id != expected.Id) Fail("message ID");

        if (expected.Kind == "session_message")
        {
            messages++;
            if (Text(row["senderSessionId"]) != expected.Sender ||
                Text(row["recipientSessionId"]) != expected.Recipient) Fail("participants");
        }
        if (!expected.Steered)
        {
            if (format.ContainsKey("insertion")) Fail("unexpected insertion");
            return;
        }
        insertions++;
        if (format["insertion"] is not JsonObject insertion || Text(insertion["messageId"]) != id)
        {
            Fail("insertion ID");
            return;
        }
        // v1 cannot attest the specific evidence or key. A reconstructed steer
        // may have neither. A key without evidence is never written.
        if (insertion.ContainsKey("evidence"))
        {
            if (Text(insertion["evidence"]) is not ("response" or "recovered")) Fail("insertion evidence");
            else evidence++;
        }
        if (insertion.ContainsKey("idempotencyKey") &&
            (!insertion.ContainsKey("evidence") || Text(insertion["idempotencyKey"]) is null))
            Fail("insertion key");
    }
}
