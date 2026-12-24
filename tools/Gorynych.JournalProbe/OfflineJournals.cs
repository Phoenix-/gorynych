using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service;

// No adapters, service connection or live data discovery. Compare reads explicit
// offline directories. Replay writes only into fresh, disposable directories.
internal static class OfflineJournals
{
    internal static int Run(string[] args)
    {
        if (args is ["compare", var primary, var shadow] && Directory.Exists(primary) &&
            Directory.Exists(shadow) && !SameDirectory(primary, shadow))
        {
            var names = Names(primary).Union(Names(shadow), StringComparer.Ordinal).Order(StringComparer.Ordinal);
            return Check(names, name => Compare(Path.Combine(primary, name), Path.Combine(shadow, name)));
        }
        if (args.Length is >= 2 and <= 5 && args[0] == "replay" && Directory.Exists(args[1]) &&
            int.TryParse(args.ElementAtOrDefault(2) ?? "5000", out var limit) && limit >= 16 &&
            int.TryParse(args.ElementAtOrDefault(3) ?? "128", out var batch) && batch > 0 &&
            int.TryParse(args.ElementAtOrDefault(4) ?? "0", out var reopen) && reopen >= 0)
            return Check(Names(args[1]).Order(StringComparer.Ordinal),
                name => Replay(Path.Combine(args[1], name), limit, batch, reopen));

        Console.Error.WriteLine("compare PRIMARY SHADOW | replay INPUT [maxEntries [batchSize [reopenEveryBatches]]]");
        return 2;
    }

    static bool SameDirectory(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static IEnumerable<string> Names(string directory) =>
        Directory.EnumerateFiles(directory, "*.jsonl").Select(path => Path.GetFileName(path));

    static int Check(IEnumerable<string> names, Func<string, JsonObject> inspect)
    {
        int count = 0, passed = 0;
        foreach (var name in names)
        {
            count++;
            JsonObject report;
            try { report = inspect(name); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
            {
                // A parser exception can contain text from the source transcript.
                report = new() { ["status"] = "error", ["error"] = e.GetType().Name };
            }
            report["file"] = name;
            Console.WriteLine(report.ToJsonString());
            if ((bool?)report["equivalent"] == true) passed++;
        }
        Console.Error.WriteLine($"{passed}/{count} equivalent");
        return count == 0 ? 2 : count == passed ? 0 : 1;
    }

    static JsonObject Compare(string primary, string shadow, JournalFactCheck? replayInput = null)
    {
        if (!File.Exists(primary) || !File.Exists(shadow))
            return new() { ["status"] = File.Exists(primary) ? "missing-shadow" : "missing-primary" };
        var checkpoint = replayInput is null ? SessionJournal.CheckShadowCopy(primary, shadow)
            : SessionJournal.CheckShadow(primary, shadow);
        var result = JournalComparison.Compare(new SessionJournal(primary, 5000), new SessionJournal(shadow, 5000),
            paired: true, replayInput: replayInput);
        return new()
        {
            ["status"] = result.Status, ["detail"] = result.Detail,
            ["checkpoint"] = checkpoint.ToString(), ["replayMatches"] = result.ReplayMatches,
            ["primaryTrimmed"] = File.Exists(primary + ".trimmed"), ["shadowTrimmed"] = File.Exists(shadow + ".trimmed"),
            ["equivalent"] = result.Equivalent && checkpoint == SessionJournal.ShadowStatus.Current,
            ["shadowV2Rows"] = result.ShadowV2Rows, ["firstV2Position"] = result.FirstV2Position,
            ["factStatus"] = result.Facts?.Status ?? "unreadable",
            ["factsChecked"] = result.Facts?.Checked, ["unpaired"] = result.Facts?.Unpaired,
            ["states"] = result.Facts?.States, ["generatedIds"] = result.Facts?.GeneratedIds,
            ["insertions"] = result.Facts?.Insertions, ["withEvidence"] = result.Facts?.WithEvidence,
            ["sessionMessages"] = result.Facts?.SessionMessages,
            ["primaryBytes"] = new FileInfo(primary).Length, ["shadowBytes"] = new FileInfo(shadow).Length,
        };
    }

    static JsonObject Replay(string input, int limit, int batchSize, int reopen)
    {
        // Decode the entire retained prefix, including terminal bases, before
        // applying new retention. Never drop malformed rows as crash repair would.
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (source.Length == 0) return new() { ["status"] = "empty" };
        source.Seek(-1, SeekOrigin.End);
        if (source.ReadByte() != '\n') return new() { ["status"] = "incomplete-tail" };
        source.Position = 0;
        using var reader = new StreamReader(source, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        if (lines.Count == 0) return new() { ["status"] = "empty" };
        var snapshot = new SessionJournal.ReplaySnapshot(0, lines.ToArray());
        var temp = Directory.CreateTempSubdirectory("gorynych-replay-");
        try
        {
            var primary = Path.Combine(temp.FullName, "journal", "test.jsonl");
            var shadow = Path.Combine(temp.FullName, "journal-shadow", "test.jsonl");
            SessionJournal Open()
            {
                var journal = new SessionJournal(primary, limit, writeV2Records: false);
                journal.EnableShadow(shadow);
                return journal;
            }

            var target = Open();
            // Preserve expectations before either writer can compact or alter
            // the input. This replay starts empty and allocates positions from 1.
            var expected = new JournalFactCheck(freshReplay: true);
            int rows = 0, batches = 0;
            foreach (var batch in snapshot.V1().Chunk(batchSize))
            {
                if (batch.Any(row => row is not JsonObject)) throw new InvalidDataException();
                if (reopen > 0 && batches > 0 && batches % reopen == 0) target = Open();
                foreach (var row in batch) expected.Primary(++rows, row.AsObject());
                target.AppendMany(batch);
                batches++;
                if (target.LastPosition != rows) throw new InvalidDataException();
            }
            if (rows != lines.Count) throw new InvalidDataException();
            var result = Compare(primary, shadow, expected);
            result["inputRows"] = rows;
            result["batches"] = batches;
            return result;
        }
        finally { temp.Delete(recursive: true); }
    }
}
