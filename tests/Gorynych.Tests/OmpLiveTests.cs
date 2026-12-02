using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Omp;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
[TestCategory("Live")]
public sealed class OmpLiveTests
{
    static string ServiceExe()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Gorynych.slnx")))
                return Directory.EnumerateFiles(Path.Combine(dir.FullName, "src", "Gorynych.Service", "bin"), "Gorynych.Service.exe", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc).First();
        throw new InvalidOperationException("repository root not found");
    }

    [TestMethod]
    [Timeout(360_000, CooperativeCancellation = true)]
    public async Task NativeSession_Peers_Approval_Cancel_AndResume()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1") Assert.Inconclusive("set GORYNYCH_LIVE=1");
        if (ExecutableLocator.Find("omp") is null) Assert.Inconclusive("omp is not on PATH");
        var dir = TestDirs.New(); var work = Path.Combine(dir, "work"); Directory.CreateDirectory(work);
        var data = Path.Combine(dir, "omp"); var logs = new List<string>();
        Action<string> log = line => { lock (logs) logs.Add(line); Console.WriteLine(line); };
        var pipe = "gorynych-omp-live-" + Guid.NewGuid().ToString("N")[..10];
        var adapter = new OmpAdapter(new OmpAdapterOptions { DataDirectory = data, Instructions = PeersServer.SystemPrompt, Log = log });
        var conductor = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "omp-live", PeerServerCommand = [ServiceExe(), "peers", "--pipe", pipe] }, [adapter]);
        using var stop = new CancellationTokenSource(); var listening = PipeListener.RunAsync(conductor, pipe, stop.Token);
        string? id = null;
        try
        {
            await using var client = await TestClient.ConnectAsync(conductor);
            var permission = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Approve = r =>
            {
                var title = r.ToolCall.Title ?? ""; Console.WriteLine("APPROVAL: " + title);
                permission.TrySetResult(title);
                return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = r.Options.First(o => o.Kind == PermissionOptionKind.AllowOnce).OptionId });
            };
            id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
                new NewSessionRequest { Cwd = work, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "omp" } }).WaitAsync(TimeSpan.FromSeconds(90))).SessionId;
            Console.WriteLine($"NEW: {id}; cwd: {work}");
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
                new JsonObject { ["sessionId"] = id, ["configId"] = "model", ["value"] = "litellm/deepseek-v4-pro" }).WaitAsync(TimeSpan.FromSeconds(90));
            var peer = await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = "Run the gorynych MCP command mcp__gorynych_list_agents once. Then reply DONE." }] }).WaitAsync(TimeSpan.FromSeconds(120));
            Console.WriteLine($"PEER TURN: {peer.StopReason}; text: {client.Text()}");
            var peerUpdates = client.Snapshot();
            Assert.IsTrue(peerUpdates.Any(update => (string?)update["status"] == "completed" &&
                update["rawOutput"]?["details"]?["toolCommands"] is JsonArray commands &&
                commands.Any(command => (string?)command?["inner"]?["serverName"] == "gorynych" &&
                    (string?)command?["inner"]?["mcpToolName"] == "list_agents" &&
                    (bool?)command?["inner"]?["isError"] == false && (int?)command?["exitCode"] == 0)),
                "no successful gorynych list_agents tool result observed");
            Assert.AreEqual(0, client.Approvals.Count, "peer tool should run unasked");
            Assert.AreEqual(StopReason.EndTurn, peer.StopReason);
            var running = client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
                new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = "Using bash run exactly: sleep 60. Do not do anything else." }] });
            var first = await Task.WhenAny(permission.Task, running, Task.Delay(TimeSpan.FromSeconds(90)));
            if (first == running) { Console.WriteLine("SLEEP TURN ENDED: " + (await running).StopReason + "; " + client.Text()); Assert.Fail("sleep ended without an approval"); }
            Assert.AreSame(permission.Task, first, "no approval received");
            StringAssert.Contains(await permission.Task, "sleep 60");
            await Task.Delay(1500);
            Assert.IsFalse(running.IsCompleted, "sleep did not remain running");
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = id });
            var cancelled = await running.WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine("CANCEL: " + cancelled.StopReason);
            Assert.AreEqual(StopReason.Cancelled, cancelled.StopReason);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        }
        finally
        {
            stop.Cancel(); await listening; await conductor.DisposeAsync();
        }
        Assert.IsNotNull(id);
        var second = new OmpAdapter(new OmpAdapterOptions { DataDirectory = data, Log = log });
        await using var instance = await second.StartAsync(CancellationToken.None);
        await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "omp-live-resume"); rpc.Start();
        await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1 }).WaitAsync(TimeSpan.FromSeconds(30));
        var resumed = await rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = id, ["cwd"] = work, ["mcpServers"] = new JsonArray() }).WaitAsync(TimeSpan.FromSeconds(90));
        Assert.IsNotNull(resumed); Console.WriteLine("RESUME: " + resumed.ToJsonString());
    }
}
