using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task TrimmedTerminalReplayStartsWithRetainedSnapshot()
    {
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            _ => new JsonObject(),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() });
        var row = new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t",
            ["_meta"] = new JsonObject
            {
                ["terminal_output"] = new JsonObject { ["terminal_id"] = "t", ["data"] = new string('a', 188) },
                ["gorynych/terminalProjection"] = new JsonObject { ["data"] = new string('a', 94), ["delta"] = true },
            },
        };
        await service.Feed(Session).PublishAsync(row, null, () => { });
        await LinkHarness.Until(() => client.Rows.Any(x => (string?)x["sessionUpdate"] == "terminal_output_chunk"), "live terminal suffix");
        var live = client.Rows.Single(x => (string?)x["sessionUpdate"] == "terminal_output_chunk");
        Assert.AreEqual(94, Convert.FromBase64String((string)live["data"]!).Length);
        await using var replay = await ConnectAsync(service, 2);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } });
        var output = replay.Rows.Single(x => x["output"] is not null);
        Assert.AreEqual(188, Convert.FromBase64String((string)output["output"]!["data"]!).Length);
        Assert.IsFalse(replay.Rows.Any(x => (string?)x["sessionUpdate"] == "terminal_output_chunk"));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ClaudeV2ShellCallShowsDescriptionCommandAndSessionDirectory()
    {
        var agent = new ScriptedAdapter("claude-acp", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            _ => new JsonObject(),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2, agent: "claude-acp");
        var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd });
        // The frames of claude-agent-acp 0.119.2 on v2: the tool is named once, the description
        // arrives last, and nothing carries commandTitle or a directory.
        var updates = new UpstreamV2Updates();
        foreach (var json in new[] {
            """{"sessionUpdate":"terminal_update","terminalId":"t"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","name":"Bash","rawInput":{},"status":"pending","title":"Terminal","kind":"execute","content":[{"type":"terminal","terminalId":"t"}]}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t","command":"echo hi"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":{"command":"echo hi"},"title":"echo hi"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":{"command":"echo hi","description":"Say hello"}}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t","output":{"data":"aGk="},"exitStatus":{"exitCode":0}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}""",
        })
            if (updates.Convert(JsonNode.Parse(json)!.AsObject()) is { } row)
                await agent.Current!.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject { ["sessionId"] = Session, ["update"] = row });
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["status"] == "completed"), "shell call completed");
        Check(client.Rows.ToArray());
        await using var replay = await ConnectAsync(service, 2, agent: "claude-acp");
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } });
        Check(replay.Rows.ToArray());

        void Check(JsonObject[] rows)
        {
            Assert.AreEqual("Say hello", (string?)rows.Last(row => (string?)row["toolCallId"] == "t" && row["title"] is not null)["title"]);
            var terminals = rows.Where(row => (string?)row["sessionUpdate"] == "terminal_update" && (string?)row["terminalId"] == "t").ToArray();
            Assert.AreEqual("echo hi", (string?)terminals.Last(row => row.ContainsKey("command"))["command"]);
            Assert.AreEqual(cwd, (string?)terminals.Last(row => row.ContainsKey("cwd"))["cwd"]);
        }
    }

    [TestMethod]
    public async Task NativeSnapshotReplacementReachesLiveAndReplayAsReplacement()
    {
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            _ => new JsonObject(),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() });
        var updates = new UpstreamV2Updates();
        foreach (var json in new[] {
            """{"sessionUpdate":"terminal_update","terminalId":"t"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","title":"Run"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t","output":{"data":"YWJj"}}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t","output":{"data":"eHl6"}}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t","exitStatus":{"exitCode":0}}"""
        })
            if (updates.Convert(JsonNode.Parse(json)!.AsObject()) is { } row)
                await service.Feed(Session).PublishAsync(row, null, () => { });
        await LinkHarness.Until(() => client.Rows.Any(row => row["exitStatus"] is not null), "terminal exited");
        Check(client.Rows.ToArray());
        await using var replay = await ConnectAsync(service, 2);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } });
        Check(replay.Rows.ToArray());

        static void Check(JsonObject[] rows)
        {
            var chunks = rows.Where(row => (string?)row["sessionUpdate"] == "terminal_output_chunk").ToArray();
            Assert.HasCount(1, chunks);
            Assert.AreEqual("YWJj", (string?)chunks[0]["data"]);
            var replacement = rows.Single(row => row["output"] is not null);
            Assert.AreEqual("terminal_update", (string?)replacement["sessionUpdate"]);
            Assert.AreEqual("eHl6", (string?)replacement["output"]?["data"]);
        }
    }
    [TestMethod]
    public async Task TerminalExtensionIsProjectedLiveAndOnReplay()
    {
        var agent = new ScriptedAdapter("claude", (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(),
            AcpMethods.Agent.SessionNew => new JsonObject { ["sessionId"] = Session },
            AcpMethods.Agent.SessionResume => new JsonObject(),
            _ => new JsonObject(),
        }));
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true }, [agent]);
        await using var client = await ConnectAsync(service, 2);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath() });
        var feed = service.Feed(Session);
        foreach (var json in new[] {
            """{"sessionUpdate":"tool_call","toolCallId":"t","title":"Describe","content":[{"type":"terminal","terminalId":"t"}],"_meta":{"terminal_info":{"terminal_id":"t","command":"echo hi","cwd":"/tmp"}}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"hello\n"}}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","_meta":{"terminal_exit":{"terminal_id":"t","exit_code":0}}}"""
        }) await feed.PublishAsync(JsonNode.Parse(json)!.AsObject(), null, () => { });
        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["status"] == "completed"), "terminal delivered");
        Check(client.Rows.ToArray());
        await using var replay = await ConnectAsync(service, 2);
        await replay.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = Session, ["replayFrom"] = new JsonObject { ["type"] = "start" } });
        Check(replay.Rows.ToArray());

        static void Check(JsonObject[] rows)
        {
            var info = Array.FindIndex(rows, row => (string?)row["command"] == "echo hi");
            var tool = Array.FindIndex(rows, row => (string?)row["content"]?[0]?["type"] == "terminal");
            Assert.IsTrue(info >= 0 && tool > info);
            Assert.AreEqual("/tmp", (string?)rows[info]["cwd"]);
            var chunk = rows.Where(row => (string?)row["sessionUpdate"] == "terminal_output_chunk").ToArray();
            Assert.HasCount(1, chunk);
            Assert.AreEqual("aGVsbG8K", (string?)chunk[0]["data"]);
            Assert.AreEqual(0, (int?)rows.Single(row => row["exitStatus"] is not null)["exitStatus"]?["exitCode"]);
            Assert.IsTrue(rows.All(row => row["_meta"]?["terminal_info"] is null && row["_meta"]?["terminal_output"] is null && row["_meta"]?["terminal_exit"] is null));
        }
    }

    [TestMethod]
    public void NativeV2FallbackSnapshotDoesNotAppendTwice()
    {
        var row = JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"one two"},"gorynych/terminalProjection":{"data":"two","delta":true}}}""")!.AsObject();
        Assert.AreEqual("dHdv", (string?)V2ClientProjection.Terminals(row).Single()["data"]);
        row["_meta"]!["gorynych/terminalProjection"] = null;
        Assert.AreEqual(0, V2ClientProjection.Terminals(row).Count());
    }

    [TestMethod]
    public void NativeTerminalIdCanDifferFromToolId()
    {
        var updates = new UpstreamV2Updates();
        JsonObject Row(string json) => JsonNode.Parse(json)!.AsObject();
        Assert.IsNull(updates.Convert(Row("""{"sessionUpdate":"terminal_update","terminalId":"terminal","command":"echo hi","cwd":"/tmp"}""")));
        var call = updates.Convert(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","title":"Run","content":[{"type":"terminal","terminalId":"terminal"}]}"""))!;
        Assert.AreEqual("echo hi", (string?)call["_meta"]?["terminal_info"]?["command"]);
        var output = updates.Convert(Row("""{"sessionUpdate":"terminal_output_chunk","terminalId":"terminal","data":"aGk="}"""))!;
        Assert.AreEqual("tool", (string?)output["toolCallId"]);
        Assert.AreEqual("hi", (string?)output["_meta"]?["terminal_output"]?["data"]);
    }
}
