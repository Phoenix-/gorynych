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
        await ManageOffline(lab, "stop", name, ct);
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

        await ManageOffline(lab, "start", name, ct);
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
        CheckOnlyMaintenanceResume(lab);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "claude-acp")]
    [DataRow("claude-acp", "codex-acp")]
    public async Task NativeProcessPilotStopAllPreventsBridgeRelaunch(string name, string other)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await lab.StopAsync(restart: false);
        await ManageOffline(lab, "stop", null, ct);
        Assert.IsTrue(ManagementState.Read(lab.Data).StoppedAll);

        lab.ExpectBridgeLaunch();
        using (var blocked = Process.Start(lab.Command("acp", PilotMode))!)
        {
            var output = blocked.StandardOutput.ReadToEndAsync(ct);
            var error = blocked.StandardError.ReadToEndAsync(ct);
            blocked.StandardInput.Close();
            await blocked.WaitForExitAsync(ct);
            var hint = await error;
            Assert.AreEqual(1, blocked.ExitCode, hint);
            StringAssert.Contains(hint, "stop --all");
            StringAssert.Contains(hint, "start --agent");
            StringAssert.Contains(hint, "--pipe");
            StringAssert.Contains(hint, "--data");
            Assert.IsFalse(hint.Contains("start --all", StringComparison.Ordinal), hint);
            Assert.AreEqual("", await output);
        }
        Assert.IsTrue(ManagementState.Read(lab.Data).StoppedAll);
        Assert.IsFalse(File.Exists(Path.Combine(sample.Home, "calls.jsonl")));

        // An offline start of one adapter clears only that hold. The next
        // bridge supplies the private pilot arguments for the new service.
        await ManageOffline(lab, "start", name, ct);
        var state = ManagementState.Read(lab.Data);
        Assert.IsFalse(state.StoppedAll);
        Assert.IsFalse(state.IsStopped(name));
        Assert.IsTrue(state.IsStopped(other));
        await using (var active = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(300), ct))
            Assert.IsNull(active);
        await using (var client = await lab.ClientAsync(PilotMode, true, ct))
        {
            await client.Resume(sample.First, ct);
            await lab.CheckHostAsync(client, 1, ct);
            CollectionAssert.AreEqual(new[] { "Amber reply 1" }, PilotAnswers(client, sample.First));
        }
        await lab.StopReattachedAsync();
        Assert.IsTrue(ManagementState.Read(lab.Data).IsStopped(other));
        CheckOnlyMaintenanceResume(lab);
    }

    static void CheckOnlyMaintenanceResume(ProcessLab lab)
    {
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckDisk("same question", PilotText);
    }

    static async Task ManageOffline(ProcessLab lab, string command, string? name, CancellationToken ct)
    {
        await using (var active = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(300), ct))
            Assert.IsNull(active);
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        var info = new ProcessStartInfo(exe)
        {
            ArgumentList = { command, "--pipe", lab.Pipe, "--data", lab.Data },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (name is null)
        {
            Assert.AreEqual("stop", command, "An offline start --all would launch an ordinary service.");
            info.ArgumentList.Add("--all");
        }
        else
        {
            info.ArgumentList.Add("--agent");
            info.ArgumentList.Add(name);
        }
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var cli = Process.Start(info)!;
        var output = cli.StandardOutput.ReadToEndAsync(ct);
        var error = cli.StandardError.ReadToEndAsync(ct);
        await cli.WaitForExitAsync(ct);
        Assert.AreEqual(0, cli.ExitCode, (await error) + (await output));
    }
}
