using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("valid")]
    [DataRow("stale")]
    [DataRow("replaced-link")]
    [DataRow("unsupported")]
    [DataRow("collision")]
    [DataRow("no-base")]
    public async Task ReplayFromNativeViewRequiresExactCutAndUniqueIdentities(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "native-history", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var id = (string)opened!["sessionId"]!;
        var feed = service.Feed(id);
        var target = feed.Clients().Single();
        await using var other = await ConnectAsync(service, 2, ct);
        await other.Rpc.SendRequestAsync("session/resume", new JsonObject { ["sessionId"] = id }, ct);

        var scope = new NativeScope(agent.Name, id);
        var path = Path.Combine(dir, "snapshot.db");
        var store = new SqliteNativeIngressStore(path);
        var connection = Guid.NewGuid();
        var route = new NativeRouteChange(scope, null, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        var at = new NativeIngress.Cursor(connection, id, 11);
        var now = DateTimeOffset.UtcNow;
        var receipt = feed.Journal.ReservePromptReceipt("steer:test", now);
        feed.Journal.UpdatePromptReceipt("steer:test", receipt.MessageId, now,
            SessionJournal.PromptReceiptState.Handed, native: new(agent.Name, id, "native"));
        NativeSessionUpdate Row(string json, bool child = false) =>
            new(child ? "child" : id, child ? id : null, JsonNode.Parse(json)!.AsObject());
        const string state = """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[]}""";
        const string input = """{"sessionUpdate":"user_message_chunk","messageId":"native","content":{"type":"text","text":"same"}}""";
        const string output = """{"sessionUpdate":"terminal_output_chunk","terminalId":"t","data":"//4A"}""";
        const string tool = """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"x","content":{"type":"content","content":{"type":"text","text":"block"}}}""";
        var cut = new NativeIngress.HostCut(at, [
            Row(input), Row("""{"sessionUpdate":"terminal_update","terminalId":"t","cwd":null}"""),
            Row(output), Row("""{"sessionUpdate":"tool_call_update","toolCallId":"x","rawOutput":null}"""),
            Row(tool), Row("""{"sessionUpdate":"subagent_update","sessionId":"child","title":"Worker"}"""),
            Row(input, true),
            Row("""{"sessionUpdate":"agent_message","messageId":"agent","content":[{"type":"text","text":"base"}]}"""),
            Row("""{"sessionUpdate":"agent_message_chunk","messageId":"agent","content":{"type":"text","text":"tail"}}"""),
            Row(state, true), Row(state)
        ]);
        cut = cut with { Proof = NativeRangeProof.Create(NativeRangeProof.Base, at, cut.Rows) };
        if (scenario != "no-base")
            Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, route.Token, null, cut, "host"));
        var next = at with { Position = 17 };
        var last = Row("""{"sessionUpdate":"user_message_chunk","messageId":"other","content":{"type":"text","text":"same"}}""");
        if (scenario == "unsupported") last.Update["sessionUpdate"] = "future_patch";
        if (scenario == "collision") last.Update["messageId"] = receipt.MessageId;
        NativeIngress.Cursor? after = scenario == "no-base" ? null : at;
        var batch = new NativeIngress.Batch(next, false, [Row(input), Row(tool), Row(output), last]);
        Assert.AreEqual(NativeCommitResult.Committed, store.Bind(scope, route.Token).TryCommit(scope, after,
            batch with { Proof = NativeRangeProof.Create(after?.Position ?? 0, next, batch.Updates) }, "host"));

        var position = feed.Journal.LastPosition;
        var timing = new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null);
        // Publish while flushing history, before the marker is enqueued.
        Task? live = null;
        target.Rpc.Trace = (direction, frame) =>
        {
            if (direction == ">" && live is null && frame.Contains("tool_call_content_chunk", StringComparison.Ordinal))
                live = feed.PublishNativeEntityAsync(id, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "live", ["status"] = "completed",
                });
        };
        var ok = await feed.TryReplayNativeAsync(target, scope, new SqliteNativeIngressStore(path),
            s => s != scope || scenario == "stale" ? at :
                scenario == "replaced-link" ? next with { Connection = Guid.NewGuid() } : next, null, timing, ct);
        Assert.AreEqual(scenario == "valid", ok);
        Assert.AreEqual(position, feed.Journal.LastPosition);
        Assert.IsEmpty(agent.Prompts);
        Assert.IsNull(feed.Journal.ReservePromptReceipt("steer:test", now).Consumption);
        if (!ok)
        {
            Assert.IsFalse(client.Rows.Any(r => r["messageId"] != null || (string?)r["sessionUpdate"] == "replay_complete"));
            return;
        }
        Assert.IsNotNull(live);
        await live.WaitAsync(ct);
        await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["toolCallId"] == "live") &&
            other.Rows.Any(r => (string?)r["toolCallId"] == "live") &&
            client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete") == 2,
            "root and child replayed").WaitAsync(ct);
        var wire = client.RoutedRows.ToArray();
        var root = wire.Where(r => r.SessionId == id).Select(r => r.Update).ToArray();
        var child = wire.Where(r => r.SessionId == "child").Select(r => r.Update).ToArray();
        Assert.AreEqual("native", (string?)child[0]["messageId"]);
        Assert.AreEqual("user_message", (string?)child[0]["sessionUpdate"]);
        Assert.AreEqual("user_message_chunk", (string?)child[1]["sessionUpdate"]);
        Assert.AreEqual("replay_complete", (string?)child[2]["sessionUpdate"]);
        var agentRows = root.Where(r => (string?)r["messageId"] == "agent").ToArray();
        Assert.HasCount(2, agentRows);
        Assert.AreEqual("base", (string?)agentRows[0]["content"]?[0]?["text"]);
        Assert.AreEqual("tail", (string?)agentRows[1]["content"]?["text"]);
        var messages = root.Where(r => (string?)r["sessionUpdate"] is "user_message" or "user_message_chunk").ToArray();
        CollectionAssert.AreEqual(new[] { receipt.MessageId, receipt.MessageId, receipt.MessageId, "other", "other" },
            messages.Select(r => (string)r["messageId"]!).ToArray());
        Assert.IsEmpty(messages[0]["content"]!.AsArray());
        Assert.HasCount(1, root.Where(r => (string?)r["toolCallId"] == "live"));
        Assert.IsTrue(Array.FindIndex(root, r => (string?)r["sessionUpdate"] == "replay_complete") <
            Array.FindIndex(root, r => (string?)r["toolCallId"] == "live"));
        var tools = root.Where(r => (string?)r["toolCallId"] == "x").ToArray();
        Assert.HasCount(4, tools);
        Assert.IsTrue(tools[0].ContainsKey("rawOutput") && tools[0]["rawOutput"] is null);
        Assert.IsEmpty(tools[1]["content"]!.AsArray());
        Assert.IsTrue(tools.Skip(2).All(r => JsonNode.DeepEquals(r, JsonNode.Parse(tool))));
        var terminals = root.Where(r => r["terminalId"] != null).ToArray();
        Assert.HasCount(4, terminals);
        Assert.AreEqual("", (string?)terminals[1]["output"]?["data"]);
        Assert.IsTrue(terminals.Skip(2).All(r => JsonNode.DeepEquals(r, JsonNode.Parse(output))));
        Assert.IsFalse(wire.Any(r => r.Update["stopReason"] is not null));
        Assert.IsFalse(other.Rows.Any(r => r["terminalId"] != null || r["messageId"] != null ||
            (string?)r["toolCallId"] == "x"));
    }
}
