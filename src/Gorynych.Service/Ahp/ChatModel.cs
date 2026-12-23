using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Microsoft.AgentHostProtocol;

namespace Gorynych.Service.Ahp;

/// <summary>
/// One chat of the AHP face: its <see cref="ChatState"/>, kept from the ACP updates of the Gorynych session it
/// shows (docs/ahp-face.md, "Chats"). Each update becomes AHP actions, which go to <see cref="Emit"/> (the face
/// numbers and sends them) and then through the package's chat reducer, as every client reduces them. While a
/// load replays, <see cref="Emit"/> is null and the actions only build the state.
/// </summary>
/// <remarks>
/// Turns: a user message with a new <c>messageId</c> begins one (its ID the message's <c>gorynych/promptId</c>,
/// else its <c>messageId</c>; one without a prompt ID of its own while a prompt's turn is open, a steered mailbox
/// message, takes that prompt's ID); an agent's update with no turn open, or the mark <c>gorynych/agentTurn: "started"</c>,
/// begins one of the agent's own (<c>agent-&lt;position&gt;</c>); the mark <c>"ended"</c> ends it by its stop reason
/// or error, when it is that turn's: the same <c>gorynych/promptId</c>, or none for the agent's own. A turn an
/// unmarked update began has no mark to end it: the face ends it when the session goes quiet
/// (<see cref="Unmarked"/>). AHP cannot add to a message once its turn started, so the chunks of one user message are held
/// until another update comes, <see cref="Flush"/> is called (the replay ended, or 100 ms passed live).
/// Not thread-safe: the face calls it under its lock.
/// </remarks>
internal sealed class ChatModel(ChatState state)
{
    public ChatState State { get; } = state;

    /// <summary>Called with each action before the reducer takes it; null while a load replays.</summary>
    public Action<StateAction>? Emit { get; set; }

    /// <summary>The time of a replayed turn: the session's <c>updatedAt</c>, as the journal keeps no times.</summary>
    public string ReplayTime { get; set; } = AhpNames.Time(DateTimeOffset.UnixEpoch);

    /// <summary>The clock of live turns.</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>When set, every action the model reduces is added to it, in order; for tests.</summary>
    public List<StateAction>? Applied { get; set; }

    /// <summary>A user message is held: the next update, or <see cref="Flush"/>, begins its turn.</summary>
    public bool Holding => held is not null;

    /// <summary>A turn runs, or is about to (a held message): the face does not close the session under it.</summary>
    public bool Busy => turn is not null || held is not null;

    sealed class Held(string turnId, string startedAt, DateTimeOffset start, JsonObject? meta, string messageId)
    {
        public string TurnId { get; } = turnId;
        public string MessageId { get; } = messageId;
        public string StartedAt { get; } = startedAt;
        public DateTimeOffset Start { get; } = start;
        public JsonObject? Meta { get; } = meta;
        public StringBuilder Text { get; } = new();
    }

    sealed class Tool(string title, string kind)
    {
        public string Title { get; set; } = title;
        public string Kind { get; } = kind;
        public List<ToolResultContent> Content { get; set; } = [];
        public bool Done { get; set; }
    }

    Held? held;
    string? turn;
    string? turnPromptId; // the prompt the open turn answers, by the ID its end will be marked with; null for the agent's own
    bool turnUnmarked;    // opened by an update outside any turn, with no mark of its start: no mark will end it
    bool settling;        // a client cancelled the turn; its agent has not marked its end yet
    string? settlingPrompt; // that turn's prompt ID; null for the agent's own
    DateTimeOffset turnStart;
    bool turnLive;
    string? partId;
    string? partKind;
    string? partMessage;
    readonly Dictionary<string, int> partUses = new(StringComparer.Ordinal);
    readonly Dictionary<string, Tool> tools = new(StringComparer.Ordinal);
    int unnamed;

    /// <summary>The ID of the turn open now; null for none.</summary>
    public string? OpenTurn => turn;

    /// <summary>The prompt the turn open now answers, by the ID its end mark carries; null for none or a turn of the agent's own.</summary>
    public string? PromptId => turnPromptId;

