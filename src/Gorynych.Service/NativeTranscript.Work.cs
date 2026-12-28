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

    readonly HashSet<(string, Entity)> initialized = [];
    readonly HashSet<(string, string)> terminals = [];
    readonly Dictionary<(string Session, string Id), (string? Sender, string? Recipient)> participants = [];

    void ValidatePatch(string session, string kind, JsonObject row, bool history)
    {
        if (includeWork && kind == "subagent_update")
        {
            var child = RequiredId(row, "sessionId");
            if (parents.TryGetValue(child, out var parent))
            {
                if (parent != session) throw Conductor.NativeHistoryUnavailable();
            }
            else
            {
                // Live discovery needs a separate admission path. A later
                // reader must never invent a marker for an unknown child.
                if (!history || child == root) throw Conductor.NativeHistoryUnavailable();
                parents.Add(child, session);
            }
            if (!history && row["state"] is { } state)
                CheckState(state as JsonObject ?? throw Conductor.NativeHistoryUnavailable(), child: true);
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
                terminals.Add((session, entity.Id));
                break;
            default:
                throw Conductor.NativeHistoryUnavailable();
        }

        if (kind != entity.Kind)
        {
            if (history && !initialized.Contains((session, entity)) || !(entity.Kind switch
                {
                    "terminal_update" => UpdateMetadata.Text(row["data"]) is not null,
                    "tool_call_update" => ToolContent(session, row["content"]),
                    _ => Block(row["content"]),
                }))
                throw Conductor.NativeHistoryUnavailable();
            return;
        }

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
        if (history) initialized.Add((session, entity));
    }

    bool Block(JsonNode? block) => block is JsonObject obj && UpdateMetadata.Text(obj["type"]) switch
    {
        "text" => UpdateMetadata.Text(obj["text"]) is not null,
        "image" when includeWork => UpdateMetadata.Text(obj["data"]) is not null &&
            UpdateMetadata.Text(obj["mimeType"]) is { Length: > 0 },
        _ => false,
    };

    bool ToolContent(string session, JsonNode? item) => item is JsonObject obj && UpdateMetadata.Text(obj["type"]) switch
    {
        "terminal" => terminals.Contains((session, RequiredId(obj, "terminalId"))),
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
        participants[(session, id)] = (sender, recipient);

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
