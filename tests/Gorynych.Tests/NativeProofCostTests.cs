using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeProofCostTests
{
    static readonly NativeScope Scope = new("test", "root");

    [TestMethod]
    public void Measure()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_NATIVE_COST") is not { Length: > 0 } dir)
        {
            Assert.Inconclusive("Opt in with a directory of offline journal copies.");
            return;
        }
        var output = TestDirs.New();
        var report = Path.Combine(dir, $"cost-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.txt");
        void Log(string value) => File.AppendAllText(report, value + Environment.NewLine);
        var tiny = new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 1 };
        Run("warm", Enumerable.Repeat(tiny, 50).ToArray(), 1);
        Run("single", Enumerable.Repeat(tiny, 512).ToArray(), 1);
        Run("empty", Enumerable.Repeat(tiny, 1024).ToArray(), 1, empty: true);
        foreach (var name in new[] { "Phoenix", "Remote" })
        {
            var rows = File.ReadLines(Path.Combine(dir, name + ".jsonl"))
                .Select(line => JsonNode.Parse(line)!.AsObject())
                .Where(r => r["sessionUpdate"]?.GetValue<string>() is "tool_call" or "tool_call_update")
                .Select(r => new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = r["toolCallId"]!.DeepClone(),
                    ["rawOutput"] = r
                }).ToArray();
            Assert.IsNotEmpty(rows);
            Run(name, rows, 8);
        }
        Run("rotate", [new JsonObject { ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = "t", ["rawOutput"] = new string('x', 1024 * 1024) }], 1, rotations: 8);

        void Run(string name, JsonObject[] rows, int batchSize, bool empty = false, int rotations = 0)
        {
            var path = Path.Combine(output, name + ".db");
            var store = new SqliteNativeIngressStore(path);
            long Size()
            {
                using var db = StorageDatabase.OpenReadOnly(path);
                return (long)StorageDatabase.Scalar(db, "PRAGMA page_size")! * (long)StorageDatabase.Scalar(db, "PRAGMA page_count")!;
            }
            Guid? token = null;
            NativeIngress.Cursor? cursor = null;
            var writes = new List<double>();
            var commits = new List<double>();
            var installs = new List<double>();
            Log($"{name} rows={rows.Length} bytes={rows.Sum(r => (long)Encoding.UTF8.GetByteCount(r.ToJsonString()))}");
            for (var i = 0; i <= rotations; i++)
            {
                var stream = new NativeIngress(64, 64 * 1024 * 1024);
                stream.Created("root", stream.BeforeNew());
                stream.Append(new("root", null, JsonNode.Parse(
                    """{"sessionUpdate":"state_update","state":"idle","background":[]}""")!.AsObject()));
                if (rotations > 0) stream.Append(new("root", null, rows[0]));
                var route = new NativeRouteChange(Scope, token, stream.ConnectionId);
                var wire = NativeHostRead.Reply(stream, "root", new() { ["capture"] = true });
                var cut = NativeHostRead.DecodeBase(JsonNode.Parse(wire.ToJsonString()),
                    new(stream.ConnectionId, "root", 0))!;
                var start = Stopwatch.GetTimestamp();
                Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
                Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(Scope, route.Token, cursor, cut, "host"));
                installs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                cursor = cut.End;
                token = route.Token;
                Log($"base={Size()}");
                if (rotations > 0) continue;
                var writer = store.Bind(Scope, route.Token);
                foreach (var group in rows.Chunk(batchSize))
                {
                    foreach (var row in group) stream.Append(new(empty ? "other" : "root", null, row));
                    start = Stopwatch.GetTimestamp();
                    var reply = NativeHostRead.Reply(stream, "root", new()
                    {
                        ["connection"] = cursor.Value.Connection.ToString("D"), ["position"] = cursor.Value.Position
                    });
                    var batch = NativeHostRead.Decode(JsonNode.Parse(reply.ToJsonString()), "root", cursor.Value)!;
                    var commit = Stopwatch.GetTimestamp();
                    var result = writer.TryCommit(Scope, cursor.Value, batch, "host");
                    var end = Stopwatch.GetTimestamp();
                    Assert.AreEqual(NativeCommitResult.Committed, result);
                    Assert.AreEqual(empty ? 0 : group.Length, batch.Updates.Count);
                    writes.Add(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
                    commits.Add(Stopwatch.GetElapsedTime(commit, end).TotalMilliseconds);
                    cursor = batch.Next;
                }
            }
            Log($"end={Size()} install={Stats(installs)} write={Stats(writes)} commit={Stats(commits)}");
            for (int i = 0; i < 4; i++) Read();

            void Read()
            {
                var before = GC.GetTotalMemory(true);
                var alloc = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                var view = store.ReadVerifiedView(Scope)!;
                var middle = Stopwatch.GetTimestamp();
                var loaded = GC.GetAllocatedBytesForCurrentThread();
                var projection = NativeIngress.RestoreProjection(view.Base!, view.Tail)!;
                var end = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var held = GC.GetTotalMemory(true) - before;
                Assert.AreEqual(cursor, view.Checkpoint);
                Assert.AreEqual(empty || rotations > 0 ? 0 : rows.Length, view.Tail.Count);
                Assert.AreEqual(1 + (rotations > 0 ? 1 : view.Tail.Count), projection.Count);
                Log(FormattableString.Invariant($"read={Stopwatch.GetElapsedTime(start,middle).TotalMilliseconds:F2} restore={Stopwatch.GetElapsedTime(middle,end).TotalMilliseconds:F2} alloc={loaded-alloc}+{allocated-loaded} held={held}"));
                GC.KeepAlive(view);
                GC.KeepAlive(projection);
            }
        }
    }

    static string Stats(List<double> values)
    {
        if (values.Count == 0) return "-";
        values.Sort();
        double P(double p) => values[(int)Math.Ceiling(p * values.Count) - 1];
        return FormattableString.Invariant($"{values.Count}/{P(.5):F3}/{P(.95):F3}/{P(.99):F3}");
    }
}