    /// <summary>
    /// The turn open now began with an update that came outside any turn, unmarked (a late chunk, the
    /// agent's work after a cancel): no mark ends it, so the face ends it once the session goes quiet.
    /// </summary>
    public bool Unmarked => turn is not null && turnUnmarked;

    /// <summary>Ends an <see cref="Unmarked"/> turn: the session went quiet.</summary>
    public void EndUnmarked(bool live)
    {
        if (Unmarked) EndTurn(null, null, live);
    }

    /// <summary>
    /// A client cancelled the turn, and its agent has not marked its end yet: what the agent still sends is that turn's
    /// tail, which the chat leaves out (the turn is over for its clients), until the end mark comes, another turn's
    /// user message, or the session goes quiet. A turn that starts meanwhile waits for it in the conductor, so its
    /// own updates come only after that end.
    /// </summary>
    public bool Settling => settling;

    /// <summary>The cancelled turn's end mark never came: it is over all the same.</summary>
    public void Settled(bool live)
    {
        settling = false;
        settlingPrompt = null;
        EndUnmarked(live);
    }

    // ---------------------------------------------------------------- a client's turns (step 2)

    /// <summary>
    /// A client began a turn (<c>chat/turnStarted</c>, which the face applied and echoed): the model takes it as the
    /// turn of a prompt whose ID is the turn's, whose end mark ends it.
    /// </summary>
    public void ClientTurnStarted(string turnId)
    {
        turn = turnId;
        turnPromptId = turnId;
        turnUnmarked = false;
        turnStart = Now();
        turnLive = true;
        partId = partKind = partMessage = null;
        partUses.Clear();
        tools.Clear();
    }

    /// <summary>
    /// A steer the agent accepted (<c>_session/steering</c> answered <c>injected</c>): the running turn is presented as
    /// two, the message it took opening the second (a tool call can live only in an open turn, and AHP 1.0.0 has no user
    /// message inside one). With no turn open (its end mark came first), one completed turn carries the message.
    /// </summary>
    public void SteerAccepted(string? promptId, Message message, string queuedMessageId, bool live = true)
    {
        var now = Now();
        if (turn is not null && (promptId is null ? turnPromptId is null : turnPromptId == promptId))
        {
            var inherited = turnPromptId;
            var unmarked = turnUnmarked;
            EndTurn(null, null, live);
            StartTurn(queuedMessageId, message, live ? AhpNames.Time(now) : ReplayTime, now, live, inherited, unmarked, queuedMessageId);
            return;
        }
        if (turn is null && State.ActiveTurn is null)
        {
            StartTurn(queuedMessageId, message, live ? AhpNames.Time(now) : ReplayTime, now, live, promptId: null, unmarked: false, queuedMessageId);
            EndTurn(null, null, live);
        }
    }

    /// <summary>A system notification part in the open turn: a notice that belongs to no agent output (e.g. an unknown steer result).</summary>
    public void Notice(string text)
    {
        if (turn is null) return;
        partId = partKind = partMessage = null;
        Apply(new ChatResponsePartAction
        {
            TurnId = turn,
            Part = new ResponsePart(new SystemNotificationResponsePart
            {
                Kind = ResponsePartKind.SystemNotification, Content = StringOrMarkdown.FromPlain(text),
            }),
        });
    }

    /// <summary>A client cancelled the open turn (<c>chat/turnCancelled</c>, applied and echoed): over here, settling in the agent.</summary>
    public void ClientTurnCancelled()
    {
        settling = true;
        settlingPrompt = turnPromptId;
        turn = null;
        turnPromptId = null;
        turnUnmarked = false;
        partId = partKind = partMessage = null;
        partUses.Clear();
        tools.Clear();
    }

    /// <summary>The prompt of a client's turn failed before its agent could mark its end (a restart refused it): the turn ends with the error.</summary>
    public void FailTurn(string turnId, int code, string message)
    {
        if (turn != turnId) return;
        EndTurn(null, new JsonObject { ["code"] = code, ["message"] = message }, live: true);
    }

