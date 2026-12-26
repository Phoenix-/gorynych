using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeEnduranceTests
{
    const int MiB = 1024 * 1024;
    const int Turns = 48;
    const int Cycles = 6;
    static readonly string[] Roots = ["busy", "medium", "quiet"];

    internal sealed class Producer
    {
        readonly NativeIngress stream = new(2048, 64 * MiB);
        readonly NativeScope scope;
        readonly Guid token;
        NativeIngress.Cursor cursor;
        readonly List<JsonObject> expected = [];

        public Producer(SqliteNativeIngressStore store, string root, int generation)
        {
            scope = new("probe", root);
            stream.Created(root, stream.BeforeNew());
            State("idle", generation);
            var route = new NativeRouteChange(scope, store.ReadRoute(scope)?.Token, stream.ConnectionId);
            Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
            token = route.Token;
            var cut = NativeHostRead.DecodeBase(NativeHostRead.Reply(stream, root, new() { ["capture"] = true }),
                new(stream.ConnectionId, root, 0))!;
            Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, token,
                store.ReadCheckpoint(scope), cut, "probe"));
            cursor = cut.End;
        }

        void State(string state, int id) => stream.Append(new(scope.Root, null, new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray(), ["probe"] = id
        }));

        public void Turn(int id, JsonObject tool)
        {
            State("running", id);
            var patch = new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = $"tool-{id}",
                ["status"] = "completed", ["rawOutput"] = tool.DeepClone()
            };
            stream.Append(new(scope.Root, null, patch));
            expected.Add(patch);
            State("idle", id);
        }

        public bool Flush(SqliteNativeIngressStore store)
        {
            var wire = NativeHostRead.Reply(stream, scope.Root, new()
            {
                ["connection"] = cursor.Connection.ToString("D"), ["position"] = cursor.Position
            });
            var batch = NativeHostRead.Decode(JsonNode.Parse(wire.ToJsonString()), scope.Root, cursor)!;
            Assert.IsFalse(batch.Gap);
            Assert.AreEqual(3, batch.Updates.Count);
            try
            {
                Assert.AreEqual(NativeCommitResult.Committed, store.Bind(scope, token)
                    .TryCommit(scope, cursor, batch, "probe"));
                cursor = batch.Next;
                return true;
            }
            catch (SqliteNativeIngressStore.CapacityExceededException)
            {
                Assert.AreEqual(cursor, store.ReadCheckpoint(scope));
                return false;
            }
        }

        public void InstallFullCut(SqliteNativeIngressStore store)
        {
            // The producer saw one more turn than the durable checkpoint.
            var cut = NativeHostRead.DecodeBase(NativeHostRead.Reply(stream, scope.Root, new() { ["capture"] = true }),
                new(stream.ConnectionId, scope.Root, 0))!;
            Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, token, cursor, cut, "probe"));
            var view = store.ReadVerifiedView(scope, token)!;
            Assert.AreEqual(cut.End, view.Checkpoint);
            Assert.IsEmpty(view.Tail);
            Assert.AreEqual(expected.Count + 1, view.Base!.Rows.Count);
            for (int i = 0; i < expected.Count; i++)
                Assert.IsTrue(JsonNode.DeepEquals(expected[i], view.Base.Rows[i].Update));
        }

        public void Verify(SqliteNativeIngressStore store)
        {
            var view = store.ReadVerifiedView(scope, token)!;
            Assert.AreEqual(cursor, view.Checkpoint);
            Assert.AreEqual(cursor.Position - 1, (long)view.Tail.Count);
            for (int i = 0; i < view.Tail.Count / 3; i++)
                Assert.IsTrue(JsonNode.DeepEquals(expected[i], view.Tail[3 * i + 1].Update));
            Assert.AreEqual(view.Tail.Count / 3 + 1, NativeIngress.RestoreProjection(view.Base!, view.Tail)!.Count);
        }
    }

    static JsonObject[] Tools(string path) => File.ReadLines(path)
        .Select(line => JsonNode.Parse(line)!.AsObject())
        .Where(r => r["sessionUpdate"]?.GetValue<string>() is "tool_call" or "tool_call_update").ToArray();

    static string Size(string path, long limit)
    {
        using var db = StorageDatabase.OpenReadOnly(path);
        long Count(string query) => (long)StorageDatabase.Scalar(db, query)!;
        long pages = Count("PRAGMA page_count"), page = Count("PRAGMA page_size");
        Assert.IsTrue(pages * page <= limit);
        long used = (pages - Count("PRAGMA freelist_count")) * page;
        long retired = Count("SELECT count(*) FROM native_retired_views");
        Assert.AreEqual(0L, Count("""
            SELECT count(*) FROM native_ranges r WHERE retired_view<>0
            AND NOT EXISTS(SELECT 1 FROM native_retired_views v WHERE v.id=r.retired_view)
            """));
        Assert.AreEqual(0L, Count("""
            SELECT count(*) FROM native_retired_patches p
            WHERE NOT EXISTS(SELECT 1 FROM native_retired_views v WHERE v.id=p.view_id)
            """));
        return $"file={pages * page} used={used} retired={retired}";
    }

    static string Stats(List<double> times)
    {
        times.Sort();
        double P(double p) => times[(int)Math.Ceiling(p * times.Count) - 1];
        return FormattableString.Invariant($"{P(.5):F2}/{P(.95):F2}/{P(.99):F2}");
    }

    [TestMethod]
    public async Task OfflineRotations()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_ENDURANCE") is not { Length: > 0 } dir ||
            !int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_SEGMENT"), out int part) || part < 0)
        {
            Assert.Inconclusive("Use an isolated directory and a zero-based segment number.");
            return;
        }
        int reserve = Environment.GetEnvironmentVariable("GORYNYCH_ROOT_RESERVE_KIB") is { } value
            ? checked(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) * 1024) : 0;
        var remote = Tools(Path.Combine(dir, "Remote.jsonl"));
        var phoenix = Tools(Path.Combine(dir, "Phoenix.jsonl"));
        var small = remote.Where(x => x.ToJsonString().Length < 1000).ToArray();
        var large = remote.Where(x => x.ToJsonString().Length > 500000).ToArray();
        Assert.IsNotEmpty(large);
        Assert.IsNotEmpty(small);
        Assert.IsNotEmpty(phoenix);
        var path = Path.Combine(dir, "rotations.db");
        var report = Path.Combine(dir, "rotations.txt");
        void Log(string line) => File.AppendAllText(report, line + Environment.NewLine);
        const int limit = 16 * MiB;
        SqliteNativeIngressStore Open() => new(path, limit, 2 * MiB, reserve);
        int start = part * Cycles;
        Assert.AreEqual(start > 0, File.Exists(path));
        Log($"segment={part} reserve={reserve}");
        var store = Open();
        JsonObject Sample(int root, int n) => root switch
        {
            0 when n % 12 == 0 => large[(n / 12) % large.Length],
            0 => phoenix[n % phoenix.Length],
            1 => phoenix[(n + 173) % phoenix.Length],
            _ => small[n % small.Length]
        };
        if (part != 0)
        {
            for (int index = 0; index < Roots.Length; index++)
            {
                var scope = new NativeScope("probe", Roots[index]);
                var view = store.ReadVerifiedView(scope, store.ReadRoute(scope)!.Value.Token)!;
                Assert.AreEqual(start - 1, (int)view.Base!.Rows[0].Update["probe"]!);
                Assert.AreEqual(3 * Turns, view.Tail.Count);
                for (int i = 0; i < Turns; i++)
                    Assert.IsTrue(JsonNode.DeepEquals(Sample(index, (start - 1) * Turns + i),
                        view.Tail[3 * i + 1].Update["rawOutput"]));
            }
        }
        for (int cycle = start; cycle < start + Cycles; cycle++)
        {
            var watch = Stopwatch.StartNew();
            var producers = Roots.Select(root => new Producer(store, root, cycle)).ToArray();
            var install = watch.ElapsedMilliseconds;
            var results = await Task.WhenAll(producers.Select((producer, index) => Task.Run(() =>
            {
                List<double> samples = [];
                for (int i = 0; i < Turns; i++)
                {
                    int n = cycle * Turns + i;
                    producer.Turn(n, Sample(index, n));
                    var at = Stopwatch.GetTimestamp();
                    Assert.IsTrue(producer.Flush(store), $"Capacity in {cycle}/{index}/{i}");
                    samples.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                }
                return samples;
            })));
            store = Open();
            foreach (var producer in producers) producer.Verify(store);
            Log($"cycle={cycle} {Size(path, limit)} installMs={install} totalMs={watch.ElapsedMilliseconds} " +
                $"flush={Stats(results.SelectMany(x => x).ToList())} roots={string.Join(' ', results.Select(Stats))}");
        }
        if (part == 0) Pressure(dir, reserve, large[0], phoenix.OrderBy(x => x.ToJsonString().Length).Last(), small[0], Log);
    }

    static void Pressure(string dir, int reserve, JsonObject huge, JsonObject normal, JsonObject small, Action<string> log)
    {
        const int limit = 8 * MiB;
        var path = Path.Combine(dir, "pressure.db");
        Assert.IsFalse(File.Exists(path));
        SqliteNativeIngressStore Open() => new(path, limit, MiB, reserve);
        var store = Open();
        var busy = new Producer(store, "busy", 0);
        var quiet = new Producer(store, "quiet", 0);
        var medium = new Producer(store, "medium", 0);
        int i = 0;
        while (i < 200)
        {
            busy.Turn(i, i < 9 ? huge : normal);
            if (!busy.Flush(store)) break;
            i++;
        }
        Assert.IsLessThan(200, i);
        busy.Verify(store);
        log($"pressure busy={i} {Size(path, limit)}");
        medium.Turn(0, normal);
        quiet.Turn(0, small);
        bool m = medium.Flush(store), q = quiet.Flush(store);
        log($"before reopen medium={m} quiet={q}");
        store = Open();
        Assert.IsFalse(busy.Flush(store));
        if (!m) Assert.IsFalse(medium.Flush(store));
        busy.Verify(store);
        medium.Verify(store);
        quiet.Verify(store);
        busy.InstallFullCut(store);
        if (!m) m = medium.Flush(store);
        log($"full cut medium={m} {Size(path, limit)}");
        // A separate synthetic generation with a minimal base is a control.
        // Never substitute such a cut for a live producer's history.
        var fresh = new Producer(store, "busy", 1);
        log($"new base {Size(path, limit)}");
        if (!m) Assert.IsTrue(medium.Flush(store));
        if (!q) Assert.IsTrue(quiet.Flush(store));
        fresh.Turn(0, huge);
        Assert.IsTrue(fresh.Flush(store));
        store = Open();
        fresh.Verify(store);
        medium.Verify(store);
        quiet.Verify(store);
        log($"resumed {Size(path, limit)}");
    }
}
