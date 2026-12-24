using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class AcpScenarioReplayTests
{
    const string Session = "scenario-session";
    const string Adapter = "scripted";

    internal sealed record Turn(string[] Prompt, JsonObject[] AgentUpdates);
    internal sealed record Replay(string SessionId, JsonObject[] Live, JsonObject[] Reopened);
    internal sealed record TranscriptEntry(string Kind, string? Id = null, string? Text = null,
        string? Status = null, string? Title = null);

    internal static Turn[] RepeatedTextAndTool() =>
    [
        new(["same", "same"],
        [
            Chunk("agent_thought_chunk", "thought", "checking"),
            Chunk("agent_message_chunk", "answer-1", "same"),
            Chunk("agent_message_chunk", "answer-1", "same"),
            new JsonObject
            {
                ["sessionUpdate"] = "tool_call", ["toolCallId"] = "read",
                ["title"] = "Read fixture", ["status"] = "pending",
            },
            new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "read", ["status"] = "in_progress",
            },
            new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "read",
                ["status"] = "completed", ["rawOutput"] = "fixture",
            },
        ]),
        new(["same"], [Chunk("agent_message_chunk", "answer-2", "same")]),
    ];

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ReopenedHistoryMatchesTheScriptWithEitherJournalWriter()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var scenario = RepeatedTextAndTool();
        var v1 = await RunAndCheckAsync(scenario, writeV2: false, limit.Token);
        var v2 = await RunAndCheckAsync(scenario, writeV2: true, limit.Token);
        CollectionAssert.AreEqual(Transcript(v1.Reopened), Transcript(v2.Reopened));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task DiagnosticWriterMatchesTheSameLiveAcpScenarioAfterRestart()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "dual-test", JournalShadow = true,
        };
        var replay = await RunAsync(RepeatedTextAndTool(), options, limit.Token);
        AssertRepeatedTextAndTool(replay);

        var name = SessionJournal.FileNameFor(replay.SessionId);
        var primary = Path.Combine(options.DataDirectory, "journal", name);
        var shadow = Path.Combine(options.DataDirectory, "journal-shadow", name);
        Assert.AreEqual(SessionJournal.ShadowStatus.Current, SessionJournal.CheckShadow(primary, shadow));
        Assert.IsTrue(File.ReadLines(primary).All(line =>
            !JsonNode.Parse(line)!.AsObject().ContainsKey(JournalUpdateFormat.Marker)));
        var comparison = JournalComparison.Compare(new SessionJournal(primary, 5000),
            new SessionJournal(shadow, 5000), paired: true);
        Assert.IsTrue(comparison.Equivalent, comparison.Detail);
        Assert.IsTrue(File.ReadLines(shadow).All(line =>
            (int?)JsonNode.Parse(line)![JournalUpdateFormat.Marker]?["version"] == 2));
    }

    static async Task<Replay> RunAndCheckAsync(Turn[] scenario, bool writeV2, CancellationToken ct)
    {
        var options = new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "scenario-test", WriteV2JournalRecords = writeV2,
        };
        var replay = await RunAsync(scenario, options, ct);
        var disk = File.ReadLines(Path.Combine(options.DataDirectory, "journal", SessionJournal.FileNameFor(replay.SessionId)))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.IsNotEmpty(disk);
        foreach (var row in disk)
        {
            if (writeV2) Assert.AreEqual(2, (int?)row[JournalUpdateFormat.Marker]?["version"]);
            else Assert.IsFalse(row.ContainsKey(JournalUpdateFormat.Marker));
        }
        AssertRepeatedTextAndTool(replay);
        return replay;
    }

    internal static void AssertRepeatedTextAndTool(Replay replay)
    {
        TranscriptEntry[] expected =
        [
            new("user_message_chunk", "prompt-1", "same"),
            new("user_message_chunk", "prompt-1", "same"),
            new("session_info_update", Title: "same"),
            new("agent_thought_chunk", "thought", "checking"),
            new("agent_message_chunk", "answer-1", "same"),
            new("agent_message_chunk", "answer-1", "same"),
            new("tool_call", "read", Status: "pending", Title: "Read fixture"),
            new("tool_call_update", "read", Status: "in_progress"),
            new("tool_call_update", "read", "fixture", "completed"),
            new("session_info_update", "prompt-1", Status: "end_turn"),
            new("user_message_chunk", "prompt-2", "same"),
            new("agent_message_chunk", "answer-2", "same"),
            new("session_info_update", "prompt-2", Status: "end_turn"),
        ];
        CollectionAssert.AreEqual(expected, Transcript(replay.Reopened), "reopened ACP history");
        CollectionAssert.AreEqual(expected.Where(entry => entry.Kind != "user_message_chunk").ToArray(),
            Transcript(replay.Live), "live ACP replies to the prompting client");

        var userIds = replay.Reopened.Where(row => Kind(row) == "user_message_chunk")
            .Select(row => (string?)row["messageId"]).ToArray();
        Assert.IsTrue(userIds.All(id => !string.IsNullOrEmpty(id)));
        Assert.AreEqual(userIds[0], userIds[1], "the two content blocks belong to the same message");
        Assert.AreNotEqual(userIds[0], userIds[2], "repeated prompt text belongs to two distinct messages");
    }

    internal static TranscriptEntry[] Transcript(IEnumerable<JsonObject> updates) => updates.Select(row => Kind(row) switch
    {
        "user_message_chunk" and var kind => new TranscriptEntry(kind, PromptId(row), (string?)row["content"]?["text"]),
        ("agent_message_chunk" or "agent_thought_chunk") and var kind =>
            new(kind, (string?)row["messageId"], (string?)row["content"]?["text"]),
        ("tool_call" or "tool_call_update") and var kind =>
            new(kind, (string?)row["toolCallId"], (string?)row["rawOutput"], (string?)row["status"], (string?)row["title"]),
        "session_info_update" and var kind => new(kind, PromptId(row),
            Status: (string?)row["_meta"]?[GorynychProtocol.MetaStopReason], Title: (string?)row["title"]),
        var kind => new(kind),
    }).ToArray();

    /// <summary>Runs a client prompt script, then reads its ACP history through a fresh conductor.</summary>
    internal static async Task<Replay> RunAsync(IReadOnlyList<Turn> turns, ConductorOptions options, CancellationToken ct)
    {
        // The script's native side has no history. All replayed content must come from the service.
        var next = 0;
        var adapter = new ScriptedAdapter(Adapter, async (host, request, token) =>
        {
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    return ScriptedAgent.Init(list: false);
                case AcpMethods.Agent.SessionNew:
                    return new JsonObject { ["sessionId"] = Session };
                case AcpMethods.Agent.SessionResume:
                    return new JsonObject();
                case AcpMethods.Agent.SessionPrompt:
                    var index = next++;
                    var turn = turns[index];
                    Assert.AreEqual(Session, (string?)request.Params?["sessionId"]);
                    Assert.AreEqual(PromptId(index), (string?)request.Params?["_meta"]?[GorynychProtocol.MetaPromptId]);
                    Assert.IsTrue(JsonNode.DeepEquals(PromptContent(turn.Prompt), request.Params?["prompt"]),
                        $"ACP prompt forwarded for turn {index + 1}");
                    foreach (var update in turn.AgentUpdates)
                    {
                        token.ThrowIfCancellationRequested();
                        await host.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                        {
                            ["sessionId"] = Session, ["update"] = update.DeepClone(),
                        });
                    }
                    return new JsonObject { ["stopReason"] = "end_turn" };
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        });

        JsonObject[] live;
        await using (var conductor = new Conductor(options, [adapter]))
        {
            await using var client = await TestClient.ConnectAsync(conductor, agent: Adapter);
            var opened = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
            {
                ["cwd"] = options.DataDirectory, ["mcpServers"] = new JsonArray(),
            }, ct);
            Assert.AreEqual(Session, (string?)opened?["sessionId"]);
            for (var index = 0; index < turns.Count; index++)
            {
                var response = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
                {
                    ["sessionId"] = Session, ["prompt"] = PromptContent(turns[index].Prompt),
                    ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = PromptId(index) },
                }, ct);
                Assert.AreEqual("end_turn", (string?)response?["stopReason"]);
            }
            live = client.Snapshot();
        }
        Assert.AreEqual(turns.Count, next);

        var reopenedAdapter = new ScriptedAdapter(Adapter, (_, request, _) => Task.FromResult(request.Method switch
        {
            AcpMethods.Agent.Initialize => ScriptedAgent.Init(list: false),
            AcpMethods.Agent.SessionResume => new JsonObject(),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method),
        }));
        await using var reopened = new Conductor(options, [reopenedAdapter]);
        await using var reader = await TestClient.ConnectAsync(reopened, agent: Adapter);
        await reader.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = options.DataDirectory,
            ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaReplayFrom] = new JsonObject { ["type"] = GorynychProtocol.ReplayFromStart },
            },
        }, ct);
        return new Replay(Session, live, reader.Snapshot());
    }

    static string Kind(JsonObject row) => (string)row["sessionUpdate"]!;
    static string? PromptId(JsonObject row) => (string?)row["_meta"]?[GorynychProtocol.MetaPromptId];
    static string PromptId(int index) => $"prompt-{index + 1}";
    static JsonArray PromptContent(IEnumerable<string> blocks) => new(blocks.Select(block => (JsonNode)TextBlock(block)).ToArray());
    static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    static JsonObject Chunk(string kind, string messageId, string text) => new()
    {
        ["sessionUpdate"] = kind, ["messageId"] = messageId, ["content"] = TextBlock(text),
    };
}
