using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One ordinary client per fresh service and host. Only the catalog survives.
    // The test adapter accepts a proposed ID. This does not move the ack boundary.
    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public Task NativeColdClientHandoffLive() => ColdClientHandoffAsync(false, false);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public Task TransitStockHostLive(bool interrupt) => ColdClientHandoffAsync(true, interrupt);

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public Task TransitPromptFaultLive(bool loseReply) => ColdClientHandoffAsync(true, true, loseReply);

    async Task ColdClientHandoffAsync(bool transit, bool interrupt, bool? loseReply = null)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            (Environment.GetEnvironmentVariable("GORYNYCH_TEST_PROMPT_ID") == "1") == transit ||
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is not { Length: > 0 } entry)
        {
            Assert.Inconclusive(transit ? "Requires stock Codex ACP" : "Requires the isolated unkeyed Codex ID probe");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const string name = "codex-acp";
        var cwd = TestDirs.New();
        var evidence = TestDirs.New();
        Console.WriteLine($"Cold handoff: {evidence}");
        var word = "river" + Guid.NewGuid().ToString("N")[..8];
        string[] prompts = [$"My code word is {word}. Reply with only that word. No tools.",
            "Repeat my code word from my previous message. Only that word. No tools."];
        if (interrupt) prompts = [prompts[0]];
        var ids = new List<string>();
        var expected = new List<(string Kind, string Id, string? Text)>();
        static (string, string, string?)[] Messages(IEnumerable<JsonObject> rows) =>
            rows.Where(r => (string?)r["sessionUpdate"] is "user_message" or "agent_message"
                or "user_message_chunk" or "agent_message_chunk")
                .Select(r => ((string)r["sessionUpdate"]!, (string)r["messageId"]!,
                    r["content"] is JsonArray { Count: 0 } ? null : (string?)r["content"]?["text"])).ToArray();
        var connections = new HashSet<Guid>();
        string root = "", previous = "";
        static string[] Users(IEnumerable<JsonObject> rows) =>
            rows.Where(r => (string?)r["sessionUpdate"] == "user_message_chunk")
                .Select(r => (string)r["messageId"]!).ToArray();
        for (var pass = 0; pass <= prompts.Length; pass++)
        {
            var dir = TestDirs.New();
            var db = Path.Combine(dir, "gorynych.db");
            if (pass != 0)
            {
                using (var original = StorageDatabase.OpenReadOnly(previous))
                using (var copy = StorageDatabase.Open(db)) original.BackupDatabase(copy);
                new SessionStore(db).Update(root, name, row =>
                {
                    row.HostSeen = null;
                    row.OtherHostSeen = null;
                    row.HostOf = null;
                    row.HostSlot = null;
                }, durable: true);
            }
            previous = db;
            var calls = new ConcurrentQueue<string>();
            var bindings = new ConcurrentQueue<NativePromptBinding>();
            var fault = pass == 0 && loseReply.HasValue ? new PromptFault(loseReply.Value) : null;
            int ended = 0;
            var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true)
            {
                TransitProbe = transit, TransitObserved = row =>
                {
                    if (row["stopReason"] != null) Interlocked.Exchange(ref ended, 1);
                    if ((string?)row["sessionUpdate"] is "user_message" or "user_message_chunk")
                        fault?.ObservedEcho.TrySetResult((string)row["messageId"]!);
                }
            };
            var raw = new ConcurrentQueue<NativeSessionUpdate>();
            Assert.IsTrue(connections.Add(ingress.ConnectionId));
            var permit = new ConcurrentQueue<string>();
            var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress, raw.Enqueue,
                binding: bindings.Enqueue, replayCalls: calls, permittedInputs: permit, fault: fault);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    TransitProbe = transit, DataDirectory = dir, ServiceId = "cold-handoff", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token
                }, [adapter]);
                hosts.Service = service;
                await using var client = await ConnectAsync(service, 2, ct, agent: name);
                if (pass == 0)
                {
                    var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject
                    {
                        ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                    }, ct);
                    root = (string)opened!["sessionId"]!;
                }
                else
                {
                    var feed = service.Feed(root);
                    Assert.IsEmpty(feed.Journal.ReadModel());
                    await client.Rpc.SendRequestAsync("session/resume", HybridRequest(root, cwd), ct);
                    await feed.OpenGate.WaitAsync(ct);
                    feed.OpenGate.Release();
                    var replay = ingress.ReadReplay(root);
                    Assert.IsNotNull(replay);
                    var rows = replay.History.Select(x => x.Update).ToArray();
                    File.WriteAllLines(Path.Combine(evidence, $"source-{pass}.jsonl"), rows.Select(x => x.ToJsonString()));
                    if (interrupt)
                    {
                        foreach (var stream in new[] { rows, client.Rows.ToArray() })
                        {
                            CollectionAssert.AreEqual(ids.ToArray(), Users(stream));
                            Assert.AreEqual(prompts[0], Messages(stream).Single(m => m.Item1 == "user_message_chunk").Item3);
                        }
                    }
                    else
                    {
                        CollectionAssert.AreEqual(expected.ToArray(), Messages(rows));
                        CollectionAssert.AreEqual(expected.ToArray(), Messages(client.Rows));
                    }
                    CollectionAssert.AreEqual(ids.ToArray(), Users(client.Rows));
                    Assert.AreEqual(1, client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                    Assert.AreEqual(1, calls.Count(m => m == "session/resume"));
                    Assert.IsFalse(calls.Any(m => m is "session/prompt" or GorynychProtocol.MethodSteering));
                }
                if (pass < prompts.Length)
                {
                    var offset = client.Rows.Count;
                    permit.Enqueue(prompts[pass]);
                    var pending = client.Rpc.SendRequestAsync("session/prompt", Prompt(prompts[pass], root), ct);
                    if (fault is { LoseReply: true })
                    {
                        // Only the independent test oracle sees the dropped response.
                        var original = await fault.Result.Task.WaitAsync(ct);
                        Assert.AreEqual(original, await fault.ObservedEcho.Task.WaitAsync(ct));
                        Assert.IsFalse(pending.IsCompleted);
                        adapter.OwnedProcess!.Kill(entireProcessTree: true);
                        hosts.BreakAll();
                        var error = await Assert.ThrowsAsync<JsonRpcException>(() => pending.WaitAsync(ct));
                        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
                        Assert.AreEqual("Adapter insertion is uncertain.", error.Message);
                        Assert.IsFalse(service.Feed(root).Journal.CaptureReplay().Events(root).Any(e => e.IsInput));
                        Assert.IsFalse(client.Rows.Skip(offset).Any(r =>
                            (string?)r["sessionUpdate"] is "user_message" or "user_message_chunk"));
                        Assert.AreEqual(0, Volatile.Read(ref ended));
                        Assert.IsEmpty(bindings);
                        ids.Add(original);
                        File.WriteAllText(Path.Combine(evidence, "uncertain.txt"), error.Message);
                        Assert.AreEqual(1, calls.Count(m => m == "session/prompt"));
                        Assert.IsFalse(calls.Contains(GorynychProtocol.MethodSteering));
                        continue;
                    }
                    var reply = await pending;
                    if (interrupt)
                    {
                        var start = System.Diagnostics.Stopwatch.StartNew();
                        adapter.OwnedProcess!.Kill(entireProcessTree: true);
                        hosts.BreakAll();
                        Console.WriteLine($"Killed test adapter tree and dropped host link after {start.Elapsed.TotalMilliseconds:F2}ms");
                        File.WriteAllText(Path.Combine(evidence, "accepted.json"), reply!.ToJsonString());
                        if (fault != null)
                        {
                            Assert.AreEqual(await fault.Result.Task.WaitAsync(ct), (string?)reply["messageId"]);
                            Assert.IsFalse(fault.ObservedEcho.Task.IsCompleted);
                            Assert.AreEqual((string?)reply["messageId"],
                                service.Feed(root).Journal.CaptureReplay().Events(root).Single(e => e.IsInput).MessageId);
                        }
                        Assert.IsFalse(raw.Any(x => x.Update["stopReason"] != null), "Adapter already ended the turn");
                        Assert.AreEqual(0, Volatile.Read(ref ended), "Terminal state arrived before projection");
                        Assert.IsEmpty(bindings);
                    }
                    var id = (string)reply!["messageId"]!;
                    Assert.IsFalse(string.IsNullOrEmpty(id) || ids.Contains(id));
                    ids.Add(id);
                    if (interrupt)
                    {
                        Assert.AreEqual(1, calls.Count(m => m == "session/prompt"));
                        Assert.IsFalse(calls.Contains(GorynychProtocol.MethodSteering));
                        continue;
                    }
                    await LinkHarness.Until(() => client.Rows.Skip(offset).Any(x =>
                        (string?)x["state"] == "idle" && x["stopReason"] != null), "turn ended").WaitAsync(ct);
                    var answer = string.Concat(client.Rows.Skip(offset)
                        .Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk")
                        .Select(x => (string?)x["content"]?["text"]));
                    Assert.AreEqual(word, answer.Trim());
                    var agentId = client.Rows.Skip(offset)
                        .Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk")
                        .Select(x => (string)x["messageId"]!).Distinct().Single();
                    Assert.IsFalse(string.IsNullOrEmpty(agentId) || expected.Any(x => x.Id == agentId));
                    expected.Add(("user_message", id, null));
                    expected.Add(("user_message_chunk", id, prompts[pass]));
                    expected.Add(("agent_message", agentId, null));
                    expected.Add(("agent_message_chunk", agentId, answer));
                    Assert.AreEqual(root, bindings.Single().SessionId);
                    Assert.AreEqual(id, bindings.Single().NativeMessageId);
                    Assert.IsEmpty(permit);
                }
                CollectionAssert.AreEqual(ids.ToArray(), Users(client.Rows));
                File.WriteAllLines(Path.Combine(evidence, $"client-{pass}.jsonl"), client.Rows.Select(x => x.ToJsonString()));
            }
            finally
            {
                if (hosts.Of(name).Length != 0) await hosts.KillAsync(name);
                if (fault != null) File.WriteAllLines(Path.Combine(evidence, "adapter-order.txt"), fault.Trace);
                File.WriteAllLines(Path.Combine(evidence, $"calls-{pass}.txt"), calls);
                File.WriteAllLines(Path.Combine(evidence, $"raw-{pass}.jsonl"), raw.Select(x => x.Update.ToJsonString()));
            }
            Assert.AreEqual(pass < prompts.Length ? 1 : 0, calls.Count(m => m == "session/prompt"));
            Assert.IsFalse(calls.Contains(GorynychProtocol.MethodSteering));
        }
    }
}
