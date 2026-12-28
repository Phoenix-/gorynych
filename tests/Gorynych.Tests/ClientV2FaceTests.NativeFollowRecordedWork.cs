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
    [DataRow("claude-acp", "GORYNYCH_BENCH_CLAUDE", false)]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", true)]
    public async Task NativeFollowRecordedWork(string name, string variable, bool missingChildren)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires a stopped v2 recording in " + variable);
            return;
        }

        var root = File.ReadAllText(Path.Combine(path, "session-id")).Trim();
        var rows = File.ReadLines(Path.Combine(path, "resume.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.AreEqual(1, rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        Assert.AreEqual(missingChildren, rows.Any(r => (string?)r["sessionUpdate"] == "subagent_update"));
        Assert.IsTrue(rows.Length > 4096 && rows.Any(r => (string?)r["sessionUpdate"] == "tool_call_update"));
        // Keep the entire wire input, including fork cursors. The reader
        // does not expose a fork operation or replay its cursor capability.
        var frames = rows.Select(row => RecordingFrame(root, row)).ToArray();
        var expected = rows.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete")
            .Where(r => (string?)r["sessionUpdate"] != "cursor_update").ToArray();
        int rounds = !missingChildren && int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_BENCH_WORK_ROUNDS"), out var count)
            ? Math.Clamp(count, 1, 25) : 1;
        for (int round = rounds > 1 ? -1 : 0; round < rounds; round++)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = limit.Token;
            var (service, adapter, journal) = RecordedService(name, root, frames);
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
                    Assert.AreEqual(expected.Length + 3, output.Length);
                    Assert.AreEqual("replay_complete", (string?)output[^3].Update["sessionUpdate"]);
                    Assert.IsTrue(JsonNode.DeepEquals(rows[^2], output[^2].Update));
                    Assert.IsTrue(JsonNode.DeepEquals(rows[^1], output[^1].Update));
                    for (int i = 0; i < expected.Length; i++)
                    {
                        if (root != output[i].SessionId || !JsonNode.DeepEquals(expected[i], output[i].Update))
                            Assert.Fail($"Different source update at {i} ({expected[i]["sessionUpdate"]}).");
                    }
                }
                Console.WriteLine($"NATIVE_WORK {name} {round} {frames.Sum(f => f.Length)} {expected.Length} " +
                    Stopwatch.GetElapsedTime(start, end).TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                await VerifyRecordedContinuation(adapter, first, second, root, ct);
            }
            CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
            Assert.IsFalse(File.Exists(journal));
        }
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
