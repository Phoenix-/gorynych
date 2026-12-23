using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Compares the ordered ACP v1 replay of two isolated journal files.</summary>
internal static class JournalComparison
{
    internal sealed record Result(bool Equivalent, string Status, string? Detail);

    internal static Result Compare(SessionJournal primary, SessionJournal shadow)
    {
        var left = Read(primary);
        if (left is null) return new(false, "gap", "Primary journal is incomplete or unreadable.");
        var right = Read(shadow);
        if (right is null) return new(false, "gap", "Shadow journal is incomplete or unreadable.");

        var trimmed = left.Trimmed || right.Trimmed;
        // Retained journals still have their original positions. Project the whole available
        // stream before cutting it, so retained patch and terminal bases feed the v1 readers.
        var first = trimmed ? Math.Max(left.FirstPosition, right.FirstPosition) : 1;
        if (trimmed && first > Math.Min(left.LastPosition, right.LastPosition))
            return new(false, "retention", "No common retained replay.");

        var a = Normalize(left, first);
        var b = Normalize(right, first);
        var coveredA = new HashSet<long>();
        var coveredB = new HashSet<long>();
        int i = 0;
        for (; i < Math.Min(a.Runs.Count, b.Runs.Count); i++)
        {
            var x = a.Runs[i];
            var y = b.Runs[i];
            if (!JsonNode.DeepEquals(x.Update, y.Update)) break;
            if (x.Last != y.Last) continue;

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
            return new(false, "gap", "Primary journal has unexplained missing positions.");
        if (HasGap(b, coveredB, first, right.LastPosition))
            return new(false, "gap", "Shadow journal has unexplained missing positions.");
        if (mismatch) return Mismatch(i);
        return trimmed
            ? new(false, "retention", "The common replay matches and at least one journal was trimmed.")
            : new(true, "equivalent", null);
    }

    static Result Mismatch(int index) => new(false, "mismatch", $"Replay differs at logical update {index + 1}.");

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

    static Replay? Read(SessionJournal journal)
    {
        try
        {
            var (snapshot, terminalDeltas, trimmed) = journal.CaptureComparisonReplay();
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
                ? new(updates, trimmed)
                : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or ArgumentException)
        {
            // Diagnostics may be exported. Parser errors can include journal text.
            return null;
        }
    }

    static Normalized Normalize(Replay replay, long first)
    {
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
                JsonNode.DeepEquals(runs[^1].Update, row))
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

    sealed record Replay(List<LocatedUpdate> Updates, bool Trimmed)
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
    internal (ReplaySnapshot Snapshot, HashSet<long> TerminalDeltas, bool Trimmed) CaptureComparisonReplay()
    {
        List<string> raw;
        bool terminated;
        try
        {
            using var input = OpenJournal(FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(input, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
            raw = ReadLines(reader, out terminated);
        }
        catch (FileNotFoundException) { return (new(0, []), [], Trimmed); }
        catch (DirectoryNotFoundException) { return (new(0, []), [], Trimmed); }

        if (raw.Count > 0 && !terminated) throw new InvalidDataException("Uncommitted journal tail.");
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
            if (meta.ContainsKey(JournalTerminalDelta.Marker)) terminalDeltas.Add(position);
        }
        return (new(last, raw.ToArray()), terminalDeltas, Trimmed);
    }
}
