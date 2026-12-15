using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionOpenTimingTests
{
    const string Session = "recorded";
    static readonly string Cwd = Path.GetTempPath();

    [TestMethod]
    [DataRow(AcpMethods.Agent.SessionLoad, false)]
    [DataRow(AcpMethods.Agent.SessionResume, false)]
    [DataRow(AcpMethods.Agent.SessionResume, true)]
    [DataRow(GorynychProtocol.MethodRead, false)]
    public async Task ClientOpenReportsPhasesAndWireBytes(string method, bool v2)
    {
        var lines = new ConcurrentQueue<string>();
        var frames = new ConcurrentQueue<string>();
        var adapter = new ScriptedAdapter("claude-acp", async (agent, request, ct) =>
        {
            await Task.Delay(35, ct);
            if (request.Method == AcpMethods.Agent.Initialize) return ScriptedAgent.Init(load: true);
            Assert.AreEqual(AcpMethods.Agent.SessionLoad, request.Method);
            await agent.Update(Session, new SessionUpdateAgentMessageChunk
            {
                MessageId = "reply", Content = new TextContent { Text = "History from Claude" },
            });
            return new JsonObject();
        });
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(),
            ServiceId = "open-timing-test",
            AcpV2 = v2,
            SessionOpenLogForTests = lines.Enqueue,
            CatchingUp = _ => Task.Delay(35),
        }, [adapter]);
        conductor.Store.Update(Session, adapter.Name, row => row.Cwd = Cwd);

        await using var client = await ConnectAsync(conductor, v2);
        client.Rpc.Trace = (direction, frame) => { if (direction == "<") frames.Enqueue(frame); };
        var parameters = new JsonObject { ["sessionId"] = Session, ["cwd"] = Cwd, ["mcpServers"] = new JsonArray() };
        if (method == AcpMethods.Agent.SessionResume)
        {
            var start = new JsonObject { ["type"] = "start" };
            if (v2) parameters["replayFrom"] = start;
            else parameters["_meta"] = new JsonObject { [GorynychProtocol.MetaReplayFrom] = start };
        }

        var reading = method == GorynychProtocol.MethodRead;
        var feed = conductor.Feed(Session);
        await feed.OpenGate.WaitAsync();
        Task<JsonNode?> opening;
        try
        {
            opening = client.Rpc.SendRequestAsync(method, parameters.DeepClone());
            await LinkHarness.Until(() => feed.Users > 0, "client enters the open");
            if (reading)
                await LinkHarness.Until(() => conductor.Agents[adapter.Name].Running is not null, "import host started before the open gate wait");
            await Task.Delay(35);
            Assert.IsFalse(opening.IsCompleted);
        }
        finally { feed.OpenGate.Release(); }

        var result = await opening.WaitAsync(TimeSpan.FromSeconds(10));
        await LinkHarness.Until(() => lines.Count == 1, "one open timing line");
        var line = lines.Single();
        StringAssert.StartsWith(line, "claude-acp recorded: opened in ");
        StringAssert.Contains(line, $"{method}{(v2 ? " v2" : "")};");
        Assert.IsTrue(Seconds(line, "queue") >= (reading ? 0 : .02), line);
        foreach (var phase in new[] { "host start", "upstream open", "catch-up" })
            Assert.IsTrue(Seconds(line, phase) >= .02, $"{phase} was measured: {line}");
        Assert.IsTrue(Seconds(line, "opened in") >= Seconds(line, "queue") + Seconds(line, "upstream open"));
        StringAssert.Contains(line, "first open since service start");

        var replay = frames.Where(frame =>
        {
            var rpc = JsonNode.Parse(frame);
            return reading ? rpc?["result"]?["updates"] is JsonArray :
                (string?)rpc?["params"]?["update"]?["sessionUpdate"] is "agent_message_chunk" or "agent_message";
        }).ToArray();
        int updateCount = reading ? result!["updates"]!.AsArray().Count : replay.Length;
        Assert.IsTrue(updateCount > 0);
        StringAssert.Contains(line, $"; {updateCount} updates, {replay.Sum(frame => Encoding.UTF8.GetByteCount(frame) + 1)} bytes;");

        await client.Rpc.SendRequestAsync(method, parameters.DeepClone()).WaitAsync(TimeSpan.FromSeconds(10));
        if (!reading)
        {
            await LinkHarness.Until(() => lines.Count == 2, "second timing line");
            var warm = lines.Last();
            StringAssert.Contains(warm, "already live");
            Assert.AreEqual(0, Seconds(warm, "upstream open"));
            Assert.IsFalse(warm.Contains("first open since service start", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedAndCancelledOpensReportPartialTiming(bool cancel)
    {
        using var cancelOpen = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new ConcurrentQueue<string>();
        var adapter = new ScriptedAdapter("fake", async (_, request, ct) =>
        {
            if (request.Method == AcpMethods.Agent.Initialize) return ScriptedAgent.Init(load: true);
            await Task.Delay(35, ct);
            entered.TrySetResult();
            if (cancel) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new JsonRpcException(JsonRpcException.ResourceNotFound, "unavailable");
        });
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "open-timing-test", SessionOpenLogForTests = lines.Enqueue,
        }, [adapter]);
        conductor.Store.Update(Session, adapter.Name, row => row.Cwd = Cwd);

        await using var client = await ConnectAsync(conductor, v2: false);
        var opening = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            new JsonObject { ["sessionId"] = Session, ["cwd"] = Cwd }, cancelOpen.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (cancel)
        {
            cancelOpen.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => opening);
        }
        else await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening);

        await LinkHarness.Until(() => lines.Count == 1, "a failed open timing line");
        var line = lines.Single();
        StringAssert.Contains(line, cancel ? "open cancelled" : "open failed");
        Assert.IsTrue(Seconds(line, "upstream open") >= .02, line);
        StringAssert.Contains(line, "; 0 updates, 0 bytes;");
    }

    static double Seconds(string line, string phase)
    {
        var match = Regex.Match(line, Regex.Escape(phase) + @" (\d+\.\d+)");
        Assert.IsTrue(match.Success, line);
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    sealed class Client(JsonRpcConnection rpc, Task serving) : IAsyncDisposable
    {
        public JsonRpcConnection Rpc => rpc;
        public async ValueTask DisposeAsync()
        {
            await rpc.DisposeAsync();
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    static async Task<Client> ConnectAsync(Conductor conductor, bool v2)
    {
        var link = new DuplexLink();
        var serving = conductor.ServeClientAsync(link.AgentEnd.Input, link.AgentEnd.Output, "test");
        var rpc = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "test");
        var client = new Client(rpc, serving);
        try
        {
            rpc.Start();
            await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject
            {
                ["protocolVersion"] = v2 ? 2 : 1,
                [v2 ? "info" : "clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
            }).WaitAsync(TimeSpan.FromSeconds(10));
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }
}
