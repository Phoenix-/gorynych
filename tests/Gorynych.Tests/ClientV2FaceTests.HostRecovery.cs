using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    public static IEnumerable<object[]> HostRecoveryCases()
    {
        foreach (var adapter in new[] { "codex-acp", "claude-acp" })
        foreach (var versioned in new[] { false, true })
        foreach (var mode in new[] { "empty", "prefix", "changed", "new-user-id", "synthetic", "late-error", "duplicate", "reordered", "thought", "dropped", "limit", "bytes",
            "legacy", "busy", "background", "concurrent", "raced", "sqlite", "ignored",
            "renewed", "extended", "continue", "twice", "ahead", "edit-before-stop", "rollback-before-stop", "background-late", "v1-first", "v2-first", "link-refused" })
            yield return [adapter, versioned, mode];
        yield return ["codex-acp", false, "shadow"];
        yield return ["claude-acp", false, "shadow"];
    }

    [TestMethod]
    [DynamicData(nameof(HostRecoveryCases))]
    public Task HostJournalRecoveryBoundary(string adapter, bool versioned, string mode) =>
        RunHostJournalLoss(versioned, false, false, mode == "ahead" ? "ahead" : "rollback", "evicted",
            verify: true, new HostRecoveryCase(mode), adapter);

    sealed class HostRecoveryCase(string mode)
    {
        public string Mode => mode;
        volatile bool partialReplay;
        readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task HistoryAsync(Func<string, Task> emit, Func<int, Task> user, Func<int, Task> reply, CancellationToken ct)
        {
            if (mode == "empty") return;
            // The retained 16 rows are identical in the limit and dropped cases.
            // Only the overflow signal distinguishes an unseen first pair.
            if (mode == "dropped") { await user(99); await reply(99); }
            await user(mode == "reordered" ? 2 : 1);
            await reply(1);
            if (mode == "prefix" || partialReplay) return;
            if (mode is "concurrent" or "raced" or "background-late")
            {
                entered.TrySetResult();
                await finish.Task.WaitAsync(ct);
            }
            if (mode == "synthetic") await reply(9);
            await user(mode is "duplicate" or "reordered" ? 1 : mode == "new-user-id" ? 9 : 2);
            if (mode == "changed")
                await emit("""{"sessionUpdate":"agent_message_chunk","messageId":"answer-2","content":{"type":"text","text":"Reply"}}""");
            else if (mode == "renewed")
            {
                await emit("""{"sessionUpdate":"agent_message_chunk","messageId":"renewed","content":{"type":"text","text":"re"}}""");
                await emit("""{"sessionUpdate":"agent_message_chunk","messageId":"renewed","content":{"type":"text","text":"ply"}}""");
            }
            else await reply(2);
            if (mode == "extended") { await user(3); await reply(3); }
            if (mode == "thought")
                await emit("""{"sessionUpdate":"agent_thought_chunk","messageId":"thought","content":{"type":"text","text":"other"}}""");
            if (mode is "dropped" or "limit")
                for (int i = 3; i <= 8; i++) { await user(i); await reply(i); }
            if (mode == "bytes")
            {
                await user(3);
                await emit($$$"""{"sessionUpdate":"agent_message_chunk","messageId":"big","content":{"type":"text","text":"{{{new string('x', 32 * 1024)}}}"}}""");
            }
        }

        public async Task ExerciseAsync(Conductor service, Func<Conductor> start, InProcessHosts hosts, string agent,
            string path, string oldMark, string expected, Func<int> resumes, CancellationToken ct)
        {
            var feed = service.Feed(Session);
            var prior = service.Store.Get(Session)!.JournalCheckpoint;
            var original = File.ReadAllBytes(path);
            Assert.IsTrue(SessionJournal.TryParsePosition(oldMark, out var old));
            if (mode is "empty" or "prefix" or "changed" or "new-user-id" or "synthetic" or "duplicate" or
                "reordered" or "thought" or "dropped" or "bytes" or "legacy")
            {
                await using var rejected = await ConnectAsync(service, 2, ct);
                Assert.AreEqual("refused", await ReadHostReplay(rejected, null, ct));
                await using var load = await ConnectAsync(service, 1, ct, agent: agent);
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => load.Rpc.SendRequestAsync("session/load",
                    new JsonObject { ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }, ct));
                StringAssert.Contains(error.Message, "Cannot verify the cached history");
                Assert.IsFalse(load.Rows.Any(row => row["messageId"] is not null));
                Assert.AreEqual(mode == "legacy" ? 0 : 2, resumes());
                Assert.IsNotNull(feed.PendingJournalRepair);
                Assert.AreEqual(prior, service.Store.Get(Session)!.JournalCheckpoint);
                CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
                return;
            }

            if (mode == "late-error")
            {
                // All messages and even the marker arrived, but the upstream
                // resume itself failed. A new explicit read can still succeed.
                await using var aborted = await ConnectAsync(service, 2, ct);
                Assert.AreEqual("refused", await ReadHostReplay(aborted, null, ct));
                Assert.IsNotNull(feed.PendingJournalRepair);
                Assert.AreEqual(prior, service.Store.Get(Session)!.JournalCheckpoint);
                CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
                await using var recovered = await ConnectAsync(service, 2, ct);
                Assert.AreEqual("full", HostReplayResult(recovered, await ReadHostReplay(recovered, null, ct), expected));
                Assert.AreEqual(2, resumes());
                return;
            }

            if (mode is "busy" or "background")
            {
                await using var deferred = await ConnectAsync(service, 2, ct);
                if (mode == "busy") await feed.TurnGate.WaitAsync(ct);
                else feed.PinBackground();
                try { Assert.AreEqual("refused", await ReadHostReplay(deferred, null, ct)); }
                finally
                {
                    if (mode == "busy") feed.TurnGate.Release();
                    else feed.ReleaseBackground();
                }
                Assert.AreEqual(0, resumes());
            }

            if (mode is "concurrent" or "raced" or "background-late")
            {
                await using var one = await ConnectAsync(service, 2, ct);
                await using var two = await ConnectAsync(service, 2, ct);
                await using var oldReader = await ConnectAsync(service, 1, ct, agent: agent);
                var first = ReadHostReplay(one, null, ct);
                Task<string>? other = null;
                try
                {
                    await entered.Task.WaitAsync(ct);
                    Assert.IsFalse(one.Rows.Any(r => r["messageId"] is not null));
                    Assert.AreEqual("refused", await ReadHostReplay(oldReader, oldMark, ct));
                    if (mode == "concurrent")
                    {
                        other = ReadHostReplay(two, null, ct);
                        await LinkHarness.Until(() => feed.UsersOutsideBackground >= 2, "both readers entered").WaitAsync(ct);
                        Assert.IsFalse(other.IsCompleted);
                        Assert.AreEqual(1, resumes());
                    }
                    else if (mode == "background-late") feed.PinBackground();
                    else
                    {
                        var edit = original.AsSpan().IndexOf("reply"u8);
                        Assert.IsTrue(edit >= 0);
                        original[edit] = (byte)'R';
                        File.WriteAllBytes(path, original);
                    }
                }
                finally { finish.TrySetResult(); }
                if (other is null)
                {
                    try { Assert.AreEqual("refused", await first); }
                    finally { if (mode == "background-late") feed.ReleaseBackground(); }
                    Assert.IsNotNull(feed.PendingJournalRepair);
                    Assert.AreEqual(prior, service.Store.Get(Session)!.JournalCheckpoint);
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
                }
                else
                {
                    Assert.AreEqual("full", HostReplayResult(one, await first, expected));
                    Assert.AreEqual("full", HostReplayResult(two, await other, expected));
                }
                Assert.AreEqual(1, resumes());
                return;
            }

            string? fresh = null;
            long floor = mode == "ahead" ? feed.Journal.LastPosition : old;
            if (mode == "ahead") Assert.IsGreaterThan(old, floor);
            var failedWrite = mode is "sqlite" or "ignored";
            if (failedWrite)
            {
                var db = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "gorynych.db");
                using var connection = StorageDatabase.Open(db);
                var failure = mode == "ignored" ? "IGNORE" : "ABORT,'checkpoint write failed'";
                StorageDatabase.Execute(connection, $"""
                    CREATE TRIGGER reject_repair BEFORE UPDATE ON sessions
                    WHEN NEW.session_id = 'v2-face-session' AND json_extract(NEW.record_json,'$.journalCheckpoint.invalidThrough') > 0
                    BEGIN SELECT RAISE({failure}); END;
                    """);
                await using var one = await ConnectAsync(service, 2, ct);
                Assert.AreEqual("refused", await ReadHostReplay(one, null, ct));
                floor = feed.Journal.LastPosition;
                Assert.IsGreaterThan(old, floor);
                Assert.IsNotNull(feed.PendingJournalRepair);
                Assert.AreEqual(prior, service.Store.Get(Session)!.JournalCheckpoint);
                Assert.AreEqual(0L, StorageDatabase.Scalar(connection,
                    "SELECT json_extract(record_json,'$.journalCheckpoint.invalidThrough') FROM sessions WHERE session_id='v2-face-session'"));
                StorageDatabase.Execute(connection, "DROP TRIGGER reject_repair");
            }
            else
            {
                await using var one = await ConnectAsync(service, 2, ct);
                var opened = await ReadHostReplay(one, null, ct);
                if (mode == "renewed") expected = expected.Replace("answer-2:reply", "renewed:re,agent:renewed:ply");
                if (mode == "extended") expected += ",user:native-3:work,agent:answer-3:reply";
                if (mode == "limit")
                    for (int i = 3; i <= 8; i++) expected += $",user:native-{i}:work,agent:answer-{i}:reply";
                Assert.AreEqual("full", HostReplayResult(one, opened, expected), HostText(one.Rows));
                await using var link = await ConnectAsync(service, 1, ct, agent: agent);
                var response = await link.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = Session }, ct);
                fresh = (string)response!["_meta"]![GorynychProtocol.MetaPosition]!;
                Assert.IsTrue(SessionJournal.TryParsePosition(fresh, out var end) && end > old);
                Assert.AreEqual(floor, service.Store.Get(Session)!.JournalCheckpoint!.InvalidThrough);
            }
            Assert.AreEqual(1, resumes());
            if (mode is "v1-first" or "v2-first" or "link-refused")
            {
                await ReconnectAsync(service, start, hosts, agent, path, original, expected, fresh!, resumes, ct);
                return;
            }
            var changedBeforeStop = mode is "edit-before-stop" or "rollback-before-stop";
            if (mode == "edit-before-stop")
            {
                var time = File.GetLastWriteTimeUtc(path);
                var content = File.ReadAllBytes(path);
                var index = content.AsSpan().IndexOf("reply"u8);
                Assert.IsTrue(index >= 0);
                content[index] = (byte)'R';
                File.WriteAllBytes(path, content);
                File.SetLastWriteTimeUtc(path, time);
            }
            if (mode == "rollback-before-stop") File.WriteAllBytes(path, original);
            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, null, hosts);
            if (mode == "twice") File.WriteAllBytes(path, original);
            await using var next = start();
            await LinkHarness.Until(() => next.Agent(agent).IsLive("still-open"), "second reconnect").WaitAsync(ct);
            var lostAgain = mode == "twice" || changedBeforeStop;
            Assert.AreEqual(failedWrite || lostAgain, next.Feed(Session).PendingJournalRepair is not null);
            await using var stale = await ConnectAsync(next, 1, ct, agent: agent);
            Assert.AreEqual("refused", await ReadHostReplay(stale, oldMark, ct));
            Assert.AreEqual(1, resumes());
            await using var reader = await ConnectAsync(next, 2, ct);
            Assert.AreEqual("full", HostReplayResult(reader, await ReadHostReplay(reader, null, ct), expected), HostText(reader.Rows));

            if (lostAgain) Assert.IsTrue(SessionJournal.TryParsePosition(fresh, out floor));
            Assert.AreEqual(floor, next.Store.Get(Session)!.JournalCheckpoint!.InvalidThrough);
            Assert.IsGreaterThan(floor, next.Feed(Session).Journal.LastPosition);
            if (mode == "ahead")
            {
                await using var oldFile = await ConnectAsync(next, 1, ct, agent: agent);
                Assert.AreEqual("refused", await ReadHostReplay(oldFile, SessionJournal.FormatPosition(floor), ct));
            }
            Assert.AreEqual(failedWrite || lostAgain ? 2 : 1, resumes());
            if (fresh is not null)
            {
                await using var tail = await ConnectAsync(next, 1, ct, agent: agent);
                if (mode == "continue")
                {
                    // This is the first explicit client input after both cold reads.
                    var ends = HostTests.EndMarks(next, Session);
                    var answer = await reader.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
                    Assert.AreEqual("native-3", (string?)answer?["messageId"]);
                    await LinkHarness.Until(() => HostTests.EndMarks(next, Session) == ends + 1, "new end").WaitAsync(ct);
                    var after = await ReadHostReplay(tail, fresh, ct);
                    Assert.AreEqual("full", HostLinkResult(tail, after, fresh, "user:native-3:work,agent:answer-3:reply"));
                    Assert.AreNotEqual(fresh, after);
                }
                else
                {
                    Assert.AreEqual(lostAgain ? "refused" : fresh, await ReadHostReplay(tail, fresh, ct));
                    Assert.AreEqual("", HostText(tail.Rows));
                }
            }
        }

        // Observe what actually reaches a consumer of the resumable link. A
        // service-side error on a private reconnect has no pending client RPC.
        async Task ReconnectAsync(Conductor service, Func<Conductor> start, InProcessHosts hosts,
            string agent, string path, byte[] original, string expected, string mark, Func<int> resumes, CancellationToken ct)
        {
            await using var old = new LinkHarness(service, agent: agent);
            await using var modern = new LinkHarness(service, agent: agent);
            await old.InitializeAsync().WaitAsync(ct);
            var initialized = await modern.Zed.SendRequestAsync("initialize", JsonNode.Parse(
                """{"protocolVersion":2,"info":{"name":"recovery","version":"1"}}"""), ct);
            Assert.AreEqual(2, (int?)initialized?["protocolVersion"]);
            Task<JsonNode?> Reload() => old.Zed.SendRequestAsync("session/load", new JsonObject
            {
                ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
            }, ct);
            await Reload();
            await modern.Zed.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            foreach (var link in new[] { old, modern })
            {
                lock (link.Updates)
                {
                    Assert.AreEqual(expected, HostText(link.Updates));
                    link.Updates.Clear();
                }
                link.ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            await HostTests.RestartAsync(service);
            await HostTests.GoneAsync(service, old, hosts);
            modern.Break();
            File.WriteAllBytes(path, original);
            await using var next = start();
            await LinkHarness.Until(() => next.Agent(agent).IsLive("still-open"), "reconnect host").WaitAsync(ct);
            Assert.IsNotNull(next.Feed(Session).PendingJournalRepair);
            partialReplay = mode == "link-refused";
            foreach (var link in mode == "v2-first" ? new[] { modern, old } : new[] { old, modern })
            {
                link.Service = next;
                link.ConnectGate!.TrySetResult();
                await LinkHarness.Until(() => link.Log().Contains("connected again"), "link reconnect").WaitAsync(ct);
                if (link == old)
                {
                    StringAssert.Contains(old.Log(), "earlier journal");
                    StringAssert.Contains(old.Sent(), AfterHostMark(mark).ToJsonString());
                    lock (old.Updates) Assert.AreEqual("", HostText(old.Updates));
                    if (mode != "v2-first") Assert.AreEqual(1, resumes());
                }
                else if (partialReplay)
                {
                    StringAssert.Contains(modern.Log(), "Cannot verify the cached history");
                    lock (modern.Updates) Assert.AreEqual("", HostText(modern.Updates));
                }
                else
                {
                    await LinkHarness.Until(() =>
                    {
                        lock (modern.Updates) return HostText(modern.Updates) == expected;
                    }, "reconnected v2 replay reached client").WaitAsync(ct);
                }
            }
            Assert.AreEqual(2, resumes());
            Assert.AreEqual(partialReplay ? 0 : 1, next.Feed(Session).Clients().Length);
            CollectionAssert.DoesNotContain(modern.Kinds(), "replay_complete");
            if (!partialReplay)
            {
                await Reload();
                lock (old.Updates) Assert.AreEqual(expected, HostText(old.Updates));
                Assert.AreEqual(2, next.Feed(Session).Clients().Length);
                Assert.AreEqual(2, resumes());
            }
        }
    }
}
