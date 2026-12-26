using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

// A comparison for one settled Codex shell invocation. Never return an
// Observation here: this evidence cannot authorize CommitContinuation.
internal static class NativeHybridPreview
{
    static string? Text(JsonNode? n) => UpdateMetadata.Text(n);
    static string? Kind(JsonObject row) => Text(row["sessionUpdate"]);
    static bool Only(JsonObject row, params string[] keys) => row.All(p => keys.Contains(p.Key));

    static bool Idle(JsonObject state) => Kind(state) == "state_update" && Text(state["state"]) == "idle" &&
        state["background"] is JsonArray { Count: 0 } && state["error"] == null;

    static bool Running(JsonObject state) => Kind(state) == "state_update" && Text(state["state"]) == "running" &&
        state["background"] is JsonArray { Count: 0 } && state["error"] == null && state["stopReason"] == null;

    static bool EndTurn(JsonObject state) => Idle(state) && Text(state["stopReason"]) == "end_turn";

    // Once the feed owns ordering, verify any concurrent native work against
    // the actual subscriber frames. Only one bound text turn is supported.
    internal static bool Covers(NativeIngress.Cursor start, IReadOnlyList<NativeSessionUpdate> newer,
        IReadOnlyList<JsonObject> sent, (Guid Connection, string Service, string Native)? binding)
    {
        if (newer.Count == 0) return binding == null;
        if (binding is not { } ids || ids.Connection != start.Connection ||
            newer.Any(x => x.History || x.SessionId != start.Root || x.OwnerSessionId != null) ||
            sent.Count != newer.Count + 1 || sent.Count < 5 ||
            !Running(sent[0]) || !Running(sent[2]) || !Running(newer[0].Update) ||
            Kind(sent[1]) != "user_message_chunk" || Text(sent[1]["messageId"]) != ids.Service ||
            !EndTurn(sent[^1]) || !EndTurn(newer[^1].Update)) return false;

        // Both running frames and both terminal states are already accounted for.
        int next = 3;
        bool echoed = false, answered = false;
        string? replyId = null;
        for (int i = 1; i < newer.Count - 1; i++)
        {
            var row = newer[i];
            var patch = row.Update;
            switch (Kind(patch))
            {
                case "user_message_chunk":
                    if (echoed || answered || Text(patch["messageId"]) != ids.Native ||
                        patch["content"] is not JsonObject input || Text(input["type"]) != "text" ||
                        !JsonNode.DeepEquals(patch["content"], sent[1]["content"])) return false;
                    echoed = true;
                    continue;
                case "agent_message_chunk":
                    if (!echoed || Text(patch["messageId"]) is not { Length: > 0 } id ||
                        (replyId ??= id) != id || id == ids.Native || id == ids.Service ||
                        patch["content"] is not JsonObject answer || Text(answer["type"]) != "text") return false;
                    answered = true;
                    break;
                case "usage_update":
                case "session_info_update":
                    break;
                default: return false;
            }
            if (next >= sent.Count - 1 || !JsonNode.DeepEquals(V2ClientProjection.Update(row, false), sent[next++])) return false;
        }
        return answered && next == sent.Count - 1;
    }

    // Historical comparison only. Revalidate the old tool and Steer with
    // the same rules, then require every subsequent pair in order.
    internal static bool MatchesRestart(SqliteNativeIngressStore.HybridSnapshot saved, NativeHostRead.ResumeSample sample) =>
        MatchesRestart(saved.Preview.Previous, [saved.First, saved.Second], sample);

    internal static bool MatchesRestart(SqliteNativeIngressStore.HybridPrefix saved, NativeHostRead.ResumeSample sample) =>
        MatchesRestart(saved.Preview.Previous, saved.Turns, sample);

