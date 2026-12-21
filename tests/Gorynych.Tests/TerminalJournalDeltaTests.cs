using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class TerminalJournalDeltaTests
{
    static JsonObject Row(string snapshot, string part, bool delta = true) => new()
    {
        ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t",
        ["_meta"] = new JsonObject
        {
            ["terminal_output"] = new JsonObject { ["terminal_id"] = "t", ["data"] = snapshot },
            ["gorynych/terminalProjection"] = new JsonObject { ["data"] = part, ["delta"] = delta },
        },
    };

    [TestMethod]
    public void StreamSizeAtRealCompactionThreshold()
    {
        var updates = Enumerable.Range(1, 1545).Select(i => (JsonNode)Row(new string('x', i * 38), new string('x', 38))).ToArray();
        var baselinePath = Path.Combine(TestDirs.New(), "baseline.jsonl");
        var compactPath = Path.Combine(TestDirs.New(), "compact.jsonl");
        var baseline = new SessionJournal(baselinePath, 3000);
        var compact = new SessionJournal(compactPath, 3000) { WriteTerminalDeltas = true };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        baseline.AppendMany(updates.Select(row => row.DeepClone()).ToArray());
        var baselineTime = clock.ElapsedMilliseconds;
        clock.Restart();
        compact.AppendMany(updates.Select(row => row.DeepClone()).ToArray());
        var compactTime = clock.ElapsedMilliseconds;
        var baselineBytes = new FileInfo(baselinePath).Length;
        var compactBytes = new FileInfo(compactPath).Length;
        Console.WriteLine($"terminal profile: baseline={baselineBytes} bytes/{baselineTime} ms compact={compactBytes} bytes/{compactTime} ms");
        Assert.IsTrue(compactBytes < baselineBytes / 4);
        Assert.AreEqual(1545 * 38, ((string)compact.ReadAll()[^1]["_meta"]!["terminal_output"]!["data"]!).Length);
    }

    [TestMethod]
    public void EscapedTerminalBytesTriggerCompaction()
    {
        var chunk = string.Concat(Enumerable.Repeat("xxx\n\nxx\n\nxx\n", 2))[..20];
        var updates = Enumerable.Range(1, 1545).Select(i => (JsonNode)Row(string.Concat(Enumerable.Repeat(chunk, i)), chunk)).ToArray();
        var path = Path.Combine(TestDirs.New(), "escaped.jsonl");
        var journal = new SessionJournal(path, 3000) { WriteTerminalDeltas = true };
        var attempts = 0;
        journal.CompactionForTests = () => attempts++;
        journal.AppendMany(updates);
        Assert.AreEqual(1, attempts);
        Assert.IsTrue(new FileInfo(path).Length < 2_000_000);
        Assert.AreEqual(string.Concat(Enumerable.Repeat(chunk, 1545)), (string?)journal.ReadAll()[^1]["_meta"]?["terminal_output"]?["data"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompactionRetainsSnapshotsAcrossTrimAndResume(bool v2)
    {
        var path = Path.Combine(TestDirs.New(), "terminal.jsonl");
        var journal = new SessionJournal(path, 20, v2, 500, 30000) { WriteTerminalDeltas = true };
        for (var i = 1; i <= 30; i++) journal.Append(Row(new string('x', i * 94), new string('x', 94)));
        var rows = journal.ReadAll();
        Assert.IsTrue(journal.Trimmed);
        Assert.IsTrue(rows.Count > 1);
        foreach (var row in rows)
        {
            var position = SessionJournal.PositionOf(row);
            Assert.AreEqual(new string('x', checked((int)position * 94)), (string?)row["_meta"]?["terminal_output"]?["data"]);
        }
        var start = SessionJournal.PositionOf(rows[0]);
        Assert.AreEqual(rows.Count - 1, journal.ReadAfter(start).Count);
        Assert.IsTrue(File.ReadAllText(path).Contains("gorynych/journalTerminalDelta"));
        var reopened = new SessionJournal(path, 20);
        Assert.AreEqual((string?)rows[^1]["_meta"]?["terminal_output"]?["data"], (string?)reopened.ReadAll()[^1]["_meta"]?["terminal_output"]?["data"]);
    }

    [TestMethod]
    public void ByteTrimRebasesTheFirstRetainedDelta()
    {
        var path = Path.Combine(TestDirs.New(), "bytes.jsonl");
        var journal = new SessionJournal(path, 1000, false, 500, 3000) { WriteTerminalDeltas = true };
        for (var i = 1; i <= 18; i++) journal.Append(Row(new string('x', i * 94), new string('x', 94)));
        Assert.IsTrue(journal.Trimmed);
        var rows = journal.ReadAll();
        Assert.IsTrue(rows.Count > 0);
        foreach (var row in rows)
            Assert.AreEqual(new string('x', checked((int)SessionJournal.PositionOf(row) * 94)), (string?)row["_meta"]?["terminal_output"]?["data"]);
        Assert.AreEqual(new string('x', 18 * 94), (string?)journal.CaptureReplay().V1().Last()["_meta"]?["terminal_output"]?["data"]);
    }

    [TestMethod]
    public void FreshReplaySeedsTrimmedBaseOnce()
    {
        var first = Row(new string('x', 188), new string('x', 94));
        var tracker = new ReplayTerminalBase();
        var v1 = (JsonObject)tracker.Apply(first, false);
        SessionFeed.ProjectTerminalOutput(v1, true);
        Assert.AreEqual(188, ((string)v1["_meta"]!["terminal_output"]!["data"]!).Length);
        var second = (JsonObject)tracker.Apply(Row(new string('x', 282), new string('x', 94)), false);
        SessionFeed.ProjectTerminalOutput(second, true);
        Assert.AreEqual(94, ((string)second["_meta"]!["terminal_output_delta"]!["data"]!).Length);
        var v2 = (JsonObject)new ReplayTerminalBase().Apply(first, true);
        var output = V2ClientProjection.Terminals(v2).Single(row => row["output"] is not null);
        Assert.AreEqual(188, Convert.FromBase64String((string)output["output"]!["data"]!).Length);
        var noProjection = Row("base", "unused");
        noProjection["_meta"]!["gorynych/terminalProjection"] = null;
        var nullBase = (JsonObject)new ReplayTerminalBase().Apply(noProjection, false);
        SessionFeed.ProjectTerminalOutput(nullBase, true);
        Assert.AreEqual("base", (string?)nullBase["_meta"]?["terminal_output"]?["data"]);
        var ordinary = Row("abc", "abc");
        Assert.AreSame(ordinary, new ReplayTerminalBase().Apply(ordinary, true));
        var newCall = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t" };
        tracker.Apply(newCall, false);
        var reused = (JsonObject)tracker.Apply(first, false);
        SessionFeed.ProjectTerminalOutput(reused, true);
        Assert.AreEqual(188, ((string)reused["_meta"]!["terminal_output"]!["data"]!).Length);
    }

    [TestMethod]
    public void CodecPreservesReplacementAndReusedToolBoundary()
    {
        var writer = new JournalTerminalDelta();
        var reader = new JournalTerminalDelta();
        foreach (var row in new[] { Row("abc", "abc"), Row("abcdef", "def"), Row("z", "z", false),
            new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t" }, Row("zz", "z") })
        {
            var expected = row.DeepClone();
            var stored = writer.Write(row.DeepClone());
            var actual = reader.Read(stored);
            Assert.IsTrue(JsonNode.DeepEquals(expected, actual));
        }
    }

    [TestMethod]
    public void CodecSeparatesRoutesAndLegacyDeltas()
    {
        var writer = new JournalTerminalDelta();
        var reader = new JournalTerminalDelta();
        var a = Row("abc", "abc");
        var b = Row("XYZ", "XYZ");
        b["_meta"]![SubagentRouting.MetaSession] = "child";
        var c = Row("abcd", "d");
        var d = Row("XYZ!", "!");
        d["_meta"]![SubagentRouting.MetaSession] = "child";
        foreach (var row in new[] { a, b, c, d })
        {
            var stored = writer.Write(row.DeepClone());
            if (ReferenceEquals(row, c) || ReferenceEquals(row, d))
                Assert.IsNotNull(stored["_meta"]?["gorynych/journalTerminalDelta"]);
            Assert.IsTrue(JsonNode.DeepEquals(row, reader.Read(stored)));
        }
    }

    [TestMethod]
    public void ReplacementRebasesItsOwnTerminalSequence()
    {
        var path = Path.Combine(TestDirs.New(), "replace.jsonl");
        var journal = new SessionJournal(path, 20, false, 500, 30000) { WriteTerminalDeltas = true };
        for (var i = 1; i <= 25; i++) journal.Append(Row(new string('a', i * 10), new string('a', 10)));
        var replacement = Enumerable.Range(1, 24).Select(i => (JsonNode)Row(new string('b', i * 10), new string('b', 10))).ToArray();
        journal.Replace(replacement, DateTimeOffset.UtcNow, null, false);
        var rows = journal.ReadAll();
        Assert.IsTrue(rows.Count > 0);
        Assert.AreEqual(new string('b', 240), (string?)rows[^1]["_meta"]?["terminal_output"]?["data"]);
        Assert.AreEqual((string?)rows[0]["_meta"]?["terminal_output"]?["data"],
            (string?)new SessionJournal(path, 20).ReadAll()[0]["_meta"]?["terminal_output"]?["data"]);
    }

    [TestMethod]
    public void TriggerCountsCandidatesRatherThanUnrelatedJournalBytes()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "trigger.jsonl"), 1000, false, 10000, 100000)
            { WriteTerminalDeltas = true };
        var rewrites = 0;
        journal.CompactionForTests = () => rewrites++;
        journal.Append(new JsonObject { ["sessionUpdate"] = "notice", ["message"] = new string('z', 40000) });
        for (var i = 0; i < 20; i++) journal.Append(Row("abcdefghij", "j"));
        Assert.AreEqual(0, rewrites);
        journal.Append(Row(new string('x', 10000), "x"));
        Assert.AreEqual(1, rewrites);
        for (var i = 0; i < 20; i++) journal.Append(Row("abcdefghij", "j"));
        Assert.AreEqual(1, rewrites);
    }

    [TestMethod]
    public void ExistingJournalIsEligibleAfterWriterIsEnabled()
    {
        var path = Path.Combine(TestDirs.New(), "old.jsonl");
        var journal = new SessionJournal(path, 1000, false, 1200, 100000);
        for (var i = 1; i <= 20; i++) journal.Append(Row(new string('x', i * 10), new string('x', 10)));
        Assert.IsFalse(File.ReadAllText(path).Contains("gorynych/journalTerminalDelta"));
        var reopened = new SessionJournal(path, 1000, false, 1200, 100000) { WriteTerminalDeltas = true };
        reopened.Append(Row(new string('x', 210), new string('x', 10)));
        Assert.IsTrue(File.ReadAllText(path).Contains("gorynych/journalTerminalDelta"));
        Assert.AreEqual(new string('x', 210), (string?)reopened.ReadAll()[^1]["_meta"]?["terminal_output"]?["data"]);
    }

    [TestMethod]
    public void UntrustedDeltaMarkerWithoutBaseDoesNotBreakReplay()
    {
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "untrusted.jsonl"), 100);
        var row = JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t","_meta":{"terminal_output_delta":{"terminal_id":"t","data":"x"},"gorynych/journalTerminalDelta":{"delta":true}}}""")!;
        journal.Append(row);
        Assert.IsNotNull(journal.ReadAll().Single());
        Assert.IsNotNull(journal.CaptureReplay().V1().Single());
    }
}
