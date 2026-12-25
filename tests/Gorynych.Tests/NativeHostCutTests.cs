using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeHostCutTests
{
    static NativeSessionUpdate Row(string json, string id = "r") =>
        new(id, id == "r" ? null : "r", JsonNode.Parse(json)!.AsObject());

    static NativeSessionUpdate State(string state, string id = "r") => new(id, id == "r" ? null : "r",
        new() { ["sessionUpdate"] = "state_update", ["state"] = state, ["background"] = new JsonArray() });

    const string Message = """{"sessionUpdate":"agent_message","messageId":"m","content":[]}""";
    const string Chunk = """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"abc"}}""";
    const string Child = """{"sessionUpdate":"subagent_update","sessionId":"child"}""";

    [TestMethod]
    public void SnapshotAndTailMatchUninterruptedRootAndChildAfterEviction()
    {
        var stream = new NativeIngress(9, 4096);
        var source = new List<NativeSessionUpdate>();
        void Add(NativeSessionUpdate row) { source.Add(row); stream.Append(row); }
        var start = stream.BeforeNew();
        Add(State("running"));
        Add(Row(Message));
        stream.Created("r", start);
        Add(Row(Chunk));
        Add(Row(Child));
        Assert.IsNull(stream.Capture("r"));
        Add(State("idle", "child"));
        Add(Row(Message, "child"));
        Add(Row(Chunk, "child"));
        for (var i = 0; i < 12; i++) Add(State(i % 2 == 0 ? "idle" : "running"));
        stream.Forget("unrelated");
        Assert.IsTrue(stream.Read("r").Gap);
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Add(Row(Chunk, "child"));
        Add(State("idle"));
        var tail = stream.Read("r", cut.End);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(2, tail.Updates);
        static Dictionary<string, string> Fold(IEnumerable<NativeSessionUpdate> rows)
        {
            var result = new Dictionary<string, string>();
            foreach (var row in rows)
            {
                var id = row.SessionId;
                var patch = row.Update;
                switch ((string?)patch["sessionUpdate"])
                {
                    case "state_update": result[id] = (string)patch["state"]!; break;
                    case "subagent_update": result[(string)patch["sessionId"]! + "/parent"] = id; break;
                    case "agent_message": result[id + "/m"] = ""; break;
                    case "agent_message_chunk": result[id + "/m"] += (string)patch["content"]!["text"]!; break;
                    default: Assert.Fail(); break;
                }
            }
            return result;
        }
        CollectionAssert.AreEquivalent(Fold(source).ToArray(), Fold(cut.Rows.Concat(tail.Updates)).ToArray());
        cut.Rows[0].Update.Clear();
        Assert.AreEqual("agent_message", (string?)stream.Capture("r")!.Rows[0].Update["sessionUpdate"]);
        stream.Forget("r");
        Assert.IsNull(stream.Capture("r"));
    }

    [TestMethod]
    public void BackgroundTerminalBytesAndExitStraddleTheCut()
    {
        var stream = new NativeIngress(6, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","cwd":null}"""));
        stream.Append(Row("""{"sessionUpdate":"terminal_output_chunk","terminalId":"t","data":"//4A"}"""));
        for (var i = 0; i < 8; i++)
            stream.Append(Row("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}"""));
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Assert.HasCount(3, cut.Rows);
        Assert.AreEqual("//4A", (string?)cut.Rows[1].Update["data"]);
        Assert.AreEqual("t", (string?)cut.Rows[2].Update["background"]![0]!["terminalId"]);
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","exitStatus":{"exitCode":0}}"""));
        Assert.IsNull(stream.Capture("r"), "terminal still listed after exit");
        stream.Append(State("idle"));
        var tail = stream.Read("r", cut.End);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(2, tail.Updates);
        Assert.AreEqual(0, (int?)tail.Updates[0].Update["exitStatus"]!["exitCode"]);
        Assert.IsNotNull(stream.Capture("r"));
    }

    // Diagnostic only. A capture does not prove that the window started at session/new.
    [TestMethod]
    public void CapturedWindowPreservesEntitiesAndLatestState()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_NATIVE_CUT_PROBE") is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Set GORYNYCH_NATIVE_CUT_PROBE to a native capture database.");
            return;
        }
        using var db = StorageDatabase.OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT adapter, root, connection, session_id, owner, history, interval, patch
            FROM native_patches ORDER BY adapter, root, connection, next_position, ordinal
            """;
        using var reader = cmd.ExecuteReader();
        (string, string, string)? current = null;
        NativeIngress? stream = null;
        var entities = new List<NativeSessionUpdate>();
        var states = new Dictionary<string, NativeSessionUpdate>();
        int total = 0, supported = 0, count = 0;
        void Check()
        {
            if (stream is null || current is not { } scope) return;
            total++;
            if (stream.Capture(scope.Item2) is not { } cut) return;
            supported++;
            Assert.HasCount(entities.Count + states.Count, cut.Rows);
            for (var i = 0; i < cut.Rows.Count; i++)
            {
                var actual = cut.Rows[i];
                var expected = i < entities.Count ? entities[i] : states[actual.SessionId];
                Assert.IsTrue(expected.SessionId == actual.SessionId && expected.OwnerSessionId == actual.OwnerSessionId &&
                    expected.ForegroundInterval == actual.ForegroundInterval && expected.History == actual.History &&
                    JsonNode.DeepEquals(expected.Update, actual.Update));
            }
        }
        while (reader.Read())
        {
            var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            if (current != key)
            {
                Check();
                current = key;
                stream = new NativeIngress(4096, 8 * 1024 * 1024);
                stream.Created(key.Item2, stream.BeforeNew());
                entities.Clear();
                states.Clear();
            }
            count++;
            var row = new NativeSessionUpdate(reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                JsonNode.Parse(reader.GetString(7))!.AsObject())
            {
                History = reader.GetBoolean(5),
                ForegroundInterval = reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6))
            };
            stream!.Append(row);
            if ((string?)row.Update["sessionUpdate"] == "state_update") states[row.SessionId] = row;
            else entities.Add(row);
        }
        Check();
        Console.WriteLine($"Captured {count} rows, supported {supported}/{total} windows.");
        Assert.IsGreaterThan(0, supported);
    }

    [TestMethod]
    public void NativeReadRejectsOrdinaryPullAndUnprovenBases()
    {
        var stream = new NativeIngress(8, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(State("idle"));
        var gap = stream.Read("r").Next;
        var pull = NativeHostRead.Reply(stream, "r", new());
        Assert.IsNull(NativeHostRead.DecodeBase(pull, gap));
        var reply = NativeHostRead.Reply(stream, "r", new() { ["capture"] = true });
        Assert.IsNull(NativeHostRead.Decode(reply, "r", null));
        Assert.IsNotNull(NativeHostRead.DecodeBase(reply, gap));
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap with { Root = "other" }));
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap with { Connection = Guid.NewGuid() }));
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap with { Position = gap.Position + 1 }));
        var payload = reply["_meta"]!["gorynych/nativeBase"]!.AsObject();
        payload["diagnosticAfter"] = 1L;
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap));
        payload.Remove("diagnosticAfter");
        var row = reply["_meta"]!["gorynych/nativeBase"]!["rows"]![0]!;
        row["history"] = true;
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap));
        row["history"] = false;
        row["update"] = JsonNode.Parse(Work);
        Assert.IsNull(NativeHostRead.DecodeBase(reply, gap));
    }

    [TestMethod]
    public void LateOrDuplicateMarkerCannotValidateHistory()
    {
        foreach (bool late in new[] { true, false })
        {
            var stream = new NativeIngress(12, 4096);
            var accept = stream.BeginReplay("r");
            stream.Append(Row(Message) with { History = true });
            if (!late) stream.Append(Row(End));
            accept();
            stream.Append(Row(End));
            Assert.IsNull(stream.ReadReplay("r"));
            Assert.IsNull(stream.Read("r").DiagnosticAfter);
            Assert.AreEqual(NativeIngress.ResumeCoverage.Unconfirmed, stream.InspectResume("r"));
        }
    }

    const string End = """{"sessionUpdate":"replay_complete"}""";

    [TestMethod]
    public void ResumeCoverageStopsAtAcceptanceAndCannotAuthorizeBase()
    {
        var stream = new NativeIngress(12, 8192);
        NativeIngress.ResumeCoverage Probe(string[] history, params NativeSessionUpdate[] live)
        {
            var accept = stream.BeginReplay("r");
            foreach (var json in history) stream.Append(Row(json) with { History = true });
            stream.Append(Row(End));
            foreach (var row in live) stream.Append(row);
            accept();
            stream.Append(State("idle")); // Too late to complete this resume.
            Assert.IsNull(stream.Capture("r"));
            return stream.InspectResume("r");
        }
        Assert.AreEqual(NativeIngress.ResumeCoverage.Empty, Probe([], State("idle")));
        Assert.AreEqual(NativeIngress.ResumeCoverage.MissingState, Probe([Message]));
        Assert.AreEqual(NativeIngress.ResumeCoverage.MissingBase, Probe([Chunk], State("idle")));
        Assert.AreEqual(NativeIngress.ResumeCoverage.MissingBase, Probe([Monitor, ToolChunk], Row(Work)));
        Assert.AreEqual(NativeIngress.ResumeCoverage.Child, Probe([Message], Row(Child), State("idle")));
        Assert.AreEqual(NativeIngress.ResumeCoverage.Unsupported, Probe([Message], Row(Work)));
        Assert.AreEqual(NativeIngress.ResumeCoverage.RootProjection,
            Probe([Message, Chunk, Monitor], Row(ToolChunk), Row(Work)));
        for (int i = 0; i < 13; i++) stream.Append(State("idle"));
        Assert.AreEqual(NativeIngress.ResumeCoverage.Evicted, stream.InspectResume("r"));
        Assert.IsNotNull(stream.Read("r").DiagnosticAfter);
        Assert.IsNull(stream.Capture("r"));
    }

    // Synthetic start for projection testing only. Never install a diagnostic suffix.
    [TestMethod]
    public void CapturedDiagnosticTerminalTransitionsMatchUninterruptedProjection()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_NATIVE_CUT_PROBE") is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Set GORYNYCH_NATIVE_CUT_PROBE to a capture database.");
            return;
        }
        using var db = StorageDatabase.OpenReadOnly(path);
        if (StorageDatabase.Scalar(db, "SELECT 1 FROM sqlite_master WHERE name='native_diagnostic_tail'") is null)
        {
            Assert.Inconclusive("No diagnostic segments in this capture.");
            return;
        }
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT adapter,root,connection,resume_position,after_position,next_position,rows_json,incomplete
            FROM native_diagnostic_tail ORDER BY adapter,root,connection,resume_position,next_position
            """;
        using var reader = cmd.ExecuteReader();
        (string, string, string, long)? segment = null;
        NativeIngress? stream = null;
        NativeIngress.HostCut? previous = null;
        long after = 0;
        int segments = 0, rows = 0, listed = 0, compared = 0, exits = 0, unavailable = 0;
        var active = new HashSet<(string Session, string Terminal)>();
        while (reader.Read())
        {
            var root = reader.GetString(1);
            var key = (reader.GetString(0), root, reader.GetString(2), reader.GetInt64(3));
            if (segment != key)
            {
                segment = key;
                segments++;
                after = key.Item4;
                stream = new NativeIngress(8192, 16 * 1024 * 1024);
                stream.Created(root, stream.BeforeNew());
                previous = null;
                active.Clear();
            }
            Assert.IsTrue(reader.GetBoolean(7));
            Assert.AreEqual(after, reader.GetInt64(4));
            after = reader.GetInt64(5);
            foreach (var node in JsonNode.Parse(reader.GetString(6))!.AsArray())
            {
                rows++;
                var id = (string)node!["sessionId"]!;
                var patch = node["update"]!.AsObject();
                stream!.Append(new(id, id == root ? null : root, patch)
                {
                    History = (bool)node["history"]!,
                    ForegroundInterval = (string?)node["interval"] is string interval ? Guid.Parse(interval) : null
                });
                if ((string?)patch["sessionUpdate"] == "terminal_update" && patch["exitStatus"] != null &&
                    active.Remove((id, (string)patch["terminalId"]!))) exits++;
                if ((string?)patch["sessionUpdate"] != "state_update") continue;
                bool background = false;
                if (patch["background"] is JsonArray items)
                    foreach (var item in items)
                        if ((string?)item?["type"] == "terminal")
                        {
                            background = true;
                            if (active.Add((id, (string)item["terminalId"]!))) listed++;
                        }
                var current = stream.Capture(root);
                if (previous != null)
                {
                    var tail = stream.Read(root, previous.End);
                    if (current == null || tail.Gap) unavailable++;
                    else
                    {
                        var restored = NativeIngress.RestoreProjection(previous, tail.Updates);
                        Assert.IsNotNull(restored);
                        Assert.HasCount(current.Rows.Count, restored);
                        for (int i = 0; i < restored.Count; i++)
                        {
                            var expected = current.Rows[i];
                            var actual = restored[i];
                            Assert.IsTrue(expected.SessionId == actual.SessionId && expected.OwnerSessionId == actual.OwnerSessionId &&
                                expected.ForegroundInterval == actual.ForegroundInterval && expected.History == actual.History &&
                                JsonNode.DeepEquals(expected.Update, actual.Update));
                        }
                        compared++;
                    }
                }
                if (background && current == null) unavailable++;
                previous = background ? current : null;
            }
        }
        Console.WriteLine($"Diagnostic segments {segments}, rows {rows}, listed terminals {listed}, exits {exits}, compared {compared}, unavailable {unavailable}.");
        if (listed == 0) Assert.Inconclusive("No listed terminals in this capture.");
        Assert.IsGreaterThan(0, compared);
    }

    [TestMethod]
    public void TerminalExitSurvivesLateBytesAndCapabilityRemoval()
    {
        const string bytes = """{"sessionUpdate":"terminal_output_chunk","terminalId":"t","data":"//4A"}""";
        const string listed = """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}""";
        var stream = new NativeIngress(12, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(Row(bytes));
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","capabilities":{}}"""));
        stream.Append(Row(listed));
        var cut = stream.Capture("r")!;
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","exitStatus":{"exitCode":0}}"""));
        stream.Append(Row(bytes));
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","capabilities":null}"""));
        Assert.IsNull(stream.Capture("r"));
        stream.Append(State("idle"));
        var restored = NativeIngress.RestoreProjection(cut, stream.Read("r", cut.End).Updates);
        Assert.IsNotNull(restored);
        Assert.HasCount(6, restored);
        Assert.AreEqual(0, (int?)restored[2].Update["exitStatus"]!["exitCode"]);
        Assert.AreEqual("//4A", (string?)restored[3].Update["data"]);
        Assert.IsTrue(restored[4].Update.ContainsKey("capabilities"));
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t","exitStatus":null}"""));
        stream.Append(Row(listed));
        Assert.IsNotNull(stream.Capture("r"));
    }

    const string Monitor = """{"sessionUpdate":"tool_call_update","toolCallId":"a","title":"Monitor","status":"in_progress"}""";
    const string Work = """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"tool_call","toolCallId":"a"}]}""";
    const string ToolChunk = """{"sessionUpdate":"tool_call_content_chunk","toolCallId":"a","content":{"type":"content","content":{"type":"text","text":"trace"}}}""";

    [TestMethod]
    public void IdleMonitorSurvivesEvictionAndChildCompletionUntilItsOwnOutcome()
    {
        var stream = new NativeIngress(12, 8192);
        stream.Created("r", stream.BeforeNew());
        var entities = new[] {
            Row(ToolChunk), Row(Monitor), Row(Child), Row(Monitor, "child"),
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"completed"}""", "child"),
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","rawOutput":null,"_meta":{"x":1}}""")
        };
        foreach (var row in entities) stream.Append(row);
        stream.Append(State("idle", "child"));
        for (var i = 0; i < 13; i++) stream.Append(Row(Work));
        Assert.IsTrue(stream.Read("r").Gap);
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Assert.HasCount(entities.Length + 2, cut.Rows);
        for (var i = 0; i < entities.Length; i++)
        {
            Assert.AreEqual(entities[i].SessionId, cut.Rows[i].SessionId);
            Assert.IsTrue(JsonNode.DeepEquals(entities[i].Update, cut.Rows[i].Update));
        }
        Assert.IsTrue(JsonNode.DeepEquals(Row(Work).Update, cut.Rows[^1].Update));
        stream.Append(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"cancelled"}"""));
        stream.Append(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","content":null}"""));
        Assert.IsNull(stream.Capture("r"));
        stream.Append(State("idle"));
        var tail = stream.Read("r", cut.End);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(3, tail.Updates);
        Assert.AreEqual("cancelled", (string?)tail.Updates[0].Update["status"]);
        Assert.IsNotNull(stream.Capture("r"));
    }

    [TestMethod]
    public void ReferencesRequireLocalAnnouncementsAndExplicitStatusResetRestoresPending()
    {
        foreach (var source in new[] { new[] { Row(ToolChunk) }, new[] { Row(Child), Row(Monitor, "child"), State("idle", "child") } })
        {
            var invalid = new NativeIngress(10, 4096);
            invalid.Created("r", invalid.BeforeNew());
            foreach (var row in source) invalid.Append(row);
            invalid.Append(Row(Work));
            Assert.IsNull(invalid.Capture("r"));
        }
        var stream = new NativeIngress(10, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(Row("""{"sessionUpdate":"terminal_update","terminalId":"t"}"""));
        stream.Append(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"failed","content":[{"type":"terminal","terminalId":"t"}]}"""));
        stream.Append(Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":null}"""));
        stream.Append(Row(Work));
        Assert.IsNotNull(stream.Capture("r"));
    }

    [TestMethod]
    public void ChunkFirstAndSessionMetadataRetainOrder()
    {
        var stream = new NativeIngress(10, 4096);
        stream.Created("r", stream.BeforeNew());
        stream.Append(State("running"));
        var rows = new[] { Row("""{"sessionUpdate":"session_info_update","title":"title"}"""),
            Row(Chunk), Row(Message), Row(Chunk), Row("""{"sessionUpdate":"usage_update","size":100,"used":5}"""),
            State("idle") };
        foreach (var row in rows) stream.Append(row);
        var cut = stream.Capture("r");
        Assert.IsNotNull(cut);
        Assert.HasCount(rows.Length, cut.Rows);
        for (var i = 0; i < rows.Length; i++) Assert.IsTrue(JsonNode.DeepEquals(rows[i].Update, cut.Rows[i].Update));
        stream.Append(Row(Chunk.Replace("agent_message", "user_message")));
        Assert.IsNull(stream.Capture("r"));
    }

    [TestMethod]
    public void LostStartInvalidDependenciesAndCapacityCannotProduceBase()
    {
        foreach (var invalid in new[] { Row("""{"sessionUpdate":"tool_call_update"}"""),
            Row("""{"sessionUpdate":"tool_call_update","toolCallId":"a","status":"future"}"""),
            Row("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"a","content":{"type":"terminal","terminalId":"missing"}}"""),
            Row(Message, "child"), Row(Message) with { History = true },
            Row("""{"sessionUpdate":"future"}"""), Row("""{"sessionUpdate":"state_update","state":"idle"}"""),
            Row("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t"}]}""") })
        {
            var stream = new NativeIngress(4, 4096);
            stream.Created("r", stream.BeforeNew());
            stream.Append(invalid);
            stream.Append(State("idle"));
            Assert.IsNull(stream.Capture("r"));
        }
        var lost = new NativeIngress(2, 1024);
        var start = lost.BeforeNew();
        for (var i = 0; i < 3; i++) lost.Append(State("idle"));
        lost.Created("r", start);
        Assert.IsNull(lost.Capture("r"));
        var bytes = new NativeIngress(10, 145);
        bytes.Created("r", bytes.BeforeNew());
        bytes.Append(State("idle"));
        Assert.IsNotNull(bytes.Capture("r"));
        bytes.Append(Row(Message));
        bytes.Append(Row(Chunk));
        Assert.IsNull(bytes.Capture("r"));
        var full = new NativeIngress(2, 1024);
        full.Created("r", full.BeforeNew());
        full.Append(State("idle"));
        full.Append(Row(Message));
        Assert.IsNotNull(full.Capture("r"));
        full.Append(Row(Chunk));
        Assert.IsNull(full.Capture("r"));
    }
}
