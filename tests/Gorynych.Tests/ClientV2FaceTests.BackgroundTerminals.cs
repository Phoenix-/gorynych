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
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeMessageReplacementsAreImmediateAndScopedToTheChild(string name, bool hosted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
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
            DataDirectory = TestDirs.New(), ServiceId = "message-child", AcpV2 = true,
            Hosts = hosted ? hosts : null, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        Task Emit(string id, string json) => agent.Current!.Rpc.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = id, ["update"] = JsonNode.Parse(json) });
        await Emit(Session, """{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}""");
        await Emit(Session, """{"sessionUpdate":"agent_message_chunk","messageId":"shared","content":{"type":"text","text":"root"}}""");
        await Emit("child", """{"sessionUpdate":"agent_thought_chunk","messageId":"shared","content":{"type":"text","text":"old"}}""");
        await Emit("child", """{"sessionUpdate":"agent_thought","messageId":"shared","content":[{"type":"text","text":"new","_meta":{"gorynych/nativeEntity":true,"vendor/data":1}}]}""");
        // No subsequent frame can flush the whole thought.
        await LinkHarness.Until(() => live.RoutedRows.Any(r => (string?)r.Update["sessionUpdate"] == "agent_thought"),
            "immediate child correction").WaitAsync(ct);
        var rows = live.RoutedRows.Where(r => (string?)r.Update["messageId"] == "shared").ToArray();
        CollectionAssert.AreEqual(new[] { Session, "child", "child" }, rows.Select(r => r.SessionId).ToArray());
        var block = rows[2].Update["content"]![0]!;
        Assert.AreEqual("new", (string?)block["text"]);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("""{"vendor/data":1}"""), block["_meta"]));
    }

    [TestMethod]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeLiveEntitiesChooseOneProjectionPerClient(string name, bool steering)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new ScriptedAdapter(name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},"_meta":{"steering":{"supported":true}}}""".Replace("true", steering ? "true" : "false")),
            "session/new" => new JsonObject { ["sessionId"] = Session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var adapter = new V2Upstream(agent);
        var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "entity-test", AcpV2 = true,
            Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        hosts.Service = service;
        await using var live = await ConnectAsync(service, 2, ct);
        await live.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        await using var legacy = await TestClient.ConnectAsync(service, agent: name, terminalOutput: true);
        await legacy.Rpc.SendRequestAsync("session/load", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }, ct);
        string[] input =
        [
            """{"sessionUpdate":"agent_message","messageId":"whole","content":[{"type":"text","text":"first"},{"type":"text","text":"second"}]}""",
            """{"sessionUpdate":"agent_thought","messageId":"idea","content":[{"type":"text","text":"thinking"}]}""",
            """{"sessionUpdate":"terminal_update","terminalId":"alone","cwd":null}""",
            """{"sessionUpdate":"terminal_output_chunk","terminalId":"alone","data":"//4A"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"alone","exitStatus":{"exitCode":0}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"x","title":"Run","status":"in_progress"}""",
            """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"x","content":{"type":"content","content":{"type":"text","text":"chunk"}},"_meta":{"vendor/n":1}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"x","rawOutput":null,"content":[{"type":"terminal","terminalId":"shell"}]}""",
            """{"sessionUpdate":"terminal_update","terminalId":"shell","command":"echo"}""",
            """{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"YQ0K"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"shell","exitStatus":{"exitCode":1}}""",
            """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"part"},"_meta":{"vendor/key":null}}""",
            """{"sessionUpdate":"agent_thought_chunk","messageId":"idea","content":{"type":"text","text":"more"}}""",
            """{"sessionUpdate":"agent_message","messageId":"m","content":[{"type":"text","text":"replacement"}]}""",
            """{"sessionUpdate":"agent_thought","messageId":"idea","content":null}""",
            """{"sessionUpdate":"agent_message","messageId":"m","content":[]}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"x","status":"cancelled"}""",
        ];
        foreach (var json in input)
            await agent.Current!.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = Session, ["update"] = JsonNode.Parse(json) });
        await LinkHarness.Until(() => legacy.Snapshot().Any(row => (string?)row["status"] == "failed"),
            "legacy outcome").WaitAsync(ct);
        await LinkHarness.Until(() => live.Rows.Any(row => (string?)row["status"] == "cancelled"),
            "native outcome").WaitAsync(ct);
        var rows = live.Rows.Where(r => r["toolCallId"] != null || r["terminalId"] != null || r["messageId"] != null).ToArray();
        CollectionAssert.AreEqual(input.Select(s => (string)JsonNode.Parse(s)!["sessionUpdate"]!).ToArray(),
            rows.Select(r => (string)r["sessionUpdate"]!).ToArray());
        for (int i = 0; i < input.Length; i++)
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(input[i]), rows[i]), $"row {i}: {rows[i]}");
        var v1 = legacy.Snapshot();
        Assert.IsTrue(v1.Any(row => (string?)row["_meta"]?["terminal_output_delta"]?["data"] == "a\n" ||
            (string?)row["_meta"]?["terminal_output"]?["data"] == "a\n"));
        Assert.IsFalse(v1.Any(row => (string?)row["sessionUpdate"] is "terminal_output_chunk" or "tool_call_content_chunk"));
        Assert.IsFalse(v1.Any(row => (string?)row["sessionUpdate"] is "agent_message" or "agent_thought"));
        CollectionAssert.AreEqual(new[] { "first", "second", "thinking", "part", "more" },
            v1.Where(row => (string?)row["sessionUpdate"] is "agent_message_chunk" or "agent_thought_chunk")
                .Select(row => (string)row["content"]!["text"]!).ToArray());
        foreach (var row in v1.Concat(live.Rows).Concat(service.Feed(Session).Journal.ReadModel()))
        {
            var json = row.ToJsonString();
            Assert.IsFalse(json.Contains(UpstreamV2Connection.NativeEntity, StringComparison.Ordinal));
            Assert.IsFalse(json.Contains(UpstreamV2Connection.LegacyOnly, StringComparison.Ordinal));
        }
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
        await Emit("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","usage":{"inputTokens":7,"_meta":{"gorynych/hostSeq":"hidden"}},"_meta":{"vendor/phase":"finished","gorynych/upstreamForeground":"hidden"},"background":[{"type":"terminal","terminalId":"one","_meta":{"gorynych/hostSeq":"hidden","vendor/name":"shell"}},{"type":"terminal","terminalId":"two"}]}""");
        static bool Both(JsonObject row) => (string?)row["state"] == "idle" && row["background"] is JsonArray { Count: 2 };
        await LinkHarness.Until(() => first.Rows.Any(Both), "idle retains both terminals").WaitAsync(ct);

        var observed = first.Rows.Single(Both);
        Assert.AreEqual(7, (int?)observed["usage"]?["inputTokens"]);
        Assert.AreEqual("finished", (string?)observed["_meta"]?["vendor/phase"]);
        Assert.IsFalse(observed.ContainsKey("promptId"));
        Assert.IsFalse(observed.ToJsonString().Contains("hidden", StringComparison.Ordinal));
        Assert.IsFalse(first.Rows.Any(row => (string?)row["state"] == "running" &&
            row["background"] is JsonArray { Count: 2 }));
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
            Assert.AreEqual("shell", (string?)rows[index]["background"]![0]!["_meta"]!["vendor/name"]);
            Assert.IsFalse(rows[index].ToJsonString().Contains("hidden", StringComparison.Ordinal));
            foreach (var id in new[] { "one", "two" })
            {
                Assert.IsTrue(rows[index]["background"]!.AsArray().Any(item => (string?)item?["terminalId"] == id));
                Assert.IsTrue(rows.Take(index).Any(row => (string?)row["sessionUpdate"] == "terminal_update" &&
                    (string?)row["terminalId"] == id));
            }
        }
        Assert.IsFalse(next.Rows.Any(r => r.ContainsKey("usage") || r.ContainsKey("stopReason")));
        await Emit("""{"sessionUpdate":"state_update","state":"idle","_meta":{"vendor/phase":"refresh"},"background":[{"type":"terminal","terminalId":"one"},{"type":"terminal","terminalId":"two"}]}""");
        foreach (var client in new[] { first, next })
            await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["_meta"]?["vendor/phase"] == "refresh"),
                "metadata-only state reaches both observers").WaitAsync(ct);
        Assert.IsFalse(service.Feed(Session).Journal.ReadModel().Any(row =>
            row.ToJsonString().Contains("vendor/phase", StringComparison.Ordinal)));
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
