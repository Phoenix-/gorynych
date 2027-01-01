using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_CHILD_CONTINUATION")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_CHILD_CONTINUATION")]
    public void NativeContinuationCheckRecordedChild(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive($"Requires a completed external child probe in {variable}.");
            return;
        }
        CheckExternalChild(path, name);
    }

    [TestMethod]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_CHILD_SOURCE", "GORYNYCH_RECORDED_CLAUDE_CHILD_COLD")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_CHILD_SOURCE", "GORYNYCH_RECORDED_CODEX_CHILD_COLD")]
    public void NativeContinuationCheckSeparateColdRead(string name, string original, string recording)
    {
        if (Environment.GetEnvironmentVariable(original) is not { Length: > 0 } source ||
            Environment.GetEnvironmentVariable(recording) is not { Length: > 0 } cold)
        {
            Assert.Inconclusive($"Requires {original} and {recording}.");
            return;
        }
        var (manifest, rows) = RecordedExternalTurn(source, name);
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(cold, "manifest.json")))!;
        foreach (var key in new[] { "agent", "root", "child", "initial", "inserted", "seed", "word" })
            Assert.IsTrue(JsonNode.DeepEquals(manifest[key], saved[key]), $"Different cold recording for {key}.");
        CheckExternalChild(cold, name, from: 2, previous: rows);
    }

    sealed record ChildText(string Session, string Kind, string Id, string Text, string? From = null,
        string? To = null, string? SenderId = null, string? RecipientId = null);

    // Independent of the reader. A replay may replace a sequence of live
    // appends with a header and a single body. Compare the resulting
    // ordered messages, preserving both addresses and both message references.
    static ChildText[] ChildMessages(JsonObject[] rows)
    {
        var order = new List<ChildText>();
        var index = new Dictionary<(string, string, string), int>();
        foreach (var row in rows)
        {
            var value = row["update"]!.AsObject();
            var kind = (string)value["sessionUpdate"]!;
            bool chunk = kind.EndsWith("_chunk", StringComparison.Ordinal);
            if (chunk) kind = kind[..^6];
            if (kind is not ("user_message" or "agent_message" or "session_message")) continue;
            var session = (string)row["sessionId"]!;
            var id = (string)value["messageId"]!;
            var key = (session, kind, id);
            if (index.TryAdd(key, order.Count)) order.Add(new(session, kind, id, ""));
            var i = index[key];
            var prior = order[i];
            string? Patch(string field, string? previous) =>
                value.TryGetPropertyValue(field, out var updated) ? (string?)updated : previous;
            string Body(JsonNode? block) => (string?)block?["type"] == "text"
                ? (string)block!["text"]! : throw new AssertFailedException("Expected a text block.");
            string text = prior.Text;
            if (chunk) text += Body(value["content"]);
            else if (value.TryGetPropertyValue("content", out var reset))
                text = reset is null ? "" : string.Concat(reset.AsArray().Select(Body));
            order[i] = prior with
            {
                Text = text, From = Patch("senderSessionId", prior.From), To = Patch("recipientSessionId", prior.To),
                SenderId = Patch("senderMessageId", prior.SenderId), RecipientId = Patch("recipientMessageId", prior.RecipientId),
            };
        }
        return order.ToArray();
    }

    static void CheckExternalChild(string evidence, string name, int from = 1, int through = 2, JsonObject[]? previous = null)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(evidence, "manifest.json")))!;
        Assert.AreEqual(name, (string?)manifest["agent"]);
        var root = (string)manifest["root"]!;
        var child = (string)manifest["child"]!;
        var word = (string)manifest["word"]!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(child) || root == child);
        var input = new[] { (string)manifest["initial"]!, (string)manifest["inserted"]! };
        Assert.AreNotEqual(input[0], input[1]);
        var live = previous is null ? null : ChildMessages(previous);
        static string? Kind(JsonObject u) => (string?)u["sessionUpdate"];
        static JsonObject[] Work(IEnumerable<JsonObject> rows) =>
            rows.Where(r => Kind(r) is "user_message" or "user_message_chunk" or "agent_message" or "agent_message_chunk" or
                "agent_thought" or "agent_thought_chunk" or "session_message" or "session_message_chunk" or
                "tool_call_update" or "tool_call_content_chunk" or "terminal_update" or "terminal_output_chunk").Select(r =>
            {
                var copy = r.DeepClone().AsObject();
                if (Kind(r) is "tool_call_update" or "terminal_update") copy.Remove("capabilities");
                return copy;
            }).ToArray();

        // Only a joining reader needs an explicit initial empty body
        // before a message that was first created by a live append.
        static IEnumerable<JsonObject> AsHistory(JsonObject[] updates)
        {
            HashSet<(string, string)> initialized = [];
            foreach (var row in updates)
            {
                if (row["messageId"] is JsonValue message)
                {
                    var kind = Kind(row)!;
                    var id = message.GetValue<string>();
                    if (kind.EndsWith("_chunk", StringComparison.Ordinal))
                    {
                        if (initialized.Add((kind[..^6], id)))
                            yield return new JsonObject
                            {
                                ["sessionUpdate"] = kind[..^6], ["messageId"] = id, ["content"] = new JsonArray(),
                            };
                    }
                    else if (row.ContainsKey("content")) initialized.Add((kind, id));
                }
                yield return row;
            }
        }

        for (int pass = from; pass <= through; pass++)
        {
            var methods = manifest[$"calls{pass}"]!.AsArray().Select(v => (string)v!).ToArray();
            CollectionAssert.AreEqual(pass == 1 ? new[] { "initialize", "session/resume", "session/prompt" } :
                new[] { "initialize", "session/resume" }, methods);
            JsonObject[] Rows(string key) => File.ReadLines(Path.Combine(evidence, $"{key}-{pass}.jsonl"))
                .Select(s => JsonNode.Parse(s)!.AsObject()).ToArray();
            JsonObject[] At(JsonObject[] rows, string session) => rows.Where(r => (string?)r["sessionId"] == session)
                .Select(r => r["update"]!.AsObject()).ToArray();
            var source = Rows("native");
            Assert.IsTrue(source.All(r => (string?)r["sessionId"] == root ? r["owner"] is null :
                (string?)r["sessionId"] == child && (string?)r["owner"] == root));
            var rootRows = At(source, root);
            var messages = NativeMessages(rootRows);
            CollectionAssert.AreEqual(input, messages.Where(m => m.Kind == "user_message").Select(m => m.Id).ToArray());
            Assert.AreEqual((string?)manifest["seed"], messages.First(m => m.Kind == "agent_message").Text);
            Assert.AreEqual(word, messages.Last(m => m.Kind == "agent_message").Text);
            var complete = ChildMessages(source);
            Assert.IsTrue(complete.Any(m => m.Session == child && m.Text.Trim() == word));
            if (live is not null) Assert.IsTrue(live.SequenceEqual(complete), "Changed message, ID or address on cold resume.");
            live = complete;
            var readers = new[] { "first", "second", "joined" }.ToDictionary(key => key, Rows);
            foreach (var (reader, rows) in readers)
            {
                Assert.IsTrue(complete.SequenceEqual(ChildMessages(rows)), $"{reader} changed an addressed message.");
                if (pass != 1 || reader == "joined") continue;
                // The two openings can fold different initial controls. Once
                // the turn begins, compare the entire routed suffix, including
                // intermediate background changes and the last foreground idle.
                int start = ExternalTurnStart(source, root, input[1]);
                int seen = ExternalTurnStart(rows, root, input[1]);
                Assert.AreEqual(source.Length - start, rows.Length - seen);
                for (int i = 0; i < source.Length - start; i++)
                {
                    var expected = source[start + i]["update"]!.DeepClone().AsObject();
                    if (Kind(expected) is "tool_call_update" or "subagent_update" or "terminal_update")
                        expected.Remove("capabilities");
                    Assert.AreEqual((string?)source[start + i]["sessionId"], (string?)rows[seen + i]["sessionId"]);
                    Assert.IsTrue(JsonNode.DeepEquals(expected, rows[seen + i]["update"]), $"{reader} live frame {i}.");
                }
            }
            foreach (var address in new[] { root, child })
            {
                var local = At(source, address);
                var work = Work(local);
                Assert.IsTrue(work.Any(u => Kind(u) == "session_message"));
                var current = local.Last(u => Kind(u) == "state_update");
                foreach (var (key, all) in readers)
                {
                    var rows = At(all, address);
                    var marker = pass == 2 || key == "joined" || address == root;
                    Assert.AreEqual(marker ? 1 : 0, rows.Count(r => Kind(r) == "replay_complete"));
                    var expected = key == "joined" ? AsHistory(work).ToArray() : work;
                    var expectedHistory = pass == 2 || key == "joined" ? expected.Length :
                        Work(source.Where(r => (string?)r["sessionId"] == address && (bool)r["history"]!)
                            .Select(r => r["update"]!.AsObject())).Length;
                    if (marker)
                        Assert.AreEqual(expectedHistory, Work(rows.TakeWhile(r => Kind(r) != "replay_complete")).Length);
                    var actual = Work(rows);
                    Assert.HasCount(expected.Length, actual);
                    for (int i = 0; i < expected.Length; ++i)
                        Assert.IsTrue(JsonNode.DeepEquals(expected[i], actual[i]), $"{key} pass {pass}, different work at {i}.");
                    Assert.IsTrue(JsonNode.DeepEquals(current, rows.Last(r => Kind(r) == "state_update")));
                    if (address != child) continue;
                    Assert.IsTrue(all.All(r => (string?)r["sessionId"] == root || (string?)r["sessionId"] == child));
                    var intro = Array.FindIndex(all, r => (string?)r["sessionId"] == root &&
                        (string?)r["update"]!["sessionUpdate"] == "subagent_update" && (string?)r["update"]!["sessionId"] == child);
                    Assert.IsTrue(intro >= 0 && intro < Array.FindIndex(all, r => (string?)r["sessionId"] == child));
                    var parent = At(all, root);
                    int mirror = Array.FindLastIndex(parent, u => Kind(u) == "subagent_update" &&
                        (string?)u["sessionId"] == child && u.ContainsKey("state"));
                    Assert.IsTrue(mirror > Array.FindIndex(parent, u => Kind(u) == "replay_complete"));
                    var expectedMirror = rootRows.Last(u => Kind(u) == "subagent_update" && u.ContainsKey("state"));
                    Assert.IsTrue(JsonNode.DeepEquals(expectedMirror["state"], parent[mirror]["state"]));
                    var last = Array.FindLastIndex(parent, u => Kind(u) == "state_update");
                    if (parent[last]["background"] is JsonArray { Count: > 0 } && key == "joined")
                        Assert.IsTrue(mirror < last);
                }
                Console.WriteLine($"pass={pass} root={address == root} work={work.Length} current={current["state"]} totalMessages={complete.Length}");
            }
        }
    }
}
