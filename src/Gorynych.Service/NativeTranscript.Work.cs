using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class NativeTranscript
{
    // An ID is scoped to the kind of entity being updated. An append on
    // the live stream may create an entity. Replaying a first append to
    // another client requires a corresponding empty field before it.
    readonly record struct Entity(string Kind, string Id)
    {
        internal string Field => Kind switch
        {
            "terminal_update" => "output",
            "compaction_update" => "summary",
            _ => "content",
        };

        static string IdField(string kind) => kind switch
        {
            "terminal_update" => "terminalId",
            "compaction_update" => "compactionId",
            "tool_call_update" => "toolCallId",
            _ => "messageId",
        };

        internal static Entity From(string kind, JsonObject row)
        {
            var update = kind switch
            {
                "session_message_chunk" => "session_message",
                "user_message_chunk" => "user_message",
                "agent_message_chunk" => "agent_message",
                "agent_thought_chunk" => "agent_thought",
                "terminal_output_chunk" => "terminal_update",
                "compaction_summary_chunk" => "compaction_update",
                "tool_call_content_chunk" => "tool_call_update",
                _ => kind,
            };
            return new(update, RequiredId(row, IdField(update)));
        }

        internal JsonObject Reset() => new()
        {
            ["sessionUpdate"] = Kind, [IdField(Kind)] = Id,
            [Field] = Kind == "terminal_update" ? new JsonObject { ["data"] = "" } : new JsonArray(),
        };
    }

    static string RequiredId(JsonObject row, string field) =>
        UpdateMetadata.Text(row[field]) is { } id && !string.IsNullOrWhiteSpace(id)
            ? id : throw Conductor.NativeHistoryUnavailable();

    // The pilot forwards the adapter's own patches. The endpoints own
    // entity assembly, including which prior content a chunk extends.
    // Indexing every message here would recreate a growing transcript.
    // The older snapshot probes still validate whole entity sequences.
    readonly HashSet<(string, Entity)> initialized = [];
    readonly HashSet<(string, string)> terminals = [];
    readonly Dictionary<(string Session, string Id), (string? Sender, string? Recipient)> participants = [];

    void ValidatePatch(string session, string kind, JsonObject row, bool history)
    {
        // A plan has its own identity, and a replacement carries the
        // full variant. Preserve future variants for clients that know them.
        if (includeWork && kind == "plan_update")
        {
            if (row["plan"] is not JsonObject plan) throw Conductor.NativeHistoryUnavailable();
            RequiredId(plan, "planId");
            var type = RequiredId(plan, "type");
            if (type == "items" && plan["entries"] is not JsonArray ||
                type == "markdown" && UpdateMetadata.Text(plan["content"]) is null)
                throw Conductor.NativeHistoryUnavailable();
            return;
        }
        if (includeWork && kind == "plan_removed")
        {
            RequiredId(row, "planId");
            return;
        }
        if (includeWork && kind == "subagent_update")
        {
            var child = RequiredId(row, "sessionId");
            if (parents.TryGetValue(child, out var parent))
            {
                if (parent != session) throw Conductor.NativeHistoryUnavailable();
            }
            else
            {
                // The parent is already known. Even after its marker, a
                // child announced before the reply needs its own real marker.
                if (child == root) throw Conductor.NativeHistoryUnavailable();
                parents.Add(child, session);
            }
            if (!history) ObserveMirror(child, row);
            return;
        }
        var entity = Entity.From(kind, row);
        switch (entity.Kind)
        {
            case "user_message" or "agent_message" or "agent_thought":
                break;
            case "tool_call_update" or "compaction_update" when includeWork:
                break;
            case "session_message" when includeWork:
                CheckParticipants(session, entity.Id, row);
                break;
            case "terminal_update" when includeWork:
                if (!streaming) terminals.Add((session, entity.Id));
                break;
            default:
                throw Conductor.NativeHistoryUnavailable();
        }

        if (kind != entity.Kind)
        {
            if (history && !streaming && !initialized.Contains((session, entity)) || !(entity.Kind switch
                {
                    "terminal_update" => UpdateMetadata.Text(row["data"]) is not null,
                    "tool_call_update" => ToolContent(session, row["content"]),
                    _ => Block(row["content"]),
                }))
                throw Conductor.NativeHistoryUnavailable();
            return;
        }

        if (kind is "terminal_update" or "tool_call_update") ObserveWork(session, entity, row);

        // Omission preserves content, including initialization by an earlier
        // patch. Explicit null clears it. Tool rawInput and rawOutput are opaque.
        if (!row.TryGetPropertyValue(entity.Field, out var value)) return;
        if (value is not null && !(entity.Kind switch
            {
                "terminal_update" => value is JsonObject output && UpdateMetadata.Text(output["data"]) is not null,
                "tool_call_update" => value is JsonArray items && items.All(item => ToolContent(session, item)),
                _ => value is JsonArray blocks && blocks.All(Block),
            }))
            throw Conductor.NativeHistoryUnavailable();
        if (history && !streaming) initialized.Add((session, entity));
    }

    bool Block(JsonNode? block) => block is JsonObject obj && UpdateMetadata.Text(obj["type"]) switch
    {
        "text" => UpdateMetadata.Text(obj["text"]) is not null,
        "image" when includeWork => Media(obj),
        "audio" when streaming && includeWork => Media(obj),
        "resource_link" when streaming && includeWork => UpdateMetadata.Text(obj["uri"]) is { Length: > 0 } &&
            UpdateMetadata.Text(obj["name"]) is not null,
        "resource" when streaming && includeWork => obj["resource"] is JsonObject resource &&
            UpdateMetadata.Text(resource["uri"]) is { Length: > 0 } &&
            (UpdateMetadata.Text(resource["text"]) is not null || UpdateMetadata.Text(resource["blob"]) is not null),
        // ACP ContentBlock has an open type. Preserve custom and future
        // payloads as data. They cannot establish routes or grant access.
        { Length: > 0 } when streaming && includeWork => true,
        _ => false,
    };

    static bool Media(JsonObject obj) => UpdateMetadata.Text(obj["data"]) is not null &&
        UpdateMetadata.Text(obj["mimeType"]) is { Length: > 0 };

    bool ToolContent(string session, JsonNode? item) => item is JsonObject obj && UpdateMetadata.Text(obj["type"]) switch
    {
        "terminal" => terminals.Contains((session, RequiredId(obj, "terminalId"))) || streaming,
        "session" => parents.GetValueOrDefault(RequiredId(obj, "sessionId")) == session,
        "content" => Block(obj["content"]),
        "diff" => obj["changes"] is JsonArray,
        _ => false,
    };

    // The two transcripts can have different IDs. Check the addresses of
    // this view only. Keep explicit references, never derive the other view.
    void CheckParticipants(string session, string id, JsonObject row)
    {
        var prior = participants.GetValueOrDefault((session, id));
        var sender = Participant("senderSessionId", prior.Sender);
        var recipient = Participant("recipientSessionId", prior.Recipient);
        if (sender is not null && recipient is not null &&
            (sender == recipient || session != sender && session != recipient))
            throw Conductor.NativeHistoryUnavailable();
        if (!streaming) participants[(session, id)] = (sender, recipient);

        string? Participant(string field, string? earlier)
        {
            if (!row.ContainsKey(field)) return earlier;
            if (row[field] is null) return null;
            var target = RequiredId(row, field);
            if (target != root && !parents.ContainsKey(target) || earlier is not null && target != earlier)
                throw Conductor.NativeHistoryUnavailable();
            return target;
        }
    }
}
