using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task FirstChildSnapshotAnnouncesItsTerminalOnTheChildRoute()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "child-terminal", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var parent = (string)opened!["sessionId"]!;
        var feed = service.Feed(parent);
        Assert.IsTrue(BackgroundWorkSnapshot.TryParse(
            JsonNode.Parse("""[{"type":"subagent","sessionId":"child"}]"""), out var work));
        feed.ReportBackground(work);
        await feed.PublishAsync(JsonNode.Parse("""
            {"sessionUpdate":"subagent_update","sessionId":"child","state":{"state":"idle",
             "background":[{"type":"terminal","terminalId":"shell"}]}}
            """)!.AsObject(), null, () => { }, journal: false, stateSource: service.Agent("turns").Running);
        await LinkHarness.Until(() => client.RoutedRows.Any(row => row.SessionId == parent &&
            (string?)row.Update["background"]?[0]?["sessionId"] == "child"), "parent now lists its child").WaitAsync(ct);
        var rows = client.RoutedRows.ToArray();
        var announcement = Array.FindIndex(rows, row => row.SessionId == parent &&
            (string?)row.Update["sessionId"] == "child");
        var terminal = Array.FindIndex(rows, row => row.SessionId == "child" &&
            (string?)row.Update["terminalId"] == "shell");
        var snapshot = Array.FindIndex(rows, row => row.SessionId == parent && row.Update["state"] is JsonObject state &&
            (string?)state["background"]?[0]?["terminalId"] == "shell");
        Assert.IsTrue(announcement >= 0 && announcement < terminal && terminal < snapshot);

        // Only the current snapshot survives. No child association is in captured history.
        await using var resumed = await ConnectAsync(service, 2, ct);
        await resumed.Rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = parent, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        rows = resumed.RoutedRows.ToArray();
        announcement = Array.FindIndex(rows, row => row.SessionId == parent && (string?)row.Update["sessionId"] == "child");
        terminal = Array.FindIndex(rows, row => row.SessionId == "child" && (string?)row.Update["terminalId"] == "shell");
        var marker = rows.Select((row, i) => (row, i)).Single(x => x.row.SessionId == "child" &&
            (string?)x.row.Update["sessionUpdate"] == "replay_complete").i;
        Assert.IsTrue(announcement >= 0 && announcement < marker && marker < terminal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeBackgroundTerminalsSurviveIdleAndAttach(bool replay)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        const string name = "claude-acp";
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "runtime-test", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var first = await ConnectAsync(service, 2, ct);
        await first.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        Task Emit(string json) => agent.Current!.Rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        await Emit("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        foreach (var id in new[] { "one", "two" })
        {
            await Emit($$"""{"sessionUpdate":"terminal_update","terminalId":"{{id}}"}""");
            if (id == "one" && replay) continue; // standalone terminal
            await Emit($$"""{"sessionUpdate":"tool_call_update","toolCallId":"{{id}}","title":"Run","status":"completed","content":[{"type":"terminal","terminalId":"{{id}}"}]}""");
        }
        await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"terminal","terminalId":"one"},{"type":"terminal","terminalId":"two"}]}""");
        static bool Both(JsonObject row) => (string?)row["state"] == "idle" && row["background"] is JsonArray { Count: 2 };
        await LinkHarness.Until(() => first.Rows.Any(Both), "idle retains both terminals").WaitAsync(ct);

        await using var next = await ConnectAsync(service, 2, ct);
        var open = new JsonObject { ["sessionId"] = Session };
        if (replay) open["replayFrom"] = new JsonObject { ["type"] = "start" };
        await next.Rpc.SendRequestAsync("session/resume", open, ct);
        Assert.AreEqual(replay, next.Rows.Any(row => (string?)row["sessionUpdate"] == "replay_complete"));
        foreach (var client in new[] { first, next })
        {
            var rows = client.Rows.ToArray();
            var index = Array.FindIndex(rows, Both);
            Assert.IsTrue(index >= 0);
            foreach (var id in new[] { "one", "two" })
            {
                Assert.IsTrue(rows[index]["background"]!.AsArray().Any(item => (string?)item?["terminalId"] == id));
                Assert.IsTrue(rows.Take(index).Any(row => (string?)row["sessionUpdate"] == "terminal_update" &&
                    (string?)row["terminalId"] == id));
            }
        }
        await Emit("""{"sessionUpdate":"terminal_update","terminalId":"one","exitStatus":{"exitCode":0}}""");
        await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"two"}]}""");
        foreach (var client in new[] { first, next })
        {
            static bool Remaining(JsonObject row) => row["background"] is JsonArray { Count: 1 } work &&
                (string?)work[0]?["terminalId"] == "two";
            await LinkHarness.Until(() => client.Rows.Any(Remaining), "one terminal remains").WaitAsync(ct);
            Assert.IsTrue(client.Rows.TakeWhile(row => !Remaining(row)).Any(row =>
                (string?)row["terminalId"] == "one" && (int?)row["exitStatus"]?["exitCode"] == 0));
        }
        await Emit("""{"sessionUpdate":"terminal_update","terminalId":"two","exitStatus":{"exitCode":0}}""");
        await Emit("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        foreach (var client in new[] { first, next })
            await LinkHarness.Until(() => client.Rows.Last(row => row["state"] is not null)["background"] is JsonArray { Count: 0 },
                "the last terminal exited").WaitAsync(ct);
    }
}
