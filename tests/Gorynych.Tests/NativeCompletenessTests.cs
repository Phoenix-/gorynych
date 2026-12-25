using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeCompletenessTests
{
    const string Root = "turns-1";
    const string Other = "other";
    const string Child = "child";
    const string Idle = """{"sessionUpdate":"state_update","state":"idle","background":[]}""";
    const string Chunk = """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"same"}}""";
    const string Tool = """{"sessionUpdate":"tool_call_update","toolCallId":"t","rawOutput":null,"status":"completed"}""";

    // Capture the producer's immutable schedule before sending anything. The
    // boundaries belong to this controlled experiment, not to arbitrary ACP
    // streams with private markers. The fixture knows the child's owner.
    sealed record Frame(string Session, string Json);
    sealed record Range(int After, int Next, Frame[] Expected);
    static readonly Frame[][] Schedule =
    [
        [new(Root, Idle)],
        [new(Root, Chunk), new(Other, Chunk), new(Root, Chunk), new(Root, Tool)],
        [new(Other, Chunk), new(Other, Tool)],
        [new(Root, Chunk), new(Root, Chunk)],
        [new(Root, """{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}"""),
            new(Child, Idle), new(Child, Chunk)],
        [new(Other, Chunk), new(Root, Chunk)],
        [new(Other, Chunk)]
    ];

    static Range[] Manifest()
    {
        int position = 0;
        return Schedule.Select(frames =>
        {
            var after = position;
            position += frames.Length;
            return new Range(after, position, frames.Where(f => f.Session is Root or Child).ToArray());
        }).ToArray();
    }

    static (JsonRpcConnection, JsonRpcConnection) Link()
    {
        var link = new DuplexLink();
        return (new(link.ClientEnd.Input, link.ClientEnd.Output, "client"),
            new(link.AgentEnd.Input, link.AgentEnd.Output, "agent"));
    }

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    public async Task CompareProducerWithLiveColdAndDamagedCopies(string adapter)
    {
        var manifest = Manifest();
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "capture.db");
        var scope = new NativeScope(adapter, Root);
        var stream = new NativeIngress(64, 65536);
        var store = new SqliteNativeIngressStore(path);
        var route = new NativeRouteChange(scope, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        var writer = store.Bind(scope, route.Token);
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        int opened = 0;
        fake.RequestHandler = (req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = ++opened == 1 ? Root : Other },
            _ => throw new InvalidOperationException(req.Method),
        });
        fake.Start();
        using var arrived = new SemaphoreSlim(0);
        var connection = new UpstreamV2Connection(local, upstream, adapter)
        {
            // Synchronization only. Expected bytes never come from the observer.
            ObserveNative = _ => arrived.Release(), Ingress = stream
        };
        connection.Start();
        client.Start();
        await client.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":1,"clientInfo":{"name":"test","version":"1"},"clientCapabilities":{"subagents":{}}}"""), ct);
        for (int i = 0; i < 2; i++)
            await client.SendRequestAsync("session/new", JsonNode.Parse("""{"cwd":"test","mcpServers":[]}"""), ct);

        NativeIngress.Cursor At(int pos) => new(stream.ConnectionId, Root, pos);
        var truncatedPath = Path.Combine(dir, "before-commit.db");
        var truncated = new SqliteNativeIngressStore(truncatedPath);
        Assert.AreEqual(NativeCommitResult.Committed, truncated.ChangeRoute(route));
        var truncatedWriter = truncated.Bind(scope, route.Token);
        for (int i = 0; i < Schedule.Length; i++)
        {
            var range = manifest[i];
            foreach (var frame in Schedule[i])
            {
                await fake.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = frame.Session, ["update"] = JsonNode.Parse(frame.Json)
                });
                await arrived.WaitAsync(ct);
            }
            var batch = stream.Read(Root, At(range.After));
            Assert.IsFalse(batch.Gap);
            Assert.AreEqual(At(range.Next), batch.Next);
            Assert.IsTrue(Matches(range.Expected, batch.Updates), $"live batch {i}");
            if (i == 0)
            {
                var snapshot = NativeHostRead.Reply(stream, Root, new JsonObject { ["capture"] = true });
                var cut = NativeHostRead.DecodeBase(snapshot, batch.Next);
                Assert.IsNotNull(cut);
                Assert.IsTrue(Matches(range.Expected, cut.Rows));
                Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, route.Token, null, cut, "host"));
                Assert.AreEqual(NativeCommitResult.Committed, truncated.InstallBase(scope, route.Token, null, cut, "host"));
            }
            else
            {
                var after = At(range.After);
                var wire = NativeHostRead.Reply(stream, Root, new JsonObject
                {
                    ["connection"] = stream.ConnectionId.ToString("D"), ["position"] = after.Position
                });
                var decoded = NativeHostRead.Decode(JsonNode.Parse(wire.ToJsonString()), Root, after);
                Assert.IsNotNull(decoded);
                Assert.IsTrue(Matches(range.Expected, decoded.Updates));
                Assert.AreEqual(NativeCommitResult.Committed, writer.TryCommit(scope, after, decoded, "host"));

                // Drop an entire nonempty pull before SQLite sees it. The
                // resulting response is indistinguishable from an empty range
                // without the producer schedule, even with a local row count.
                if (i == 3) wire["_meta"]![NativeHostRead.Key]!["rows"] = new JsonArray();
                var altered = NativeHostRead.Decode(JsonNode.Parse(wire.ToJsonString()), Root, after);
                if (i == 3)
                {
                    Assert.IsNull(altered);
                    Assert.AreEqual(after, truncatedWriter.ReadCheckpoint(scope));
                    // A legacy response without evidence is diagnostic only.
                    wire["_meta"]![NativeHostRead.Key]!.AsObject().Remove("rangeV1");
                    altered = NativeHostRead.Decode(wire, Root, after);
                }
                Assert.IsNotNull(altered);
                Assert.AreEqual(i != 3, Matches(range.Expected, altered.Updates));
                Assert.AreEqual(NativeCommitResult.Committed, truncatedWriter.TryCommit(scope, after, altered, "host"));
            }
            Assert.AreEqual(At(range.Next), writer.ReadCheckpoint(scope));
        }

        // Recreate the store and projection with no reference to the live reader.
        var view = new SqliteNativeIngressStore(path).ReadView(scope)!;
        Assert.AreEqual(At(manifest[^1].Next), view.Checkpoint);
        Assert.AreEqual(At(manifest[0].Next), view.Base!.End);
        Assert.IsTrue(Matches(manifest[0].Expected, view.Base.Rows));
        var expected = manifest.Skip(1).SelectMany(r => r.Expected).ToArray();
        Assert.IsTrue(Matches(expected, view.Tail));
        Assert.IsTrue(Complete(path, scope, stream.ConnectionId, manifest));
        var missing = new SqliteNativeIngressStore(truncatedPath).ReadView(scope)!;
        Assert.AreEqual(view.Checkpoint, missing.Checkpoint);
        Assert.IsNotNull(NativeIngress.RestoreProjection(missing.Base!, missing.Tail));
        Assert.IsFalse(Complete(truncatedPath, scope, stream.ConnectionId, manifest));
        var replay = NativeIngress.RestoreProjection(view.Base, view.Tail);
        Assert.IsNotNull(replay);
        Assert.IsTrue(Matches(expected.Where(f => f.Json != Idle).ToArray(),
            replay.Where(r => (string?)r.Update["sessionUpdate"] != "state_update").ToArray()));
        Assert.IsTrue(Matches([new(Root, Idle), new(Child, Idle)],
            replay.Where(r => (string?)r.Update["sessionUpdate"] == "state_update").OrderByDescending(r => r.SessionId).ToArray()));

        async Task CheckWire(string database, bool intact, NativeIngress.Cursor? published = null)
        {
            var rows = await ClientV2FaceTests.ReplayCompletenessFixture(scope, database, published ?? view.Checkpoint, intact, ct);
            if (!intact) { Assert.IsEmpty(rows); return; }
            var events = rows.Where(r => (string?)r.Update["sessionUpdate"] is
                "agent_message_chunk" or "subagent_update" or "tool_call_update").ToArray();
            var entities = expected.Where(f => f.Json != Idle).ToArray();
            var matches = events.Length == entities.Length && entities.Zip(events).All(pair =>
                pair.First.Session == pair.Second.SessionId &&
                JsonNode.DeepEquals(JsonNode.Parse(pair.First.Json), pair.Second.Update));
            Assert.AreEqual(intact, matches, database);
        }
        await CheckWire(path, true);
        // Only Other advanced the connection after the last root chunk.
        var lastRoot = At(manifest[^2].Next);
        await CheckWire(path, true, lastRoot);
        await CheckWire(path, false, At(manifest[^2].Next - 1));
        await CheckWire(path, false, At(manifest[^1].Next + 1));
        await CheckWire(path, false, lastRoot with { Root = Other });
        await CheckWire(path, false, lastRoot with { Connection = Guid.NewGuid() });
        await CheckWire(truncatedPath, false);

        foreach (var (fault, sql) in new (string, string)[]
        {
            ("empty", "DELETE FROM native_ranges WHERE next_position=7"),
            ("final-empty", "DELETE FROM native_ranges WHERE next_position=15"),
            ("count", "UPDATE native_ranges SET row_count=0 WHERE next_position=9"),
            ("digest", "UPDATE native_ranges SET digest='bad' WHERE next_position=5"),
            ("base", "UPDATE native_bases SET snapshot=replace(snapshot,'idle','running')"),
            ("middle", "DELETE FROM native_patches WHERE next_position=5 AND ordinal=1"),
            ("last", "DELETE FROM native_patches WHERE next_position=5 AND ordinal=2"),
            ("batch", "DELETE FROM native_patches WHERE next_position=9"),
            ("suffix", "DELETE FROM native_patches WHERE next_position=14"),
            ("child", "DELETE FROM native_patches WHERE session_id='child' AND ordinal=2"),
            ("payload", "UPDATE native_patches SET patch=replace(patch,'same','different') WHERE next_position=9 AND ordinal=1"),
            ("range", "UPDATE native_patches SET after_position=6 WHERE next_position=9"),
        })
        {
            var copy = Path.Combine(dir, fault + ".db");
            using (var source = StorageDatabase.OpenReadOnly(path))
            using (var target = StorageDatabase.Open(copy))
            {
                source.BackupDatabase(target);
                StorageDatabase.Execute(target, sql);
                Assert.IsTrue(StorageDatabase.Scalar(target, "SELECT changes()") is long changes && changes > 0, fault);
            }
            var damaged = new SqliteNativeIngressStore(copy);
            Assert.AreEqual(view.Checkpoint, damaged.ReadCheckpoint(scope));
            if (fault is not ("empty" or "final-empty" or "count" or "digest"))
                Assert.IsFalse(Complete(copy, scope, stream.ConnectionId, manifest), fault);
            Assert.IsNull(damaged.ReadVerifiedView(scope), fault);
            await CheckWire(copy, false);
        }
    }

    static bool Matches(Frame[] expected, IReadOnlyList<NativeSessionUpdate> actual) =>
        expected.Length == actual.Count && expected.Zip(actual).All(pair =>
            pair.First.Session == pair.Second.SessionId &&
            pair.Second.OwnerSessionId == (pair.First.Session == Child ? Root : null) &&
            !pair.Second.History && JsonNode.DeepEquals(JsonNode.Parse(pair.First.Json), pair.Second.Update));

    // The oracle checks the active ranges. This fixture also knows exactly
    // what the initial one-row base must contain on each quiescent copy.
    static bool Complete(string path, NativeScope scope, Guid connection, Range[] ranges)
    {
        NativeIngress.Cursor At(int pos) => new(connection, scope.Root, pos);
        var source = ranges.Skip(1).Select(range => new NativeRangeOracle.Range(range.After, range.Next,
            range.Expected.Select(f => new NativeSessionUpdate(f.Session, f.Session == Child ? Root : null,
                JsonNode.Parse(f.Json)!.AsObject())).ToArray())).ToArray();
        if (NativeRangeOracle.Check(path, scope, At(ranges[0].Next), At(ranges[^1].Next), source) != null)
            return false;
        using var db = StorageDatabase.OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$a", scope.Adapter);
        cmd.Parameters.AddWithValue("$r", scope.Root);
        cmd.Parameters.AddWithValue("$c", connection.ToString("D"));
        cmd.CommandText = """
            SELECT snapshot FROM native_bases WHERE adapter=$a AND root=$r AND connection=$c
            """;
        if (cmd.ExecuteScalar() is not string json ||
            JsonNode.Parse(json)?["_meta"]?["gorynych/nativeBase"] is not JsonObject snapshot ||
            (long?)snapshot["position"] != ranges[0].Next || (string?)snapshot["root"] != scope.Root ||
            (string?)snapshot["connection"] != connection.ToString("D") ||
            snapshot["rows"] is not JsonArray { Count: 1 } rows ||
            (string?)rows[0]?["sessionId"] != scope.Root ||
            !JsonNode.DeepEquals(rows[0]?["update"], JsonNode.Parse(ranges[0].Expected.Single().Json))) return false;
        return true;
    }
}

