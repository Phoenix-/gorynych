using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class AdapterRestartTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RejectedSteerNeverBecomesARestartRetry(bool v2, bool hosted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns") { Steers = true };
        agent.SteerResult = () => agent.SteersCount == 1
            ? throw new JsonRpcException(JsonRpcException.InvalidParams, "adapter refusal", new JsonObject
            {
                [GorynychProtocol.MetaRestarting] = true, [GorynychProtocol.MetaRestart] = 7,
                [GorynychProtocol.MetaSteerRefused] = "turnNotSteerable", ["reason"] = "example",
            })
            : AcpSteering.Result(AcpSteering.Injected);
        var hosts = hosted ? new InProcessHosts(_ => agent) : null;
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [agent]);
        if (hosts != null) hosts.Service = service;
        await using var client = new LinkHarness(service);
        if (v2)
            await client.Zed.SendRequestAsync(AcpMethods.Agent.Initialize, JsonNode.Parse(
                """{"protocolVersion":2,"info":{"name":"v2 client","version":"1"}}"""), ct);
        else await client.InitializeAsync().WaitAsync(ct);
        var session = await client.NewSessionAsync().WaitAsync(ct);
        // A genuine refusal for an already cancelled restart would be retried
        // immediately. An adapter error carrying the same fields must not be.
        service.Feed(session).Clients().Single().Notify(GorynychProtocol.MethodRestartAborted, new JsonObject { ["restart"] = 7 });
        var result = client.SteerAsync(session, "once");
        var error = await FailureAsync(result, ct);
        Assert.AreEqual(1, agent.SteersCount);
        Assert.IsNotNull(error);
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual("adapter refusal", error.Message);
        Assert.AreEqual("example", (string?)error.ErrorData?["reason"]);
        Assert.AreEqual("turnNotSteerable", (string?)error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
        Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestarting]);
        Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestart]);
        Assert.AreEqual(1, client.Sent().Split("\"_session/steering\"").Length - 1);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartedPromptCannotBeRefusedForRestartByTheAdapter(bool hosted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        agent.During = (_, _, _) => agent.Prompts.Count == 1
            ? throw new JsonRpcException(JsonRpcException.InternalError, "started and failed", new JsonObject
            {
                [GorynychProtocol.MetaRestarting] = true, [GorynychProtocol.MetaRestart] = 7, ["reason"] = "example",
            })
            : Task.CompletedTask;
        var hosts = hosted ? new InProcessHosts(_ => agent) : null;
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test", Hosts = hosts, HostToken = InProcessHosts.Token,
        }, [agent]);
        if (hosts != null) hosts.Service = service;
        await using var client = new LinkHarness(service);
        await client.InitializeAsync().WaitAsync(ct);
        var session = await client.NewSessionAsync().WaitAsync(ct);
        service.Feed(session).Clients().Single().Notify(GorynychProtocol.MethodRestartAborted, new JsonObject { ["restart"] = 7 });
        var error = await FailureAsync(client.PromptAsync(session, "once"), ct);
        Assert.AreEqual(1, agent.Prompts.Count);
        Assert.IsNotNull(error);
        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
        Assert.AreEqual("started and failed", error.Message);
        Assert.AreEqual("example", (string?)error.ErrorData?["reason"]);
        Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestarting]);
        Assert.IsNull(error.ErrorData?[GorynychProtocol.MetaRestart]);
        Assert.AreEqual(1, HostTests.EndMarks(service, session));
    }

    static async Task<JsonRpcException?> FailureAsync(Task<JsonNode?> task, CancellationToken ct)
    {
        try { await task.WaitAsync(ct); return null; }
        catch (JsonRpcException e) { return e; }
    }
}
