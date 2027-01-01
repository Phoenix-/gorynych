using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

// One fresh creator subscription and exactly one complete text-only work
// turn. Preserve visible text, including whitespace. Never select a turn by
// the similarity of its answer to an assignment summary.
internal static class NativePeerTurn
{
    internal static string Read(IEnumerable<(string Address, JsonObject Update)> source,
        string root, string input, string envelope)
    {
        var rows = source.Take(8193).ToArray();
        if (rows.Length > 8192 || !NativeMailboxEvidence.Matches(rows, root, input, envelope, replay: false))
            throw Ambiguous();
        var text = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? active = null;
        bool started = false, running = false, ended = false;
        foreach (var (address, row) in rows)
        {
            if (address != root) throw Ambiguous();
            switch ((string?)row["sessionUpdate"])
            {
                case "user_message" or "user_message_chunk":
                    if (ended || active is not null || (string?)row["messageId"] != input) throw Ambiguous();
                    started = true;
                    break;
                case "agent_message" or "agent_message_chunk":
                    if (!started || ended || (string?)row["messageId"] is not { Length: > 0 } id) throw Ambiguous();
                    var header = (string)row["sessionUpdate"]! == "agent_message";
                    if (active != id)
                    {
                        if (!seen.Add(id)) throw Ambiguous();
                        if (active is not null) text.Append('\n');
                        active = id;
                    }
                    else if (header) throw Ambiguous();
                    if (!header) Append(row["content"]);
                    else if (row["content"] is JsonArray blocks)
                        foreach (var block in blocks) Append(block);
                    else if (row["content"] is not null) throw Ambiguous();
                    break;
                case "state_update":
                    if (row["background"] is not JsonArray { Count: 0 }) throw Ambiguous();
                    if ((string?)row["state"] == "idle")
                    {
                        if (!started && !running && row["stopReason"] is null) break;
                        if (!running || ended || (string?)row["stopReason"] != "end_turn") throw Ambiguous();
                        ended = true;
                    }
                    else if (!ended && (string?)row["state"] is "running" or "requires_action")
                        running = true;
                    else throw Ambiguous();
                    break;
                case "subagent_update" or "replay_complete":
                    throw Ambiguous();
            }
        }
        var result = text.ToString();
        if (!ended || string.IsNullOrWhiteSpace(result) || Encoding.UTF8.GetByteCount(result) > 16384) throw Ambiguous();
        return result;

        void Append(JsonNode? block)
        {
            if ((string?)block?["type"] != "text" || (string?)block?["text"] is not { } part ||
                part.Length > 16384 - text.Length) throw Ambiguous();
            text.Append(part);
        }
    }

    static InvalidDataException Ambiguous() => new("Expected one complete native turn for the observed delegation.");
}
