using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalComparisonTests
{
    [TestMethod]
    public void FreshReplayUsesOriginalPositionsWhenPrimaryCompactsFirst()
    {
        var (primary, shadow) = Paths();
        var input = new JournalFactCheck(freshReplay: true);
        input.Primary(1, Chunk("a"));
        input.Primary(2, Chunk("b"));
        Write(primary, (2, Chunk("ab")));
        var writer = new JournalUpdateFormat.Writer();
        Write(shadow, (1, writer.Encode(Chunk("a"))), (2, writer.Encode(Chunk("b"))));
        var snapshots = JournalComparison.Compare(new(primary, 100), new(shadow, 100), paired: true);
        Assert.AreEqual("partial", snapshots.Facts?.Status);
        Assert.IsTrue(snapshots.ReplayMatches);
        var replay = JournalComparison.Compare(new(primary, 100), new(shadow, 100), paired: true, replayInput: input);
        Assert.IsTrue(replay.Equivalent, replay.Detail);
        Assert.AreEqual(2, replay.Facts?.Checked);
    }

    [TestMethod]
    [DataRow("path")]
    [DataRow("operation")]
    [DataRow("planId")]
    [DataRow("extra")]
    public void PairedFactsCatchChangesMaskedByDiffAndPlanDowngrade(string field)
    {
        var (primary, shadow) = Paths();
        var plan = new JsonObject { ["sessionUpdate"] = "plan", ["entries"] = new JsonArray() };
        Write(primary, (1, Tool()), (2, plan));
        var writer = new JournalUpdateFormat.Writer();
        var rows = File.ReadLines(primary).Select(line => writer.Encode(JsonNode.Parse(line)!.AsObject())).ToArray();
        if (field is "path" or "operation") rows[0]["content"]![0]!["changes"]![0]![field] = "private";
        else rows[1]["plan"]![field] = "private";
        File.WriteAllLines(shadow, rows.Select(row => row.ToJsonString()));
        var result = JournalComparison.Compare(new(primary, 100), new(shadow, 100), paired: true);
        Assert.IsTrue(result.ReplayMatches);
        Assert.IsFalse(result.Equivalent);
        Assert.AreEqual("mismatch", result.Facts?.Status);
    }

    [TestMethod]
    public void PairedCoverageDistinguishesSeedOnlyUnpairedAndReconstructedSteer()
    {
        var (primary, shadow) = Paths();
        var steer = Chunk("inserted");
        steer["sessionUpdate"] = "user_message_chunk";
        steer["_meta"] = new JsonObject { [GorynychProtocol.MetaSteered] = true };
        Write(primary, (1, steer));
        File.Copy(primary, shadow);
        JournalComparison.Result Compare() => JournalComparison.Compare(new(primary, 100), new(shadow, 100), paired: true);
        var seed = Compare();
        Assert.IsFalse(seed.Equivalent);
        Assert.AreEqual("no-v2", seed.Facts?.Status);
        var row = new JournalUpdateFormat.Writer().Encode(steer);
        Write(shadow, (1, row));
        var reconstructed = Compare();
        Assert.IsTrue(reconstructed.ReplayMatches);
        Assert.AreEqual("missing-evidence", reconstructed.Facts?.Status);
        Write(shadow, (2, row));
        var shifted = Compare();
        Assert.IsFalse(shifted.Equivalent);
        Assert.AreEqual("partial", shifted.Facts?.Status);
    }

    [TestMethod]
    [DataRow("companion")]
    [DataRow("generated")]
    [DataRow("evidence")]
    [DataRow("id")]
    [DataRow("missing")]
    [DataRow("key")]
    [DataRow("reason")]
    [DataRow("marker")]
    [DataRow("participants")]
    public void PairedFactsAreCheckedBeforeLegacyProjection(string fault)
    {
        var (primary, shadow) = Paths();
        var prompt = Chunk("prompt");
        prompt["sessionUpdate"] = "user_message_chunk";
        prompt["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "p" };
        var steer = Chunk("steer", "insertion");
        steer["sessionUpdate"] = "user_message_chunk";
        steer["_meta"] = new JsonObject { [GorynychProtocol.MetaSteered] = true };
        var end = Boundary("ended");
        end["_meta"]![GorynychProtocol.MetaStopReason] = "cancelled";
        var message = new JsonObject
        {
            ["sessionUpdate"] = "session_message", ["senderSessionId"] = "a",
            ["recipientSessionId"] = "b", ["messageId"] = "m", ["content"] = new JsonArray()
        };
        Write(primary, (1, prompt), (2, Chunk("reply", null)), (3, steer), (4, end), (5, message));
        var writer = new JournalUpdateFormat.Writer();
        var rows = File.ReadLines(primary).Select(line => writer.Encode(JsonNode.Parse(line)!.AsObject(),
            new JournalUpdateFormat.InsertionDetails(JournalUpdateFormat.InsertionEvidence.Recovered, "private"))).ToArray();
        JournalComparison.Result Compare()
        {
            File.WriteAllLines(shadow, rows.Select(row => row.ToJsonString()));
            return JournalComparison.Compare(new(primary, 100), new(shadow, 100), paired: true);
        }
        var good = Compare();
        Assert.IsTrue(good.Equivalent, good.Detail);
        Assert.AreEqual(new JournalFactCheck.Summary(5, 0, 2, 1, 1, 1, 1, null), good.Facts);
        const string marker = JournalUpdateFormat.Marker;
        var format = rows[2][marker]!.AsObject();
        switch (fault)
        {
            case "companion": rows[0][marker]!.AsObject().Remove("turnState"); break;
            case "generated": rows[1]["messageId"] = "private"; break;
            case "evidence": format["insertion"]!["evidence"] = "private"; break;
            case "id": format["insertion"]!["messageId"] = "private"; break;
            case "missing": format.Remove("insertion"); break;
            case "key": format["insertion"]!.AsObject().Remove("evidence"); break;
            case "reason": rows[3]["stopReason"] = "private"; break;
            case "marker": rows[4].Remove(marker); break;
            case "participants": rows[4]["senderSessionId"] = "private"; break;
        }
        var bad = Compare();
        Assert.IsFalse(bad.Equivalent);
        Assert.AreEqual("mismatch", bad.Status);
        Assert.IsNotNull(bad.Facts?.Error);
        Assert.IsFalse(bad.Detail!.Contains("private", StringComparison.Ordinal));
        if (fault != "participants") Assert.IsTrue(bad.ReplayMatches);
    }

    [TestMethod]
    public void OnlySupersededWholeToolFieldsMayBeAbsent()
    {
        var (primary, shadow) = Paths();
        var compact = Tool();
        compact.Remove("content");
        var replacement = ToolUpdate();
        replacement["content"] = new JsonArray();
        Write(primary, (1, Tool()), (2, replacement));
        Write(shadow, (1, compact), (2, replacement));
        AssertStatus(primary, shadow, "equivalent");
        AssertStatus(shadow, primary, "equivalent");
        Write(shadow, (1, compact), (2, ToolUpdate()));
        AssertStatus(primary, shadow, "mismatch");

        // A new call reusing the same ID cannot supersede the first call.
        Write(primary, (1, Tool()), (2, Tool()));
        Write(shadow, (1, compact), (2, Tool()));
        AssertStatus(primary, shadow, "mismatch");
        SubagentRouting.SetSession(replacement, "other");
        Write(primary, (1, Tool()), (2, replacement));
        Write(shadow, (1, compact), (2, replacement));
        AssertStatus(primary, shadow, "mismatch");
    }

    [TestMethod]
    public void CompactedHostChunksNeedTheSameFinalHostAndSequence()
    {
        var (primary, shadow) = Paths();
        static JsonObject Stamped(string text, string stamp)
        {
            var row = Chunk(text);
            row["_meta"] = new JsonObject { [GorynychProtocol.MetaHostSeq] = stamp };
            return row;
        }
        Write(primary, (1, Stamped("a", "h/1")), (2, Stamped("b", "h/2")));
        Write(shadow, (2, Stamped("ab", "h/2")));
        AssertStatus(primary, shadow, "equivalent");
        AssertStatus(shadow, primary, "equivalent");
        foreach (var stamp in new[] { "h/1", "other/2" })
        {
            Write(shadow, (2, Stamped("ab", stamp)));
            Assert.AreEqual(false, JournalComparison.Compare(new(primary, 100), new(shadow, 100)).ReplayMatches);
        }
        Write(shadow, (1, Stamped("a", "h/0")), (2, Stamped("b", "h/2")));
        AssertStatus(primary, shadow, "mismatch");
    }

    [TestMethod]
    public void MixedFormatReplayAndChangedTextChunkingAreEquivalent()
    {
        var (primary, shadow) = Paths();
        var v1 = new SessionJournal(primary, 100, writeV2Records: false);
        var v2 = new SessionJournal(shadow, 100, writeV2Records: true);
        v1.AppendMany([Boundary("started"), Chunk("hello "), Chunk("world"), Tool(), ToolUpdate(), Boundary("ended")]);
        v2.AppendMany([Boundary("started"), Chunk("hello world"), Tool()]);
        new SessionJournal(shadow, 100, writeV2Records: false).Append(ToolUpdate());
        v2.Append(Boundary("ended"));

        Assert.IsTrue(File.ReadAllText(shadow).Contains(JournalUpdateFormat.Marker, StringComparison.Ordinal));
        AssertStatus(v1, v2, "equivalent");
        var paired = JournalComparison.Compare(v1, v2, paired: true);
        Assert.AreEqual("mismatch", paired.Status);
        Assert.IsTrue(paired.ReplayMatches);
        Assert.AreEqual(4, paired.ShadowV2Rows);
        Assert.AreEqual(1L, paired.FirstV2Position);
    }

    [TestMethod]
    public void ExplainsPositionGapsUsingCompactedTextAndSupersededCommands()
    {
        var (primary, shadow) = Paths();
        Write(primary, (1, Commands("old")), (2, Chunk("one")), (3, Chunk("two")), (4, Commands("current")), (5, Tool()));
        Write(shadow, (3, Chunk("onetwo")), (4, Commands("current")), (5, Tool()));

        AssertStatus(primary, shadow, "equivalent");
        AssertStatus(shadow, primary, "equivalent");
        AssertStatus(shadow, shadow, "gap");
    }

    [TestMethod]
    [DataRow("messageId")]
    [DataRow("route")]
    [DataRow("turn")]
    [DataRow("toolId")]
    [DataRow("toolResult")]
    [DataRow("metadata")]
    [DataRow("order")]
    [DataRow("lag")]
    [DataRow("extra")]
    public void DetectsLogicalDifferencesWithoutExportingPayload(string fault)
    {
        var (primary, shadow) = Paths();
        var v1 = new SessionJournal(primary, 100, writeV2Records: false);
        var v2 = new SessionJournal(shadow, 100, writeV2Records: true);
        v1.AppendMany([Boundary("started"), Chunk("private transcript"), Tool(), ToolUpdate(), Boundary("ended")]);
        var candidate = new List<JsonNode> { Boundary("started"), Chunk("private transcript"), Tool(), ToolUpdate(), Boundary("ended") };
        switch (fault)
        {
            case "messageId": candidate[1]["messageId"] = "another"; break;
            case "route": SubagentRouting.SetSession(candidate[1].AsObject(), "another"); break;
            case "turn": candidate[4]["_meta"]![GorynychProtocol.MetaPromptId] = "another"; break;
            case "toolId": candidate[2]["toolCallId"] = "another"; break;
            case "toolResult": candidate[3]["rawOutput"] = "private result"; break;
            case "metadata": candidate[3]["_meta"]!.AsObject().Remove("example/null"); break;
            case "order": (candidate[2], candidate[3]) = (candidate[3], candidate[2]); break;
            case "lag": candidate.RemoveAt(4); break;
            case "extra": candidate.Add(Boundary("ended")); break;
        }
        v2.AppendMany(candidate);
        var result = AssertStatus(v1, v2, "mismatch");
        Assert.IsFalse(result.Detail!.Contains("private", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AnonymousChunksRemainSeparate()
    {
        var (primary, shadow) = Paths();
        var v1 = new SessionJournal(primary, 100, writeV2Records: false);
        var v2 = new SessionJournal(shadow, 100, writeV2Records: true);
        v1.AppendMany([Chunk("one", null), Chunk("two", null)]);
        v2.Append(Chunk("onetwo", null));
        AssertStatus(v1, v2, "mismatch");
    }

    [TestMethod]
    [DataRow(false, "retention")]
    [DataRow(true, "mismatch")]
    public void TrimmedJournalStillComparesCommonReplay(bool changed, string status)
    {
        var (primary, shadow) = Paths();
        Write(primary, (1, Boundary("started")), (2, Chunk("answer")), (3, Tool()), (4, Boundary("ended")));
        Write(shadow, (2, Chunk(changed ? "different" : "answer")), (3, Tool()), (4, Boundary("ended")));
        File.WriteAllText(shadow + ".trimmed", "");
        AssertStatus(primary, shadow, status);
        AssertStatus(shadow, primary, status);
    }

    [TestMethod]
    public void SameRetainedRowsWithAnUnexplainedHoleDoNotPass()
    {
        var (primary, shadow) = Paths();
        Write(primary, (1, Boundary("started")), (3, Boundary("ended")));
        File.Copy(primary, shadow);
        AssertStatus(primary, shadow, "gap");
        var result = JournalComparison.Compare(new SessionJournal(primary, 100), new SessionJournal(shadow, 100));
        Assert.AreEqual(true, result.ReplayMatches);
        Assert.IsFalse(result.Equivalent);
    }

    [TestMethod]
    public void ComplementaryHolesInEqualTextRunsDoNotProveCoverage()
    {
        var (primary, shadow) = Paths();
        Write(primary, (1, Chunk("one")), (3, Chunk("two")));
        Write(shadow, (2, Chunk("one")), (3, Chunk("two")));
        AssertStatus(primary, shadow, "gap");
    }

    [TestMethod]
    public void TerminalDeltasAreComparedAsReconstructedSnapshots()
    {
        var (primary, shadow) = Paths();
        static JsonObject Output(string text, string suffix) => new()
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "tool",
            ["_meta"] = new JsonObject
            {
                ["terminal_output"] = new JsonObject { ["terminal_id"] = "terminal", ["data"] = text },
                ["gorynych/terminalProjection"] = new JsonObject { ["data"] = suffix, ["delta"] = true },
            },
        };
        var start = Output("one", "one");
        var end = Output("onetwo", "two");
        var encoder = new JournalTerminalDelta();
        encoder.Observe(start);
        var encoded = encoder.Write(end.DeepClone()).AsObject();
        Assert.IsTrue(encoded["_meta"]!.AsObject().ContainsKey(JournalTerminalDelta.Marker));
        Write(primary, (1, start), (2, end));
        Write(shadow, (1, start.DeepClone().AsObject()), (2, encoded));
        AssertStatus(primary, shadow, "equivalent");
    }

    [TestMethod]
    [DataRow("{\"private\":", false)]
    [DataRow("{broken private row}", true)]
    [DataRow("{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"1\"}}", true)]
    [DataRow("{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"},\"_gorynychJournal\":{\"version\":99}}", true)]
    [DataRow("{\"sessionUpdate\":\"tool_call_update\",\"toolCallId\":\"t\",\"_meta\":{\"gorynych/position\":\"2\",\"terminal_output_delta\":{\"terminal_id\":\"t\",\"data\":\"private\"},\"gorynych/journalTerminalDelta\":{}}}", true)]
    public void IncompleteOrUnreadableRowsDoNotPassOrTriggerRepair(string row, bool newline)
    {
        var (primary, shadow) = Paths();
        Write(primary, (1, Chunk("answer")));
        File.AppendAllText(primary, row + (newline ? "\n" : ""));
        File.Copy(primary, shadow);
        var original = File.ReadAllBytes(primary);

        var result = AssertStatus(primary, shadow, "gap");
        Assert.IsFalse(result.Detail!.Contains("private", StringComparison.Ordinal));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(primary));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(shadow));
        Assert.AreEqual(2, Directory.GetFileSystemEntries(Path.GetDirectoryName(primary)!).Length);
    }

    static (string Primary, string Shadow) Paths()
    {
        var root = TestDirs.New();
        return (Path.Combine(root, "primary.jsonl"), Path.Combine(root, "shadow.jsonl"));
    }

    static void Write(string path, params (long Position, JsonObject Update)[] rows)
    {
        foreach (var (position, row) in rows)
        {
            if (row["_meta"] is not JsonObject) row["_meta"] = new JsonObject();
            row["_meta"]![GorynychProtocol.MetaPosition] = SessionJournal.FormatPosition(position);
        }
        File.WriteAllLines(path, rows.Select(row => row.Update.ToJsonString()));
    }

    static JournalComparison.Result AssertStatus(string primary, string shadow, string status) =>
        AssertStatus(new SessionJournal(primary, 100), new SessionJournal(shadow, 100), status);

    static JournalComparison.Result AssertStatus(SessionJournal primary, SessionJournal shadow, string status)
    {
        var result = JournalComparison.Compare(primary, shadow);
        Assert.AreEqual(status, result.Status, result.Detail);
        Assert.AreEqual(status == "equivalent", result.Equivalent);
        return result;
    }

    static JsonObject Chunk(string text, string? id = "message") => new()
    {
        ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    static JsonObject Boundary(string mark) => new()
    {
        ["sessionUpdate"] = "session_info_update",
        ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgentTurn] = mark, [GorynychProtocol.MetaPromptId] = "prompt" },
    };

    static JsonObject Tool() => JsonNode.Parse(
        """{"sessionUpdate":"tool_call","toolCallId":"tool","title":"Edit","_meta":{"example/seen":true},"content":[{"type":"diff","path":"file","oldText":"old","newText":"new"}]}""")!.AsObject();

    static JsonObject ToolUpdate() => JsonNode.Parse(
        """{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed","rawOutput":"result","_meta":{"example/null":null}}""")!.AsObject();

    static JsonObject Commands(string name) => new()
    {
        ["sessionUpdate"] = "available_commands_update",
        ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = name, ["description"] = "A command" }),
    };
}
