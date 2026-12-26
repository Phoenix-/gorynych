using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Dedicated v2 host route. The normal Conductor prompt handler is deliberately
    // absent. Only the native session and the independent expectations survive.
    [TestMethod, TestCategory("Live"), DoNotParallelize]
    public async Task TransitColdHostLive()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_TEST_PROMPT_ID") == "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_TRANSIT_CODEX_ENTRY") is not { Length: > 0 } entry)
        {
            Assert.Inconclusive("Requires the stock Codex ACP v2 entry");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var cwd = TestDirs.New();
        var evidence = TestDirs.New();
        Console.WriteLine($"Transit cold host: {evidence}");
        var word = "lake" + Guid.NewGuid().ToString("N")[..8];
        string[] prompts = [$"My code word is {word}. Reply with only that word. No tools.",
            "Repeat my previous code word. Only that word. No tools."];
        string root = "";
        var expected = new List<(string Kind, string Id, string Text)>();
        for (var pass = 0; pass <= prompts.Length; ++pass)
        {
            var calls = new ConcurrentQueue<string>();
            var permit = new ConcurrentQueue<string>();
            var process = new DialogueProcess(Path.GetFullPath(entry), cwd, "codex-acp",
                replayCalls: calls, permittedInputs: permit);
            var instance = await process.StartNativeAsync(ct);
            var pipe = new DuplexLink();
            var host = new AdapterHost(instance, _ => Task.FromResult<(Stream, Stream)>(pipe.ClientEnd),
                new AdapterHostOptions { Adapter = "codex-acp", Token = "test" });
            var run = host.RunAsync();
            await using var upstream = new JsonRpcConnection(pipe.AgentEnd.Input, pipe.AgentEnd.Output, "cold-host");
            var rows = new ConcurrentQueue<JsonObject>();
            upstream.NotificationHandler = (method, p) =>
            {
                if (method == "session/update" && p?["update"] is JsonObject)
                    rows.Enqueue((JsonObject)p.DeepClone());
                return Task.CompletedTask;
            };
            upstream.Start();
            JsonObject[] Updates() => rows.Where(p => (string?)p["sessionId"] == root)
                .Select(p => (JsonObject)p["update"]!).ToArray();
            try
            {
                var init = await upstream.SendRequestAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = 2, ["capabilities"] = new JsonObject(),
                    ["info"] = new JsonObject { ["name"] = "cold-host", ["version"] = "1" },
                }, ct);
                Assert.AreEqual(2, (int)init!["protocolVersion"]!);
                await upstream.SendRequestAsync(GorynychProtocol.MethodHostReplay,
                    new JsonObject { ["after"] = new JsonObject() }, ct);
                if (pass == 0)
                {
                    var opened = await upstream.SendRequestAsync("session/new", new JsonObject
                    {
                        ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
                    }, ct);
                    root = (string)opened!["sessionId"]!;
                }
                else
                {
                    var resume = HybridRequest(root, cwd);
                    resume.Remove("_meta");
                    await upstream.SendRequestAsync("session/resume", resume, ct);
                    await LinkHarness.Until(() => Updates().Any(x => (string?)x["sessionUpdate"] == "replay_complete"),
                        "native replay complete").WaitAsync(ct);
                    var replay = Updates().TakeWhile(x => (string?)x["sessionUpdate"] != "replay_complete")
                        .Where(x => (string?)x["sessionUpdate"] is "agent_message_chunk" or "user_message_chunk")
                        .Select(x => ((string)x["sessionUpdate"]!, (string)x["messageId"]!, (string)x["content"]!["text"]!)).ToArray();
                    CollectionAssert.AreEqual(expected.ToArray(), replay);
                    Assert.IsFalse(calls.Contains("session/prompt"));
                }
                if (pass < prompts.Length)
                {
                    var feed = new SessionFeed(root, new SessionJournal(Path.Combine(TestDirs.New(), "cold.jsonl"), 100));
                    var link = new DuplexLink();
                    await using var client = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "cold-client");
                    await using var relay = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "cold-relay");
                    var attempt = new TransitAttempt(feed, upstream, ct);
                    relay.RequestHandler = attempt.SubmitAsync;
                    relay.NotificationHandler = attempt.CancelAsync;
                    relay.Start();
                    client.Start();
                    var offset = Updates().Length;
                    permit.Enqueue(prompts[pass]);
                    var response = await client.StartRequestAsync("session/prompt", Prompt(prompts[pass], root), ct);
                    await Task.WhenAny(attempt.Accepted.Task, response).WaitAsync(ct);
                    if (!attempt.Accepted.Task.IsCompleted) await response;
                    Assert.IsTrue(attempt.Accepted.Task.IsCompletedSuccessfully);
                    Assert.IsEmpty(feed.Journal.ReadModel());
                    attempt.Publish.SetResult();
                    await attempt.Published.Task.WaitAsync(ct);
                    var id = feed.Journal.CaptureReplay().Events(root).Single(x => x.IsInput).MessageId!;
                    Assert.IsFalse(string.IsNullOrWhiteSpace(id) || expected.Any(x => x.Id == id));
                    if (pass == 1) await client.DisposeAsync();
                    attempt.Respond.SetResult();
                    await attempt.Finished.Task.WaitAsync(ct);
                    if (pass == 0) Assert.AreEqual(id, (string?)(await response)?["messageId"]);
                    else
                    {
                        try { await response; Assert.Fail("Disconnected client received an answer"); }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
                    }
                    await LinkHarness.Until(() => Updates().Skip(offset).Any(x =>
                        (string?)x["state"] == "idle" && x["stopReason"] != null), "turn ended").WaitAsync(ct);
                    var live = Updates().Skip(offset).ToArray();
                    var echo = live.Single(x => (string?)x["sessionUpdate"] == "user_message_chunk");
                    Assert.AreEqual(id, (string?)echo["messageId"]);
                    Assert.AreEqual(prompts[pass], (string?)echo["content"]?["text"]);
                    var chunks = live.Where(x => (string?)x["sessionUpdate"] == "agent_message_chunk").ToArray();
                    var answer = string.Concat(chunks.Select(x => (string?)x["content"]?["text"]));
                    Assert.AreEqual(word, answer.Trim());
                    var agentId = chunks.Select(x => (string)x["messageId"]!).Distinct().Single();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(agentId) || agentId == id || expected.Any(x => x.Id == agentId));
                    expected.Add(("user_message_chunk", id, prompts[pass]));
                    expected.Add(("agent_message_chunk", agentId, answer));
                    File.WriteAllText(Path.Combine(evidence, $"accepted-{pass}.txt"), id);
                    Assert.IsEmpty(permit);
                }
            }
            finally
            {
                await upstream.DisposeAsync();
                await instance.DisposeAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(15));
                File.WriteAllLines(Path.Combine(evidence, $"source-{pass}.jsonl"), rows.Select(x => x.ToJsonString()));
                File.WriteAllLines(Path.Combine(evidence, $"calls-{pass}.txt"), calls);
            }
            Assert.AreEqual(pass < prompts.Length ? 1 : 0, calls.Count(m => m == "session/prompt"));
            Assert.IsFalse(calls.Contains(GorynychProtocol.MethodSteering));
        }
    }
}