    /// <summary>
    /// An approval the agent asks of the face (<c>session/request_permission</c>): its tool call, started if the agent
    /// had not said it yet, goes back to waiting for confirmation, with the agent's options. Returns the turn it is in;
    /// null when the tool call cannot wait for one any more (it finished).
    /// </summary>
    public string? Approval(string toolCallId, string? title, string? kind, JsonNode? rawInput, List<ConfirmationOption> options)
    {
        EnsureTurn(new JsonObject(), live: true);
        partId = partKind = partMessage = null;
        if (!tools.TryGetValue(toolCallId, out var tool))
        {
            tool = new Tool(title ?? kind ?? "Tool", kind ?? "other");
            tools[toolCallId] = tool;
            Apply(new ChatToolCallStartAction { TurnId = turn!, ToolCallId = toolCallId, ToolName = tool.Kind, DisplayName = tool.Title });
        }
        else if (title is not null) tool.Title = title;
        Apply(new ChatToolCallReadyAction
        {
            TurnId = turn!, ToolCallId = toolCallId,
            InvocationMessage = StringOrMarkdown.FromPlain(tool.Title),
            ToolInput = rawInput is null ? null : new ToolInput { Inline = rawInput.ToJsonString() },
            Options = options,
        });
        return Pending(turn!, toolCallId) is null ? null : turn;
    }

    /// <summary>A synthetic spawn card: the child's chat, title and agent, under the tool call ID its origin names.</summary>
    public readonly record struct SpawnCard(string ToolCallId, string ChatUri, string Title, string Agent);

    /// <summary>
    /// Puts the face's spawn cards into the open turn; with none open, into one face-owned completed turn of its own
    /// (an empty agent message and the cards), as AHP lets a tool call live only in an active turn. A held user message
    /// is flushed first, so the cards go into the turn it opens. Works in a replay too (<see cref="Emit"/> null).
    /// </summary>
    public void AddSpawnCards(IReadOnlyList<SpawnCard> cards, bool live)
    {
        if (cards.Count == 0) return;
        if (held is not null) Flush(live);
        if (turn is null)
        {
            var now = Now();
            StartTurn($"spawn-{cards[0].ToolCallId}", new Message { Text = "", Origin = new MessageOrigin { Kind = MessageKind.Agent } },
                live ? AhpNames.Time(now) : ReplayTime, now, live, promptId: null, unmarked: false);
            foreach (var card in cards) SpawnCardPart(card);
            EndTurn(null, null, live);
            return;
        }
        foreach (var card in cards) SpawnCardPart(card);
    }

    void SpawnCardPart(SpawnCard card)
    {
        partId = partKind = partMessage = null; // a tool call breaks the message before it
        var title = $"Spawned {card.Title}";
        var turnId = turn!;
        Apply(new ChatToolCallStartAction { TurnId = turnId, ToolCallId = card.ToolCallId, ToolName = "spawn", DisplayName = title, Intention = title });
        Apply(new ChatToolCallReadyAction
        {
            TurnId = turnId, ToolCallId = card.ToolCallId, InvocationMessage = StringOrMarkdown.FromPlain(title),
            Confirmed = ToolCallConfirmationReason.NotNeeded,
        });
        Apply(new ChatToolCallCompleteAction
        {
            TurnId = turnId, ToolCallId = card.ToolCallId,
            Result = new ToolCallResult
            {
                Success = true, PastTenseMessage = StringOrMarkdown.FromPlain(title),
                Content = [new ToolResultContent(new ToolResultSubagentContent
                {
                    Type = ToolResultContentType.Subagent, Resource = card.ChatUri, Title = card.Title, AgentName = card.Agent,
                })],
            },
        });
    }

    /// <summary>The tool call waiting for confirmation, by its turn and ID; null for none.</summary>
    public ToolCallPendingConfirmationState? Pending(string turnId, string toolCallId) =>
        State.ActiveTurn is { } active && active.Id == turnId
            ? active.ResponseParts.Select(p => p.Value).OfType<ToolCallResponsePart>().Select(p => p.ToolCall.Value)
                .OfType<ToolCallPendingConfirmationState>().FirstOrDefault(t => t.ToolCallId == toolCallId)
            : null;

