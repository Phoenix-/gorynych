using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>
/// Brings a session's journal up to date with its agent's own history, which may have grown outside
/// Gorynych (docs/service-protocol.md, "History made outside Gorynych"). Given what the agent
/// replayed when the session was opened, it decides what to append, or that the history was
/// rewritten and is imported again. Pure: the conductor applies the plan.
/// </summary>
internal static class HistoryCatchUp
{
    /// <summary>What the agent replayed.</summary>
    public enum Replayed
    {
        /// <summary>What follows the journal's mark.</summary>
        AfterMark,

        /// <summary>
        /// All of it: there was no mark (a journal from before marks, an agent without them, Kimi),
        /// or the mark is no longer in the history.
        /// </summary>
        All,
    }

    public enum Kind { Nothing, Append, Replace }

    /// <summary>
    /// The updates to append, or the journal's new entries; whether the journal then misses a part
    /// of the history (the replay was longer than the journal keeps, and what it dropped was not in
    /// the journal yet); and why, for the log.
    /// </summary>
    public sealed record Plan(Kind Kind, List<JsonObject> Updates, bool Trimmed, string Why);

    public const string NativeOrigin = "native";
    public const string NoticeOrigin = "notice";
    public const string HistoryRewritten = "historyRewritten";

    const string Reminder = "<system-reminder>";
    const string ReminderEnd = "</system-reminder>";

    sealed class TurnTracking
    {
        public readonly Dictionary<JsonObject, int> Sources = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<JsonObject, int> Outputs = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<int> Partial = [];
        public bool Trimmed;
        public bool Imported;
    }

    sealed record TurnAlignment(Plan Plan, int Boundary, bool Trimmed, bool Imported, Dictionary<JsonObject, int> Positions);

    /// <param name="journal">The journal as it is.</param>
    /// <param name="replay">The agent's updates in the order it sent them (its last ones, when <paramref name="dropped"/>).</param>
    /// <param name="dropped">Older updates of the replay were dropped, as the journal could not keep them.</param>
    /// <param name="agent">The agent's display name, for the notice of a rewrite.</param>
    public static Plan Make(IReadOnlyList<JsonNode> journal, IReadOnlyList<JsonObject> replay, Replayed replayed, string agent, bool dropped = false)
    {
        if (journal.Any(SubagentRouting.IsPreview)) journal = journal.Where(u => !SubagentRouting.IsPreview(u)).ToArray();
        var full = replay.Where(u => !SubagentRouting.IsPreview(u)).ToList();
        var tracking = new TurnTracking();
        var history = new List<JsonObject>();
        for (var i = 0; i < full.Count; i++)
        {
            var row = full[i];
            if (!SessionJournal.IsTurnKind((string?)row["sessionUpdate"]) || WithoutReminder(row) is not { } turn) continue;
            if (ReferenceEquals(turn, row)) turn = row.DeepClone().AsObject();
            history.Add(turn);
            tracking.Sources[turn] = i;
        }
        var alignment = AlignTurns(journal, history, replayed, agent, dropped, tracking);
        return WeaveCompactions(journal, full, alignment, replayed);
    }

    static TurnAlignment AlignTurns(IReadOnlyList<JsonNode> journal, List<JsonObject> history, Replayed replayed, string agent, bool dropped, TurnTracking tracking)
    {
        var plan = history.Count == 0
            ? new Plan(Kind.Nothing, [], false, "the agent replayed no turn; the journal is kept")
            : MakeTurns(journal, history, replayed, agent, dropped, tracking);
        if (history.Count == 0)
        {
            tracking.Trimmed = dropped;
            tracking.Imported = journal.Count == 0 && replayed != Replayed.AfterMark;
        }
        var appended = tracking.Outputs.Values.ToHashSet();
        var boundary = history.Select(turn => tracking.Sources[turn])
            .Where(pos => !appended.Contains(pos) || tracking.Partial.Contains(pos)).DefaultIfEmpty(-1).Max();
        return new TurnAlignment(plan, boundary, tracking.Trimmed, tracking.Imported, tracking.Outputs);
    }

