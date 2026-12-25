using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal enum JournalBoundary { None, Start, End }
internal enum JournalMessageKind { None, User, Notice, Agent, Thought, Incoming, Outgoing, UnresolvedSession }

// A view over one committed model row. Keep the payload for content, metadata and unknown fields.
// ExecutionStart is a local reference within this replay, never a durable ID or proof of delivery.
internal readonly record struct JournalEvent(
    JsonObject Row, string Route, JournalBoundary Boundary, long? ExecutionStart,
    JournalMessageKind MessageKind, string? MessageId, string? Sender, string? Recipient,
    JsonObject? Insertion)
{
    // A native session_message can be a transcript-only view. Only service input
    // provides recovery evidence, even if a native view has the same message ID.
    internal bool IsInput => (MessageKind is JournalMessageKind.User or JournalMessageKind.Incoming) &&
        (UpdateMetadata.Text(Row["sessionUpdate"]) is "user_message_chunk" or "user_message" || Insertion is not null);
    internal bool IsSteeredInput => IsInput && (Insertion is not null ||
        (Row["_meta"] as JsonObject)?[GorynychProtocol.MetaSteered] is JsonValue flag &&
        flag.TryGetValue<bool>(out var value) && value);
    // A whole-message upsert can replace earlier content without a new model step.
    internal bool IsAgentStep => IsAgentStepRow(Row);
    internal static bool IsAgentStepRow(JsonObject row) => JournalUpdateFormat.V1Kind(row) is
        "agent_message_chunk" or "agent_thought_chunk" or "tool_call";

    internal long Position => SessionJournal.PositionOf(Row);
    internal string? PromptId => UpdateMetadata.Text((Row["_meta"] as JsonObject)?[GorynychProtocol.MetaPromptId]);
    internal JsonObject? State => JournalUpdateFormat.TurnState(Row);
}

/// <summary>One instance per ordered model stream (snapshot followed by committed live rows).</summary>
internal sealed class JournalEventDecoder(string rootSessionId)
{
    readonly Dictionary<string, (string? Prompt, long Start)> active = new(StringComparer.Ordinal);
    readonly Dictionary<(string Route, string Id), (string? Sender, string? Recipient)> participants = [];

    internal static bool IsIncoming(JsonObject meta, out string? sender)
    {
        var origin = UpdateMetadata.Text(meta[GorynychProtocol.MetaOrigin]);
        sender = UpdateMetadata.Text(meta[GorynychProtocol.MetaFromSessionId]);
        if (origin == "spawn") sender ??= UpdateMetadata.Text(meta[GorynychProtocol.MetaParentSessionId]);
        return origin is "peer" or "spawn" or "report" ||
            (origin is "channel" or "live" && !string.IsNullOrEmpty(sender));
    }

    internal JournalEvent Decode(JsonObject row)
    {
        var route = JournalUpdateFormat.Route(row);
        var owner = route.Length == 0 ? rootSessionId : route;
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        var meta = row["_meta"] as JsonObject;
        var prompt = UpdateMetadata.Text(meta?[GorynychProtocol.MetaPromptId]);
        // The v2 converter synthesizes display IDs even for old anonymous chunks.
        // Never expose those as correlation keys for delivery or recovery.
        var generated = JournalUpdateFormat.HasGeneratedId(row);
        var id = generated ? null : UpdateMetadata.Text(row["messageId"]);
        var message = JournalMessageKind.None;
        string? sender = null, recipient = null;
        if (kind is "user_message_chunk" or "user_message")
        {
            if (meta is not null && IsIncoming(meta, out var from))
            {
                message = JournalMessageKind.Incoming;
                sender = from;
                recipient = owner;
            }
            else message = UpdateMetadata.Text(meta?[GorynychProtocol.MetaOrigin]) == "notice"
                ? JournalMessageKind.Notice : JournalMessageKind.User;
        }
        else if (kind is "agent_message" or "agent_message_chunk") message = JournalMessageKind.Agent;
        else if (kind is "agent_thought" or "agent_thought_chunk") message = JournalMessageKind.Thought;
        else if (kind is "session_message" or "session_message_chunk")
        {
            message = JournalMessageKind.UnresolvedSession;
            if (id is { Length: > 0 })
            {
                var key = (route, id);
                (sender, recipient) = participants.GetValueOrDefault(key);
                if (kind == "session_message")
                {
                    if (row.TryGetPropertyValue("senderSessionId", out var from)) sender = UpdateMetadata.Text(from);
                    if (row.TryGetPropertyValue("recipientSessionId", out var to)) recipient = UpdateMetadata.Text(to);
                    participants[key] = (sender, recipient);
                }
                if (sender == owner && recipient != owner) message = JournalMessageKind.Outgoing;
                if (recipient == owner && sender != owner) message = JournalMessageKind.Incoming;
            }
        }

        // A state snapshot alone (including running after requires_action) is not a boundary.
        // Marker-only v1 updates become state_update with the original discriminator retained.
        var boundary = JournalBoundary.None;
        long? start = null;
        var legacy = JournalUpdateFormat.V1Kind(row);
        var state = JournalUpdateFormat.TurnState(row);
        var marked = UpdateMetadata.Text(meta?[GorynychProtocol.MetaAgentTurn]) is "started" or "ended" ||
            (kind == "state_update" && legacy == "session_info_update");
        var insertion = generated ? null : JournalUpdateFormat.InsertionOf(row);
        var steered = meta?[GorynychProtocol.MetaSteered] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        var hasTurn = active.TryGetValue(route, out var current);
        var belongs = hasTurn && current.Prompt == prompt;
        if (marked && UpdateMetadata.Text(state?["state"]) == "idle")
        {
            boundary = JournalBoundary.End;
            if (belongs)
            {
                start = current.Start;
                active.Remove(route);
            }
        }
        else if ((marked || (legacy == "user_message_chunk" && prompt is { Length: > 0 } &&
                  !steered && insertion is null && message != JournalMessageKind.Notice)) &&
                 UpdateMetadata.Text(state?["state"]) == "running")
        {
            if (!belongs)
            {
                boundary = JournalBoundary.Start;
                current = (prompt, SessionJournal.PositionOf(row));
                active[route] = current;
            }
            start = current.Start;
        }
        else if (hasTurn && (insertion is not null || steered ||
                 ((prompt is null || belongs) && (message is JournalMessageKind.Agent or JournalMessageKind.Thought ||
                  kind is "tool_call_update" or "plan_update" or "state_update"))))
            start = current.Start;

        return new(row, route, boundary, start, message, id, sender, recipient, insertion);
    }
}
