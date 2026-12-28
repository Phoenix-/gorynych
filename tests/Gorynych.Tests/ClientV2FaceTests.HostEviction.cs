using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false, "intact")]
    [DataRow(true, "intact")]
    [DataRow(false, "missing")]
    [DataRow(true, "missing")]
    [DataRow(false, "absent")]
    [DataRow(true, "absent")]
    [DataRow(false, "prefix")]
    [DataRow(true, "prefix")]
    [DataRow(false, "suffix")]
    [DataRow(true, "suffix")]
    [DataRow(false, "edit")]
    [DataRow(true, "edit")]
    [DataRow(false, "retained")]
    [DataRow(true, "retained")]
    [DataRow(false, "shadow")]
    [DataRow(false, "shadow-edit")]
    [DataRow(false, "lost-marker")]
    [DataRow(true, "lost-marker")]
    public async Task UnloadedHostHistoryUsesTheSavedCursorAfterFullBufferEviction(bool versioned, string file)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string other = "still-open";
        var created = 0;
        var closeLeaked = false;
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new")
                return new JsonObject { ["sessionId"] = ++created == 1 ? Session : other };
            if (req.Method == "session/close")
            {
                closeLeaked |= req.Params?["_meta"] is not null;
                return new JsonObject();
            }
            Task Emit(string row) => transport.Rpc.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = (string)req.Params!["sessionId"]!, ["update"] = JsonNode.Parse(row),
            });
            const string user = """{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""";
            const string answer = """{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"reply"}}""";
            if (req.Method == "session/resume")
            {
                await Emit(user);
                await Emit(answer);
                await Emit("""{"sessionUpdate":"replay_complete"}""");
                return new JsonObject();
            }
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            await Emit(user);
            await Emit("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
            await Emit(answer);
            await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""");
            return new JsonObject { ["messageId"] = "native-user" };
        });
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter) { WriteV2JournalRecords = versioned, BufferBytes = 1 };
        var dir = TestDirs.New();
        Conductor Start(bool loseHistory = false)
        {
            var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "evicted", AcpV2 = true, WriteV2JournalRecords = versioned,
                Hosts = hosts, HostToken = InProcessHosts.Token, JournalShadow = file.StartsWith("shadow", StringComparison.Ordinal),
                UnloadAfter = TimeSpan.Zero, CleanupQuietPeriod = TimeSpan.Zero,
            }, [adapter]);
            if (loseHistory)
            {
                // Negative control. The returning conductor has neither a receipt for
                // the stream position nor the journal for the unloaded session.
                service.Store.Update(Session, agent.Name, r => { r.HostSeen = null; r.OtherHostSeen = null; });
                service.Feed(Session).Journal.Replace([], DateTimeOffset.UtcNow, null, trimmed: false);
            }
            hosts.Service = service;
            return service;
        }

        var first = Start();
        var gone = false;
        try
        {
            await using var active = await ConnectAsync(first, 2, ct);
            await using (var closed = await ConnectAsync(first, 2, ct))
            {
                foreach (var client in new[] { closed, active })
                    await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
                await closed.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
                await LinkHarness.Until(() => HostTests.EndMarks(first, Session) == 1, "recorded end").WaitAsync(ct);
                await LinkHarness.Until(() => closed.Rows.Any(row => (string?)row["stopReason"] == "end_turn"), "idle").WaitAsync(ct);
                AssertReceiptTranscript(closed.Rows);
                if (file is "retained" or "lost-marker") first.Feed(Session).Journal.MarkTrimmed();
            }

            var host = first.Agent(agent.Name);
            await LinkHarness.Until(() => !host.IsLive(Session), "session unloaded").WaitAsync(ct);
            // The one remaining buffered frame now belongs to another session.
            await active.Rpc.SendRequestAsync("session/prompt", Prompt("work", other), ct);
            await LinkHarness.Until(() => HostTests.EndMarks(first, other) == 1, "other end").WaitAsync(ct);
            var id = host.RouteOf(other)!.HostId!;
            var report = hosts[agent.Name].Host.Report();
            Assert.IsFalse(report["sessions"]!.AsArray().Any(s => (string?)s == Session));
            Assert.IsFalse(report["buffered"]!.AsArray().Any(s => (string?)s == Session));
            var checks = report["_meta"]!["gorynych/host"]!["unloaded"]!.AsObject();
            var through = (long)checks[Session]!["through"]!;
            Assert.IsGreaterThan(0L, through);
            Assert.AreEqual(first.Feed(Session).HostCursor(id), through);
            Assert.AreEqual(64, ((string)checks[Session]!["sha256"]!).Length);
            Assert.IsFalse(checks.ContainsKey(other));
            var cursor = first.Feed(Session).Journal.LastHostSeq(id);
            Assert.IsGreaterThan(0L, cursor);
            Assert.AreEqual(file is "retained" or "lost-marker", first.Feed(Session).Journal.Trimmed);
            Assert.IsFalse(first.Feed(Session).Journal.ReplayGap);
            await HostTests.RestartAsync(first);
            await HostTests.GoneAsync(first, null, hosts);
            gone = true;
            Assert.IsFalse(closeLeaked);
            var path = Path.Combine(dir, "journal", SessionJournal.FileNameFor(Session));
            var original = File.ReadAllBytes(path);
            Assert.IsGreaterThan(1, original.Count(b => b == '\n'));
            switch (file)
            {
                case "absent": File.Delete(path); break;
                case "prefix": File.WriteAllBytes(path, original[..(Array.IndexOf(original, (byte)'\n') + 1)]); break;
                case "suffix": File.WriteAllBytes(path, original[(Array.IndexOf(original, (byte)'\n') + 1)..]); break;
                case "lost-marker": File.Delete(path + ".trimmed"); break;
                case "shadow-edit":
                case "edit":
                    var timestamp = File.GetLastWriteTimeUtc(path);
                    var index = original.AsSpan().IndexOf("reply"u8);
                    Assert.IsGreaterThanOrEqualTo(0, index);
                    original[index] = (byte)'R';
                    File.WriteAllBytes(path, original);
                    File.SetLastWriteTimeUtc(path, timestamp);
                    break;
            }
            await using var second = Start(file == "missing");
            await LinkHarness.Until(() => second.Agent(agent.Name).IsLive(other), "reconnected").WaitAsync(ct);
            var journal = second.Feed(Session).Journal;
            var damaged = file is not ("intact" or "retained" or "shadow");
            Assert.AreEqual(damaged, journal.ReplayGap, "Only an unchanged journal can cover an unloaded session.");
            Assert.AreEqual(damaged || file == "retained", journal.Trimmed);
            Assert.AreEqual(2, agent.Methods.Count(m => m == "session/prompt"));
            if (damaged) return;
            Assert.AreEqual(cursor, journal.LastHostSeq(id));
            Assert.IsFalse(second.Agent(agent.Name).IsLive(Session));
            Assert.IsNull(second.HostCursors(id, [])[Session]);
            Assert.AreEqual(through, (long)second.HostCursors(id, [], unloaded: checks)[Session]!);
            Assert.IsNull(second.HostCursors("different-host", [], unloaded: checks)[Session]);
            checks[Session]!["through"] = through + 1;
            Assert.IsNull(second.HostCursors(id, [], unloaded: checks)[Session]);
            checks[Session]!["through"] = through;
            checks[Session]!["sha256"] = new string('0', 64);
            Assert.IsNull(second.HostCursors(id, [], unloaded: checks)[Session]);
            await using var reader = await ConnectAsync(second, 2, ct);
            await reader.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            AssertReceiptTranscript(reader.Rows);
            // Progressive replay can finish before the adapter opens the session.
            await LinkHarness.Until(() => second.Agent(agent.Name).IsLive(Session), "session reopened").WaitAsync(ct);
            var reopened = hosts[agent.Name].Host.Report();
            Assert.IsNull(reopened["_meta"]!["gorynych/host"]!["unloaded"]![Session]);
            Assert.AreEqual(2, agent.Methods.Count(m => m == "session/prompt"));
        }
        finally
        {
            if (!gone) await first.DisposeAsync();
        }
    }
}
