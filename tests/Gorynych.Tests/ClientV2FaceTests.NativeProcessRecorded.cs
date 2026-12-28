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
        bool tree = shape == "tree";
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires an offline recording in " + variable);
            return;
        }
        var recording = Path.Combine(path, tree ? "wire-1.jsonl" : "resume.jsonl");
        var root = tree ? (string)JsonNode.Parse(File.ReadLines(recording).First())!["sessionId"]!
            : File.ReadAllText(Path.Combine(path, "session-id")).Trim();
        if (tree)
        {
            var reply = File.ReadLines(recording).Select(s => JsonNode.Parse(s)!.AsObject()).Single(r => r.ContainsKey("reply"));
            Assert.IsTrue((string?)reply["reply"] == "session/resume" && (bool)reply["ok"]!);
        }
        var expected = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        var order = new List<string>();
        HashSet<string> marked = new(StringComparer.Ordinal), declared = new(StringComparer.Ordinal);
        var source = tree ? Path.Combine(path, "source-1.jsonl") : recording;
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
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var home = TestDirs.New();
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
        bool incomplete = !declared.IsSubsetOf(marked);
        Assert.AreEqual(shape == "missing", incomplete);
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        await using var lab = new ProcessLab(name, home, root) { Recording = recording };
        await lab.StartAsync("read", ct);
        await using (var ordinary = await lab.ClientAsync("read", true, ct))
        await using (var direct = await lab.ClientAsync("read", false, ct))
        {
            await lab.ListAsync(ordinary, ct);
            var start = Stopwatch.GetTimestamp();
            if (incomplete)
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
                await LinkHarness.Until(() => Current(ordinary), "recorded state", 15000).WaitAsync(ct);
                await direct.Resume(root, ct);
                await LinkHarness.Until(() => Current(direct), "joined state", 15000).WaitAsync(ct);
                foreach (var reader in new[] { ordinary, direct })
                {
                    var done = new HashSet<string>(StringComparer.Ordinal);
                    var replayOrder = new List<string>();
                    foreach (var (address, update) in reader.Routed)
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
                        if (shape == "empty-child-control" && id != root) Assert.AreEqual(0, marker);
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
                        Console.WriteLine($"NATIVE_TAIL {name} bridge={reader == ordinary} root={id == root} " +
                            $"history={marker} {string.Join(',', tail.Select(r => (string?)r["sessionUpdate"]))}");
                    }
                }
            }
            Console.WriteLine($"NATIVE_PROCESS {name} shape={shape} bytes={new FileInfo(recording).Length} " +
                $"rows={ordinary.Routed.Count}/{direct.Routed.Count} declared={declared.Count} " +
                $"markers={marked.Count} elapsedMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} evidence={home}");
            await lab.CheckHostAsync(direct, 1, ct);
        }
        await lab.StopAsync(false);
        Assert.HasCount(incomplete ? 2 : 1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/new"));
        // Include late messages and tool calls on every address. Short IDs can
        // also occur in ordinary process logs or SQLite metadata.
        var sentinels = expected.Values.SelectMany(rows => rows)
            .SelectMany(row => new[] { (string?)row["messageId"], (string?)row["toolCallId"] })
            .OfType<string>().Where(id => id.Length > 10).Distinct(StringComparer.Ordinal).ToArray();
        lab.CheckDisk(sentinels);

        static bool Marker(JsonObject row) => (string?)row["sessionUpdate"] == "replay_complete";

        bool Current(ProcessReader reader)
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