    static bool MatchesRestart(SessionFeed.HistoricalDialogue previous,
        SqliteNativeIngressStore.HybridTurn[] turns, NativeHostRead.ResumeSample sample)
    {
        if (turns.Length == 0 || sample.Next.Connection == Guid.Empty ||
            turns.Any(turn => turn.End.Connection == sample.Next.Connection) ||
            sample.Replay.History.Any(x => !x.History || x.SessionId != sample.Next.Root || x.OwnerSessionId != null))
            return false;
        int users = 0, split = 0;
        foreach (var row in sample.Replay.History)
        {
            if (Kind(row.Update) == "user_message" && ++users == 3) break;
            split++;
        }
        if (users != 3 || !Matches(previous, sample with
            { Replay = sample.Replay with { History = sample.Replay.History.Take(split).ToArray() } })) return false;

        var rest = new Transcript(sample.Replay.History.Skip(split).Select(x => x.Update).ToArray());
        foreach (var turn in turns)
        {
            if (!Covers(turn.After, turn.Source, turn.Wire, turn.Binding) ||
                !rest.Message("user_message", out var user, out var question) || user != turn.Binding.Native ||
                question != Text(turn.Wire[1]["content"]?["text"]) ||
                !rest.Message("agent_message", out var agent, out var answer)) return false;
            var chunks = turn.Source.Where(x => Kind(x.Update) == "agent_message_chunk").ToArray();
            if (agent != Text(chunks[0].Update["messageId"]) ||
                answer != string.Concat(chunks.Select(x => Text(x.Update["content"]?["text"])))) return false;
        }
        return rest.Done;
    }

    internal static bool Matches(SessionFeed.HistoricalDialogue old, NativeHostRead.ResumeSample sample)
    {
        var root = old.Checkpoint.Root;
        if (sample.Next.Root != root || sample.Next.Connection == old.Checkpoint.Connection ||
            sample.Replay.End.Connection != sample.Next.Connection || sample.Replay.End.Root != root ||
            sample.Next.Position < sample.Replay.End.Position || !Idle(old.RootState) ||
            old.Inputs is not [{ Steer: false }, { Steer: true }] ||
            old.Inputs.Any(x => string.IsNullOrWhiteSpace(x.NativeId)) ||
            old.Inputs[0].NativeId == old.Inputs[1].NativeId ||
            old.History.Any(x => x.Target != root) ||
            sample.Replay.History.Any(x => !x.History || x.SessionId != root || x.OwnerSessionId != null) ||
            sample.Tail.Any(x => x.History || x.SessionId != root || x.OwnerSessionId != null) ||
            sample.Tail.Count == 0) return false;

        var idle = sample.Tail[^1].Update;
        if (!Idle(idle) || idle.Count != 3) return false;
        foreach (var row in sample.Tail.SkipLast(1))
        {
            var patch = row.Update;
            if (Kind(patch) == "usage_update")
            {
                if (!Only(patch, "sessionUpdate", "used", "size") ||
                    patch["used"] is not JsonValue used || !used.TryGetValue<long>(out var n) || n < 0 ||
                    patch["size"] is not JsonValue size || !size.TryGetValue<long>(out var total) || total < 0)
                    return false;
            }
            else if (Kind(patch) != "session_info_update" || !Only(patch, "sessionUpdate", "title", "_meta") ||
                patch["title"] != null && Text(patch["title"]) == null ||
                patch["_meta"] != null && !JsonNode.DeepEquals(patch["_meta"], IdleMetadata) ||
                V2ClientProjection.Update(row, false) == null) return false;
        }

        var saved = new Transcript(old.History.Select(x => x.Patch).ToArray());
        var replay = new Transcript(sample.Replay.History.Select(x => x.Update).ToArray());
        var ids = new HashSet<string>();
        bool Message(string role, SessionFeed.PublishedInput? binding = null)
        {
            if (!saved.Message(role, out var id, out var body) ||
                !replay.Message(role, out var restored, out var text) || body != text ||
                binding != null && binding.Id != id || (binding?.NativeId ?? id) != restored) return false;
            return ids.Add(restored);
        }

        if (!Message("user_message", old.Inputs[0]) || !Message("agent_message") ||
            saved.Take("terminal_update") is not { } terminal ||
            saved.Take("tool_call_update") is not { } start ||
            Text(start["status"]) != "in_progress" || Text(start["name"]) != "exec_command" ||
            Text(start["kind"]) != "execute" || Text(start["toolCallId"]) is not { Length: > 0 } tool ||
            start["content"] is not JsonArray { Count: 1 } content || content[0] is not JsonObject link || link.Count != 2 ||
            Text(link["type"]) != "terminal" || Text(link["terminalId"]) is not { Length: > 0 } tid ||
            Text(terminal["terminalId"]) != tid || terminal.Count != 4 ||
            start["rawInput"] is not JsonObject raw || raw.Count != 2 ||
            Text(raw["command"]) is not { Length: > 0 } command || command != Text(terminal["command"]) ||
            Text(raw["cwd"]) is not { Length: > 0 } cwd || cwd != Text(terminal["cwd"]) ||
            !Only(start, "sessionUpdate", "toolCallId", "name", "kind", "status", "title", "rawInput", "content") ||
            !Message("user_message", old.Inputs[1])) return false;

        // A display-only command refresh can abbreviate the original launch.
        if (saved.Take("terminal_update") is not { Count: 4 } display ||
            Text(display["terminalId"]) != tid || Text(display["cwd"]) != cwd ||
            Text(display["command"]) is not { Length: > 0 }) return false;

        // Preserve the side of completion on which the answer was published.
        bool answerLast = !saved.At("agent_message");
        if (!answerLast && !Message("agent_message")) return false;

        var exit = saved.Take("terminal_update");
        if (exit is { Count: 3 } && Text(exit["terminalId"]) == tid &&
            exit["exitStatus"] is JsonObject pending && JsonNode.DeepEquals(pending, Pending))
            exit = saved.Take("terminal_update");
        if (exit is not { Count: 3 } || Text(exit["terminalId"]) != tid ||
            !JsonNode.DeepEquals(exit["exitStatus"], Success) ||
            saved.Take("tool_call_update") is not { Count: 4 } end ||
            Text(end["toolCallId"]) != tool || Text(end["name"]) != "exec_command" ||
            Text(end["status"]) != "completed") return false;
        if (saved.At("terminal_update") && (saved.Take("terminal_update") is not { Count: 2 } last ||
            Text(last["terminalId"]) != tid)) return false;

        if (replay.Take("terminal_update") is not { } introduction ||
            replay.Take("tool_call_update") is not { } final || replay.Take("terminal_update") is not { } result ||
            (answerLast && !Message("agent_message")) || !saved.Done || !replay.Done) return false;
        var completed = start.DeepClone().AsObject();
        completed["status"] = "completed";
        return Equivalent(terminal, introduction) && Equivalent(completed, final) && Equivalent(exit, result);
    }