    /// <summary>The agent withdrew its approval: the tool call no longer waits for one, and runs as far as the face knows.</summary>
    public void Withdraw(string turnId, string toolCallId)
    {
        if (Pending(turnId, toolCallId) is not { } pending) return;
        Apply(new ChatToolCallReadyAction
        {
            TurnId = turnId, ToolCallId = toolCallId, InvocationMessage = pending.InvocationMessage, Confirmed = ToolCallConfirmationReason.NotNeeded,
        });
    }

    /// <summary>A form the agent asks the face (<c>elicitation/create</c>): an input request in the open turn. Returns the turn.</summary>
    public string InputRequest(ChatInputRequest request)
    {
        EnsureTurn(new JsonObject(), live: true);
        partId = partKind = partMessage = null;
        Apply(new ChatInputRequestedAction { Request = request });
        return turn!;
    }

    /// <summary>The input request still waiting for its answer, by its ID; null for none.</summary>
    public InputRequestResponsePart? OpenInput(string requestId) =>
        State.ActiveTurn?.ResponseParts.Select(p => p.Value).OfType<InputRequestResponsePart>()
            .FirstOrDefault(p => p.Request.Id == requestId && p.Response is null);

    /// <summary>The agent withdrew its form: closed as cancelled, if still open.</summary>
    public void CancelInput(string requestId)
    {
        if (OpenInput(requestId) is not null) Apply(new ChatInputCompletedAction { RequestId = requestId, Response = ChatInputResponseKind.Cancel });
    }

    /// <summary>Takes one ACP update of the session. <paramref name="live"/>: it came now, not in a load's replay.</summary>
    public void Take(JsonObject update, bool live)
    {
        var kind = AhpNames.Text(update["sessionUpdate"]);
        var meta = update["_meta"] as JsonObject;
        if (kind == "user_message_chunk")
        {
            var messageId = AhpNames.Text(update["messageId"]) ?? held?.MessageId ?? $"message-{++unnamed}";
            var text = TextOf(update["content"]);
            if (held is not null && held.MessageId == messageId)
            {
                held.Text.Append(text);
                return;
            }
            Flush(live);
            var now = Now();
            held = new Held(AhpNames.Text(meta?[GorynychProtocol.MetaPromptId]) ?? messageId,
                live ? AhpNames.Time(now) : ReplayTime, now, meta, messageId);
            held.Text.Append(text);
            return;
        }
        Flush(live);
        // The tail of a turn a client cancelled: over for its clients, so left out.
        if (settling && kind is "agent_message_chunk" or "agent_thought_chunk" or "tool_call" or "tool_call_update" or "plan" or "usage_update") return;
        switch (kind)
        {
            case "agent_message_chunk":
                Part(update, "markdown", live);
                break;
            case "agent_thought_chunk":
                Part(update, "reasoning", live);
                break;
            case "tool_call" or "tool_call_update":
                ToolCall(update, live);
                break;
            case "plan":
                Plan(update, live);
                break;
            case "session_info_update":
                Mark(update, meta, live);
                break;
            case "usage_update" when turn is not null:
                Usage(update);
                break;
        }
    }

    /// <summary>
    /// ACP's <c>usage_update</c> (how much of its context the agent's model holds; Codex sends it) as the turn's usage:
    /// the tokens in context as its input tokens, the context's size and the cost in <c>_meta</c>.
    /// </summary>
    void Usage(JsonObject update)
    {
        var meta = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (update["size"] is JsonValue size) meta["gorynych/contextSize"] = AhpNames.Element(size);
        if (update["cost"] is JsonObject cost) meta["gorynych/cost"] = AhpNames.Element(cost);
        Apply(new ChatUsageAction
        {
            TurnId = turn!,
            Usage = new UsageInfo
            {
                InputTokens = update["used"] is JsonValue used && double.TryParse(used.ToJsonString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var tokens) ? (long)tokens : null,
                Meta = meta.Count > 0 ? meta : null,
            },
        });
    }

