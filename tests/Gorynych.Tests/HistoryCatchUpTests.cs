using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// The journal caught up with the agent's own history (docs/service-protocol.md, "History made
/// outside Gorynych"): whenever the service opens a session that is not loaded, before anything
/// runs in it, what the agent's history gained outside Gorynych is added once, in its place, marked
/// <c>native</c>; a history rewritten outside is imported again, with a notice and the earlier
/// journal kept. The fake agents keep a history of their own: <c>KeepsHistory</c> with marks and
/// IDs as Codex, <c>LoadsWithoutIds</c> as Kimi.
/// </summary>
[TestClass]
public sealed class HistoryCatchUpTests
{
    [TestMethod]
    public void FullReplayAfterLateOldHostAnswerDoesNotRepeatTheQuestion()
    {
        var old = Agent("old answer", "a1");
        var answer = Agent("current answer", "a2");
        JsonNode[] journal = [User("question", "local"), answer, old];
        JsonObject[] replay = [old, User("question", "native"), answer];
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var plan = HistoryCatchUp.Make(journal, [.. replay, User("question", "again"), Agent("new answer", "a3")], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(2, plan.Updates.Count);
        Assert.AreEqual("again", (string?)plan.Updates[0]["messageId"]);
    }

    [TestMethod]
    public void FullReplayAfterLateOldHostAnswerCompletesTheNewerPartialMessage()
    {
        var old = Agent("old answer", "a1");
        JsonNode[] journal = [User("question", "local"), Agent("part", "a2"), old];
        JsonObject[] replay = [old, User("question", "native"), Agent("part", "a2"), Agent(" two", "a2")];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(1, plan.Updates.Count);
        Assert.AreEqual(" two", (string?)plan.Updates[0]["content"]?["text"]);
    }

    static JsonObject Compact(string id, string kind = "compaction_update") => new() { ["sessionUpdate"] = kind, ["compactionId"] = id };

    static JsonObject Compaction(string id, string status) { var c = Compact(id); c["status"] = status; return c; }

    [TestMethod]
    public void AfterMarkKnownCompactionDeltaDoesNotHideNewEntity()
    {
        var q = User("q", "u"); var a = Agent("a", "m");
        var known = Compaction("c1", "completed"); var added = Compaction("c2", "completed");
        var lateChunk = Compact("c1", "compaction_summary_chunk");
        JsonNode[] journal = [q, a, known]; JsonObject[] replay = [added, lateChunk];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.AfterMark, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        Assert.AreEqual("c2", (string?)plan.Updates.Single()["compactionId"]);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.AfterMark, "Codex ACP").Kind);
    }

    [TestMethod]
    public void CompactionEntityBoundaryAccountsForPartialMessage()
    {
        var q = User("q", "u"); var c = Compaction("c", "completed");
        var plan = HistoryCatchUp.Make([q, Agent("hello", "m")], [q, c, Agent("hello world", "m")], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(1, plan.Updates.Count);
        Assert.AreEqual(" world", (string?)plan.Updates[0]["content"]?["text"]);
    }

    [TestMethod]
    public void CompactionEntityBeginningBeforeBoundaryIsNotMoved()
    {
        var q = User("q", "u"); var a = Agent("a", "m");
        var start = Compaction("c", "in_progress"); var end = Compaction("c", "completed");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([q, a], [q, start, a, end], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var c1 = Compaction("c1", "completed"); var c2 = Compaction("c2", "completed");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([q, a, c2], [q, a, c1, c2], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
    }

    [TestMethod]
    public void KnownCompactionOnlyAcceptsItsFinalTransition()
    {
        var start = Compaction("c", "in_progress"); var end = Compaction("c", "completed");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([end], [start, end], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var plan = HistoryCatchUp.Make([start], [end], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        Assert.AreEqual("completed", (string?)plan.Updates.Single()["status"]);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([start, .. plan.Updates], [end], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
    }

    [TestMethod]
    public void CompactionOnlyReplayIsImportedAndPreservesTrimmed()
    {
        var c = Compaction("c", "completed");
        var delta = HistoryCatchUp.Make([User("q", "u")], [c], HistoryCatchUp.Replayed.AfterMark, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, delta.Kind);
        Assert.AreEqual("c", (string?)delta.Updates.Single()["compactionId"]);
        var imported = HistoryCatchUp.Make([], [c], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, imported.Kind);
        Assert.AreEqual("c", (string?)imported.Updates.Single()["compactionId"]);
        Assert.IsTrue(HistoryCatchUp.Make([], [c], HistoryCatchUp.Replayed.All, "Codex ACP", dropped: true).Trimmed);
        var first = Compaction("c", "in_progress");
        var changed = Compaction("c", "in_progress"); changed["summary"] = new JsonArray();
        var repeated = HistoryCatchUp.Make([], [first, first, changed, c], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(4, repeated.Updates.Count, "all upserts retain their replay order");
    }

    [TestMethod]
    public void TextAlignedPromptWithDifferentIdKeepsFollowingCompaction()
    {
        var plan = HistoryCatchUp.Make([User("q", "local")], [User("q", "native"), Compaction("c", "completed")], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual("c", (string?)plan.Updates.Single()["compactionId"]);
    }

    [TestMethod]
    public void KnownCompactionSelectsLastTerminalUpdate()
    {
        var start = Compaction("c", "in_progress"); var end = Compaction("c", "completed");
        var patch = Compact("c"); patch["summary"] = new JsonArray();
        var plan = HistoryCatchUp.Make([start], [end, patch], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual("completed", (string?)plan.Updates.Single()["status"]);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([start, .. plan.Updates], [end, patch], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
    }

    [TestMethod]
    public void KnownCompactionBoundaryUsesFirstRow()
    {
        var q = User("q", "u"); var a = Agent("a", "m");
        var start = Compaction("c1", "in_progress"); var end = Compaction("c1", "completed");
        var c2 = Compaction("c2", "completed"); var summary = Compact("c2", "compaction_summary_chunk");
        JsonNode[] journal = [q, a, start]; JsonObject[] replay = [q, a, start, c2, summary, end];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "c2", "c2", "c1" }, plan.Updates.Select(x => (string)x["compactionId"]!).ToArray());
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
    }

    [TestMethod]
    public void CompactionImportRetainsRepeatedUpsertsAcrossChunks()
    {
        var first = Compaction("c", "in_progress"); first["summary"] = new JsonArray("A");
        var chunk = Compact("c", "compaction_summary_chunk"); chunk["content"] = new JsonObject { ["type"] = "text", ["text"] = "B" };
        var plan = HistoryCatchUp.Make([], [first, chunk, first], HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "compaction_update", "compaction_summary_chunk", "compaction_update" }, plan.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        var q = User("q", "u"); var a = Agent("a", "m");
        var append = HistoryCatchUp.Make([q, a], [q, a, first, chunk, first], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(3, append.Updates.Count);
        var replace = HistoryCatchUp.Make([User("other", "old")], [q, a, first, chunk, first], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Replace, replace.Kind);
        Assert.AreEqual(3, replace.Updates.Count(x => (string?)x["compactionId"] == "c"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AlignedTerminalOnlyPatchDoesNotMarkDroppedHistoryTrimmed(bool afterMark)
    {
        var q = User("q", "u"); var a = Agent("a", "m"); var start = Compaction("c", "in_progress"); var end = Compaction("c", "completed");
        var plan = HistoryCatchUp.Make([q, a, start], [a, end], afterMark ? HistoryCatchUp.Replayed.AfterMark : HistoryCatchUp.Replayed.All, "Codex ACP", dropped: true);
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        Assert.IsFalse(plan.Trimmed);
        Assert.AreEqual("completed", (string?)plan.Updates.Single()["status"]);
    }

    [TestMethod]
    public void CompactionsRideHistoryWithoutMovingOldMarkers()
    {
        JsonNode[] journal = [User("a", "u1"), Agent("x", "m1")];
        JsonObject[] replay = [User("a", "u1"), Compact("old"), Agent("x", "m1"), Compact("new"), Compact("new", "compaction_summary_chunk"), User("b", "u2"), Agent("y", "m2")];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "compaction_update", "compaction_summary_chunk", "user_message_chunk", "agent_message_chunk" }, plan.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make(journal, replay.Take(3).ToArray(), HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var known = HistoryCatchUp.Make([.. journal, Compact("new")], replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.IsFalse(known.Updates.Any(x => (string?)x["compactionId"] == "new" && (string?)x["sessionUpdate"] == "compaction_update"));
        var imported = HistoryCatchUp.Make([], replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(replay.Select(x => (string)x["sessionUpdate"]!).ToArray(), imported.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        Assert.IsFalse(imported.Updates.SelectMany(x => x).Any(p => p.Key.StartsWith("gorynych/catch-up-", StringComparison.Ordinal)));
        var partialImport = HistoryCatchUp.Make([Compact("old")], replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.IsFalse(partialImport.Updates.Any(x => (string?)x["compactionId"] == "old"));
        var marked = HistoryCatchUp.Make(journal, [Compact("new"), User("b", "u2"), Agent("y", "m2")], HistoryCatchUp.Replayed.AfterMark, "Codex ACP");
        Assert.AreEqual("compaction_update", (string?)marked.Updates[0]["sessionUpdate"]);
        var textAligned = HistoryCatchUp.Make([User("a"), Agent("x")], [User("a"), Agent("x"), Compact("new"), User("b"), Agent("y")], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual("compaction_update", (string?)textAligned.Updates[0]["sessionUpdate"]);
        var replaced = HistoryCatchUp.Make([User("other", "u0"), Agent("x", "m0")], replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Replace, replaced.Kind);
        CollectionAssert.AreEqual(new[] { "old", "new", "new" }, replaced.Updates.Where(x => x["compactionId"] is not null).Select(x => (string)x["compactionId"]!).ToArray());
    }

    [TestMethod]
    public void CompactionsNeverChangeTurnAlignment()
    {
        var c = Compact("c");
        var u1 = User("one", "u1"); var a1 = Agent("answer", "a1"); var u2 = User("two", "u2"); var a2 = Agent("done", "a2");
        var plan = HistoryCatchUp.Make([u1, a1, u2], [u1, a1, c, u2, a2], HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "agent_message_chunk" }, plan.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        var a = Agent("a", "m"); var b = Agent("b", "m");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([u1, a, b], [u1, a, c, b], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var call = JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","status":"pending"}""")!.AsObject();
        var done = JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}""")!.AsObject();
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([u1, call, done], [u1, call, c, done], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var q1 = User("ab", "q"); var q2 = User("cd", "q");
        var split = HistoryCatchUp.Make([q1, q2], [q1, c, q2, a1], HistoryCatchUp.Replayed.All, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "agent_message_chunk" }, split.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        var mark = HistoryCatchUp.Make([User("question", "old")], [c, User("question", "new"), a1], HistoryCatchUp.Replayed.AfterMark, "Codex ACP");
        CollectionAssert.AreEqual(new[] { "agent_message_chunk" }, mark.Updates.Select(x => (string)x["sessionUpdate"]!).ToArray());
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([c], [c], HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var existingPlan = JsonNode.Parse("""{"sessionUpdate":"plan","entries":[]}""")!.AsObject();
        var textPlan = HistoryCatchUp.Make([User("one"), Agent("answer"), c, existingPlan], [User("one"), Agent("answer"), c, existingPlan], HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, textPlan.Kind);
    }

    [TestMethod]
    public void CompactionStatusAndSummaryDeduplicateIndependently()
    {
        var q = User("q", "u"); var a = Agent("a", "m");
        var start = Compact("c"); start["status"] = "in_progress";
        var end = Compact("c"); end["status"] = "completed";
        var s1 = Compact("c", "compaction_summary_chunk"); var s2 = Compact("c", "compaction_summary_chunk");
        JsonNode[] journal = [q, a, start, s1];
        JsonObject[] replay = [q, a, start, s1, s2, end];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(1, plan.Updates.Count);
        Assert.AreEqual("completed", (string?)plan.Updates[0]["status"]);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Codex ACP").Kind);
        var noSummary = HistoryCatchUp.Make([q, a, start], replay, HistoryCatchUp.Replayed.All, "Codex ACP");
        Assert.AreEqual(0, noSummary.Updates.Count(x => (string?)x["sessionUpdate"] == "compaction_summary_chunk"));
    }

    [TestMethod]
    public async Task UpstreamLoadDoesNotPublishOldCompactionsAsState()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, "codex-acp", "First");
        agent.AddNativeUpdates(id, Compact("old"));
        agent.AddNativeTurn(id, "Next", "Done");
        var first = await SeenAsync(conductor, id);
        Assert.AreEqual(1, first.Updates.Count(x => (string?)x["compactionId"] == "old"));
        await conductor.CleanupsIdleAsync();
        var second = await SeenAsync(conductor, id);
        Assert.AreEqual(1, second.Updates.Count(x => (string?)x["compactionId"] == "old"));
        Assert.AreEqual(1, conductor.Feed(id).Journal.ReadAll().Count(x => (string?)x["compactionId"] == "old"));
    }

    [TestMethod]
    public async Task UpstreamLoadDropsMarkerInsideExistingJournal()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, "codex-acp", "First");
        agent.AddNativeUpdates(id, Compact("old"));
        var turn = agent.AddNativeTurn(id, "Next", "Done");
        conductor.Feed(id).Journal.Append(User("Next", turn + "-user"));
        conductor.Feed(id).Journal.Append(Agent("Done", turn + "-answer"));
        var opened = await SeenAsync(conductor, id);
        Assert.IsFalse(opened.Updates.Any(x => (string?)x["compactionId"] == "old"));
        Assert.IsFalse(conductor.Feed(id).Journal.ReadAll().Any(x => (string?)x["compactionId"] == "old"));
    }
    [TestMethod]
    public async Task ReopenCatchesUpTerminalOutputAfterDisconnectAtRefinement()
    {
        JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
        var call = Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"Terminal","status":"pending"}""");
        var refinement = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":{"command":"echo hi"}}""");
        var output = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"hi\n"}}}""");
        var done = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}""");
        var agent = new LifecycleAgent("claude-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        string id;
        await using (var client = await TestClient.ConnectAsync(conductor, "owner"))
        {
            id = await NewPromptedAsync(client, "claude-acp", "First");
            await conductor.Feed(id).PublishAsync(call.DeepClone().AsObject(), null, () => { });
            await conductor.Feed(id).PublishAsync(refinement.DeepClone().AsObject(), null, () => { });
            agent.AddNativeUpdates(id, call, refinement, output, done);
            await CloseAsync(client, id);
        }
        await conductor.CleanupsIdleAsync();
        Assert.IsFalse(conductor.Feed(id).Journal.ReadAll().Any(row => row["_meta"]?["terminal_output"] is not null));
        await SeenAsync(conductor, id);
        Assert.AreEqual("hi\n", (string?)conductor.Feed(id).Journal.ReadAll().Single(row => row["_meta"]?["terminal_output"] is not null)["_meta"]?["terminal_output"]?["data"]);
    }
    [TestMethod]
    public void CatchUpRestoresMetadataOnlyTerminalOutputAfterRefinement()
    {
        JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
        var call = Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"Terminal","status":"pending"}""");
        var refinement = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":{"command":"echo hi"}}""");
        var output = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output":{"terminal_id":"t","data":"hi\n"}}}""");
        var done = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}""");
        JsonNode[] journal = [User("q", "u"), call, refinement];
        JsonObject[] replay = [User("q", "u"), call, refinement, output, done];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude ACP");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        Assert.AreEqual("hi\n", (string?)plan.Updates.Single(row => row["_meta"]?["terminal_output"] is not null)["_meta"]?["terminal_output"]?["data"]);
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Claude ACP").Kind);
        var delta = Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output_delta":{"terminal_id":"t","data":"hi\n"}}}""");
        var deltaPlan = HistoryCatchUp.Make([.. journal, output], [User("q", "u"), call, refinement, output, delta], HistoryCatchUp.Replayed.All, "Claude ACP");
        Assert.IsNotNull(deltaPlan.Updates.Single()["_meta"]?["terminal_output_delta"]);
    }
    static readonly string Cwd = Path.GetTempPath();

    static Conductor Conductor(params IAgentAdapter[] adapters) => new(new ConductorOptions
    {
        DataDirectory = TestDirs.New(),
        ServiceId = "t",
        PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        UnloadAfter = TimeSpan.Zero, CleanupQuietPeriod = TimeSpan.Zero, // a session its client left is closed in its agent at once
    }, adapters);

    static async Task<string> NewPromptedAsync(TestClient client, string agent, string text)
    {
        var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = Cwd, McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent },
        })).SessionId;
        await PromptAsync(client, id, text);
        return id;
    }

    static Task PromptAsync(TestClient client, string sessionId, string text) =>
        client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = sessionId, Prompt = [new TextContent { Text = text }] });

    static Task LoadAsync(TestClient client, string sessionId) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() });

    static Task CloseAsync(TestClient client, string sessionId) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId });

    /// <summary>A session one client made and prompted, then closed: it is closed in its agent too.</summary>
    static async Task<string> LeftSessionAsync(Conductor conductor, string agent, string text)
    {
        string id;
        await using (var owner = await TestClient.ConnectAsync(conductor, "owner"))
        {
            id = await NewPromptedAsync(owner, agent, text);
            await CloseAsync(owner, id);
        }
        await conductor.CleanupsIdleAsync();
        Assert.IsFalse(conductor.Agents[agent].IsLive(id), "closed in its agent");
        return id;
    }

    /// <summary>A prompt through a client that then leaves, so the session is closed in its agent again.</summary>
    static async Task PromptAndLeaveAsync(Conductor conductor, string sessionId, string text)
    {
        await using (var client = await TestClient.ConnectAsync(conductor, "again"))
        {
            await PromptAsync(client, sessionId, text);
            await CloseAsync(client, sessionId);
        }
        await conductor.CleanupsIdleAsync();
    }

    /// <summary>What a client that loads the session sees, message by message: "user: …", "agent: …".</summary>
    static async Task<(string[] Texts, JsonObject[] Updates)> SeenAsync(Conductor conductor, string sessionId)
    {
        await using var client = await TestClient.ConnectAsync(conductor, "viewer");
        await LoadAsync(client, sessionId);
        var updates = client.Snapshot();
        return (Texts(updates), updates);
    }

    static string[] Texts(IEnumerable<JsonNode?> updates) =>
        updates.OfType<JsonObject>()
            .Where(u => (string?)u["sessionUpdate"] is "user_message_chunk" or "agent_message_chunk")
            .Select(u => $"{((string)u["sessionUpdate"]!).Split('_')[0]}: {(string?)u["content"]?["text"]}")
            .ToArray();

    static string? Origin(JsonObject update) => (string?)update["_meta"]?[GorynychProtocol.MetaOrigin];

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    public async Task UpstreamOpen_AlwaysLoadsAndCatchesUp(string name)
    {
        var agent = new LifecycleAgent(name, canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, name, "First");
        var first = await SeenAsync(conductor, id);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, first.Texts);
        Assert.IsFalse(agent.CallsFor(id).Contains(AcpMethods.Agent.SessionResume));
        Assert.IsTrue(agent.CallsFor(id).Contains(AcpMethods.Agent.SessionLoad));
        await conductor.CleanupsIdleAsync();
        agent.AddNativeTurn(id, "Outside", "Done");
        var next = await SeenAsync(conductor, id);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done" }, next.Texts);
        Assert.IsTrue(agent.CallsFor(id).Contains(AcpMethods.Agent.SessionLoad));
        await conductor.CleanupsIdleAsync();
        CollectionAssert.AreEqual(next.Texts, (await SeenAsync(conductor, id)).Texts);
    }

    [TestMethod]
    public async Task UpstreamOpen_MissingLastIdFallsBackToText()
    {
        var agent = new LifecycleAgent("claude-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, "claude-acp", "First");
        conductor.Feed(id).Journal.Append(Agent("extra", "missing-id"));
        agent.AddNativeTurn(id, "Outside", "Done");
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "agent: extra", "user: Outside", "agent: Done" }, (await SeenAsync(conductor, id)).Texts);
    }

    [TestMethod]
    public async Task UpstreamOpen_FailedLoadKeepsJournal()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, "codex-acp", "First");
        var before = conductor.Feed(id).Journal.ReadAll().Select(x => x.ToJsonString()).ToArray();
        agent.AddNativeTurn(id, "Outside", "Done");
        agent.FailLoad = true;
        await SeenAsync(conductor, id);
        CollectionAssert.AreEqual(before, conductor.Feed(id).Journal.ReadAll().Select(x => x.ToJsonString()).ToArray());
    }

    [TestMethod]
    public async Task UpstreamFirstRead_FailedLoadDoesNotJournal_AndRetryImports()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true, existing: ["external"]) { UpstreamHistory = true, FailLoad = true };
        agent.AddNativeTurn("external", "Outside", "Done");
        await using var conductor = Conductor(agent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "reader");
        async Task<JsonNode?> Read() => await client.Rpc.SendRequestAsync(GorynychProtocol.MethodRead, new JsonObject { ["sessionId"] = "external" });
        await Assert.ThrowsExactlyAsync<JsonRpcException>(Read);
        Assert.AreEqual(0, conductor.Feed("external").Journal.Count);
        agent.FailLoad = false;
        var result = await Read();
        Assert.IsTrue(result!["updates"]!.ToJsonString().Contains("Outside"));
        Assert.IsTrue(result["updates"]!.ToJsonString().Contains("Done"));
        Assert.AreEqual(2, agent.CallsFor("external").Count(x => x == AcpMethods.Agent.SessionLoad));
    }

    [TestMethod]
    public void IdAlignment_CompletesPartialMessageAcrossChunkBoundaries()
    {
        var journal = new JsonNode[] { User("question", "u"), Agent("hel", "m"), Agent("lo ", "m") };
        var replay = new[] { User("question", "u"), Agent("hello", "m"), Agent(" world", "m"), User("next", "u2"), Agent("done", "m2") };
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        CollectionAssert.AreEqual(new[] { "agent: world", "user: next", "agent: done" }, Texts(plan.Updates));
        var again = HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, again.Kind);
        JsonNode[] different = [User("q", "u"), Agent("wrong", "m"), new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "gone", ["status"] = "completed" }];
        var divergent = HistoryCatchUp.Make(different, [User("q", "u"), Agent("hello", "m")], HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, divergent.Kind);
        StringAssert.Contains(divergent.Why, "diverged");
        var afterMark = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.AfterMark, "Claude");
        CollectionAssert.AreEqual(new[] { "agent: world", "user: next", "agent: done" }, Texts(afterMark.Updates));
        Assert.IsTrue(HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.AfterMark, "Claude", dropped: true).Trimmed);
    }

    [TestMethod]
    public void IdAlignment_DivergentMessageKeepsJournal()
    {
        var plan = HistoryCatchUp.Make([User("q", "u"), Agent("wrong", "m")], [User("q", "u"), Agent("right", "m")], HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, plan.Kind);
        StringAssert.Contains(plan.Why, "diverged");
        var continued = HistoryCatchUp.Make([User("q", "u"), Agent("wrong", "m")],
            [User("q", "u"), Agent("right", "m"), User("next", "u2"), Agent("done", "m2")], HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, continued.Kind);
        CollectionAssert.AreEqual(new[] { "user: next", "agent: done" }, Texts(continued.Updates));
    }

    [TestMethod]
    public void IdAlignment_InterleavedMessageSegmentsAreNotRepeated()
    {
        var tool = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t", ["status"] = "completed" };
        JsonNode[] journal = [User("q", "u"), Agent("before", "m"), tool, Agent("after", "m")];
        JsonObject[] replay = [User("q", "u"), Agent("before", "m"), tool.DeepClone().AsObject(), Agent("after", "m")];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, plan.Kind);
    }

    [TestMethod]
    public void IdAlignment_EmitsNewToolBeforeLaterMessageSuffix()
    {
        JsonNode[] journal = [User("q", "u"), Agent("before", "m")];
        var tool = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "new-tool", ["status"] = "completed" };
        JsonObject[] replay = [User("q", "u"), Agent("be", "m"), Agent("fore", "m"), tool, Agent("af", "m"), Agent("ter", "m")];
        foreach (var how in new[] { HistoryCatchUp.Replayed.All, HistoryCatchUp.Replayed.AfterMark })
        {
            var plan = HistoryCatchUp.Make(journal, replay, how, "Claude");
            Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
            CollectionAssert.AreEqual(new[] { "tool_call", "agent_message_chunk", "agent_message_chunk" },
                plan.Updates.Select(u => (string?)u["sessionUpdate"]).ToArray());
            Assert.AreEqual("new-tool", (string?)plan.Updates[0]["toolCallId"]);
            CollectionAssert.AreEqual(new[] { "agent: af", "agent: ter" }, Texts(plan.Updates));
            Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, how, "Claude").Kind);
        }
    }

    [TestMethod]
    public void IdAlignment_EvictedMediaMatchesOriginal()
    {
        JsonObject Media(string id) => new() { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = id,
            ["content"] = new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(new byte[768]) } };
        var original = Media("m");
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "journal.jsonl"), 100, maxBytes: 1500);
        journal.AppendMany([original, Media("other"), Media("third")]);
        var evicted = journal.ReadAll()[0];
        Assert.IsTrue(SessionJournal.HasEvictedMedia(evicted.AsObject()));
        var plan = HistoryCatchUp.Make([evicted], [original], HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, plan.Kind);
        Assert.IsFalse(plan.Why.Contains("diverged"));
    }

    [TestMethod]
    public async Task PartialRepair_PreservesPositionsAndSendsOnlySuffix()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor, "viewer");
        var id = await NewPromptedAsync(client, "codex-acp", "First");
        var feed = conductor.Feed(id);
        feed.Journal.Append(Agent("hello ", "partial"));
        var before = feed.Journal.ReadAll().Select(x => (JsonNode)x.DeepClone()).ToArray();
        var plan = HistoryCatchUp.Make(before, [User("First"), Agent("hello", "partial"), Agent(" world", "partial")], HistoryCatchUp.Replayed.All, "Codex");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        var seen = client.Snapshot().Length;
        await feed.AppendHistoryAsync(plan.Updates);
        await LinkHarness.Until(() => client.Snapshot().Length > seen, "suffix received");
        CollectionAssert.AreEqual(new[] { "agent: world" }, Texts(client.Snapshot().Skip(seen)));
        var after = feed.Journal.ReadAll();
        CollectionAssert.AreEqual(before.Select(SessionJournal.PositionOf).ToArray(), after.Take(before.Length).Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void TextFallback_CompletesPartialMessageWhenLastToolIsMissing()
    {
        JsonNode[] journal = [User("q", "u"), Agent("hel", "m"), new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "gone", ["status"] = "completed" }];
        JsonObject[] replay = [User("q", "u"), Agent("hello", "m"), User("next", "u2"), Agent("done", "m2")];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        CollectionAssert.AreEqual(new[] { "agent: lo", "user: next", "agent: done" }, Texts(plan.Updates));
        var again = HistoryCatchUp.Make([.. journal, .. plan.Updates], replay, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, again.Kind);
    }

    [TestMethod]
    public void TextFallback_EmitsNewToolBeforeLaterMessageSuffix()
    {
        JsonNode[] journal = [User("q", "u"), Agent("before", "m"), new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "gone", ["status"] = "completed" }];
        JsonObject[] replay = [User("q", "u"), Agent("before", "m"), new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "new", ["status"] = "completed" }, Agent("after", "m")];
        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude");
        CollectionAssert.AreEqual(new[] { "tool_call", "agent_message_chunk" }, plan.Updates.Select(u => (string?)u["sessionUpdate"]).ToArray());
        Assert.AreEqual("new", (string?)plan.Updates[0]["toolCallId"]);
        Assert.AreEqual("after", (string?)plan.Updates[1]["content"]?["text"]);
        JsonNode[] complete = [User("q", "u"), Agent("beforeafter", "m"), new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "gone", ["status"] = "completed" }];
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make(complete, replay, HistoryCatchUp.Replayed.All, "Claude").Kind);
    }

    [TestMethod]
    public async Task UpstreamOpen_ListFailureForcesLoad()
    {
        var agent = new LifecycleAgent("codex-acp", canDelete: true) { UpstreamHistory = true };
        await using var conductor = Conductor(agent.Adapter);
        var id = await LeftSessionAsync(conductor, "codex-acp", "First");
        agent.BeforeList = () => throw new JsonRpcException(JsonRpcException.InternalError, "list failed");
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, (await SeenAsync(conductor, id)).Texts);
        Assert.IsTrue(agent.CallsFor(id).Contains(AcpMethods.Agent.SessionLoad));
    }

    [TestMethod]
    public async Task ATurnMadeOutside_IsAddedOnce_InItsPlace_BeforeTheNextTurnTheServiceRuns()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done outside"); // in Codex Desktop, while Gorynych had let it go

        await PromptAndLeaveAsync(conductor, id, "Next");   // the prompt opens it: caught up first, then its turn

        var (texts, updates) = await SeenAsync(conductor, id);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside", "user: Next", "agent: ok" }, texts);
        Assert.IsTrue(updates.Where(u => (string?)u["content"]?["text"] is "Outside" or "Done outside").All(u => Origin(u) == "native"));
        Assert.IsTrue(updates.Where(u => (string?)u["content"]?["text"] is "First" or "Next").All(u => Origin(u) is null), "the service's own turns are its own");
        Assert.AreEqual("gorynych/after", (string?)codex.Replays[0].ReplayFrom["type"]);
        Assert.AreEqual("t1", (string?)codex.Replays[0].ReplayFrom["mark"], "the mark the first turn ended with");

        // Opened again, twice: nothing is added again, and each open asks after the last turn.
        var again = (await SeenAsync(conductor, id)).Texts;
        await conductor.CleanupsIdleAsync();
        CollectionAssert.AreEqual(texts, again);
        CollectionAssert.AreEqual(texts, (await SeenAsync(conductor, id)).Texts);
        Assert.AreEqual(codex.Replays.Count, codex.Replays.Select(r => (string?)r.ReplayFrom["mark"]).Count(m => m is not null));
        Assert.AreEqual("t3", (string?)codex.Replays[^1].ReplayFrom["mark"]);
    }


    [TestMethod]
    public async Task ASessionStillLoaded_IsNotCaughtUp()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var id = await NewPromptedAsync(zed, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done outside"); // cannot happen with one writer; the service does not look

        var texts = (await SeenAsync(conductor, id)).Texts;

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, texts);
        Assert.AreEqual(0, codex.Replays.Count);
    }

    [TestMethod]
    public async Task EmptyCacheCannotResumeAfterASurvivingMark()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        var journal = conductor.Feed(id).Journal;
        journal.Replace([], DateTimeOffset.UtcNow, "t1", false);
        Assert.AreEqual("t1", journal.NativeMark);

        var texts = (await SeenAsync(conductor, id)).Texts;

        Assert.AreEqual("start", (string?)codex.Replays[^1].ReplayFrom["type"]);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, texts);
    }

    [TestMethod]
    public async Task AStaleMark_RepeatsNothing()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        await PromptAndLeaveAsync(conductor, id, "Second");
        conductor.Feed(id).Journal.NativeMark = "t1"; // as if the service stopped before keeping the second turn's mark
        codex.AddNativeTurn(id, "Outside", "Done outside");

        var texts = (await SeenAsync(conductor, id)).Texts;

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Second", "agent: ok", "user: Outside", "agent: Done outside" }, texts);
    }

    [TestMethod]
    public async Task AJournalWithoutAMark_IsBroughtUpToDate_ByTheMessagesIds()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        conductor.Feed(id).Journal.NativeMark = null; // a journal from before marks
        var outside = codex.AddNativeTurn(id, "Outside", "Done outside");

        var texts = (await SeenAsync(conductor, id)).Texts;

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside" }, texts);
        Assert.AreEqual("start", (string?)codex.Replays[^1].ReplayFrom["type"]);
        Assert.AreEqual(outside, conductor.Feed(id).Journal.NativeMark);
    }


    [TestMethod]
    public async Task ASessionTheJournalNeverSaw_IsImportedFromTheAgent_AsItIs()
    {
        var codex = new LifecycleAgent("codex", canDelete: true, existing: ["made-in-desktop"]) { KeepsHistory = true };
        var last = codex.AddNativeTurn("made-in-desktop", "Hello", "Hi");
        await using var conductor = Conductor(codex.Adapter);

        var (texts, updates) = await SeenAsync(conductor, "made-in-desktop");

        CollectionAssert.AreEqual(new[] { "user: Hello", "agent: Hi" }, texts);
        Assert.IsTrue(updates.All(u => Origin(u) is null), "a first import is just that: not marked native");
        Assert.AreEqual(last, conductor.Feed("made-in-desktop").Journal.NativeMark);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptAndAnotherLoad_DuringACatchUp_WaitForIt()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(),
            ServiceId = "t",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
            UnloadAfter = TimeSpan.Zero, CleanupQuietPeriod = TimeSpan.Zero,
            CatchingUp = async _ =>
            {
                if (Interlocked.Increment(ref first) != 1) return;
                holding.TrySetResult();
                await release.Task;
            },
        }, [codex.Adapter]);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done outside");

        await using var viewer = await TestClient.ConnectAsync(conductor, "viewer");
        var loading = LoadAsync(viewer, id);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the agent answered the open; the catch-up is held
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        var prompting = PromptAsync(zed, id, "Next");
        await using var other = await TestClient.ConnectAsync(conductor, "other");
        var loadingToo = LoadAsync(other, id);
        await Task.Delay(300);
        Assert.IsFalse(prompting.IsCompleted || loadingToo.IsCompleted, "both wait for the catch-up");
        lock (codex.Prompts) Assert.AreEqual(1, codex.Prompts.Count, "the prompt has not reached the agent");
        release.SetResult();
        await Task.WhenAll(loading, prompting, loadingToo).WaitAsync(TimeSpan.FromSeconds(20));

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside", "user: Next", "agent: ok" },
            Texts(conductor.Feed(id).Journal.ReadAll()));
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside" }, Texts(other.Snapshot()).Take(4).ToArray());
        Assert.AreEqual(2, codex.Prompts.Count);
        Assert.AreEqual("t3", conductor.Feed(id).Journal.NativeMark, "the prompt's turn, after the native one");
    }

    [TestMethod]
    public async Task MoreMadeOutsideThanTheJournalKeeps_AddsItsEnd_AndMarksTheJournalTrimmed()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "t", PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
            UnloadAfter = TimeSpan.Zero, CleanupQuietPeriod = TimeSpan.Zero, JournalMaxEntries = 16, // its least: the replay keeps the last 16 updates
        }, [codex.Adapter]);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done", answerChunks: 20); // 21 updates; their one message compacts to one entry

        var (texts, _) = await SeenAsync(conductor, id);

        Assert.AreEqual("user: First", texts[0]);
        Assert.IsFalse(texts.Contains("user: Outside"), "dropped with the replay's start");
        Assert.IsTrue(conductor.Feed(id).Journal.Trimmed, "the journal misses a part of the history: " + string.Join(" | ", texts));
    }

    [TestMethod]
    public async Task AnEmptyReplay_KeepsTheJournal()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        var kimi = new LifecycleAgent("kimi", canDelete: true) { LoadsWithoutIds = true };
        await using var conductor = Conductor(codex.Adapter, kimi.Adapter);
        var withMark = await LeftSessionAsync(conductor, "codex", "First");
        var withoutMarks = await LeftSessionAsync(conductor, "kimi", "First");
        codex.DropNativeTurns(withMark, 1);   // an empty or unreadable history: the mark is gone, nothing comes back
        kimi.DropNativeTurns(withoutMarks, 1);

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, (await SeenAsync(conductor, withMark)).Texts);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, (await SeenAsync(conductor, withoutMarks)).Texts);
        Assert.AreEqual(0, conductor.Feed(withMark).Journal.KeptHistories().Count, "nothing imported again");
        Assert.AreEqual(0, conductor.Feed(withoutMarks).Journal.KeptHistories().Count);
    }

    [TestMethod]
    public async Task AMarkTheAgentNoLongerHas_ButAHistoryThatStillHoldsTheJournal_OnlyAppends()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        conductor.Feed(id).Journal.NativeMark = "a-turn-it-forgot"; // replayed from the start
        var outside = codex.AddNativeTurn(id, "Outside", "Done outside");

        var (texts, updates) = await SeenAsync(conductor, id);

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside" }, texts);
        Assert.IsFalse(updates.Any(u => Origin(u) == "notice"), "no notice: the journal is the start of the history");
        Assert.AreEqual(0, conductor.Feed(id).Journal.KeptHistories().Count);
        Assert.AreEqual(outside, conductor.Feed(id).Journal.NativeMark);
    }

    [TestMethod]
    public async Task AHistoryRewrittenOutside_IsImportedAgain_WithANotice_AndTheEarlierJournalKept()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        await PromptAndLeaveAsync(conductor, id, "Second");
        var firstId = (await SeenAsync(conductor, id)).Updates.Single(u => (string?)u["content"]?["text"] == "First")["messageId"]!.GetValue<string>();
        await conductor.CleanupsIdleAsync();
        codex.DropNativeTurns(id, 1); // rolled back in Codex: the mark's turn is gone
        var instead = codex.AddNativeTurn(id, "Instead", "Another answer");

        var (texts, updates) = await SeenAsync(conductor, id);

        StringAssert.StartsWith(texts[0], "user: [Gorynych: codex's own history of this session no longer holds");
        Assert.AreEqual("notice", Origin(updates[0]));
        Assert.AreEqual("historyRewritten", (string?)updates[0]["_meta"]?[GorynychProtocol.MetaNotice]);
        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Instead", "agent: Another answer" }, texts[1..]);
        Assert.AreEqual(firstId, (string?)updates.Single(u => (string?)u["content"]?["text"] == "First")["messageId"], "a message that is still there keeps its ID");
        var kept = conductor.Feed(id).Journal.KeptHistories();
        Assert.AreEqual(1, kept.Count);
        StringAssert.Contains(File.ReadAllText(kept[0]), "Second", "the earlier journal is kept");
        Assert.AreEqual(instead, conductor.Feed(id).Journal.NativeMark);
    }

    [TestMethod]
    public async Task AnAgentThatCannotReadItsHistory_LeavesTheJournalAsItIs()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true, HistoryUnreadable = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done outside");

        var texts = (await SeenAsync(conductor, id)).Texts;

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok" }, texts);
        Assert.AreEqual("t1", conductor.Feed(id).Journal.NativeMark);
    }

    [TestMethod]
    public async Task AnAgentWithoutMarks_IsAlignedByText_AlsoAfterACompaction_AndImportedAgainAfterAnUndo()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true) { LoadsWithoutIds = true };
        await using var conductor = Conductor(kimi.Adapter);
        var id = await LeftSessionAsync(conductor, "kimi", "First");
        await PromptAndLeaveAsync(conductor, id, "Second"); // reopened with its load: its own turns are not added again
        kimi.AddNativeTurn(id, "Outside", "Done outside");
        kimi.CompactNatively(id, keep: 2); // its replay is now a summary, Second and Outside

        var texts = (await SeenAsync(conductor, id)).Texts;

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Second", "agent: ok", "user: Outside", "agent: Done outside" }, texts);

        await conductor.CleanupsIdleAsync();
        kimi.DropNativeTurns(id, 1); // an undo in the Kimi CLI: Outside is gone
        var (after, updates) = await SeenAsync(conductor, id);
        Assert.AreEqual("notice", Origin(updates[0]));
        CollectionAssert.AreEqual(new[] { "agent: Summary of the earlier work.", "user: Second", "agent: ok" }, after[1..]);
    }

    [TestMethod]
    public async Task ATextThatRepeats_IsNotTakenForTheSameTurn_SoNoTurnIsSkipped()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true) { LoadsWithoutIds = true };
        await using var conductor = Conductor(kimi.Adapter);
        var id = await LeftSessionAsync(conductor, "kimi", "Start");
        await PromptAndLeaveAsync(conductor, id, "continue");
        kimi.AddNativeTurn(id, "continue", "Done outside");
        kimi.CompactNatively(id, keep: 2); // continue, continue: which one is the journal's?

        var (texts, updates) = await SeenAsync(conductor, id);

        Assert.AreEqual("notice", Origin(updates[0]), "ambiguous: imported again rather than a turn lost");
        CollectionAssert.AreEqual(new[] { "agent: Summary of the earlier work.", "user: continue", "agent: ok", "user: continue", "agent: Done outside" }, texts[1..]);
    }

    [TestMethod]
    public async Task UpdatesThatAreNotTurns_DuringAResume_ArePublished()
    {
        var codex = new LifecycleAgent("codex", canDelete: true) { KeepsHistory = true };
        await using var conductor = Conductor(codex.Adapter);
        var id = await LeftSessionAsync(conductor, "codex", "First");
        codex.AddNativeTurn(id, "Outside", "Done outside");
        codex.BeforeResume = async sid => await codex.Adapter.Current!.Update(sid, new SessionInfoUpdate { Title = "Named in Codex" });

        var (texts, updates) = await SeenAsync(conductor, id);

        CollectionAssert.AreEqual(new[] { "user: First", "agent: ok", "user: Outside", "agent: Done outside" }, texts);
        Assert.AreEqual("Named in Codex", conductor.Store.Get(id)?.Title, "the title went through, not into the replay");
    }

    [TestMethod]
    public async Task ALoadOfANeverJournaledSession_ThatItsAgentCannotResume_ShowsNothingInsteadOfFailing()
    {
        // A resume-only agent (Claude, DSH): as before, the history is not worth an error there.
        var claude = new LifecycleAgent("claude", canDelete: false, existing: ["never-journaled"])
        {
            BeforeResume = _ => throw new JsonRpcException(JsonRpcException.InternalError, "cannot open it now"),
        };
        await using var conductor = Conductor(claude.Adapter);

        var (texts, _) = await SeenAsync(conductor, "never-journaled");

        Assert.AreEqual(0, texts.Length);
    }

    // ---------------------------------------------------------------- the plan alone

    static JsonObject Chunk(string kind, string text, string? id = null) =>
        new() { ["sessionUpdate"] = kind, ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }, ["messageId"] = id };

    static JsonObject User(string text, string? id = null) => Chunk("user_message_chunk", text, id);

    static JsonObject Agent(string text, string? id = null) => Chunk("agent_message_chunk", text, id);

    static string[] Planned(HistoryCatchUp.Plan plan) => Texts(plan.Updates);

    [TestMethod]
    public void AnEmptyText_IsNeverAligned_ButTheOthersAre()
    {
        JsonNode[] journal = [User("a", "j1"), Agent("x", "j2"), User("", "j3"), Agent("y", "j4"), User("b", "j5"), Agent("z", "j6")];
        JsonObject[] replay = [User("a"), Agent("x"), User(""), Agent("y"), User("b"), Agent("z"), User("c"), Agent("w")];

        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Kimi Code");

        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        CollectionAssert.AreEqual(new[] { "user: c", "agent: w" }, Planned(plan));
        Assert.AreEqual(HistoryCatchUp.Kind.Replace,
            HistoryCatchUp.Make([User("", "j1"), Agent("x", "j2")], [User(""), Agent("x"), User("next"), Agent("y")], HistoryCatchUp.Replayed.All, "Kimi Code").Kind,
            "only an empty text: nothing to align by");
    }

    [TestMethod]
    public void AJournalThatEndsWithAnUnansweredPrompt_GetsItsAnswer()
    {
        JsonNode[] journal = [User("a", "j1"), Agent("x", "j2"), User("b", "j3")]; // the service stopped before the answer came
        JsonObject[] replay = [User("a"), Agent("x"), User("b"), Agent("y"), User("c"), Agent("z")];

        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Kimi Code");

        CollectionAssert.AreEqual(new[] { "agent: y", "user: c", "agent: z" }, Planned(plan));
    }

    [TestMethod]
    public void ATurnTakenAgainWithTheSamePrompt_IsNotTakenForTheJournalsOwn()
    {
        // An agent that gives IDs: the last prompt's text is there again, but answered by other messages.
        JsonNode[] journal = [User("a", "u1"), Agent("x", "m1"), User("b", "u2"), Agent("y", "m2")];
        JsonObject[] replay = [User("a", "u1"), Agent("x", "m1"), User("b", "u9"), Agent("other", "m9")];

        Assert.AreEqual(HistoryCatchUp.Kind.Replace, HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Claude Code").Kind);
    }

    [TestMethod]
    public void AKimiTurnWithAToolCall_ReplayedUnderAnotherToolCallId_IsTheSameTurn()
    {
        // Probed with Kimi Code 2.5.2: no message IDs in the replay, and the tool call's ID is another.
        JsonNode[] journal =
        [
            User("Read note.txt", "j1"),
            new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "0:Read_0_bb3e5e8a", ["status"] = "completed", ["title"] = "Read" },
            Agent("kiwi", "j2"),
        ];
        JsonObject[] replay =
        [
            User("Read note.txt"),
            new() { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "1:Read_0_bb3e5e8a", ["status"] = "completed", ["title"] = "Read" },
            Agent("kiwi"),
        ];

        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Kimi Code").Kind);
        var outside = HistoryCatchUp.Make(journal, [.. replay, User("Then"), Agent("ok")], HistoryCatchUp.Replayed.All, "Kimi Code");
        CollectionAssert.AreEqual(new[] { "user: Then", "agent: ok" }, Planned(outside), "a turn made outside after it is added");
    }

    [TestMethod]
    public void AfterAStopInATurn_ThePromptTheJournalHasUnanswered_IsNotAddedAgain()
    {
        // The service stopped while Claude ran the prompt: the mark is from before it, and the
        // transcript has the prompt under its own uuid.
        JsonNode[] journal = [User("a", "j1"), Agent("x", "m1"), User("b", "j3")];

        var plan = HistoryCatchUp.Make(journal, [User("b", "uuid-b"), Agent("y", "m2"), User("c", "uuid-c"), Agent("z", "m3")], HistoryCatchUp.Replayed.AfterMark, "Claude Code");

        CollectionAssert.AreEqual(new[] { "agent: y", "user: c", "agent: z" }, Planned(plan));
        var answered = HistoryCatchUp.Make([User("a", "j1"), Agent("x", "m1"), User("b", "j3"), Agent("y", "m2")],
            [User("b", "uuid-b2"), Agent("again", "m4")], HistoryCatchUp.Replayed.AfterMark, "Claude Code");
        CollectionAssert.AreEqual(new[] { "user: b", "agent: again" }, Planned(answered), "an answered prompt sent again outside is a turn of its own");
        var notFirst = HistoryCatchUp.Make(journal, [Agent("y", "m2"), User("b", "uuid-b")], HistoryCatchUp.Replayed.AfterMark, "Claude Code");
        CollectionAssert.AreEqual(new[] { "agent: y", "user: b" }, Planned(notFirst), "only the replay's first message is the prompt again");
    }

    [TestMethod]
    public void OnlyAnAppendThatMissesAPartOfTheHistory_IsTrimmed()
    {
        JsonNode[] journal = [User("a", "u1"), Agent("x", "m1")];

        Assert.IsTrue(HistoryCatchUp.Make(journal, [User("c", "u3"), Agent("z", "m3")], HistoryCatchUp.Replayed.AfterMark, "Codex", dropped: true).Trimmed,
            "after the mark: what was dropped came right after it");
        Assert.IsTrue(HistoryCatchUp.Make([], [User("c", "u3"), Agent("z", "m3")], HistoryCatchUp.Replayed.All, "Codex", dropped: true).Trimmed,
            "a first import of the history's end");
        var aligned = HistoryCatchUp.Make(journal, [User("a", "u1"), Agent("x", "m1"), User("c", "u3"), Agent("z", "m3")], HistoryCatchUp.Replayed.All, "Codex", dropped: true);
        Assert.AreEqual((HistoryCatchUp.Kind.Append, false), (aligned.Kind, aligned.Trimmed), "aligned: what was dropped came before what the journal has");
        Assert.IsFalse(HistoryCatchUp.Make(journal, [User("a", "u1"), Agent("x", "m1")], HistoryCatchUp.Replayed.AfterMark, "Codex", dropped: true).Trimmed,
            "nothing to add");
    }

    [TestMethod]
    public void AToolCallTheJournalOnlyStarted_AlignedByItsId_GetsTheUpdateThatEndsIt()
    {
        JsonNode[] journal =
        [
            User("a", "u1"),
            new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["status"] = "in_progress", ["title"] = "ls" }, // the service stopped here
        ];
        JsonObject[] replay =
        [
            User("a", "u1"),
            new() { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["status"] = "in_progress", ["title"] = "ls" },
            new() { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t1", ["status"] = "completed" },
            Agent("listed", "m1"),
        ];

        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.All, "Codex");

        Assert.AreEqual("aligned by ID", plan.Why);
        CollectionAssert.AreEqual(new[] { "tool_call_update t1 completed", "agent_message_chunk  " },
            plan.Updates.Select(u => $"{(string?)u["sessionUpdate"]} {(string?)u["toolCallId"]} {(string?)u["status"]}").ToArray());
    }

    [TestMethod]
    public void AToolCallTheJournalOnlyStarted_GetsTheUpdateThatEndsIt()
    {
        JsonNode[] journal =
        [
            new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["status"] = "in_progress", ["title"] = "ls" },
            new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t2", ["status"] = "in_progress", ["title"] = "pwd" },
            new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t2", ["status"] = "completed" },
        ];
        JsonObject[] replay =
        [
            new() { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t1", ["status"] = "completed" },
            new() { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t2", ["status"] = "completed", ["title"] = "pwd" },
        ];

        var plan = HistoryCatchUp.Make(journal, replay, HistoryCatchUp.Replayed.AfterMark, "Codex");

        Assert.AreEqual("t1", (string?)plan.Updates.Single()["toolCallId"], "t1's end is new; t2 the journal has done already");
    }

    [TestMethod]
    public void OnlyASystemReminderTheAgentPutFirst_IsCutOff()
    {
        JsonObject[] replay =
        [
            User("<system-reminder>\nPlan mode is the exception.\n</system-reminder>", "r1"),
            User("<system-reminder>a note</system-reminder>\nThe real question", "r2"),
            User("Explain the <system-reminder> tag in this file", "r3"),
        ];

        var plan = HistoryCatchUp.Make([User("a", "j1"), Agent("x", "j2")], replay, HistoryCatchUp.Replayed.AfterMark, "Kimi Code");

        CollectionAssert.AreEqual(new[] { "user: The real question", "user: Explain the <system-reminder> tag in this file" }, Planned(plan));
    }

    [TestMethod]
    public void NativeChunksOfOneMessage_AreMergedWhenTheJournalCompacts()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), SessionJournal.FileNameFor("s1")), 16);
        for (var i = 0; i < 17; i++) // one past its limit: it compacts
        {
            var chunk = Agent($"part{i} ", "msg_1");
            chunk["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = "native" };
            journal.Append(chunk);
        }

        var read = journal.ReadAll();
        var merged = read[0];

        StringAssert.StartsWith((string?)merged["content"]?["text"], "part0 part1 ");
        Assert.AreEqual("native", (string?)merged["_meta"]?[GorynychProtocol.MetaOrigin]);
        // The newest quarter stays apart, for a client that resumes after one of them.
        Assert.AreEqual(1 + 16 / 4, read.Count);
        Assert.AreEqual("part13 ", (string?)read[1]["content"]?["text"]);
        Assert.AreEqual(13, SessionJournal.PositionOf(merged), "a merged entry stands where its last part stood");
        Assert.AreEqual(14, SessionJournal.PositionOf(read[1]));
    }

    [TestMethod]
    public void TheMark_IsKeptNextToTheJournal_WrittenWithAReplacement_AndGoesWithIt()
    {
        var dir = TestDirs.New();
        var path = Path.Combine(dir, SessionJournal.FileNameFor("s1"));
        var journal = new SessionJournal(path, 100);
        journal.Append(User("hi", "j1"));
        journal.NativeMark = "turn-7";

        Assert.AreEqual("turn-7", new SessionJournal(path, 100).NativeMark, "read again after a restart");
        var at = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++) journal.Replace([Agent($"v{i}", $"m{i}")], at, mark: $"turn-{10 + i}", trimmed: false); // the same millisecond
        Assert.AreEqual("turn-14", new SessionJournal(path, 100).NativeMark, "written with the replacement");
        Assert.AreEqual(SessionJournal.KeptHistoryCount, journal.KeptHistories().Count, "the last three earlier journals, none overwritten");
        StringAssert.Contains(File.ReadAllText(journal.KeptHistories()[^1]), "v3");

        journal.Delete();
        Assert.IsNull(new SessionJournal(path, 100).NativeMark);
        Assert.AreEqual(0, journal.KeptHistories().Count);
    }
}
