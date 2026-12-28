using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use pre-encoded copies of a stopped replay. No CLI, model, UI,
    // prompts, live session or access to the original harness archive.
    sealed class FollowRecording(string name, NativeIngress ingress, byte[][] frames) : IAgentAdapter
    {
        public string Name => name;
        public string DisplayName => Name;
        public readonly ConcurrentQueue<string> Calls = [];
        public JsonRpcConnection? Source;

        public Task<AgentInstance> StartAsync(CancellationToken ct)
        {
            var pipe = new DuplexLink();
            var (input, output) = pipe.AgentEnd;
            var rpc = Source = new JsonRpcConnection(input, output, "recorded v2");
            rpc.RequestHandler = async (request, token) =>
            {
                Calls.Enqueue(request.Method);
                if (request.Method == "initialize") return AdapterReceiptInit();
                if (request.Method == "session/close") return new JsonObject();
                if (request.Method != "session/resume" || (string?)request.Params?["sessionId"] != Session ||
                    (string?)request.Params?["replayFrom"]?["type"] != "start")
                    throw new InvalidOperationException("Unexpected operation on the recording.");
                foreach (var frame in frames) await output.WriteAsync(frame.AsMemory(), token);
                return new JsonObject();
            };
            rpc.Start();
            var (from, to) = pipe.ClientEnd;
            return Task.FromResult(UpstreamV2Adapter.Project(new(from, to, rpc.Completion, rpc.DisposeAsync), name, ingress: ingress));
        }
    }

    sealed class FollowMeasurement
    {
        public long First, Marker, Bytes;
        public readonly ConcurrentQueue<JsonObject> Rows = [];

        public void Observe(V2Wire wire) => wire.Rpc.NotificationHandler = (method, p) =>
        {
            if (method == "session/update" && p?["update"] is JsonObject row && (string?)p["sessionId"] == Session)
            {
                if (Marker == 0) Bytes += wire.Rpc.NotificationFrameBytes;
                if ((string?)row["sessionUpdate"] == "replay_complete") Marker = Stopwatch.GetTimestamp();
                if (First == 0 && (row["content"] is JsonObject part && (string?)part["text"] is { Length: > 0 } ||
                    row["content"] is JsonArray blocks && blocks.Any(b => (string?)b?["text"] is { Length: > 0 })))
                    First = Stopwatch.GetTimestamp();
                Rows.Enqueue(row);
            }
            return Task.CompletedTask;
        };
    }

    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_BENCH_CLAUDE", false)]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", false)]
    [DataRow("claude-acp", "GORYNYCH_BENCH_CLAUDE", true)]
    [DataRow("codex-acp", "GORYNYCH_BENCH_CODEX", true)]
    public async Task NativeFollowRecordedOpen(string name, string variable, bool mixed)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires a stopped v2 recording in " + variable);
            return;
        }

        var raw = File.ReadLines(Path.Combine(path, "resume.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.AreEqual(1, raw.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        var messages = raw.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete")
            .Where(r => (string?)r["sessionUpdate"] is "user_message" or "user_message_chunk" or "agent_message" or "agent_message_chunk")
            .ToArray();
        // Keep only whole plain-text messages. Exclude every patch for an
        // attachment-bearing ID. Never filter the mixed negative control.
        var excluded = messages.Where(r => r["content"] is JsonObject b && (string?)b["type"] != "text" ||
                r["content"] is JsonArray a && a.Any(item => (string?)item?["type"] != "text"))
            .Select(r => (string)r["messageId"]!).ToHashSet();
        var rows = messages.Where(r => !excluded.Contains((string)r["messageId"]!)).ToArray();
        var ids = rows.Select(r => ((string)r["messageId"]!, ((string)r["sessionUpdate"]!).StartsWith("user_", StringComparison.Ordinal)))
            .Distinct().Count();
        Assert.IsGreaterThan(0, ids);
        var frames = mixed ? raw.Select(Encode).ToArray() : rows.Select(Encode).Append(
                Encode(FollowRow("""{"sessionUpdate":"replay_complete"}""")))
            .Append(Encode(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""))).ToArray();
        var rounds = !mixed && int.TryParse(Environment.GetEnvironmentVariable("GORYNYCH_BENCH_ROUNDS"), out var count)
            ? Math.Clamp(count, 1, 50) : 1;
        for (int round = rounds > 1 ? -1 : 0; round < rounds; round++)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = limit.Token;
            var dir = TestDirs.New();
            var ingress = new NativeIngress(4096, 8 << 20);
            var adapter = new FollowRecording(name, ingress, frames);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "recorded-follow", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
                NativeHistoryRootForTests = Session, FollowNativeHistoryForTests = true,
            }, [adapter]);
            hosts.Service = service;
            service.Store.Update(Session, name, r => { r.Draft = false; r.Cwd = dir; }, durable: true);
            await using var first = await ConnectAsync(service, 2, ct, agent: name);
            await using var second = await ConnectAsync(service, 2, ct, agent: name);
            var a = new FollowMeasurement();
            var b = new FollowMeasurement();
            a.Observe(first);
            b.Observe(second);
            var start = Stopwatch.GetTimestamp();
            if (mixed)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(first, ct));
                Assert.IsEmpty(a.Rows);
                Assert.IsEmpty(service.Feed(Session).Clients());
                Assert.IsTrue(raw.Any(r => (string?)r["sessionUpdate"] == "tool_call_update"));
            }
            else
            {
                await Task.WhenAll(FollowLab.Open(first, ct), FollowLab.Open(second, ct));
                var end = Stopwatch.GetTimestamp();
                foreach (var reader in new[] { a, b })
                {
                    Assert.IsTrue(start < reader.First && reader.First <= reader.Marker && reader.Marker <= end);
                    var output = reader.Rows.ToArray();
                    Assert.AreEqual(rows.Length + 2, output.Length);
                    Assert.AreEqual("replay_complete", (string?)output[^2]["sessionUpdate"]);
                    Assert.AreEqual("idle", (string?)output[^1]["state"]);
                    for (int i = 0; i < rows.Length; i++)
                    {
                        var expected = rows[i];
                        var actual = output[i];
                        if ((string?)expected["sessionUpdate"] != (string?)actual["sessionUpdate"] ||
                            (string?)expected["messageId"] != (string?)actual["messageId"] ||
                            expected.ContainsKey("content") != actual.ContainsKey("content") ||
                            !JsonNode.DeepEquals(expected["content"], actual["content"]))
                            Assert.Fail($"Different message patch at {i}.");
                    }
                }
                Assert.AreEqual(a.Bytes, b.Bytes);
                await adapter.Source!.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = Session,
                    ["update"] = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"recorded-live","content":{"type":"text","text":"test"}}"""),
                });
                await LinkHarness.Until(() => a.Rows.Count > rows.Length + 2 && b.Rows.Count > rows.Length + 2,
                    "live row after the recorded boundary").WaitAsync(ct);
                foreach (var reader in new[] { a, b })
                {
                    Assert.AreEqual(rows.Length + 3, reader.Rows.Count);
                    Assert.AreEqual("recorded-live", (string?)reader.Rows.Last()["messageId"]);
                }
                double Ms(long at) => Math.Round(Stopwatch.GetElapsedTime(start, at).TotalMilliseconds, 2);
                Console.WriteLine("NATIVE_FOLLOW " + new JsonObject
                {
                    ["adapter"] = name, ["round"] = round, ["messages"] = ids,
                    ["text_ms"] = Ms(Math.Min(a.First, b.First)), ["both_text_ms"] = Ms(Math.Max(a.First, b.First)),
                    ["both_markers_ms"] = Ms(Math.Max(a.Marker, b.Marker)), ["both_replies_ms"] = Ms(end),
                    ["input_bytes"] = frames.Sum(f => f.Length), ["per_reader_bytes"] = a.Bytes,
                }.ToJsonString());
            }
            CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
            Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(Session))));
        }

        static byte[] Encode(JsonObject update) => Encoding.UTF8.GetBytes(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session/update",
            ["params"] = new JsonObject { ["sessionId"] = Session, ["update"] = update },
        }.ToJsonString(AcpJson.TextOptions) + "\n");
    }
}
