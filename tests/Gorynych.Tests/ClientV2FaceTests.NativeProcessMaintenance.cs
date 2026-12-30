using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Management;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use the ordinary maintenance CLI on a stopped, initialized pilot.
    // Neither the editor connection nor a restart can release a manual stop.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotPreservesAnOfflineAdapterStop(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await lab.StopAsync(restart: false);
        await Manage("stop");
        Assert.IsTrue(ManagementState.Read(lab.Data).IsStopped(name));
        foreach (var bridge in new[] { false, true })
        {
            await lab.StartAsync(PilotMode, ct);
            await using (var client = await lab.ClientAsync(PilotMode, bridge, ct))
            {
                var rpc = client.Rpc;
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync(GorynychProtocol.MethodStart,
                    new JsonObject { ["agents"] = new JsonArray(name) }, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("session/list",
                    new JsonObject { ["cwd"] = lab.Workspace }, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Resume(sample.First, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(client, lab.Workspace, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(client, sample.First, ct));
                var status = await rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                Assert.AreEqual(name, (string?)status!["maintenance"]!["stoppedAgents"]!.AsArray().Single());
                Assert.IsEmpty(status["agents"]!.AsArray().Single()!["hosts"]!.AsArray());
            }
            await lab.StopAsync(restart: !bridge);
            Assert.IsTrue(ManagementState.Read(lab.Data).IsStopped(name));
            Assert.IsFalse(File.Exists(Path.Combine(sample.Home, "calls.jsonl")));
        }

        await Manage("start");
        Assert.IsFalse(ManagementState.Read(lab.Data).IsStopped(name));
        Assert.IsFalse(File.Exists(Path.Combine(sample.Home, "calls.jsonl")));
        await lab.StartAsync(PilotMode, ct);
        await using (var client = await lab.ClientAsync(PilotMode, true, ct))
        {
            await client.Resume(sample.First, ct);
            await lab.CheckHostAsync(client, 1, ct);
            CollectionAssert.AreEqual(new[] { "Amber reply 1" }, PilotAnswers(client, sample.First));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckDisk("same question", PilotText);

        async Task Manage(string command)
        {
            await using (var active = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(300), ct))
                Assert.IsNull(active);
            var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
            var info = new ProcessStartInfo(exe)
            {
                ArgumentList = { command, "--pipe", lab.Pipe, "--data", lab.Data, "--agent", name },
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
            using var cli = Process.Start(info)!;
            var output = cli.StandardOutput.ReadToEndAsync(ct);
            var error = cli.StandardError.ReadToEndAsync(ct);
            await cli.WaitForExitAsync(ct);
            Assert.AreEqual(0, cli.ExitCode, (await error) + (await output));
        }
    }
}
