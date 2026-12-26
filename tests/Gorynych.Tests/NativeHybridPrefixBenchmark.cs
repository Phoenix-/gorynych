using System.Diagnostics;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHybridPrefixBenchmark
{
    // One writer, warm local filesystem, one attachment. Include SQLite open,
    // validation and commit. Exclude generation of the next synthetic input.
    [TestMethod, DoNotParallelize]
    [DataRow(0)]
    [DataRow(16384)]
    public void MeasureHybridPrefix(int extraAnswerBytes)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_PREFIX_BENCH") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_HYBRID_RESTART_COPY") is not { Length: > 0 } directory)
        {
            Assert.Inconclusive("Set GORYNYCH_PREFIX_BENCH=1 and GORYNYCH_HYBRID_RESTART_COPY.");
            return;
        }

        var path = Path.Combine(TestDirs.New(), "copy.db");
        NativeScope scope;
        using (var original = StorageDatabase.OpenReadOnly(Path.Combine(directory, "capture.db")))
        using (var target = StorageDatabase.Open(path))
        {
            original.BackupDatabase(target);
            using var cmd = target.CreateCommand();
            cmd.CommandText = "SELECT adapter,root FROM native_hybrid_v1";
            using var row = cmd.ExecuteReader();
            Assert.IsTrue(row.Read());
            scope = new(row.GetString(0), row.GetString(1));
            Assert.IsFalse(row.Read());
        }

        var store = new SqliteNativeIngressStore(path);
        var pair = store.ReadHybrid(scope)!;
        var owner = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, pair.First.After.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(owner));
        var last = pair.First;
        string? digest = null;
        var samples = new Queue<(double Append, double Read, long Allocated)>();
        for (int i = 1; i <= 256; i++)
        {
            var turn = i switch
            {
                1 => pair.First,
                2 => pair.Second,
                _ => NativeHybridPrefixTests.Repeat(last, i)
            };
            if (i == 3 && extraAnswerBytes > 0)
            {
                var text = new string('x', extraAnswerBytes);
                foreach (var rows in new[] { turn.Wire, turn.Source.Select(x => x.Update).ToArray() })
                {
                    var chunk = rows.First(x => (string?)x["sessionUpdate"] == "agent_message_chunk");
                    chunk["content"]!["text"] = (string)chunk["content"]!["text"]! + text;
                }
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var result = store.AppendHybrid(scope, owner.Token, pair.Preview, digest, turn);
            var committed = Stopwatch.GetTimestamp();
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            var saved = store.ReadHybridPrefix(scope)!;
            var end = Stopwatch.GetTimestamp();
            Assert.AreEqual(NativeCommitResult.Committed, result);
            Assert.AreEqual(i, saved.Turns.Length);
            Assert.AreEqual(turn.End, saved.Turns[^1].End);
            digest = saved.Digest;
            last = turn;
            samples.Enqueue((Stopwatch.GetElapsedTime(start, committed).TotalMilliseconds,
                Stopwatch.GetElapsedTime(committed, end).TotalMilliseconds, allocated));
            if (samples.Count > 15) samples.Dequeue();
            if (i is not (16 or 64 or 128 or 256)) continue;
            using var db = StorageDatabase.OpenReadOnly(path);
            var pages = (long)StorageDatabase.Scalar(db, "PRAGMA page_count")!;
            var size = (long)StorageDatabase.Scalar(db, "PRAGMA page_size")!;
            var payload = (long)StorageDatabase.Scalar(db, "SELECT sum(length(payload)) FROM native_hybrid_turns")!;
            Console.WriteLine($"extra={extraAnswerBytes} turns={i} bytes={pages * size} payload={payload} " +
                $"append_ms={samples.Select(x => x.Append).Order().ElementAt(7):F2} " +
                $"read_ms={samples.Select(x => x.Read).Order().ElementAt(7):F2} " +
                $"append_alloc={samples.Select(x => x.Allocated).Order().ElementAt(7)}");
        }
    }
}
