using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow(false, "done")]
    [DataRow(true, "done")]
    [DataRow(false, "active")]
    [DataRow(true, "unknown")]
    public async Task NativeProcessCatalogReloadsLongPairAfterUpgrade(bool busyFirst, string after)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var a = sample.First;
        var b = sample.Second;
        SetupPair(sample, lab, true);
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_PAIR_MESSAGES") is { } folder)
        {
            using var history = File.CreateText(Path.Combine(sample.Home, "pilot-events.jsonl"));
            foreach (var (root, path) in new[] { (a, "a.jsonl"), (b, "b.jsonl") })
                foreach (var line in File.ReadLines(Path.Combine(folder, path)))
                    history.WriteLine(new JsonObject { ["sessionId"] = root, ["update"] = JsonNode.Parse(line) }.ToJsonString());
        }
        lab.ConfigureCatalog(peers: true);
        string Marker(string path) => Path.Combine(sample.Home, path);
        File.WriteAllText(Marker("steering"), "ack-first");
        File.WriteAllText(Marker("await-cancel"), b);
        File.WriteAllText(Marker("hold-steered-turn"), "");
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_CATALOG_PREVIOUS_EXE") is { } old)
        {
            var install = Directory.CreateDirectory(Marker("install"));
            lab.CatalogServiceCopy = Path.Combine(install.FullName, TestDirs.Exe("Gorynych.Service"));
            File.Copy(old, lab.CatalogServiceCopy);
        }
        File.WriteAllText(Marker("work-during-upgrade"), after);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(a, ct);
            await user.Resume(b, ct);
            await PeerStatus(user, 2, ct);
            await PilotSend(user, b, ct, "work");
            await LinkHarness.Until(() => PilotRunning(user, b), "running").WaitAsync(ct);
            await user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(b, "update"), ct);
            await LinkHarness.Until(() => File.Exists(Marker("paused")), "hold").WaitAsync(ct);
            if (lab.CatalogServiceCopy is not null && OperatingSystem.IsWindows())
                UpdateCommand.RememberNativeHosts((await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct))!.AsObject(), lab.Data);
        }
        await lab.StopAsync(restart: true);
        if (lab.CatalogServiceCopy is { } copy)
        {
            File.Move(copy, copy + ".previous");
            if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") is { } current)
                File.Copy(current, copy);
            else
                foreach (var file in Directory.GetFiles(Path.GetDirectoryName(BridgeTests.ServiceExe())!))
                    File.Copy(file, Path.Combine(Path.GetDirectoryName(copy)!, Path.GetFileName(file)));
        }
        await lab.StartAsync(CatalogMode, ct);
        var order = busyFirst ? new[] { b, a } : new[] { a, b };
        try
        {
            await using var early = await lab.ClientAsync(CatalogMode, true, ct);
            foreach (var id in order)
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => early.Resume(id, ct));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        finally
        {
            File.WriteAllText(Marker("await-cancel"), "");
            File.WriteAllText(Marker("release"), "");
        }
        await using (var fresh = await lab.ClientAsync(CatalogMode, true, ct))
        {
            while (true)
            {
                var status = await fresh.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                var hosts = status!["agents"]!.AsArray().SelectMany(agent => agent!["hosts"]!.AsArray()).ToArray();
                if (hosts.Length > 0 && hosts.All(h => (int)h!["turns"]! == 0)) break;
                await Task.Delay(50, ct);
            }
            if (after != "done")
            {
                foreach (var id in order)
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fresh.Resume(id, ct));
                Assert.HasCount(2, lab.Calls("session/resume"));
                Assert.HasCount(1, lab.Calls("session/prompt"));
                Assert.IsEmpty(lab.Calls("session/cancel"));
                return;
            }
            foreach (var id in order)
            {
                await fresh.Resume(id, ct);
                var expected = File.ReadLines(Marker("pilot-events.jsonl")).Select(line => JsonNode.Parse(line)!)
                    .Where(row => (string?)row["sessionId"] == id).Select(row => row["update"]!.AsObject());
                var replay = fresh.Routed.Where(r => r.Address == id).Select(r => r.Update)
                    .TakeWhile(row => (string?)row["sessionUpdate"] != "replay_complete");
                Assert.IsTrue(NativeMessages(expected, trim: false).SequenceEqual(NativeMessages(replay, trim: false)));
            }
            await PeerStatus(fresh, 2, ct);
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
    }
}
