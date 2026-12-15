using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamV2HoldMailboxTests
{
    sealed class Projected(IAgentAdapter native) : IAgentAdapter
    {
        public string Name => native.Name;
        public string DisplayName => native.DisplayName;
        public async Task<AgentInstance> StartAsync(CancellationToken ct) => UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
    }

    [TestMethod]
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", false, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", false, true)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task CancelledMailboxPromptFailsOnlyIfNotInserted(string name, bool inserted, bool full)
    {
        var seen = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new ScriptedAdapter(name, async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") stopped.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = "target" };
                case "session/close": return new JsonObject();
                case "session/prompt":
                    var text = (string?)req.Params?["prompt"]?[0]?["text"] ?? "";
                    seen.Enqueue(text);
                    if (text.Contains("queued mail"))
                    {
                        if (!inserted)
                        {
                            entered.TrySetResult(); await stopped.Task.WaitAsync(ct);
                            throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                        }
                        req.AfterResult(async () =>
                        {
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                            entered.TrySetResult(); await stopped.Task.WaitAsync(ct);
                            await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "cancelled" } });
                        });
                        return new JsonObject { ["messageId"] = Guid.NewGuid().ToString("D") };
                    }
                    req.AfterResult(async () =>
                    {
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "running" } });
                        await agent.Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = "target", ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "end_turn" } });
                    });
                    return new JsonObject { ["messageId"] = Guid.NewGuid().ToString("D") };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        var directory = TestDirs.New();
        await using var service = hosts.Conductor(directory, adapter); hosts.Service = service;
        await using var client = await TestClient.ConnectAsync(service);
        await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
        await service.AcceptMailboxAsync("outside:test", "target", "queued mail", "mail-test", false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (full) service.ReplyMailbox.CapacityForTests = 1;
        await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = "target" });
        await LinkHarness.Until(() => service.Store.Get("target")?.Hold is not null, "held").WaitAsync(TimeSpan.FromSeconds(15));
        await LinkHarness.Until(() => full ? service.ReplyMailbox.Read("outside:test", 0, 20).Count > 0 : (bool?)service.ReplyMailbox.Find("mail-test")?["delivered"] == true, "delivery settled").WaitAsync(TimeSpan.FromSeconds(15));
        var row = service.ReplyMailbox.Find("mail-test");
        if (inserted) Assert.IsNull(row!["error"]);
        else
        {
            if (!full) StringAssert.Contains((string)row!["error"]!, "Not delivered: target was stopped by the user");
            var notices = service.ReplyMailbox.Read("outside:test", 0, 20).Where(e => (string?)e["sender"] == "service").ToArray();
            Assert.AreEqual(1, notices.Length);
            StringAssert.Contains((string)notices[0]["text"]!, "Not delivered: target was stopped by the user");
            StringAssert.Contains((string)notices[0]["text"]!, "Send it again after the session resumes");
            var reopened = new MailboxStore(TestDirs.StoragePath(Path.Combine(directory, "mailbox.json")));
            if (!full) Assert.AreEqual((string?)row!["error"], (string?)reopened.Find("mail-test")?["error"]);
            Assert.AreEqual(1, reopened.Read("outside:test", 0, 20).Count(e => (string?)e["sender"] == "service"));
        }
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = "target", Prompt = [new TextContent { Text = "resume" }] }).WaitAsync(TimeSpan.FromSeconds(15));
        await Task.Delay(150);
        Assert.AreEqual(1, seen.Count(t => t.Contains("queued mail")), "neither the inserted nor refused prompt is replayed");
    }

    [TestMethod]
    [DataRow("claude-acp")]
    [DataRow("codex-acp")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task V2CloseRefusalDoesNotClaimUserStop(string name)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new ScriptedAdapter(name, async (agent, req, ct) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    agent.Rpc.NotificationHandler = (method, _) => { if (method == "session/cancel") cancelled.TrySetResult(); return Task.CompletedTask; };
                    return JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
                case "session/new": return new JsonObject { ["sessionId"] = "target" };
                case "session/prompt":
                    entered.TrySetResult(); await cancelled.Task.WaitAsync(ct);
                    throw new JsonRpcException(JsonRpcException.RequestCancelled, "not inserted");
                case "session/close": return new JsonObject();
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        });
        var adapter = new Projected(native); var hosts = new InProcessHosts(_ => adapter);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "v2-close-refusal",
            Hosts = hosts, HostToken = InProcessHosts.Token, AcpV2 = true }, [adapter]);
        hosts.Service = service;
        var link = new DuplexLink(); var (input, output) = link.AgentEnd;
        var serving = service.ServeClientAsync(input, output, "v2-close-test");
        var (from, to) = link.ClientEnd;
        await using var client = new JsonRpcConnection(from, to, "v2-close-client");
        client.NotificationHandler = (_, _) => Task.CompletedTask;
        client.Start();
        await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 2, ["info"] = new JsonObject { ["name"] = "test", ["version"] = "1" } });
        await client.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaAgent] = name } });
        await service.AcceptMailboxAsync("outside:test", "target", "queued mail", "close-mail", false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await client.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = "target" }).WaitAsync(TimeSpan.FromSeconds(15));
        await LinkHarness.Until(() => (bool?)service.ReplyMailbox.Find("close-mail")?["delivered"] == true, "close refusal settled").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.IsNull(service.Store.Get("target")?.Hold);
        var reason = (string)service.ReplyMailbox.Find("close-mail")!["error"]!;
        StringAssert.Contains(reason, "dropped pending input before taking the message (it was stopped or closed)");
        Assert.IsFalse(reason.Contains("stopped by the user", StringComparison.Ordinal));
        var notice = service.ReplyMailbox.Read("outside:test", 0, 10).Single(e => (string?)e["sender"] == "service");
        StringAssert.Contains((string)notice["text"]!, "it was stopped or closed");
        await client.DisposeAsync(); await serving.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
