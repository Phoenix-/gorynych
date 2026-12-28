using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Reject a root-only export of a tree. The child markers are missing
    // even if the tool, title and session-directed rows look complete.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_BENCH_CLAUDE", "recorded")]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", "missing")]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", "empty-child-control")]
    public async Task NativeFollowRecordedWork(string name, string variable, string mode)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires a stopped v2 recording in " + variable);
            return;
        }

        var root = File.ReadAllText(Path.Combine(path, "session-id")).Trim();
        var rows = File.ReadLines(Path.Combine(path, "resume.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.AreEqual(1, rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        var children = rows.Where(r => (string?)r["sessionUpdate"] == "subagent_update")
            .Select(r => (string)r["sessionId"]!).Distinct().ToArray();
        Assert.AreEqual(mode == "recorded", children.Length == 0);
        bool missingChildren = mode == "missing";
        Assert.IsTrue(rows.Length > 4096 && rows.Any(r => (string?)r["sessionUpdate"] == "tool_call_update"));
        // Keep the entire wire input, including fork cursors. The reader
        // does not expose a fork operation or replay its cursor capability.
        var frames = rows.Select(row => RecordingFrame(root, row)).ToList();
        if (mode == "empty-child-control")
        {
            // Explicitly synthetic upstream control for the same large
            // payload. No client, host or transcript fabricates a marker.
            var index = Array.FindIndex(rows, row => (string?)row["sessionUpdate"] == "replay_complete");
            frames.InsertRange(index, children.Select(id =>
                RecordingFrame(id, new JsonObject { ["sessionUpdate"] = "replay_complete" })));
        }
        var input = frames.ToArray();
        var expected = rows.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete")
            .Where(r => (string?)r["sessionUpdate"] != "cursor_update").ToArray();
        foreach (var row in expected)
        {
            if ((string?)row["sessionUpdate"] is "tool_call_update" or "subagent_update" or "terminal_update")
                row.Remove("capabilities");
            if ((string?)row["sessionUpdate"] == "subagent_update") row.Remove("state");
        }
        int rounds = !missingChildren && int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_BENCH_WORK_ROUNDS"), out var count)
            ? Math.Clamp(count, 1, 25) : 1;
        for (int round = rounds > 1 ? -1 : 0; round < rounds; round++)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = limit.Token;
            var (service, adapter, journal) = RecordedService(name, root, input);
            await using var release = service;
            await using var first = await ConnectAsync(service, 2, ct, agent: name);
            await using var second = await ConnectAsync(service, 2, ct, agent: name);
            Task<JsonNode?> Open(V2Wire wire) => wire.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            var start = Stopwatch.GetTimestamp();
            if (missingChildren)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Open(first));
                Assert.IsEmpty(first.RoutedRows);
                Assert.IsEmpty(service.Feed(root).Clients());
            }
            else
            {
                await Task.WhenAll(Open(first), Open(second));
                var end = Stopwatch.GetTimestamp();
                foreach (var reader in new[] { first, second })
                {
                    var output = reader.RoutedRows.ToArray();
                    var markers = output.Where(r => (string?)r.Update["sessionUpdate"] == "replay_complete")
                        .Select(r => r.SessionId).ToArray();
                    CollectionAssert.AreEquivalent(children.Append(root).ToArray(), markers);
                    Assert.IsTrue(output.Where(r => r.SessionId != root)
                        .All(r => (string?)r.Update["sessionUpdate"] == "replay_complete"));
                    Assert.AreEqual("replay_complete", (string?)output[expected.Length].Update["sessionUpdate"]);
                    Assert.AreEqual("replay_complete", (string?)output[expected.Length + children.Length].Update["sessionUpdate"]);
                    var current = output.Skip(expected.Length + markers.Length).Select(r => r.Update).ToArray();
                    Assert.IsTrue(current.All(row => (string?)row["sessionUpdate"] is "session_info_update" or "notice" or "state_update"));
                    Assert.IsTrue(JsonNode.DeepEquals(rows[^1], current.Single(row => (string?)row["sessionUpdate"] == "state_update")));
                    Assert.IsTrue(JsonNode.DeepEquals(RecordedInfo(rows), RecordedInfo(current)));
                    for (int i = 0; i < expected.Length; i++)
                    {
                        if (root != output[i].SessionId || !JsonNode.DeepEquals(expected[i], output[i].Update))
                            Assert.Fail($"Different source update at {i} ({expected[i]["sessionUpdate"]}).");
                    }
                }
                Console.WriteLine($"NATIVE_WORK {name} {mode} {round} {frames.Sum(f => f.Length)} {expected.Length} " +
                    Stopwatch.GetElapsedTime(start, end).TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                await VerifyRecordedContinuation(adapter, first, second, root, ct);
            }
            CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
            Assert.IsFalse(File.Exists(journal));
        }
    }

    // Compare the fields visible after the final upsert, regardless of
    // how many session information updates each client needed to apply.
    static JsonObject RecordedInfo(IEnumerable<JsonObject> rows)
    {
        var result = new JsonObject();
        var meta = new JsonObject();
        foreach (var row in rows.Where(row => (string?)row["sessionUpdate"] == "session_info_update"))
        {
            foreach (var (key, value) in row)
            {
                if (key != "_meta") result[key] = value?.DeepClone();
                else if (value is null) meta.Clear();
                else foreach (var (name, patch) in value.AsObject())
                {
                    if (patch is null) meta.Remove(name);
                    else meta[name] = patch.DeepClone();
                }
            }
        }
        result["_meta"] = meta;
        return result;
    }

    static byte[] RecordingFrame(string session, JsonObject update) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["jsonrpc"] = "2.0", ["method"] = "session/update",
        ["params"] = new JsonObject { ["sessionId"] = session, ["update"] = update },
    }.ToJsonString(AcpJson.TextOptions) + "\n");

    static (Conductor, FollowRecording, string) RecordedService(string name, string root, byte[][] frames)
    {
        var dir = TestDirs.New();
        var ingress = new NativeIngress(4096, 8 << 20);
        var adapter = new FollowRecording(name, ingress, frames, root);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "work-follow", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
            NativeHistoryRootForTests = root, FollowNativeHistoryForTests = true, ReplayNativeWorkForTests = true,
        }, [adapter]);
        hosts.Service = service;
        service.Store.Update(root, name, r => { r.Draft = false; r.Cwd = dir; }, durable: true);
        return (service, adapter, Path.Combine(dir, "journal", SessionJournal.FileNameFor(root)));
    }

    static async Task VerifyRecordedContinuation(FollowRecording adapter, V2Wire first, V2Wire second, string root,
        CancellationToken ct)
    {
        var a = first.RoutedRows.Count;
        var b = second.RoutedRows.Count;
        var extra = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"recorded-live","content":{"type":"text","text":"test"}}""");
        await adapter.Source!.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = root, ["update"] = extra,
        });
        await LinkHarness.Until(() => first.RoutedRows.Count > a && second.RoutedRows.Count > b,
            "live traffic after recorded work").WaitAsync(ct);
        Assert.AreEqual(a + 1, first.RoutedRows.Count);
        Assert.AreEqual(b + 1, second.RoutedRows.Count);
        foreach (var wire in new[] { first, second })
        {
            var last = wire.RoutedRows.Last();
            Assert.AreEqual(root, last.SessionId);
            Assert.IsTrue(JsonNode.DeepEquals(extra, last.Update));
        }
    }
}