    /// <summary>Begins the turn of a held user message: another update came, the replay ended, or 100 ms passed.</summary>
    public void Flush(bool live)
    {
        if (held is not { } h) return;
        held = null;
        settling = false; // the session runs one turn at a time: a cancelled one before it is over
        settlingPrompt = null;
        // An insertion can carry its own request ID. Keep the visible segment's ID
        // separate from the execution whose end mark closes it, even for autonomous work.
        var inserted = h.Meta?[GorynychProtocol.MetaSteered] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        var promptId = inserted && turn is not null ? turnPromptId
            : AhpNames.Text(h.Meta?[GorynychProtocol.MetaPromptId]) ?? turnPromptId;
        if (turn is not null) EndTurn(null, null, live); // a new message ends the turn before it
        StartTurn(h.TurnId, Message(h.Text.ToString(), h.Meta), h.StartedAt, h.Start, live, promptId, unmarked: false);
    }

    /// <summary>A load said no turn runs: one the replay left open is over.</summary>
    public void EndOpenTurn(bool live)
    {
        Flush(live);
        if (turn is not null) EndTurn(null, null, live);
    }

    // ---------------------------------------------------------------- turns

    void StartTurn(string id, Message message, string startedAt, DateTimeOffset start, bool live, string? promptId, bool unmarked, string? queuedMessageId = null)
    {
        var unique = id;
        for (var n = 2; Used(unique); n++) unique = $"{id}#{n}";
        Apply(new ChatTurnStartedAction { TurnId = unique, StartedAt = startedAt, Message = message, QueuedMessageId = queuedMessageId });
        turn = unique;
        turnPromptId = promptId;
        turnUnmarked = unmarked;
        turnStart = start;
        turnLive = live;
        partId = partKind = partMessage = null;
        partUses.Clear();
        tools.Clear();
    }

    bool Used(string id) => State.ActiveTurn?.Id == id || State.Turns.Any(t => t.Id == id);

    /// <summary>A turn of the agent's own, for an update that came with no turn open, or for the mark of its start.</summary>
    void EnsureTurn(JsonObject update, bool live, bool marked = false)
    {
        if (turn is not null) return;
        var position = AhpNames.Text((update["_meta"] as JsonObject)?[GorynychProtocol.MetaPosition]);
        var now = Now();
        StartTurn(position is null ? $"agent-{++unnamed}" : $"agent-{position}",
            new Message { Text = "", Origin = new MessageOrigin { Kind = MessageKind.Agent } },
            live ? AhpNames.Time(now) : ReplayTime, now, live, promptId: null, unmarked: !marked);
    }

    /// <param name="stopReason">ACP's stop reason; null for a turn that simply ended (complete).</param>
    /// <param name="error">The mark's <c>gorynych/error</c>: the turn failed so.</param>
    void EndTurn(string? stopReason, JsonObject? error, bool live)
    {
        var id = turn!;
        var duration = live && turnLive ? Math.Max(0, (long)(Now() - turnStart).TotalMilliseconds) : 0;
        if (error is not null)
            Apply(new ChatErrorAction
            {
                TurnId = id, Duration = duration,
                Part = new ErrorResponsePart
                {
                    Error = new ErrorInfo
                    {
                        ErrorType = error["code"]?.ToJsonString() ?? "error",
                        Message = AhpNames.Text(error["message"]) ?? "The turn failed.",
                    },
                },
            });
        else if (stopReason == "cancelled") Apply(new ChatTurnCancelledAction { TurnId = id, Duration = duration });
        else Apply(new ChatTurnCompleteAction { TurnId = id, Duration = duration });
        if (State.Activity is not null) Apply(new ChatActivityChangedAction { Activity = null });
        turn = null;
        turnPromptId = null;
        turnUnmarked = false;
        partId = partKind = partMessage = null;
        partUses.Clear();
        tools.Clear();
    }

