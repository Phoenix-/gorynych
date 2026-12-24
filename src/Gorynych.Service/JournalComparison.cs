using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Compares the ordered ACP v1 replay of two isolated journal files.</summary>
internal static class JournalComparison
{
    internal sealed record Result(bool Equivalent, string Status, string? Detail, bool? ReplayMatches = null,
        int? ShadowV2Rows = null, long? FirstV2Position = null, JournalFactCheck.Summary? Facts = null);

    internal static Result Compare(SessionJournal primary, SessionJournal shadow, bool paired = false,
        JournalFactCheck? replayInput = null)
    {
        var check = replayInput ?? (paired ? new JournalFactCheck() : null);
        var left = Read(primary, check is null || replayInput is not null ? null : check.Primary);
        if (left is null) return new(false, "gap", "Primary journal is incomplete or unreadable.");
        var right = Read(shadow, check is null ? null : check.Shadow);
        if (right is null) return new(false, "gap", "Shadow journal is incomplete or unreadable.");

        var result = CompareReplay(left, right, paired) with
        {
            ShadowV2Rows = right.V2Rows, FirstV2Position = right.FirstV2, Facts = check?.Result
        };
        if (result.Facts?.Error is { } error)
            return result with { Equivalent = false, Status = "mismatch", Detail = error };
        if (result.Equivalent && result.Facts is { Checked: 0, Unpaired: 0 })
            return result with { Equivalent = false, Status = "no-v2", Detail = "No versioned rows to check." };
        if (result.Equivalent && result.Facts is { Unpaired: > 0 })
            return result with { Equivalent = false, Status = "gap", Detail = "Unpaired v2 facts." };
        return result;
    }

    static Result CompareReplay(Replay left, Replay right, bool paired)
    {
        var trimmed = left.Trimmed || right.Trimmed;
        // Retained journals still have their original positions. Project the whole available
        // stream before cutting it, so retained patch and terminal bases feed the v1 readers.
        var first = trimmed ? Math.Max(left.FirstPosition, right.FirstPosition) : 1;
        if (trimmed && first > Math.Min(left.LastPosition, right.LastPosition))
            return new(false, "retention", "No common retained replay.");

        AlignSupersededFields(left, right);
        AlignSupersededFields(right, left);
        var a = Normalize(left, first, right);
        var b = Normalize(right, first, left);
        var coveredA = new HashSet<long>();
        var coveredB = new HashSet<long>();
        bool shifted = false;
        int i = 0;
        for (; i < Math.Min(a.Runs.Count, b.Runs.Count); i++)
        {
            var x = a.Runs[i];
            var y = b.Runs[i];
            if (!JsonNode.DeepEquals(x.Update, y.Update)) break;
            if (x.Last != y.Last) { shifted = true; continue; }

            // A compacted run stays at its last chunk's position. Use the other
            // copy's constituent chunks as evidence for what occupied missing slots.
            var lowerA = i == 0 ? first - 1 : a.Runs[i - 1].Last;
            var lowerB = i == 0 ? first - 1 : b.Runs[i - 1].Last;
            CoverCompactedRun(x, y, lowerA, coveredA);
            CoverCompactedRun(y, x, lowerB, coveredB);
            if (SessionJournal.IsCommands(x.Update))
            {
                coveredA.UnionWith(b.SupersededCommands);
                coveredB.UnionWith(a.SupersededCommands);
            }
        }

        var mismatch = i < a.Runs.Count || i < b.Runs.Count;
        if (trimmed && mismatch) return Mismatch(i);
        if (HasGap(a, coveredA, first, left.LastPosition))
            return new(false, "gap", "Primary journal has unexplained missing positions.", !mismatch);
        if (HasGap(b, coveredB, first, right.LastPosition))
            return new(false, "gap", "Shadow journal has unexplained missing positions.", !mismatch);
        if (mismatch) return Mismatch(i);
        if (paired && shifted) return new(false, "mismatch", "Paired replay positions differ.", true);
        return trimmed
            ? new(false, "retention", "The common replay matches and at least one journal was trimmed.", true)
            : new(true, "equivalent", null, true);
    }

    static Result Mismatch(int index) => new(false, "mismatch", $"Replay differs at logical update {index + 1}.", false);