public sealed partial class ClientV2FaceTests
{
    // Supply the publication frontier explicitly, as in the other native
    // replay fixtures. This exercises the wire, not production admission.
    internal static async Task<(string SessionId, JsonObject Update)[]> ReplayCompletenessFixture(
        NativeScope scope, string path, NativeIngress.Cursor published, bool intact, CancellationToken ct)
    {
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "oracle", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        Assert.AreEqual(scope.Root, (string?)opened!["sessionId"]);
        var feed = service.Feed(scope.Root);
        var timing = new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null);
        var target = feed.Clients().Single();
        int frames = 0;
        target.Rpc.Trace = (direction, frame) =>
        {
            if (direction == ">" && frame.Contains("session/update", StringComparison.Ordinal))
                Interlocked.Increment(ref frames);
        };
        Assert.AreEqual(intact, await feed.TryReplayNativeAsync(target, scope,
            new SqliteNativeIngressStore(path), _ => published, null, timing, ct));
        if (!intact)
        {
            Assert.AreEqual(0, frames);
            Assert.IsEmpty(agent.Prompts);
            return client.RoutedRows.ToArray();
        }
        await LinkHarness.Until(() => client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete") == 2,
            "root and child replay complete").WaitAsync(ct);
        Assert.IsEmpty(agent.Prompts);
        return client.RoutedRows.ToArray();
    }
}