    void Mark(JsonObject update, JsonObject? meta, bool live)
    {
        switch (AhpNames.Text(meta?[GorynychProtocol.MetaAgentTurn]))
        {
            case "started":
                var owner = AhpNames.Text(meta?[GorynychProtocol.MetaPromptId]);
                if (turn is not null && owner is not null && owner == turnPromptId) break;
                settling = false;
                settlingPrompt = null;
                if (turn is not null) EndTurn(null, null, live);
                EnsureTurn(update, live, marked: true);
                turnPromptId = owner;
                break;
            // The end of a turn a client cancelled: it is over in its agent too, and so is its tail.
            case "ended" when settling && AhpNames.Text(meta![GorynychProtocol.MetaPromptId]) == settlingPrompt:
                settling = false;
                settlingPrompt = null;
                if (Unmarked) EndTurn("cancelled", null, live);
                break;
            // A mark ends the turn it is for: a prompt's by the prompt's ID, the agent's own without one.
            // The late mark of a turn a newer one ended already ends nothing.
            case "ended" when turn is not null && AhpNames.Text(meta![GorynychProtocol.MetaPromptId]) == turnPromptId:
                EndTurn(AhpNames.Text(meta[GorynychProtocol.MetaStopReason]), meta[GorynychProtocol.MetaError] as JsonObject, live);
                break;
        }
    }

    // ---------------------------------------------------------------- within a turn

    void Part(JsonObject update, string kind, bool live)
    {
        var text = TextOf(update["content"]);
        if (text.Length == 0) return;
        EnsureTurn(update, live);
        var messageId = AhpNames.Text(update["messageId"]);
        if (partId is not null && partKind == kind && partMessage == messageId)
        {
            Apply(kind == "markdown"
                ? new ChatDeltaAction { TurnId = turn!, PartId = partId, Content = text }
                : new ChatReasoningAction { TurnId = turn!, PartId = partId, Content = text });
            return;
        }
        var baseId = messageId ?? $"part-{++unnamed}";
        var uses = partUses.GetValueOrDefault(baseId) + 1;
        partUses[baseId] = uses;
        var id = uses == 1 ? baseId : $"{baseId}#{uses}";
        Apply(new ChatResponsePartAction
        {
            TurnId = turn!,
            Part = kind == "markdown"
                ? new ResponsePart(new MarkdownResponsePart { Id = id, Content = text })
                : new ResponsePart(new ReasoningResponsePart { Id = id, Content = text }),
        });
        partId = id;
        partKind = kind;
        partMessage = messageId;
    }

    void ToolCall(JsonObject update, bool live)
    {
        if (AhpNames.Text(update["toolCallId"]) is not { } id) return;
        EnsureTurn(update, live);
        partId = partKind = partMessage = null; // a tool call breaks the message before it
        var title = AhpNames.Text(update["title"]);
        var status = AhpNames.Text(update["status"]);
        if (!tools.TryGetValue(id, out var tool))
        {
            tool = new Tool(title ?? AhpNames.Text(update["kind"]) ?? "Tool", AhpNames.Text(update["kind"]) ?? "other");
            tools[id] = tool;
            Apply(new ChatToolCallStartAction { TurnId = turn!, ToolCallId = id, ToolName = tool.Kind, DisplayName = tool.Title });
            Apply(new ChatToolCallReadyAction
            {
                TurnId = turn!, ToolCallId = id,
                InvocationMessage = StringOrMarkdown.FromPlain(tool.Title),
                ToolInput = update["rawInput"] is { } input ? new ToolInput { Inline = input.ToJsonString() } : null,
                Confirmed = ToolCallConfirmationReason.NotNeeded,
            });
        }
        else if (title is not null) tool.Title = title;
        if (tool.Done) return;
        var finished = status is "completed" or "failed";
        if (update["content"] is JsonArray content)
        {
            tool.Content = Content(content);
            if (!finished) Apply(new ChatToolCallContentChangedAction { TurnId = turn!, ToolCallId = id, Content = tool.Content });
        }
        if (!finished) return;
        tool.Done = true;
        Apply(new ChatToolCallCompleteAction
        {
            TurnId = turn!, ToolCallId = id,
            Result = new ToolCallResult { Success = status == "completed", PastTenseMessage = StringOrMarkdown.FromPlain(tool.Title), Content = tool.Content },
        });
    }

