using System.Text.Json.Nodes;
using Gorynych.Acp;

namespace Gorynych.Adapters.Claude;

/// <summary>
/// Pure mapping between Claude Code's stream-json messages (<c>claude -p --input-format stream-json
/// --output-format stream-json</c>, the protocol the Agent SDK speaks) and ACP. Kept free of state
/// and I/O, like <see cref="ClaudeHooks"/>, so tests can run it on recorded lines. The mapping is
/// documented in docs/adapters.md.
/// </summary>
public static class StreamJson
{
    /// <summary>The flags every headless launch starts with.</summary>
    public static readonly string[] BaseArgs =
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
        "--include-partial-messages", "--replay-user-messages", "--permission-prompt-tool=stdio",
    ];

    /// <summary>
    /// The per-launch settings of a headless session: no hooks; the gorynych tools that need no
    /// approval allowed, and the rule that hides gorynych-outside.
    /// </summary>
    public static JsonObject Settings() => new() { ["permissions"] = ClaudeHooks.Permissions() };

    // ---------------------------------------------------------------- adapter → Claude

    /// <summary>A user message for Claude's stdin, stamped with <paramref name="uuid"/> so its replay can be told apart.</summary>
    public static JsonObject UserMessage(string uuid, JsonNode content) => new()
    {
        ["type"] = "user",
        ["uuid"] = uuid,
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = content },
        ["parent_tool_use_id"] = null,
    };

    /// <summary>
    /// ACP prompt content as Anthropic message content: plain text when every block is text (joined
    /// by blank lines, resource links as <c>@uri</c>), otherwise text and image blocks.
    /// </summary>
    public static JsonNode Content(IEnumerable<ContentBlock> prompt)
    {
        var blocks = prompt.ToList();
        if (blocks.All(b => b is not ImageContent))
            return JsonValue.Create(string.Join("\n\n", blocks.Select(BlockText).Where(t => t.Length > 0)))!;
        var content = new JsonArray();
        foreach (var block in blocks)
        {
            if (block is ImageContent image)
                content.Add((JsonNode)new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = image.MimeType, ["data"] = image.Data },
                });
            else if (BlockText(block) is { Length: > 0 } text)
                content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
        }
        return content;
    }

    /// <summary>The text of an ACP block the adapter passes on as text; empty for others.</summary>
    public static string BlockText(ContentBlock block) => block switch
    {
        TextContent t => t.Text,
        ResourceLink l => $"@{l.Uri}",
        _ => "",
    };

    /// <summary>True when the prompt has some text or an image to send.</summary>
    public static bool HasContent(IEnumerable<ContentBlock> prompt) =>
        prompt.Any(b => b is ImageContent || BlockText(b).Length > 0);

    public static JsonObject Allow(JsonObject input) => new() { ["behavior"] = "allow", ["updatedInput"] = input.DeepClone() };

    public static JsonObject Deny(string message) => new() { ["behavior"] = "deny", ["message"] = message };

    // ---------------------------------------------------------------- Claude → ACP

    /// <summary>Native authentication and billing errors (<c>SDKAssistantMessageError</c>), relayed as prompt failures.</summary>
    public static readonly HashSet<string> AuthenticationErrors =
        ["authentication_failed", "oauth_org_not_allowed", "account_on_hold", "verification_required", "billing_error"];

    /// <summary>The <c>error</c> of an <c>assistant</c> message when it is one of <see cref="AuthenticationErrors"/>.</summary>
    public static string? AuthenticationError(JsonObject assistant) =>
        (string?)assistant["error"] is { } error && AuthenticationErrors.Contains(error) ? error : null;

    public static string? Type(JsonObject m) => (string?)m["type"];

    public static string? Subtype(JsonObject m) => (string?)m["subtype"];

    /// <summary>True for messages of a subagent (they carry the <c>Task</c> tool call they belong to).</summary>
    public static bool IsSubagent(JsonObject m) => (string?)m["parent_tool_use_id"] is { Length: > 0 };

    /// <summary>The ID of the assistant message a <c>stream_event</c> <c>message_start</c> opens.</summary>
    public static string? MessageStartId(JsonObject streamEvent) =>
        streamEvent["event"] is JsonObject e && (string?)e["type"] == "message_start" ? (string?)e["message"]?["id"] : null;

    /// <summary>A text or thinking delta of a <c>stream_event</c> as an ACP chunk of <paramref name="messageId"/>; null for other events.</summary>
    public static SessionUpdate? Delta(JsonObject streamEvent, string? messageId)
    {
        if (streamEvent["event"] is not JsonObject e || (string?)e["type"] != "content_block_delta" || e["delta"] is not JsonObject d) return null;
        return (string?)d["type"] switch
        {
            "text_delta" when (string?)d["text"] is { Length: > 0 } text =>
                new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = text }, MessageId = messageId },
            "thinking_delta" when (string?)d["thinking"] is { Length: > 0 } thinking =>
                new SessionUpdateAgentThoughtChunk { Content = new TextContent { Text = thinking }, MessageId = messageId },
            _ => null,
        };
    }

    /// <summary>The ID of a complete <c>assistant</c> message.</summary>
    public static string? AssistantId(JsonObject assistant) => (string?)assistant["message"]?["id"];

    /// <summary>The text blocks of a complete <c>assistant</c> message, joined.</summary>
    public static string AssistantText(JsonObject assistant) =>
        string.Concat(Blocks(assistant).Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"] ?? ""));

    /// <summary>The <c>tool_use</c> blocks of an <c>assistant</c> message, as ACP tool calls, with the tool's name and input.</summary>
    public static IEnumerable<(ToolCall Call, string Tool, JsonObject? Input)> ToolUses(JsonObject assistant, string? cwd = null)
    {
        foreach (var block in Blocks(assistant).Where(b => (string?)b["type"] == "tool_use"))
        {
            var tool = (string?)block["name"] ?? "tool";
            var input = block["input"] as JsonObject;
            var call = ClaudeHooks.ToolCall(new JsonObject
            {
                ["tool_name"] = tool,
                ["tool_input"] = input?.DeepClone(),
                ["tool_use_id"] = (string?)block["id"],
                ["cwd"] = (string?)assistant["cwd"] ?? cwd,
            });
            yield return (call, tool, input);
        }
    }

    /// <summary>
    /// One <c>tool_result</c> block of a <c>user</c> message, with the message's structured
    /// <c>tool_use_result</c> when it carries exactly one result and the tool whose call it answers.
    /// Kept apart from the ACP mapping so a stateful consumer (Claude's task plan) can pair the
    /// result with its call by <c>ToolCallId</c> and read the native output.
    /// </summary>
    public readonly record struct ToolResultDetail(string ToolCallId, string Tool, bool Failed, JsonNode? Structured, string? Text);

    /// <summary>
    /// The <c>tool_result</c> blocks of a <c>user</c> message. <paramref name="toolOf"/> names the
    /// tool of a <c>tool_use_id</c>.
    /// </summary>
    public static IEnumerable<ToolResultDetail> ToolResultDetails(JsonObject user, Func<string, string?> toolOf)
    {
        var results = Blocks(user).Where(b => (string?)b["type"] == "tool_result").ToList();
        foreach (var block in results)
        {
            var id = Text(block["tool_use_id"]) ?? "";
            var failed = Flag(block["is_error"]);
            var structured = results.Count == 1 ? user["tool_use_result"] : null;
            yield return new ToolResultDetail(id, toolOf(id) ?? "tool", failed, structured?.DeepClone(), ResultText(block["content"]));
        }
    }

    /// <summary>
    /// The <c>tool_result</c> blocks of a <c>user</c> message as ACP tool call updates. A message with
    /// one result carries the tool's structured output in <c>tool_use_result</c>, which becomes
    /// <c>rawOutput</c>; <paramref name="toolOf"/> names the tool of a <c>tool_use_id</c>.
    /// </summary>
    public static IEnumerable<SessionUpdateToolCallUpdate> ToolResults(JsonObject user, Func<string, string?> toolOf) =>
        ToolResultDetails(user, toolOf).Select(detail => ToolResultUpdate(detail));

    /// <summary>One tool result as its ACP update, with the structured output or the error text.</summary>
    public static SessionUpdateToolCallUpdate ToolResultUpdate(ToolResultDetail detail, string? command = null) =>
        ClaudeHooks.ToolCallFinished(new JsonObject
        {
            // A replay after a restart may not have seen the call, but shell results carry stdout/stderr.
            ["tool_name"] = detail.Tool == "tool" && detail.Structured is JsonObject output &&
                (output["stdout"] is not null || output["stderr"] is not null) ? "Bash" : detail.Tool,
            ["tool_input"] = command is null ? null : new JsonObject { ["command"] = command },
            ["tool_use_id"] = detail.ToolCallId,
            ["tool_response"] = detail.Failed ? null : (detail.Structured ?? (detail.Text is null ? null : JsonValue.Create(detail.Text))),
            ["error"] = detail.Failed ? detail.Text ?? (string?)detail.Structured : null,
        }, detail.Failed);

    /// <summary>The text of a replayed user message, or null when it carries none (a tool result).</summary>
    public static string? UserText(JsonObject user) => user["message"]?["content"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray blocks when blocks.OfType<JsonObject>().Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"]).ToList() is { Count: > 0 } texts
            => string.Join("\n\n", texts),
        _ => null,
    };

    /// <summary>True for the echo of a user message the adapter wrote (<c>--replay-user-messages</c>).</summary>
    public static bool IsReplay(JsonObject user) => (bool?)user["isReplay"] == true;

    /// <summary>A native task completion delivered as input to a new Claude turn.</summary>
    public static bool IsTaskNotificationInput(JsonObject user) =>
        (string?)user["origin"]?["kind"] == "task-notification" ||
        UserText(user) is { } text && text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal);

    /// <summary>
    /// True for a user message Claude Code writes itself about a slash command it ran: the command's
    /// echo (<c>&lt;command-…&gt;</c>) or its output (<c>&lt;local-command-…&gt;</c>). <c>set_model</c>
    /// replays one in a session that has a conversation (<c>&lt;local-command-stdout&gt;Set model to …</c>,
    /// a <c>uuid</c> of Claude's own; probed with 2.1.302), and no turn or <c>result</c> follows it.
    /// </summary>
    public static bool IsCommandRecord(string text) =>
        text.StartsWith("<command-", StringComparison.Ordinal) || text.StartsWith("<local-command-", StringComparison.Ordinal);

    /// <summary>How a <c>result</c> ends the ACP turn.</summary>
    /// <param name="cancelled">The client cancelled this turn.</param>
    public static StopReason StopReasonOf(JsonObject result, bool cancelled)
    {
        if (cancelled) return StopReason.Cancelled;
        return (Subtype(result), (string?)result["stop_reason"]) switch
        {
            ("error_max_turns", _) => StopReason.MaxTurnRequests,
            (_, "max_tokens") => StopReason.MaxTokens,
            (_, "refusal") => StopReason.Refusal,
            _ => StopReason.EndTurn,
        };
    }

    /// <summary>What went wrong in a failed <c>result</c>, for a note in the feed; null for a success.</summary>
    public static string? ResultError(JsonObject result)
    {
        if ((bool?)result["is_error"] != true && Subtype(result) == "success") return null;
        if (Subtype(result) == "error_max_turns") return null; // the stop reason says it
        var errors = (result["errors"] as JsonArray)?.Select(e => (string?)e).Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
        var text = errors.Count > 0 ? string.Join("; ", errors) : (string?)result["result"];
        return string.IsNullOrWhiteSpace(text) ? Subtype(result) ?? "error" : text;
    }

    static IEnumerable<JsonObject> Blocks(JsonObject m) => (m["message"]?["content"] as JsonArray)?.OfType<JsonObject>() ?? [];

    static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    static string? ResultText(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Where(p => (string?)p["type"] == "text").Select(p => (string?)p["text"])),
        _ => null,
    };
}