    static void CoverCompactedRun(Run compacted, Run witness, long previous, HashSet<long> covered)
    {
        // Complementary holes cannot corroborate each other. Each position that
        // survived compaction must also belong to the witness's matching run.
        if (witness.Positions.Count > compacted.Positions.Count &&
            compacted.Positions.All(p => witness.Positions.BinarySearch(p) >= 0))
            covered.UnionWith(witness.Positions.Where(p => p > previous));
    }

    static bool HasGap(Normalized replay, HashSet<long> covered, long first, long last) =>
        last >= first && last - first + 1 != replay.Positions.Count +
            covered.LongCount(p => p >= first && p <= last && !replay.Positions.Contains(p));

    static Replay? Read(SessionJournal journal, Action<long, JsonObject>? observe)
    {
        try
        {
            var (snapshot, terminalDeltas, trimmed, v2Rows, firstV2) = journal.CaptureComparisonReplay(observe);
            var updates = new List<LocatedUpdate>();
            foreach (var node in snapshot.V1())
            {
                if (node is not JsonObject row || row["_meta"] is not JsonObject meta)
                    return null;
                var position = SessionJournal.PositionOf(row);
                if (position <= (updates.Count == 0 ? 0 : updates[^1].Position)) return null;
                if (terminalDeltas.Contains(position) &&
                    (meta["terminal_output"] is not JsonObject || meta.ContainsKey("terminal_output_delta")))
                    return null;
                meta.Remove(GorynychProtocol.MetaPosition);
                if (meta.Count == 0) row.Remove("_meta");
                updates.Add(new(position, row));
            }
            return (updates.Count == 0 ? 0 : updates[^1].Position) == snapshot.Position
                ? new(updates, trimmed, v2Rows, firstV2)
                : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or ArgumentException)
        {
            // Diagnostics may be exported. Parser errors can include journal text.
            return null;
        }
    }

    // A rewrite may discard older whole-field snapshots. Permit an omission
    // only when the same routed call replaces that field later. Preserve both
    // values if they are present, and always compare the final assignment.
    static void AlignSupersededFields(Replay source, Replay other)
    {
        var opposite = other.Updates.ToDictionary(x => x.Position, x => x.Update);
        var seen = new HashSet<(string Route, string Id, string Field)>();
        for (int i = source.Updates.Count - 1; i >= 0; i--)
        {
            var (position, row) = source.Updates[i];
            var kind = UpdateMetadata.Text(row["sessionUpdate"]);
            if (kind is not ("tool_call" or "tool_call_update") ||
                UpdateMetadata.Text(row["toolCallId"]) is not { Length: > 0 } id) continue;
            var route = JournalUpdateFormat.Route(row);
            foreach (var field in ToolSnapshots)
            {
                var key = (route, id, field);
                if (row.ContainsKey(field) && !seen.Add(key) &&
                    opposite.TryGetValue(position, out var peer) &&
                    UpdateMetadata.Text(peer["sessionUpdate"]) == kind &&
                    UpdateMetadata.Text(peer["toolCallId"]) == id &&
                    JournalUpdateFormat.Route(peer) == route && !peer.ContainsKey(field))
                    row.Remove(field);
                if (kind == "tool_call") seen.Remove(key);
            }
        }
    }

    static readonly string[] ToolSnapshots = ["content", "rawOutput"];

    // One writer can compact sooner. A missing chunk can be covered only by a
    // matching run ending at the same host watermark. Keep comparing host
    // stamps individually where both sides still have the original rows.
    static bool SameChunk(JsonObject prior, JsonObject next, bool missing)
    {
        if (JsonNode.DeepEquals(prior, next)) return true;
        if (!missing || prior["_meta"] is not JsonObject a || next["_meta"] is not JsonObject b ||
            !SessionJournal.TryParseHostSeq(UpdateMetadata.Text(a[GorynychProtocol.MetaHostSeq]), out var host, out var from) ||
            !SessionJournal.TryParseHostSeq(UpdateMetadata.Text(b[GorynychProtocol.MetaHostSeq]), out var other, out var to) ||
            host != other || from > to) return false;

        var candidate = prior.DeepClone().AsObject();
        candidate["_meta"]![GorynychProtocol.MetaHostSeq] = b[GorynychProtocol.MetaHostSeq]!.DeepClone();
        if (!JsonNode.DeepEquals(candidate, next)) return false;
        a[GorynychProtocol.MetaHostSeq] = b[GorynychProtocol.MetaHostSeq]!.DeepClone();
        return true;
    }