    /// <summary>AHP has no plan: the entry in progress is the chat's activity.</summary>
    void Plan(JsonObject update, bool live)
    {
        EnsureTurn(update, live);
        var doing = (update["entries"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(e => AhpNames.Text(e["status"]) == "in_progress") is { } entry ? AhpNames.Text(entry["content"]) : null;
        if (doing != State.Activity) Apply(new ChatActivityChangedAction { Activity = doing });
    }

    /// <summary>ACP tool content as AHP's: text as text, a resource link as a resource, a diff and a terminal described in text (step 1).</summary>
    static List<ToolResultContent> Content(JsonArray content)
    {
        var mapped = new List<ToolResultContent>();
        foreach (var item in content.OfType<JsonObject>())
            switch (AhpNames.Text(item["type"]))
            {
                case "content" when item["content"] is JsonObject block:
                    switch (AhpNames.Text(block["type"]))
                    {
                        case "text" when AhpNames.Text(block["text"]) is { } text:
                            mapped.Add(new ToolResultContent(new ToolResultTextContent { Text = text }));
                            break;
                        case "resource_link" when AhpNames.Text(block["uri"]) is { } uri:
                            mapped.Add(new ToolResultContent(new ToolResultResourceContent { Uri = uri }));
                            break;
                        case "resource" when block["resource"] is JsonObject resource:
                            if (AhpNames.Text(resource["text"]) is { } inline) mapped.Add(new ToolResultContent(new ToolResultTextContent { Text = inline }));
                            else if (AhpNames.Text(resource["uri"]) is { } link) mapped.Add(new ToolResultContent(new ToolResultResourceContent { Uri = link }));
                            break;
                    }
                    break;
                case "diff":
                    mapped.Add(new ToolResultContent(new ToolResultTextContent { Text = DiffText(item) }));
                    break;
                case "terminal":
                    mapped.Add(new ToolResultContent(new ToolResultTextContent { Text = $"Terminal {AhpNames.Text(item["terminalId"])}" }));
                    break;
            }
        return mapped;
    }

    /// <summary>
    /// A diff in text. AHP's <c>fileEdit</c> refers to its two sides by URIs the client reads through
    /// <c>resourceRead</c>, which the face serves only from step 2; until then a diff is said in text.
    /// </summary>
    internal static string DiffText(JsonObject diff)
    {
        var path = AhpNames.Text(diff["path"]) ?? "a file";
        var before = AhpNames.Text(diff["oldText"]);
        var after = AhpNames.Text(diff["newText"]) ?? "";
        var removed = before is null ? [] : before.Split('\n');
        var added = after.Split('\n');
        var text = new StringBuilder(before is null ? $"Created {path}" : $"Edited {path}");
        const int Shown = 200;
        if (removed.Length + added.Length > Shown)
            return text.Append($" ({removed.Length} lines before, {added.Length} after)").ToString();
        text.Append("\n```diff");
        foreach (var line in removed) text.Append("\n-").Append(line.TrimEnd('\r'));
        foreach (var line in added) text.Append("\n+").Append(line.TrimEnd('\r'));
        return text.Append("\n```").ToString();
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The user message of a turn: who wrote it, from <c>gorynych/origin</c>, and the service's marks of it in <c>_meta</c>.</summary>
    static Message Message(string text, JsonObject? meta)
    {
        var kind = AhpNames.Text(meta?[GorynychProtocol.MetaOrigin]) switch
        {
            "peer" or "channel" or "live" or "report" or "spawn" => MessageKind.Agent,
            "notice" => MessageKind.SystemNotification,
            _ => MessageKind.User,
        };
        var message = new Message { Text = text, Origin = new MessageOrigin { Kind = kind } };
        var kept = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in new[] { GorynychProtocol.MetaOrigin, GorynychProtocol.MetaSender, GorynychProtocol.MetaFromSessionId, GorynychProtocol.MetaOpinion })
            if (meta?[key] is { } value) kept[key] = AhpNames.Element(value);
        if (kept.Count > 0) message.Meta = kept;
        return message;
    }

    /// <summary>The text of a content block; other blocks are left out in step 1.</summary>
    static string TextOf(JsonNode? content) =>
        content is JsonObject block && AhpNames.Text(block["type"]) == "text" ? AhpNames.Text(block["text"]) ?? "" : "";

    void Apply(object action)
    {
        var wrapped = new StateAction(action);
        Emit?.Invoke(wrapped);
        Reducers.ApplyToChat(State, wrapped);
        Applied?.Add(wrapped);
    }
}
