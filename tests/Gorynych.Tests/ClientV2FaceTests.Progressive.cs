using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Adapters.Omp;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task ProgressiveHistoryPromptWaitsForOmpAndReceivesConfiguration()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter("omp", async (_, req, _) =>
        {
            if (req.Method == AcpMethods.Agent.Initialize) return ScriptedAgent.Init(load: true, resume: false);
            if (req.Method == AcpMethods.Agent.SessionLoad)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return JsonNode.Parse("""{"configOptions":[{"type":"boolean","id":"fast","name":"Fast","currentValue":true}]}""");
            }
            return new JsonObject { ["stopReason"] = "end_turn" };
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test-service" }, [adapter]);
        service.Store.Update(Session, adapter.Name, r => r.Cwd = Path.GetTempPath());
        service.Feed(Session).Journal.Append(JsonNode.Parse("""
            {"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"stored"}}
            """)!);
        await using var client = await TestClient.ConnectAsync(service, agent: adapter.Name, notices: true);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = Path.GetTempPath() }, ct);
        await entered.Task.WaitAsync(ct);
        var prompt = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = Session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "next" }),
        }, ct);
        try
        {
            await LinkHarness.Until(() => service.Feed(Session).Users >= 2, "prompt waiting for open");
            lock (adapter.Methods) Assert.IsFalse(adapter.Methods.Contains(AcpMethods.Agent.SessionPrompt));
        }
        finally { release.TrySetResult(); }
        Assert.AreEqual("end_turn", (string?)(await prompt)?["stopReason"]);
        lock (adapter.Methods) Assert.AreEqual(1, adapter.Methods.Count(m => m == AcpMethods.Agent.SessionLoad));
        lock (client.Updates) Assert.IsTrue(client.Updates.Any(r => (string?)r["configOptions"]?[0]?["id"] == "fast"));
    }

    [TestMethod]
    public async Task ProgressiveHistoryShowsHeldOmpCacheWithoutOpeningOrForking()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var data = TestDirs.New();
        var fake = new ScriptedAdapter("omp", (_, req, _) => Task.FromResult<JsonNode?>(
            req.Method == AcpMethods.Agent.Initialize ? ScriptedAgent.Init(load: true) : new JsonObject()));
        var adapter = new OmpAdapter(new OmpAdapterOptions
        {
            DataDirectory = data, Instructions = "Test",
            Lease = (ids, _) => Task.FromResult<IReadOnlySet<string>>(ids.ToHashSet()),
            Launch = (_, ct) => fake.StartAsync(ct),
        });
        await using var service = new Conductor(new ConductorOptions { DataDirectory = data, ServiceId = "test-service" }, [adapter]);
        service.Store.Update(Session, adapter.Name, r => r.Cwd = data);
        service.Feed(Session).Journal.Append(JsonNode.Parse("""
            {"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"stored"}}
            """)!);
        await using var client = await TestClient.ConnectAsync(service, agent: adapter.Name, notices: true);
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = data }, limit.Token);
        await LinkHarness.Until(() => service.Feed(Session).ReadOnly is not null, "lease refusal");
        StringAssert.Contains(service.Feed(Session).ReadOnly!.Reason, "another omp process");
        lock (client.Updates) Assert.IsTrue(client.Updates.Any(r => (string?)r["content"]?["text"] == "stored"));
        lock (fake.Methods)
            Assert.IsFalse(fake.Methods.Any(m => m is "session/fork" or AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume));
    }

    [TestMethod]
    [DataRow("claude-acp", true, true)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", false, false)]
    [DataRow("omp", true, false)]
    [DataRow("codex-acp", true, false, true)]
    [DataRow("claude-acp", true, true, false, true)]
    public async Task ProgressiveHistoryBeforeNativeOpen(string name, bool cached, bool hosted, bool close = false, bool failRead = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var native = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!cached) allowRead.SetResult();
        static JsonObject Row(string text) => new()
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = text,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        };
        var agent = new ScriptedAdapter(name, async (a, req, token) =>
        {
            Task Send(JsonObject row)
            {
                if (name != "omp" && row.Remove("content", out var block))
                {
                    row["sessionUpdate"] = "user_message";
                    row["content"] = new JsonArray(block);
                }
                return a.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                    new JsonObject { ["sessionId"] = Session, ["update"] = row });
            }
            if (req.Method == AcpMethods.Agent.Initialize)
                return name == "omp" ? ScriptedAgent.Init(load: true, resume: false) :
                    JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{"prompt":{},"resume":{},"close":{}}},"_meta":{"sessionRead":{"supported":true}}}""");
            if (req.Method == "_session/read")
            {
                read.TrySetResult();
                await allowRead.Task.WaitAsync(ct);
                if (failRead)
                {
                    await Send(Row("discarded partial read"));
                    throw new JsonRpcException(JsonRpcException.InternalError, "preview failed");
                }
                await Send(Row("stored"));
                await Send(Row("external"));
                await Send(new JsonObject { ["sessionUpdate"] = "replay_complete" });
                return new JsonObject();
            }
            if (req.Method is AcpMethods.Agent.SessionResume or AcpMethods.Agent.SessionLoad)
            {
                native.TrySetResult();
                await release.Task.WaitAsync(ct);
                await Send(Row("stored"));
                await Send(Row("external"));
                await Send(Row("latest"));
                if (name != "omp") await Send(new JsonObject { ["sessionUpdate"] = "replay_complete" });
            }
            return new JsonObject();
        });
        IAgentAdapter adapter = name == "omp" ? agent : new V2Upstream(agent);
        var hosts = hosted ? new InProcessHosts(_ => adapter) : null;
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [adapter]);
        if (hosts is not null) hosts.Service = service;
        var cwd = Path.GetTempPath();
        service.Store.Update(Session, name, r => r.Cwd = cwd);
        if (cached) service.Feed(Session).Journal.Append(Row("stored"));
        await using var client = await ConnectAsync(service, 2, ct, agent: name);
        string[] Texts() => client.Rows.Select(r => (string?)(r["content"] is JsonArray a ? a.FirstOrDefault() : r["content"])?["text"]).OfType<string>().ToArray();
        try
        {
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject
            {
                ["sessionId"] = Session, ["cwd"] = cwd, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
            if (cached) CollectionAssert.AreEqual(new[] { "stored" }, Texts());
            if (name != "omp")
            {
                await read.Task.WaitAsync(ct);
                if (close)
                {
                    await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = Session }, ct);
                    allowRead.TrySetResult();
                    await LinkHarness.Until(() => service.Feed(Session).OpenGate.CurrentCount == 1, "preview released");
                    Assert.IsFalse(native.Task.IsCompleted);
                    return;
                }
                allowRead.TrySetResult();
                if (!failRead)
                    await LinkHarness.Until(() => Texts().Contains("external"), "preview arrived before native open");
            }
            await native.Task.WaitAsync(ct);
            if (failRead) CollectionAssert.AreEqual(new[] { "stored" }, Texts());
            Assert.IsFalse(service.Agents[name].IsLive(Session));
            var waiting = service.EnsureLiveAsync(service.Store.Get(Session)!, ct);
            Assert.IsFalse(waiting.IsCompleted);
            release.TrySetResult();
            await waiting;
            await LinkHarness.Until(() => Texts().Contains("latest"), "native replay appended");
            CollectionAssert.AreEqual(new[] { "stored", "external", "latest" }, Texts());
            Assert.AreEqual(1, client.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            Assert.AreEqual(name != "omp", read.Task.IsCompleted);
            lock (agent.Methods) Assert.AreEqual(1, agent.Methods.Count(m => m is AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume));
        }
        finally { allowRead.TrySetResult(); release.TrySetResult(); }
    }
}
