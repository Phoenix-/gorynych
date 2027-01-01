using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use the frozen wire and pre-projection copy for trees, and the complete
    // root export for long histories. Nothing in this test calls an agent.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_TREE", "tree")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_TREE", "tree")]
    [DataRow("claude-acp", "GORYNYCH_BENCH_CLAUDE", "root")]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", "missing")]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", "empty-child-control")]
    public async Task NativeProcessRecordedHistoryChecksEveryAddress(string name, string variable, string shape)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var home = TestDirs.New();
        var replay = new RecordedReplay(variable, shape, home);
        string root = replay.Root;
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        await using var lab = new ProcessLab(name, home, root) { Recording = replay.PathOnDisk };
        await lab.StartAsync("read", ct);
        await using (var ordinary = await lab.ClientAsync("read", true, ct))
        await using (var direct = await lab.ClientAsync("read", false, ct))
        {
            await lab.ListAsync(ordinary, ct);
            var start = Stopwatch.GetTimestamp();
            if (replay.Incomplete)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.Resume(root, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => direct.Resume(root, ct));
                Assert.IsEmpty(ordinary.Routed);
                Assert.IsEmpty(direct.Routed);
            }
            else
            {
                await ordinary.Resume(root, ct);
                // The adapter may send its last state or usage after replying.
                await LinkHarness.Until(() => replay.Current(ordinary), "recorded state", 15000).WaitAsync(ct);
                await direct.Resume(root, ct);
                await LinkHarness.Until(() => replay.Current(direct), "joined state", 15000).WaitAsync(ct);
                foreach (var reader in new[] { ordinary, direct })
                {
                    Assert.IsTrue(reader.Routed.All(r => replay.Addresses.Contains(r.Address)));
                    replay.Check(reader, name, reader == ordinary);
                }
            }
            Console.WriteLine($"NATIVE_PROCESS {name} shape={shape} bytes={new FileInfo(replay.PathOnDisk).Length} " +
                $"rows={ordinary.Routed.Count}/{direct.Routed.Count} declared={replay.Children} " +
                $"markers={replay.Markers} elapsedMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} evidence={home}");
            await lab.CheckHostAsync(direct, 1, ct);
        }
        await lab.StopAsync(false);
        Assert.HasCount(replay.Incomplete ? 2 : 1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/new"));
        lab.CheckDisk(replay.Sentinels());
    }

    // Exercise two real, frozen sources on the same connection. The fake
    // starts alternating their packets only once it has both requests.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "CLAUDE", "root")]
    [DataRow("codex-acp", "CODEX", "missing")]
    [DataRow("codex-acp", "CODEX", "empty-child-control")]
    public Task NativeProcessDiscoveryRecordedPair(string name, string adapter, string shape) =>
        RecordedPairAsync(name, adapter, shape, treeWriter: null);

    // Check the whole retained view before submitting one synthetic turn.
    // The test double handles prompt only for its configured primary root.
    // None of these input files is a target for writes.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "CLAUDE", "root", false)]
    [DataRow("claude-acp", "CLAUDE", "root", true)]
    [DataRow("codex-acp", "CODEX", "missing", true)]
    [DataRow("codex-acp", "CODEX", "empty-child-control", true)]
    public Task NativeProcessRecordedPilotPair(string name, string adapter, string shape, bool treeWriter) =>
        RecordedPairAsync(name, adapter, shape, treeWriter);

    static async Task RecordedPairAsync(string name, string adapter, string shape, bool? treeWriter)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var home = TestDirs.New();
        var history = new RecordedReplay($"GORYNYCH_BENCH_{adapter}", shape, home);
        var tree = new RecordedReplay($"GORYNYCH_RECORDED_{adapter}_TREE", "tree", home);
        Assert.IsFalse(history.Addresses.Intersect(tree.Addresses).Any());
        var sample = new DiscoveryCase(home) { First = history.Root, Second = tree.Root };
        sample.Pages();
        var mode = treeWriter is null ? ReadMany : PilotMode;
        var (primary, secondary) = treeWriter is true ? (tree, history) : (history, tree);
        File.WriteAllText(Path.Combine(home, "root.txt"), primary.Root);
        File.WriteAllText(Path.Combine(home, "overlap"), "");
        await using var lab = new ProcessLab(name, home, primary.Root)
        {
            OtherRoots = [secondary.Root], Recording = primary.PathOnDisk, TreeRecording = secondary.PathOnDisk,
            PilotWriters = [primary.Root], PilotViewers = [secondary.Root],
        };
        await lab.StartAsync(mode, ct);
        await using (var ordinary = await lab.ClientAsync(mode, true, ct))
        await using (var direct = await lab.ClientAsync(mode, false, ct))
        {
            var start = Stopwatch.GetTimestamp();
            Task first = history.Incomplete
                ? Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.Resume(history.Root, ct))
                : ordinary.Resume(history.Root, ct);
            await Task.WhenAll(first, direct.Resume(tree.Root, ct));
            await LinkHarness.Until(() => tree.Current(direct), "child state", 15000).WaitAsync(ct);
            Assert.IsTrue(direct.Routed.All(r => tree.Addresses.Contains(r.Address)));
            int prefix = 0;
            if (history.Incomplete && treeWriter is not null)
            {
                prefix = history.CheckFailedPrefix(ordinary);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(ordinary, history.Root, ct));
                Assert.IsEmpty(lab.Calls("session/prompt"));
            }
            else if (history.Incomplete) Assert.IsEmpty(ordinary.Routed);
            else Assert.IsTrue(ordinary.Routed.All(r => history.Addresses.Contains(r.Address)));

            await ordinary.Resume(tree.Root, ct);
            if (!history.Incomplete) await direct.Resume(history.Root, ct);
            foreach (var reader in new[] { ordinary, direct })
            {
                await LinkHarness.Until(() => tree.Current(reader) && (history.Incomplete || history.Current(reader)),
                    "independent replay tails", 15000).WaitAsync(ct);
                Assert.IsTrue(reader.Routed.Skip(reader == ordinary ? prefix : 0).All(r => tree.Addresses.Contains(r.Address) ||
                    !history.Incomplete && history.Addresses.Contains(r.Address)));
                tree.Check(reader, name, reader == ordinary);
                if (!history.Incomplete) history.Check(reader, name, reader == ordinary);
            }
            Console.WriteLine($"NATIVE_PAIR {name} shape={shape} rows={ordinary.Routed.Count}/{direct.Routed.Count} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} evidence={home}");
            await lab.CheckHostAsync(direct, 1, ct);
            if (treeWriter is not null)
            {
                Assert.IsFalse(primary.Incomplete);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(ordinary, secondary.Root, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => direct.Rpc.SendRequestAsync("session/prompt",
                    Keyed(primary.Root, "pilot-key", PilotText), ct));
                Assert.IsEmpty(lab.Calls("session/prompt"));
                var id = await PilotSend(ordinary, primary.Root, ct);
                foreach (var reader in new[] { ordinary, direct })
                {
                    // Recorded messages may have an empty header and continue in chunks.
                    // Only the two fresh messages have the test agent's single-block shape.
                    await LinkHarness.Until(() => reader.Routed.Any(r => (string?)r.Update["messageId"] == "answer-" + id),
                        "answer after recorded history", 15000).WaitAsync(ct);
                    foreach (var (expected, kind, text) in new[] { (id, "user_message", PilotText),
                        ("answer-" + id, "agent_message", "reply-" + id) })
                    {
                        var row = reader.Routed.Single(r => (string?)r.Update["messageId"] == expected);
                        Assert.AreEqual(primary.Root, row.Address);
                        Assert.AreEqual(kind, (string?)row.Update["sessionUpdate"]);
                        Assert.AreEqual(text, (string?)row.Update["content"]![0]!["text"]);
                    }
                }
            }
        }
        await lab.StopAsync(false);
        lab.CheckDisk([.. history.Sentinels(), .. tree.Sentinels(), PilotText]);
        var opens = lab.Calls("session/resume");
        // Only the small child tree fits the pilot's shared prefix. A
        // second reader of the large root needs a new adapter replay.
        string[] wanted = treeWriter is not null && !history.Incomplete
            ? [history.Root, tree.Root, history.Root] : [history.Root, tree.Root];
        CollectionAssert.AreEquivalent(wanted, opens.Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.AreEqual(1, opens.Select(c => (int)c["pid"]!).Distinct().Count());
        if (treeWriter is null) Assert.IsEmpty(lab.Calls("session/prompt"));
        else Assert.AreEqual(primary.Root, (string?)lab.Calls("session/prompt").Single()["params"]?["sessionId"]);
        foreach (var method in new[] { "session/new", "session/cancel" }) Assert.IsEmpty(lab.Calls(method));
    }

    sealed class RecordedReplay
    {
        internal readonly string Root, PathOnDisk;
        internal readonly bool Incomplete;
        internal int Children => declared.Count;
        internal int Markers => marked.Count;
        internal IEnumerable<string> Addresses => expected.Keys;
        readonly string shape;
        readonly Dictionary<string, List<JsonObject>> expected = new(StringComparer.Ordinal);
        readonly List<string> order = [];
        readonly HashSet<string> marked = new(StringComparer.Ordinal), declared = new(StringComparer.Ordinal);

        internal RecordedReplay(string variable, string shape, string home, int pass = 1)
        {
            this.shape = shape;
            bool tree = shape == "tree";
            var path = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(path))
                Assert.Inconclusive("Requires an offline recording in " + variable);
            var recording = PathOnDisk = Path.Combine(path, tree ? $"wire-{pass}.jsonl" : "resume.jsonl");
            var root = Root = tree ? (string)JsonNode.Parse(File.ReadLines(recording).First())!["sessionId"]!
                : File.ReadAllText(Path.Combine(path, "session-id")).Trim();
            if (tree)
            {
                var reply = File.ReadLines(recording).Select(s => JsonNode.Parse(s)!.AsObject()).Single(r => r.ContainsKey("reply"));
                Assert.IsTrue((string?)reply["reply"] == "session/resume" && (bool)reply["ok"]!);
            }
            var source = tree ? Path.Combine(path, $"source-{pass}.jsonl") : recording;
            foreach (var line in File.ReadLines(source))
            {
                var row = JsonNode.Parse(line)!.AsObject();
                var id = tree ? (string)row["sessionId"]! : root;
                if (tree) Assert.IsTrue(id == root ? row["owner"] is null : (string?)row["owner"] == root);
                var update = tree ? row["update"]!.AsObject() : row;
                var kind = (string)update["sessionUpdate"]!;
                if (kind == "cursor_update") continue;
                if (!marked.Contains(id)) order.Add(id);
                if (kind == "replay_complete") Assert.IsTrue(marked.Add(id));
                if (kind is "tool_call_update" or "subagent_update" or "terminal_update") update.Remove("capabilities");
                if (kind == "subagent_update")
                {
                    declared.Add((string)update["sessionId"]!);
                    if (!marked.Contains(id)) update.Remove("state");
                }
                if (!expected.TryGetValue(id, out var updates)) expected[id] = updates = [];
                updates.Add(update);
            }
            Assert.IsTrue(marked.Contains(root));
            if (tree)
            {
                Assert.HasCount(1, declared);
                CollectionAssert.AreEquivalent(declared.Append(root).ToArray(), marked.ToArray());
            }
            else Assert.IsGreaterThan(4096, expected[root].Count);
            if (shape == "empty-child-control")
            {
                // Same root bytes as the rejected export. Only the scripted
                // upstream supplies four explicitly empty child histories.
                Assert.HasCount(4, declared);
                var children = declared.Order(StringComparer.Ordinal).ToArray();
                File.WriteAllLines(Path.Combine(home, "empty-children.txt"), children);
                order.InsertRange(order.Count - 1, children);
                foreach (var child in children)
                {
                    Assert.IsTrue(marked.Add(child));
                    expected.Add(child, [new JsonObject { ["sessionUpdate"] = "replay_complete" }]);
                }
            }
            Incomplete = !declared.IsSubsetOf(marked);
            Assert.AreEqual(shape == "missing", Incomplete);
        }

        // Include late messages and tool calls on every address.
        internal string[] Sentinels() => expected.Values.SelectMany(rows => rows)
            .SelectMany(row => new[] { (string?)row["messageId"], (string?)row["toolCallId"] })
            .OfType<string>().Where(id => id.Length > 10).Distinct(StringComparer.Ordinal).ToArray();

        internal int CheckFailedPrefix(ProcessReader reader)
        {
            // The scripted export has no end for its children. The pilot
            // can have forwarded a strict prefix, never a successful open.
            var rows = reader.Routed.ToArray();
            Assert.IsTrue(rows.Length > 0 && rows.Length < expected[Root].Count);
            for (int i = 0; i < rows.Length; i++)
            {
                Assert.AreEqual(Root, rows[i].Address);
                Assert.IsFalse(Marker(rows[i].Update));
                Assert.IsTrue(JsonNode.DeepEquals(expected[Root][i], rows[i].Update), $"Different prefix patch at {i}.");
            }
            return rows.Length;
        }

        internal void Check(ProcessReader reader, string name, bool bridge)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            var replayOrder = new List<string>();
            foreach (var (address, update) in reader.Routed.Where(r => expected.ContainsKey(r.Address)))
            {
                Assert.IsTrue(marked.Contains(address));
                if (!done.Contains(address)) replayOrder.Add(address);
                if (Marker(update)) done.Add(address);
            }
            Assert.IsTrue(order.SequenceEqual(replayOrder), "Replay order changed across sessions.");
            foreach (var (id, updates) in expected)
            {
                var output = reader.Routed.Where(r => r.Address == id).Select(r => r.Update).ToArray();
                var marker = updates.FindIndex(Marker);
                if (shape == "empty-child-control" && id != Root) Assert.AreEqual(0, marker);
                else Assert.IsGreaterThan(0, marker);
                Assert.AreEqual(1, output.Count(Marker));
                Assert.AreEqual(marker, Array.FindIndex(output, Marker));
                for (int i = 0; i <= marker; i++)
                    Assert.IsTrue(JsonNode.DeepEquals(updates[i], output[i]), $"Different replay patch at {i}.");
                // Current session attributes can be folded for a later reader.
                // Retain every history patch and compare the resulting fields.
                var tail = output.Skip(marker + 1).ToArray();
                Assert.IsTrue(tail.All(row => (string?)row["sessionUpdate"] is "session_info_update"
                    or "state_update" or "subagent_update" or "config_option_update" or "usage_update" or "notice"));
                Assert.IsTrue(JsonNode.DeepEquals(RecordedInfo(updates.Skip(marker + 1)), RecordedInfo(tail)));
                Console.WriteLine($"NATIVE_TAIL {name} bridge={bridge} root={id == Root} " +
                    $"history={marker} {string.Join(',', tail.Select(r => (string?)r["sessionUpdate"]))}");
            }
        }

        static bool Marker(JsonObject row) => (string?)row["sessionUpdate"] == "replay_complete";

        internal bool Current(ProcessReader reader)
        {
            foreach (var (id, updates) in expected)
            {
                var current = reader.Routed.Where(r => r.Address == id).Select(r => r.Update).SkipWhile(u => !Marker(u)).Skip(1).ToArray();
                var reference = updates.SkipWhile(u => !Marker(u)).Skip(1);
                foreach (var kind in new[] { "state_update", "subagent_update", "config_option_update", "usage_update" })
                {
                    bool Matches(JsonObject row) => (string?)row["sessionUpdate"] == kind;
                    if (!JsonNode.DeepEquals(reference.LastOrDefault(Matches), current.LastOrDefault(Matches))) return false;
                }
            }
            return true;
        }
    }
}
