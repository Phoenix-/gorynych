using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task UnloadedHostHistoryUsesTheSavedCursorAfterFullBufferEviction(bool versioned, bool missing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string other = "still-open";
        var created = 0;
        var agent = new ScriptedAdapter("codex-acp", async (transport, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/new")
                return new JsonObject { ["sessionId"] = ++created == 1 ? Session : other };
            if (req.Method == "session/close") return new JsonObject();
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
                Hosts = hosts, HostToken = InProcessHosts.Token,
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
            }

            var host = first.Agent(agent.Name);
            await LinkHarness.Until(() => !host.IsLive(Session), "session unloaded").WaitAsync(ct);
            // The one remaining buffered frame now belongs to another session.
            await active.Rpc.SendRequestAsync("session/prompt", Prompt("work", other), ct);
            await LinkHarness.Until(() => HostTests.EndMarks(first, other) == 1, "other end").WaitAsync(ct);
            var id = host.RouteOf(other)!.HostId!;
            var report = hosts[agent.Name].Host.Report();
            Assert.IsFalse(report["sessions"]!.AsArray().Any(s => (string?)s == Session));
            var cursor = first.Feed(Session).Journal.LastHostSeq(id);
            Assert.IsGreaterThan(0L, cursor);
            Assert.IsFalse(first.Feed(Session).Journal.Trimmed);
            await HostTests.RestartAsync(first);
            await HostTests.GoneAsync(first, null, hosts);
            gone = true;
            await using var second = Start(missing);
            await LinkHarness.Until(() => second.Agent(agent.Name).IsLive(other), "reconnected").WaitAsync(ct);
            var journal = second.Feed(Session).Journal;
            Assert.AreEqual(missing ? 0L : cursor, journal.LastHostSeq(id));
            Assert.AreEqual(missing, journal.ReplayGap, "Eviction is a gap only when the saved cursor falls short.");
            Assert.AreEqual(missing, journal.Trimmed);
            if (missing) return;
            await using var reader = await ConnectAsync(second, 2, ct);
            await reader.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            AssertReceiptTranscript(reader.Rows);
            Assert.AreEqual(2, agent.Methods.Count(m => m == "session/prompt"));
        }
        finally
        {
            if (!gone) await first.DisposeAsync();
        }
    }
}
