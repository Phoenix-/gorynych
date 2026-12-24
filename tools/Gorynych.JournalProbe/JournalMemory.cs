using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;

// Run each mode in a fresh process. Only disposable copies go through Load,
// which may repair a tail or compact the journal.
internal static class JournalMemory
{
    internal static int Run(string[] args)
    {
        if (args is not ["memory", var input, "primary" or "paired"] || !Directory.Exists(input))
        {
            Console.Error.WriteLine("memory SNAPSHOT_DIR primary|paired");
            return 2;
        }
        var files = Directory.GetFiles(input, "*.jsonl").Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0) return 2;
        bool paired = args[2] == "paired";
        var temp = Directory.CreateTempSubdirectory("journal-memory-");
        try
        {
            string primaryDir = temp.CreateSubdirectory("primary").FullName;
            string shadowDir = temp.CreateSubdirectory("shadow").FullName;
            var journals = new List<SessionJournal>();
            long bytes = 0;
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                string primary = Path.Combine(primaryDir, name);
                File.Copy(file, primary);
                if (File.Exists(file + ".trimmed")) File.Copy(file + ".trimmed", primary + ".trimmed");
                bytes += new FileInfo(primary).Length;
                var journal = new SessionJournal(primary, 5000, writeV2Records: false);
                if (paired) journal.EnableShadow(Path.Combine(shadowDir, name));
                journals.Add(journal);
            }

            var update = new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = "Memory probe" };
            using var process = Process.GetCurrentProcess();
            long baseline = GC.GetTotalMemory(true);
            long initialWorking = process.WorkingSet64;
            long initialPrivate = process.PrivateMemorySize64;
            var timer = Stopwatch.StartNew();
            foreach (var journal in journals) journal.Append(update);
            var cold = timer.ElapsedMilliseconds;
            var warm = new List<double>();
            for (int pass = 0; pass < 3; pass++)
                foreach (var journal in journals)
                {
                    long start = Stopwatch.GetTimestamp();
                    journal.Append(update);
                    warm.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            if (paired)
                foreach (var file in files)
                {
                    string name = Path.GetFileName(file);
                    if (SessionJournal.CheckShadow(Path.Combine(primaryDir, name), Path.Combine(shadowDir, name))
                        != SessionJournal.ShadowStatus.Current)
                        throw new InvalidDataException("Shadow stopped during measurement.");
                }
            warm.Sort();
            long retained = GC.GetTotalMemory(true) - baseline;
            process.Refresh();
            var result = new JsonObject
            {
                ["mode"] = args[2], ["files"] = files.Length, ["inputBytes"] = bytes,
                ["retainedBytes"] = retained, ["workingSetBytes"] = process.WorkingSet64,
                ["peakWorkingSetBytes"] = process.PeakWorkingSet64, ["privateBytes"] = process.PrivateMemorySize64,
                ["initialWorkingSetBytes"] = initialWorking, ["initialPrivateBytes"] = initialPrivate,
                ["firstPassMs"] = cold, ["warmMedianMs"] = warm[warm.Count / 2],
                ["warmP95Ms"] = warm[(int)(warm.Count * 0.95)]
            };
            GC.KeepAlive(journals);
            Console.WriteLine(result.ToJsonString());
            return 0;
        }
        finally { temp.Delete(recursive: true); }
    }
}