    static Plan MakeTurns(IReadOnlyList<JsonNode> journal, List<JsonObject> history, Replayed replayed, string agent, bool dropped, TurnTracking tracking)
    {
        Plan Appending(IEnumerable<JsonObject> updates, bool native, bool trimmed, string why)
        {
            tracking.Trimmed = trimmed;
            tracking.Imported = !native;
            var copies = new List<JsonObject>();
            foreach (var update in updates)
            {
                var copy = native ? Native(update) : update.DeepClone().AsObject();
                tracking.Outputs[copy] = tracking.Sources[update];
                copies.Add(copy);
            }
            return copies.Count == 0 ? new Plan(Kind.Nothing, [], false, why) : new Plan(Kind.Append, copies, trimmed, why);
        }
        // Text the agent put into a user message itself (a
        // leading system reminder, as Kimi adds one to each) was not typed and is cut off.
        var known = KnownKeys(journal);
        var parts = journal.OfType<JsonObject>().Where(e => SessionJournal.IsTurnKind((string?)e["sessionUpdate"]) && !IsNotice(e)).ToList();
        var lastAgent = parts.LastOrDefault(p => IsAgentPart(p) && AnchorId(p) is not null);
        // What the replay dropped came right after the mark, so the journal misses it.
        if (replayed == Replayed.AfterMark && (lastAgent is null || !SessionJournal.IsChunkKind((string?)lastAgent["sessionUpdate"]) || !history.Any(u => AnchorId(u) == AnchorId(lastAgent))))
            return Appending(WithoutPromptAgain(parts, history.Where(u => !known.Contains(KnownKey(u))).ToList()), native: true, trimmed: dropped, "after the mark");
        if (parts.Count == 0) return Appending(history, native: false, trimmed: dropped, "imported"); // the first import is just that
        // A replay without a single turn says nothing about the journal's turns (an empty or
        // unreadable history, turns without items): the journal stays.
        if (!history.Any(u => SessionJournal.IsTurnKind((string?)u["sessionUpdate"]))) return new Plan(Kind.Nothing, [], false, "the agent replayed no turn; the journal is kept");
        // Aligned with the journal (below), the history goes on from a part the journal has: what
        // the replay dropped came before it, so the journal has that already.
        // First by the ID of the journal's last part of a turn from the agent, from that part's
        // first update. A tool call's later ones (the one that ends it) are then left to what the
        // journal knows: it may have only started the call.
        if (lastAgent is { } last)
        {
            var at = history.FindIndex(u => AnchorId(u) == AnchorId(last));
            // Buffered replies from an old host can follow a newer answer in the journal.
            // In a full replay use the furthest shared answer in native order. Otherwise
            // local prompts with fresh native IDs reappear without their already-known replies.
            if (at >= 0 && replayed == Replayed.All && (string?)last["sessionUpdate"] == "agent_message_chunk")
            {
                for (var i = history.Count - 1; i > at; i--)
                {
                    var candidate = history[i];
                    if ((string?)candidate["sessionUpdate"] != "agent_message_chunk" ||
                        AnchorId(candidate) is not { } id || !known.Contains(id)) continue;
                    if (id != AnchorId(last))
                    {
                        last = candidate;
                        at = history.FindIndex(u => AnchorId(u) == id);
                    }
                    break;
                }
            }
            if (at >= 0)
            {
                var key = AnchorId(last);
                if (SessionJournal.IsChunkKind((string?)last["sessionUpdate"]))
                {
                    var mine = parts.Where(p => AnchorId(p) == key).ToList();
                    var theirs = history.Where(p => AnchorId(p) == key).ToList();
                    var (suffix, divergent) = MessageSuffix(mine, theirs, tracking);
                    var updates = replayed == Replayed.AfterMark
                        ? WithoutPromptAgain(parts, history.Take(at).Where(u => !known.Contains(KnownKey(u))).ToList()) : [];
                    foreach (var update in history.Skip(at))
                        if (AnchorId(update) == key)
                        {
                            if (suffix.TryGetValue(update, out var remaining)) updates.Add(remaining);
                        }
                        else if (!known.Contains(KnownKey(update))) updates.Add(update);
                    var aligned = Appending(updates, native: true, trimmed: replayed == Replayed.AfterMark && dropped, divergent ? "aligned by ID; message content diverged" : "aligned by ID and content");
                    if (aligned.Kind == Kind.Nothing) tracking.Trimmed = false;
                    return aligned;
                }
                return Appending(history.Skip(at).Where(u => !known.Contains(KnownKey(u))), native: true, trimmed: false, "aligned by ID");
            }
        }
        // Else by the user messages' text: an agent that gives no IDs (Kimi), or a last part of the
        // journal's that has an ID of the service's (a text Claude gave none).
        var (next, why) = AfterUserTexts(parts, history);
        if (next is { } from)
        {
            var message = parts.LastOrDefault(p => (string?)p["sessionUpdate"] is "agent_message_chunk" or "agent_thought_chunk" && AnchorId(p) is not null);
            if (from > 0 && message is not null && AnchorId(message) is { } id)
            {
                var theirs = history.Take(from).Where(p => AnchorId(p) == id).ToList();
                if (theirs.Count > 0)
                {
                    var mine = parts.Where(p => AnchorId(p) == id).ToList();
                    var (suffix, divergent) = MessageSuffix(mine, theirs, tracking);
                    var start = history.FindIndex(u => AnchorId(u) == id);
                    var updates = new List<JsonObject>();
                    foreach (var update in suffix.Count > 0 ? history.Skip(start).Take(from - start) : [])
                        if (AnchorId(update) == id)
                        {
                            if (suffix.TryGetValue(update, out var remaining)) updates.Add(remaining);
                        }
                        else if ((string?)update["sessionUpdate"] != "user_message_chunk" && !known.Contains(KnownKey(update))) updates.Add(update);
                    updates.AddRange(history.Skip(from).Where(u => !known.Contains(KnownKey(u))));
                    return Appending(updates, native: true, trimmed: false,
                        why + (divergent ? "; message content diverged" : "; checked matching message"));
                }
            }
            return Appending(history.Skip(from).Where(u => !known.Contains(KnownKey(u))), native: true, trimmed: false, why);
        }
        var rewritten = Rewritten(journal, history, agent, dropped, why);
        for (var i = 0; i < history.Count; i++) tracking.Outputs[rewritten.Updates[i + 1]] = tracking.Sources[history[i]];
        tracking.Trimmed = dropped;
        return rewritten;
    }