    static Normalized Normalize(Replay replay, long first, Replay other)
    {
        var otherPositions = other.Updates.Select(x => x.Position).ToHashSet();
        var runs = new List<Run>();
        var positions = new HashSet<long>();
        var superseded = new HashSet<long>();
        // Match SessionJournal's legacy command-list repair: only the last list is current.
        var lastCommands = replay.Updates.FindLastIndex(item => SessionJournal.IsCommands(item.Update));
        for (int i = 0; i < replay.Updates.Count; i++)
        {
            var (position, row) = replay.Updates[i];
            if (position < first) continue;
            positions.Add(position);
            if (i != lastCommands && SessionJournal.IsCommands(row))
            {
                superseded.Add(position);
                continue;
            }

            var text = MergeableText(row);
            if (text is not null && runs.Count > 0 && runs[^1].Text is { } pending &&
                SameChunk(runs[^1].Update, row, !otherPositions.Contains(runs[^1].Last)))
            {
                pending.Append(text);
                runs[^1].Positions.Add(position);
            }
            else runs.Add(new(row, [position], text is null ? null : new StringBuilder(text)));
        }
        foreach (var run in runs)
            if (run.Text is { } text) run.Update["content"]!["text"] = text.ToString();
        return new(runs, positions, superseded);
    }

    static string? MergeableText(JsonObject row)
    {
        var kind = UpdateMetadata.Text(row["sessionUpdate"]);
        if (!(SessionJournal.IsChunkKind(kind) || kind == "session_message_chunk") ||
            UpdateMetadata.Text(row["messageId"]) is not { Length: > 0 } ||
            row["_meta"] is JsonObject meta && meta.ContainsKey(GorynychProtocol.MetaAgentTurn) ||
            row["content"] is not JsonObject content || UpdateMetadata.Text(content["type"]) != "text" ||
            (content["_meta"] as JsonObject)?["gorynych/mediaEvicted"] is not null ||
            UpdateMetadata.Text(content["text"]) is not { } text)
            return null;
        content.Remove("text");
        return text;
    }

    sealed record LocatedUpdate(long Position, JsonObject Update);

    sealed record Replay(List<LocatedUpdate> Updates, bool Trimmed, int V2Rows, long? FirstV2)
    {
        public long FirstPosition => Updates.Count == 0 ? 1 : Updates[0].Position;
        public long LastPosition => Updates.Count == 0 ? 0 : Updates[^1].Position;
    }

    sealed record Run(JsonObject Update, List<long> Positions, StringBuilder? Text)
    {
        public long Last => Positions[^1];
    }

    sealed record Normalized(List<Run> Runs, HashSet<long> Positions, HashSet<long> SupersededCommands);
}

public sealed partial class SessionJournal
{
    // The usual capture repairs invalid rows and can erase evidence of a fault.
    // Compare isolated files without taking the writable journal lease.
    internal (ReplaySnapshot Snapshot, HashSet<long> TerminalDeltas, bool Trimmed, int V2Rows, long? FirstV2) CaptureComparisonReplay(Action<long, JsonObject>? observe)
    {
        List<string> raw;
        bool terminated;
        try
        {
            using var input = OpenJournal(FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(input, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
            raw = ReadLines(reader, out terminated);
        }
        catch (FileNotFoundException) { return (new(0, []), [], Trimmed, 0, null); }
        catch (DirectoryNotFoundException) { return (new(0, []), [], Trimmed, 0, null); }

        if (raw.Count > 0 && !terminated) throw new InvalidDataException("Uncommitted journal tail.");
        int v2Rows = 0;
        long? firstV2 = null;
        long last = 0;
        var terminalDeltas = new HashSet<long>();
        foreach (var line in raw)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (TryParse(line) is not JsonObject row || row["_meta"] is not JsonObject meta ||
                UpdateMetadata.Text(row["sessionUpdate"]) is not { Length: > 0 })
                throw new InvalidDataException("Invalid journal row.");
            var position = PositionOf(row);
            if (position <= last) throw new InvalidDataException("Invalid journal position.");
            last = position;
            if (JournalUpdateFormat.StoredFormatOf(row) is not null)
            {
                v2Rows++;
                firstV2 ??= position;
            }
            observe?.Invoke(position, row);
            if (meta.ContainsKey(JournalTerminalDelta.Marker)) terminalDeltas.Add(position);
        }
        return (new(last, raw.ToArray()), terminalDeltas, Trimmed, v2Rows, firstV2);
    }
}