    static readonly JsonNode IdleMetadata = JsonNode.Parse("""{"codex":{"threadStatus":{"type":"idle"}}}""")!;
    static readonly JsonNode Pending = JsonNode.Parse("""{"exitCode":null,"signal":null}""")!;
    static readonly JsonNode Success = JsonNode.Parse("""{"exitCode":0,"signal":null}""")!;

    static bool Equivalent(JsonObject expected, JsonObject actual)
    {
        var copy = actual.DeepClone().AsObject();
        foreach (var key in new[] { "_meta", "capabilities", "locations", "rawOutput" })
            if (copy[key] == null) copy.Remove(key);
        return JsonNode.DeepEquals(expected, copy);
    }

    sealed class Transcript(JsonObject[] rows)
    {
        int index;
        internal bool Done => index == rows.Length;
        internal bool At(string kind) => !Done && Kind(rows[index]) == kind;
        internal JsonObject? Take(string kind) => !Done && Kind(rows[index]) == kind ? rows[index++] : null;

        internal bool Message(string role, out string id, out string body)
        {
            id = body = "";
            if (Take(role) is not { } header || header["content"] is not JsonArray { Count: 0 } ||
                !Only(header, "sessionUpdate", "messageId", "content", "_meta") || header["_meta"] != null ||
                Text(header["messageId"]) is not { Length: > 0 } key) return false;
            var text = new StringBuilder();
            while (Take(role + "_chunk") is { } chunk)
            {
                if (chunk.Count != 3 || Text(chunk["messageId"]) != key ||
                    chunk["content"] is not JsonObject { Count: 2 } block || Text(block["type"]) != "text" ||
                    Text(block["text"]) is not { } value) return false;
                text.Append(value);
            }
            id = key;
            body = text.ToString();
            return body.Length > 0;
        }
    }
}
