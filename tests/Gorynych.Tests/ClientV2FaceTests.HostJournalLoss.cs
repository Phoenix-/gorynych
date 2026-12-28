using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One surviving host, a new conductor and the original SQLite database. Only the
    // target session's primary JSONL is disturbed. The control client obtains real
    // resumable-link marks, separately from the public v2 readers starting at zero.
    public static IEnumerable<object[]> HostJournalLossData()
    {
        foreach (var versioned in new[] { false, true })
        foreach (var loaded in new[] { false, true })
        foreach (var oldFirst in new[] { false, true })
        {
            foreach (var file in new[] { "intact", "commands", "rollback", "missing", "suffix", "edited" })
                yield return [versioned, loaded, oldFirst, file, "evicted"];
            foreach (var file in new[] { "rollback", "missing" })
            {
                yield return [versioned, loaded, oldFirst, file, "buffered"];
                if (!loaded) yield return [versioned, loaded, oldFirst, file, "unavailable"];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(HostJournalLossData))]
    public Task HostJournalLossWithSavedPosition(bool versioned, bool loaded, bool oldFirst, string file, string route) =>
        RunHostJournalLoss(versioned, loaded, oldFirst, file, route, verify: false);

    public static IEnumerable<object[]> VerifiedHostJournalCases()
    {
        foreach (var adapter in new[] { "codex-acp", "claude-acp" })
        foreach (var row in HostJournalLossData())
            yield return [adapter, .. row];
    }

    [TestMethod]
    [DynamicData(nameof(VerifiedHostJournalCases))]
    public Task HostJournalVerifiedRecovery(string adapter, bool versioned, bool loaded, bool oldFirst, string file, string route) =>
        RunHostJournalLoss(versioned, loaded, oldFirst, file, route, verify: true, upstream: adapter);

    static async Task RunHostJournalLoss(bool versioned, bool loaded, bool oldFirst, string file, string route, bool verify,
        HostRecoveryCase? check = null, string upstream = "codex-acp", NativeHistoryCase? native = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string other = "still-open";
        int created = 0, prompts = 0, resumes = 0;
        var count = file == "commands" ? 1 : 2;
        const string firstTurn = "user:native-1:work,agent:answer-1:reply";
        const string secondTurn = "user:native-2:work,agent:answer-2:reply";
        var expected = count == 1 ? firstTurn : firstTurn + "," + secondTurn;
        var agent = new ScriptedAdapter(upstream, async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new")
                return new JsonObject { ["sessionId"] = ++created == 1 ? Session : other };
            if (req.Method == "session/close") return new JsonObject();
            var id = (string)req.Params!["sessionId"]!;
            Task Emit(string row) => transport.Rpc.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = id, ["update"] = JsonNode.Parse(row),
            });
            Task User(int n) => Emit($$$"""{"sessionUpdate":"user_message","messageId":"native-{{{n}}}","content":[{"type":"text","text":"work"}]}""");
            Task Reply(int n) => Emit($$$"""{"sessionUpdate":"agent_message_chunk","messageId":"answer-{{{n}}}","content":{"type":"text","text":"reply"}}""");
            if (req.Method == "session/resume")
            {
                if (id == Session)
                {
                    Interlocked.Increment(ref resumes);
                    if (route == "unavailable") throw new JsonRpcException(-32001, "Unavailable source");
                    Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                    if (native is not null) return await native.RespondAsync(req.Params!, Emit);
                    if (check is not null) await check.HistoryAsync(Emit, User, Reply, ct);
                    else
                        for (int i = 1; i <= count; i++)
                        {
                            await User(i);
                            await Reply(i);
                        }
                }
                await Emit("""{"sessionUpdate":"replay_complete"}""");
                if (id == Session && check?.Mode == "late-error" && resumes == 1)
                    throw new JsonRpcException(-32001, "Unavailable source");
                return new JsonObject();
            }
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            var n = id == Session ? Interlocked.Increment(ref prompts) : 3;
            await User(n);
            await Emit("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
            await Reply(n);
            await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
            return new JsonObject { ["messageId"] = $"native-{n}" };
        });
        var adapter = new V2Upstream(agent, ingress: native?.Ingress);
        var hosts = new InProcessHosts(_ => adapter)
        {
            Ingress = native?.Ingress, WriteV2JournalRecords = versioned, BufferBytes = route == "buffered" ? 1 << 20 : 1,
        };
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "journal", SessionJournal.FileNameFor(Session));
        Conductor Start(bool restart = false)
        {
            var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "host-loss", AcpV2 = true, WriteV2JournalRecords = versioned,
                Hosts = hosts, HostToken = InProcessHosts.Token,
                NativeHistoryRootForTests = restart && native is not null ? Session : null,
                FollowNativeHistoryForTests = restart && native?.Follow == true,
                VerifyHostJournalForTests = verify && (restart || check?.Mode != "legacy" && native?.HasCheckpoint != false),
                JournalShadow = check?.Mode == "shadow", JournalMaxEntries = check?.Mode is "dropped" or "limit" ? 16 : 5000,
                JournalMaxBytes = check?.Mode == "bytes" ? 16 * 1024 : SessionJournal.DefaultMaxJournalBytes,
                UnloadAfter = !loaded && !restart ? TimeSpan.Zero : TimeSpan.FromHours(1), CleanupQuietPeriod = TimeSpan.Zero,
            }, [adapter]);
            hosts.Service = service;
            return service;
        }

        var first = Start();
        var gone = false;
        try
        {
            await using var active = await ConnectAsync(first, 2, ct);
            byte[] prefix = [];
            var marks = new List<string>();
            await using (var closed = await ConnectAsync(first, 2, ct))
            {
                foreach (var client in new[] { closed, active })
                    await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
                for (int i = 1; i <= count; i++)
                {
                    var accepted = await closed.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
                    Assert.AreEqual($"native-{i}", (string?)accepted?["messageId"]);
                    await LinkHarness.Until(() => HostTests.EndMarks(first, Session) == i, "recorded end").WaitAsync(ct);
                    await LinkHarness.Until(() => closed.Rows.Count(row => (string?)row["stopReason"] == "end_turn") == i, "idle").WaitAsync(ct);
                    // OnTurnEndedAsync publishes the end before advancing the receipt.
                    var id = first.Agent(agent.Name).RouteOf(Session)!.HostId!;
                    var target = first.Feed(Session);
                    var end = target.Journal.LastHostSeq(id);
                    Assert.IsGreaterThan(0L, end);
                    await LinkHarness.Until(() => target.HostCursor(id) == end, "end receipt taken").WaitAsync(ct);
                    await using var old = await ConnectAsync(first, 1, ct, agent: agent.Name);
                    var reply = await old.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
                    string mark = (string)reply!["_meta"]![GorynychProtocol.MetaPosition]!;
                    Assert.AreEqual(SessionJournal.FormatPosition(first.Feed(Session).Journal.LastPosition), mark);
                    marks.Add(mark);
                    if (i == 1) prefix = File.ReadAllBytes(path);
                }
                Assert.AreEqual(expected, HostText(closed.Rows));
                if (file == "commands")
                {
                    // Five taken but unjournaled frames put HostSeen just as far
                    // ahead as rolling back an entire second turn in this script.
                    var id = first.Agent(agent.Name).RouteOf(Session)!.HostId!;
                    var seq = first.Feed(Session).HostCursor(id);
                    for (int j = 0; j < 5; j++)
                        await agent.Current!.Rpc.SendNotificationAsync("session/update", new JsonObject
                        {
                            ["sessionId"] = Session,
                            ["update"] = JsonNode.Parse("""{"sessionUpdate":"available_commands_update","availableCommands":[]}""")
                        });
                    await LinkHarness.Until(() => first.Feed(Session).HostCursor(id) >= seq + 5, "commands taken").WaitAsync(ct);
                    Assert.AreEqual(seq, first.Feed(Session).Journal.LastHostSeq(id));
                }
            }

            var host = first.Agent(agent.Name);
            if (!loaded) await LinkHarness.Until(() => !host.IsLive(Session), "session unloaded").WaitAsync(ct);
            // With a one-byte limit even the last buffered frame now belongs to another session.
            await active.Rpc.SendRequestAsync("session/prompt", Prompt("work", other), ct);
            await LinkHarness.Until(() => HostTests.EndMarks(first, other) == 1, "other end").WaitAsync(ct);
            var hostId = host.RouteOf(other)!.HostId!;
            var report = hosts[agent.Name].Host.Report();
            Assert.AreEqual(loaded, report["sessions"]!.AsArray().Any(s => (string?)s == Session));
            var reported = report["buffered"]!.AsArray().Any(s => (string?)s == Session);
            if (route == "buffered") Assert.IsTrue(reported);
            var cursor = first.Feed(Session).Journal.LastHostSeq(hostId);
            Assert.IsGreaterThan(0L, cursor);
            Assert.IsFalse(first.Feed(Session).Journal.Trimmed);
            await HostTests.RestartAsync(first);
            await HostTests.GoneAsync(first, null, hosts);
            gone = true;
            Assert.IsTrue(File.Exists(Path.Combine(dir, "gorynych.db")));
            Assert.AreEqual(0, resumes);

            // Three independent checks taken at a quiescent boundary. None of
            // these values are supplied to the returning conductor.
            Assert.IsTrue(SessionJournal.TryParsePosition(marks[^1], out var original));
            var saved = File.ReadAllBytes(path);
            Assert.IsTrue(saved.AsSpan().StartsWith(prefix));
            foreach (var line in File.ReadLines(path))
                Assert.AreEqual(versioned, JsonNode.Parse(line)!.AsObject().ContainsKey(JournalUpdateFormat.Marker));
            var digest = SHA256.HashData(saved);
            switch (file)
            {
                case "rollback": File.WriteAllBytes(path, prefix); break;
                case "missing": File.Move(path, path + ".original"); break;
                case "suffix": File.WriteAllBytes(path, saved[prefix.Length..]); break;
                case "ahead":
                    new SessionJournal(path, 5000, versioned).Append(new JsonObject
                        { ["sessionUpdate"] = "session_info_update", ["title"] = "later" });
                    break;
                case "edited":
                    var edit = saved.AsSpan().IndexOf("reply"u8);
                    Assert.IsTrue(edit >= 0);
                    var copy = saved.ToArray();
                    copy[edit] = (byte)'R';
                    File.WriteAllBytes(path, copy);
                    break;
            }
            var restored = File.Exists(path) ? File.ReadAllBytes(path) : [];
            var changed = !digest.AsSpan().SequenceEqual(SHA256.HashData(restored));
            Assert.AreEqual(file is not ("intact" or "commands"), changed);
            Assert.AreEqual(file is "missing" or "rollback" or "suffix", restored.Length < saved.Length);

            if (native is not null)
            {
                await native.ExerciseAsync(() => Start(restart: true), path, agent, hostId, cursor, marks, oldFirst, ct);
                Assert.AreEqual(1, hosts.Launches);
                Assert.AreEqual(count, prompts);
                Assert.AreEqual(native.ExpectedResumes, resumes);
                lock (agent.Methods)
                {
                    Assert.AreEqual(count + 1, agent.Methods.Count(m => m == "session/prompt"));
                    Assert.IsFalse(agent.Methods.Any(m => m.Contains("steer", StringComparison.Ordinal)));
                }
                return;
            }

            await using var second = Start(restart: true);
            await LinkHarness.Until(() => second.Agent(agent.Name).IsLive(other), "reconnected").WaitAsync(ct);
            var feed = second.Feed(Session);
            var journal = feed.Journal;
            Assert.IsTrue(SessionJournal.TryParseHostSeq(second.Store.Get(Session)!.HostSeen, out var savedHost, out var seen));
            Assert.AreEqual(hostId, savedHost);
            Assert.AreEqual(verify && check?.Mode != "legacy", second.Store.Get(Session)!.JournalCheckpoint is not null);
            Assert.AreEqual(verify && changed, feed.PendingJournalRepair is not null);
            Assert.AreEqual(file == "commands" ? cursor + 5 : cursor, seen);
            var pos = journal.LastPosition;
            var disk = journal.LastHostSeq(hostId);
            Assert.AreEqual(file is "missing" or "rollback", pos < original);
            Assert.AreEqual(file is "missing" or "rollback", disk < cursor);
            Assert.AreEqual(seen, feed.HostCursor(hostId));
            if (verify && changed && !loaded && !reported)
            {
                // A receipt alone cannot retire a lost range. The host retained
                // the digest from the unload, independently of the SQLite row.
                var checks = report["_meta"]!["gorynych/host"]!["unloaded"]!.AsObject();
                Assert.AreEqual(seen, (long)checks[Session]!["through"]!);
                var proof = second.HostCursors(hostId, [], unloaded: checks)[Session];
                if (check?.Mode == "legacy")
                {
                    Assert.IsNull(proof);
                    Assert.IsTrue(journal.ReplayGap);
                }
                else
                {
                    Assert.AreEqual(seen, (long?)proof);
                    Assert.IsFalse(journal.Trimmed);
                    Assert.AreEqual(feed.PendingJournalRepair!.Prior.FileDigest, (string?)checks[Session]!["sha256"]);
                    Assert.IsNull(second.HostCursors("other-host", [], unloaded: checks)[Session]);
                    checks[Session]!["through"] = seen + 1;
                    Assert.IsNull(second.HostCursors(hostId, [], unloaded: checks)[Session]);
                    checks[Session]!["through"] = seen;
                    checks[Session]!["sha256"] = new string('0', 64);
                    Assert.IsNull(second.HostCursors(hostId, [], unloaded: checks)[Session]);
                    Assert.IsNotNull(feed.PendingJournalRepair);
                }
            }
            if (check is not null)
            {
                await check.ExerciseAsync(second, () => Start(restart: true), hosts, agent.Name,
                    path, marks[^1], expected, () => Volatile.Read(ref resumes), ct);
                Assert.AreEqual(1, hosts.Launches);
                var explicitInputs = count + (check.Mode == "continue" ? 1 : 0);
                Assert.AreEqual(explicitInputs, prompts);
                lock (agent.Methods)
                {
                    Assert.AreEqual(explicitInputs + 1, agent.Methods.Count(m => m == "session/prompt"));
                    Assert.IsFalse(agent.Methods.Any(m => m.Contains("steer", StringComparison.Ordinal)));
                }
                return;
            }
            var gap = journal.ReplayGap;
            await using var one = await ConnectAsync(second, 2, ct);
            await using var two = await ConnectAsync(second, 2, ct);
            await using var recent = await ConnectAsync(second, 1, ct, agent: agent.Name);
            await using var early = await ConnectAsync(second, 1, ct, agent: agent.Name);

            var latest = oldFirst ? await ReadHostReplay(recent, marks[^1], ct) : null;
            var a = await ReadHostReplay(one, null, ct);
            var b = await ReadHostReplay(two, null, ct);
            latest ??= await ReadHostReplay(recent, marks[^1], ct);
            var prior = await ReadHostReplay(early, marks[0], ct);

            // Only v1 supports gorynych/after. The rejected requests also
            // fence the output of the progressive open on both v2 links.
            foreach (var reader in new[] { one, two })
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reader.Rpc.SendRequestAsync("session/resume",
                    new JsonObject { ["sessionId"] = Session, ["replayFrom"] = AfterHostMark(marks[^1]) }, ct));
                Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
            }
            Assert.AreEqual(1, hosts.Launches);
            Assert.AreEqual(count, prompts);
            if (verify && changed) Assert.AreEqual(route == "unavailable" ? 2 : 1, resumes);
            else if (loaded) Assert.AreEqual(0, resumes);
            else Assert.IsGreaterThan(0, resumes);
            lock (agent.Methods)
            {
                Assert.AreEqual(count + 1, agent.Methods.Count(m => m == "session/prompt"));
                Assert.IsFalse(agent.Methods.Any(m => m.Contains("steer", StringComparison.Ordinal)));
            }
            var firstRead = HostReplayResult(one, a, expected);
            var secondRead = HostReplayResult(two, b, expected);
            var latestRead = HostLinkResult(recent, latest, marks[^1], "");
            var priorRead = HostLinkResult(early, prior, marks[0], count == 1 ? "" : secondTurn);
            var result = $"{firstRead}/{secondRead} {latestRead}/{priorRead}";
            Console.WriteLine($"HOST file={file} route={route} v2Journal={versioned} loaded={loaded} oldFirst={oldFirst} " +
                $"reported={reported} disk={disk} seen={seen} position={pos}/{original} gap={gap} opens={resumes} " +
                $"read={result} marks={marks[0]}:{marks[^1]} returned={prior}:{latest} adapter={upstream}");
            var later = one.Rows.SkipWhile(r => (string?)r["sessionUpdate"] != "replay_complete").Skip(1)
                .Select(r => (string?)r["sessionUpdate"]);
            Console.WriteLine($"After marker {string.Join(",", later)}. First {HostText(one.Rows)}. " +
                $"Second {HostText(two.Rows)}. After first {HostText(early.Rows)}.");
            // The ordinary run verifies the controls and the independent detectors.
            // Strict mode also checks the service with a damaged primary. A replay
            // marker before the missing text arrives cannot vouch for that text.
            if (!changed)
                Assert.AreEqual("full/full full/full", result);
            else if (verify)
            {
                Assert.AreEqual(route == "unavailable" ? "refused/refused refused/refused" : "full/full refused/refused", result);
                if (route != "unavailable")
                {
                    Assert.IsTrue(journal.LastPosition > original);
                    Assert.IsNull(feed.PendingJournalRepair);
                }
            }
            else if (Environment.GetEnvironmentVariable("GORYNYCH_REQUIRE_HOST_HISTORY") == "1")
                foreach (var outcome in new[] { firstRead, secondRead, latestRead, priorRead })
                    Assert.IsTrue(outcome is "full" or "refused", result);
        }
        finally
        {
            if (!gone) await first.DisposeAsync();
        }
    }

    static JsonObject AfterHostMark(string mark) => new() { ["type"] = GorynychProtocol.ReplayAfterMark, ["mark"] = mark };

    static async Task<string> ReadHostReplay(V2Wire wire, string? mark, CancellationToken ct)
    {
        var request = new JsonObject { ["sessionId"] = Session };
        if (mark == null) request["replayFrom"] = new JsonObject { ["type"] = "start" };
        else request["_meta"] = new JsonObject { [GorynychProtocol.MetaReplayFrom] = AfterHostMark(mark) };
        try
        {
            var result = await wire.Rpc.SendRequestAsync("session/resume", request, ct);
            return mark == null ? "start" : (string)result!["_meta"]![GorynychProtocol.MetaPosition]!;
        }
        catch (JsonRpcException e) when (
            e.Code == JsonRpcException.InvalidParams && mark != null && e.Message.Contains("earlier journal", StringComparison.Ordinal) ||
            e.Code == JsonRpcException.InternalError && e.Message.Contains("missing an update", StringComparison.Ordinal) ||
            e.Code == JsonRpcException.InternalError && e.Message.Contains("Cannot verify the cached history", StringComparison.Ordinal) ||
            e.Code == -32001 && e.Message.Contains("Unavailable source", StringComparison.Ordinal))
        {
            Assert.IsFalse(wire.Rows.Any(r => r["messageId"] != null || (string?)r["sessionUpdate"] == "replay_complete"));
            return "refused";
        }
    }

    static string HostText(IEnumerable<JsonObject> rows) => string.Join(",", rows
        .Where(r => r["content"] is JsonObject block && block["text"] != null)
        .Select(r => $"{((string)r["sessionUpdate"]!).Split('_')[0]}:{r["messageId"]}:{r["content"]!["text"]}"));

    static string HostReplayResult(V2Wire wire, string status, string expected)
    {
        if (status == "refused") return status;
        var rows = wire.Rows.ToArray();
        Assert.HasCount(1, rows.Where(r => (string?)r["sessionUpdate"] == "replay_complete"));
        var atMarker = HostText(rows.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete"));
        if (HostText(rows) != expected) return "incomplete";
        return atMarker == expected ? "full" : "late";
    }

    static string HostLinkResult(V2Wire wire, string result, string requested, string expected)
    {
        if (result == "refused") return result;
        Assert.IsTrue(SessionJournal.TryParsePosition(result, out var returned));
        Assert.IsTrue(SessionJournal.TryParsePosition(requested, out var after));
        if (returned < after) return "backwards";
        return HostText(wire.Rows) == expected ? "full" : "incomplete";
    }
}