    static Plan WeaveCompactions(IReadOnlyList<JsonNode> journal, List<JsonObject> full, TurnAlignment alignment, Replayed replayed)
    {
        var plan = alignment.Plan;
        var replacing = plan.Kind == Kind.Replace;
        var existing = replacing ? [] : journal.OfType<JsonObject>().ToList();
        var known = existing.Where(IsCompaction).Where(u => u["compactionId"] is not null)
            .GroupBy(u => (string)u["compactionId"]!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var compactions = full.Select((row, pos) => (row, pos)).Where(x => IsCompaction(x.row)).ToList();
        var groups = compactions.GroupBy(x => (string?)x.row["compactionId"] ?? $"missing-id:{x.pos}", StringComparer.Ordinal).ToList();
        var boundary = alignment.Boundary;
        // A delta after the mark cannot contain an existing entity's first row. Its later
        // updates do not establish a boundary for new entities in that delta.
        if (replayed == Replayed.All)
            foreach (var group in groups)
                if (known.ContainsKey(group.Key)) boundary = Math.Max(boundary, group.First().pos);

        var selected = new HashSet<int>();
        var terminalUpdates = new List<JsonObject>();
        foreach (var group in groups)
        {
            var rows = group.ToList();
            if (known.TryGetValue(group.Key, out var saved))
            {
                // Existing entities already have a position. Only their terminal transition is needed.
                if (!saved.Any(IsTerminalCompaction) && rows.LastOrDefault(x => IsTerminalCompaction(x.row)).row is { } last)
                    terminalUpdates.Add(last);
                continue;
            }
            // The first row fixes an entity's position: do not move an old entity to the end.
            if (!replacing && rows[0].pos <= boundary) continue;
            foreach (var row in rows) selected.Add(row.pos);
        }
        foreach (var (row, pos) in compactions.Where(x => selected.Contains(x.pos)))
        {
            var copy = alignment.Imported ? row.DeepClone().AsObject() : Native(row);
            var at = plan.Updates.FindIndex(u => alignment.Positions.TryGetValue(u, out var index) && index > pos);
            if (at < 0) plan.Updates.Add(copy); else plan.Updates.Insert(at, copy);
        }
        foreach (var row in terminalUpdates) plan.Updates.Add(Native(row));
        return plan.Kind == Kind.Nothing && plan.Updates.Count > 0 ? new Plan(Kind.Append, plan.Updates, alignment.Trimmed, plan.Why) : plan;
    }

    static bool IsTerminalCompaction(JsonObject row) => (string?)row["sessionUpdate"] == "compaction_update" &&
        (string?)row["status"] is "completed" or "failed" or "cancelled";

    sealed record MessageAtom(List<JsonObject> Updates, JsonObject Content, bool Text);

    // Coalesce text regardless of stream chunk boundaries; media remains an atomic block.
    static List<MessageAtom> MessageAtoms(List<JsonObject> updates)
    {
        var result = new List<MessageAtom>();
        foreach (var update in updates)
        {
            if (update["content"] is not JsonObject original) continue;
            var content = original.DeepClone().AsObject();
            var isText = (string?)content["type"] == "text" && content["text"] is JsonValue &&
                (bool?)content["_meta"]?["gorynych/mediaEvicted"] != true;
            if (isText && result.LastOrDefault() is { Text: true } previous)
            {
                previous.Content["text"] = (string?)previous.Content["text"] + (string?)content["text"];
                previous.Updates.Add(update);
            }
            else result.Add(new MessageAtom([update], content, isText));
        }
        return result;
    }

    static (Dictionary<JsonObject, JsonObject> Suffix, bool Divergent) MessageSuffix(List<JsonObject> saved, List<JsonObject> replay, TurnTracking tracking)
    {
        if (saved.Any(u => u["content"] is not JsonObject) || replay.Any(u => u["content"] is not JsonObject)) return ([], true);
        var mine = MessageAtoms(saved);
        var theirs = MessageAtoms(replay);
        var i = 0;
        var offset = 0;
        for (; i < mine.Count; i++)
        {
            if (i >= theirs.Count) return ([], true);
            var a = mine[i]; var b = theirs[i];
            if (a.Text && b.Text)
            {
                var oldText = (string?)a.Content["text"] ?? "";
                var newText = (string?)b.Content["text"] ?? "";
                if (!newText.StartsWith(oldText, StringComparison.Ordinal)) return ([], true);
                if (oldText.Length < newText.Length)
                {
                    if (i != mine.Count - 1) return ([], true);
                    offset = oldText.Length;
                    break;
                }
            }
            else
            {
                var left = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = a.Content.DeepClone() };
                var right = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = b.Content.DeepClone() };
                SessionJournal.NormalizeMediaForDedup(left, right);
                SessionJournal.NormalizeMediaForDedup(right, left);
                if (!JsonNode.DeepEquals(left["content"], right["content"])) return ([], true);
            }
        }
        var suffix = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        for (; i < theirs.Count; i++)
        {
            var atom = theirs[i];
            foreach (var original in atom.Updates)
            {
                var update = original.DeepClone().AsObject();
                if (atom.Text)
                {
                    var text = (string?)update["content"]?["text"] ?? "";
                    if (offset >= text.Length) { offset -= text.Length; continue; }
                    if (offset > 0) { update["content"]!["text"] = text[offset..]; tracking.Partial.Add(tracking.Sources[original]); offset = 0; }
                }
                tracking.Sources[update] = tracking.Sources[original];
                suffix.Add(original, update);
            }
        }
        return (suffix, false);
    }

    /// <summary>
    /// The updates without the first one's user message when it is the journal's last prompt
    /// again, still unanswered there (compared as <see cref="AfterUserTexts"/> does): the service
    /// stopped in that turn, so the mark is from before it, and the agent's history has the prompt
    /// under an ID of its own. An answered prompt is never taken: the same text may have been sent
    /// again outside.
    /// </summary>
    static List<JsonObject> WithoutPromptAgain(List<JsonObject> journal, List<JsonObject> updates)
    {
        var prompt = Messages(journal).LastOrDefault(m => m.Kind == "user_message_chunk");
        if (prompt is null || prompt.Text.Length == 0 || journal.Skip(prompt.End).Any(IsAgentPart)) return updates;
        var first = Messages(updates).FirstOrDefault();
        if (first is null || first.Start != 0 || first.Kind != "user_message_chunk" || first.Text != prompt.Text) return updates;
        return updates.Skip(first.End).ToList();
    }

    /// <summary>
    /// The journal anew: a notice that says what happened, then the agent's history, whose messages
    /// keep the journal's IDs where they are the same messages.
    /// </summary>
    static Plan Rewritten(IReadOnlyList<JsonNode> journal, List<JsonObject> history, string agent, bool dropped, string why)
    {
        var entries = new List<JsonObject>
        {
            new()
            {
                ["sessionUpdate"] = "user_message_chunk",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"[Gorynych: {agent}'s own history of this session no longer holds what this session showed before " +
                        "(it was rolled back, rewound or undone outside Gorynych). Below is that history as " +
                        $"{agent} has it now; the service keeps the earlier one next to its journal.]",
                },
                ["messageId"] = SessionFeed.NewMessageId(),
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = NoticeOrigin, [GorynychProtocol.MetaNotice] = HistoryRewritten },
            },
        };
        var copy = history.Select(u => (JsonObject)u.DeepClone()).ToList();
        RestoreInputIdentity(journal.OfType<JsonObject>().ToList(), copy);
        entries.AddRange(copy.Select(Native));
        return new Plan(Kind.Replace, entries, dropped, why);
    }

    // A replacement is a new history. Never transplant position, host sequence,
    // prompt ownership, turn boundaries or adapter-specific metadata into it.
    static readonly string[] InputFacts =
    [
        GorynychProtocol.MetaOrigin, GorynychProtocol.MetaSender, GorynychProtocol.MetaFromSessionId,
        GorynychProtocol.MetaParentSessionId, GorynychProtocol.MetaMailboxMessage,
        GorynychProtocol.MetaAssignmentId, GorynychProtocol.MetaReportDelivery, GorynychProtocol.MetaSteered,
    ];

    static bool HasInputFacts(JsonObject row) => row["_meta"] is JsonObject meta &&
        (JournalEventDecoder.IsIncoming(meta, out _) ||
         meta[GorynychProtocol.MetaSteered] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value);

    static void RestoreInputIdentity(List<JsonObject> journal, List<JsonObject> copy)
    {
        var replay = Messages(copy);
        var supplied = replay.Where(m => m.Id is not null).ToLookup(m => m.Id!, StringComparer.Ordinal);
        var userIds = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        foreach (var group in Messages(journal).Where(m => m.Kind == "user_message_chunk" && m.Id is { Length: > 0 })
                     .GroupBy(m => m.Id!, StringComparer.Ordinal))
        {
            // Disjoint occurrences cannot safely identify one input.
            if (group.Count() != 1) continue;
            var saved = group.First();
            if (IsNotice(journal[saved.Start])) continue;
            if (supplied.Contains(group.Key))
            {
                var matches = supplied[group.Key];
                if (matches.Count() == 1 && matches.First() is { Kind: "user_message_chunk" } target &&
                    HasInputFacts(journal[saved.Start]))
                    RestoreFacts(journal.GetRange(saved.Start, saved.End - saved.Start),
                        copy.GetRange(target.Start, target.End - target.Start));
                continue;
            }

            // Preserve the existing text fallback for anonymous ordinary prompts only.
            // A copied delivery ID alone can suppress a later report retry.
            if (saved.Text.Length == 0 || journal.GetRange(saved.Start, saved.End - saved.Start).Any(HasInputFacts)) continue;
            if (!userIds.TryGetValue(saved.Text, out var ids)) userIds[saved.Text] = ids = new();
            ids.Enqueue(group.Key);
        }
        foreach (var m in replay)
        {
            if (m.Id is not null) continue;
            var id = m.Kind == "user_message_chunk" && userIds.TryGetValue(m.Text, out var ids) && ids.Count > 0
                ? ids.Dequeue() : SessionFeed.NewMessageId();
            for (var i = m.Start; i < m.End; i++) copy[i]["messageId"] = id;
        }
    }

    static void RestoreFacts(List<JsonObject> saved, List<JsonObject> replay)
    {
        // IDs may survive an edit. Require identical content, allowing text rechunking
        // but no whitespace normalization or substitution for missing media.
        static bool PlainText(JsonObject row) => row["content"] is JsonObject block &&
            block.Count == 2 && UpdateMetadata.Text(block["type"]) == "text" && UpdateMetadata.Text(block["text"]) is not null;
        static string Text(List<JsonObject> rows) => string.Concat(rows.Select(row => (string?)row["content"]!["text"]));
        if (saved.All(PlainText) && replay.All(PlainText))
        {
            if (Text(saved) != Text(replay)) return;
        }
        else if (saved.Count != replay.Count || !saved.Zip(replay).All(pair =>
            pair.First["content"] is JsonObject block && JsonNode.DeepEquals(block, pair.Second["content"]))) return;

        var source = saved[0]["_meta"]!.AsObject();
        foreach (var key in InputFacts)
        {
            if (saved.Any(row => !JsonNode.DeepEquals(row["_meta"]?[key], source[key]))) return;
            foreach (var row in replay)
            {
                if (row["_meta"]?[key] is not { } existing) continue;
                if (key == GorynychProtocol.MetaOrigin && UpdateMetadata.Text(existing) == NativeOrigin) continue;
                if (!JsonNode.DeepEquals(existing, source[key])) return;
            }
        }
        foreach (var row in replay)
        {
            if (row["_meta"] is not JsonObject meta) row["_meta"] = meta = [];
            foreach (var key in InputFacts)
                if (source[key] is { } value) meta[key] = value.DeepClone();
        }
    }

    /// <summary>
    /// Where the history goes on past the journal, found by the user messages' text (compared
    /// without white space; an empty text, a prompt of only an image, is left out of both):
    /// the journal's user messages as the start of the history's; else its last three in a row,
    /// else two, else the last alone (a compaction may keep only the end), where they occur once.
    /// Occurring more than once is not taken: a turn could be skipped. Returns where the new part
    /// starts: the next user message, or right after the matched one when the journal has no
    /// answer to it yet.
    /// </summary>
    static (int? From, string Why) AfterUserTexts(List<JsonObject> journal, List<JsonObject> history)
    {
        var mine = Messages(journal).Where(m => m.Kind == "user_message_chunk" && m.Text.Length > 0).ToList();
        var theirs = Messages(history).Where(m => m.Kind == "user_message_chunk" && m.Text.Length > 0).ToList();
        if (mine.Count == 0) return (null, "no user message to align by");
        int? matched = null;
        var why = "";
        if (theirs.Count >= mine.Count && mine.Select((m, i) => theirs[i].Text == m.Text).All(same => same))
        {
            matched = mine.Count - 1;
            why = "the journal is the start of the history";
        }
        for (var k = Math.Min(3, mine.Count); matched is null && k >= 1; k--)
        {
            var at = new List<int>();
            for (var i = 0; i + k <= theirs.Count; i++)
            {
                var same = true;
                for (var j = 0; j < k && same; j++) same = theirs[i + j].Text == mine[mine.Count - k + j].Text;
                if (same) at.Add(i + k - 1);
            }
            if (at.Count > 1) return (null, $"the journal's last {k} user messages occur {at.Count} times in the history");
            if (at.Count == 1)
            {
                matched = at[0];
                why = $"aligned by the last {k} user messages";
            }
        }
        if (matched is not { } u) return (null, "the journal's last user messages are not in the history");
        var answer = journal.Skip(mine[^1].End).Where(IsAgentPart).ToList();
        // The journal's last user message got no answer in it yet (the service stopped in the turn): its answer is new.
        if (answer.Count == 0) return (theirs[u].End, why);
        var turnEnd = u + 1 < theirs.Count ? theirs[u + 1].Start : history.Count;
        // An agent that gives its messages IDs answered that turn with other messages and tool
        // calls: it was taken again, not the same turn. One that gives none (Kimi) replays its tool
        // calls under other IDs than it gave them live (probed with Kimi Code 2.5.2: "0:Read_0_…"
        // live, "1:Read_0_…" replayed), so they say nothing.
        if (!history.Any(h => SessionJournal.IsChunkKind((string?)h["sessionUpdate"]) && h["messageId"] is not null)) return (turnEnd, why);
        var mineIds = answer.Select(AnchorId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var theirIds = history.Skip(theirs[u].End).Take(turnEnd - theirs[u].End).Where(IsAgentPart).Select(AnchorId).OfType<string>().ToList();
        if (theirIds.Count > 0 && !theirIds.Any(mineIds.Contains)) return (null, "the journal's last turn was answered differently in the history");
        return (turnEnd, why);
    }

    /// <summary>A message: consecutive chunks of one kind and one <c>messageId</c> (or none), as a client would read them.</summary>
    sealed record Message(int Start, int End, string Kind, string? Id, string Text);

    static List<Message> Messages(IReadOnlyList<JsonObject> updates)
    {
        var all = new List<Message>();
        for (var i = 0; i < updates.Count;)
        {
            var kind = (string?)updates[i]["sessionUpdate"];
            if (!SessionJournal.IsChunkKind(kind)) { i++; continue; }
            var id = (string?)updates[i]["messageId"];
            var text = new StringBuilder();
            var start = i;
            while (i < updates.Count && (string?)updates[i]["sessionUpdate"] == kind && (string?)updates[i]["messageId"] == id)
            {
                text.Append(updates[i]["content"]?["text"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : "");
                i++;
            }
            all.Add(new Message(start, i, kind!, id, Normalized(text.ToString())));
        }
        return all;
    }

    /// <summary>Text compared without its white space: a prompt of two blocks comes back joined differently.</summary>
    static string Normalized(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>A message's or tool call's ID, apart by kind, to find a part of a turn in the history.</summary>
    static string? AnchorId(JsonNode? update)
    {
        var kind = (string?)update?["sessionUpdate"];
        if (SessionJournal.IsChunkKind(kind)) return update!["messageId"] is JsonValue m && m.TryGetValue<string>(out var id) ? $"{kind}:{id}" : null;
        if (kind is "tool_call" or "tool_call_update") return update!["toolCallId"] is JsonValue t && t.TryGetValue<string>(out var id) ? "tool:" + id : null;
        return null;
    }

    /// <summary>
    /// What the journal already has of an update: a message by its ID, a tool call by its ID and
    /// status, so a tool call the journal has only started still gets the update that ends it.
    /// </summary>
    static string KnownKey(JsonNode? update)
    {
        var id = AnchorId(update);
        if (id is null) return "";
        if (!id.StartsWith("tool:", StringComparison.Ordinal)) return id;
        var state = update!["status"] is JsonValue s && s.TryGetValue<string>(out var status) ? status : "";
        var meta = update["_meta"] as JsonObject;
        var output = meta?["terminal_output"];
        var kind = "terminal_output";
        if (output is null) { output = meta?["terminal_output_delta"]; kind = "terminal_output_delta"; }
        return output is null ? $"{id}:{state}" : $"{id}:{state}:{kind}:{output.ToJsonString()}";
    }

    // Missing compactions before the alignment point are deliberately not appended: their
    // original position is already in the journal and appending would put them out of order.
    internal static bool IsHistoryKind(string? kind) => SessionJournal.IsTurnKind(kind) || kind is "compaction_update" or "compaction_summary_chunk";
    static bool IsCompaction(JsonNode? update) => (string?)update?["sessionUpdate"] is "compaction_update" or "compaction_summary_chunk";

    static HashSet<string> KnownKeys(IReadOnlyList<JsonNode> journal)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in journal)
            if (KnownKey(entry) is { Length: > 0 } key) known.Add(key);
        return known;
    }

    static bool IsAgentPart(JsonObject update) => (string?)update["sessionUpdate"] is "agent_message_chunk" or "agent_thought_chunk" or "tool_call" or "tool_call_update";

    static bool IsNotice(JsonObject entry) => (string?)entry["_meta"]?[GorynychProtocol.MetaOrigin] == NoticeOrigin;

    /// <summary>
    /// A user message chunk without the system reminders it starts with (Kimi puts one of its own
    /// after every replayed user message, as a part of its own); null when nothing else is left. A
    /// reminder anywhere else is part of what the person wrote and stays.
    /// </summary>
    static JsonObject? WithoutReminder(JsonObject update)
    {
        if ((string?)update["sessionUpdate"] != "user_message_chunk" || update["content"]?["text"] is not JsonValue v || !v.TryGetValue<string>(out var text)) return update;
        var rest = text;
        while (rest.TrimStart().StartsWith(Reminder, StringComparison.Ordinal) && rest.IndexOf(ReminderEnd, StringComparison.Ordinal) is var end && end >= 0)
            rest = rest[(end + ReminderEnd.Length)..];
        if (ReferenceEquals(rest, text)) return update;
        if (rest.Trim().Length == 0) return null;
        var copy = (JsonObject)update.DeepClone();
        copy["content"]!["text"] = rest.TrimStart();
        return copy;
    }

    /// <summary>A copy marked as coming from the agent's own history, unless the agent named its origin.</summary>
    static JsonObject Native(JsonObject update)
    {
        var copy = (JsonObject)update.DeepClone();
        if (copy["_meta"] is not JsonObject meta) copy["_meta"] = meta = [];
        if (meta[GorynychProtocol.MetaOrigin] is null) meta[GorynychProtocol.MetaOrigin] = NativeOrigin;
        return copy;
    }
}
