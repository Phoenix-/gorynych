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
        if (lab.CatalogServiceCopy is not null)
        {
            // The first complete replay after service replacement established
            // an idle position. Reopen before the periodic sweep can run.
            await using var reloaded = await lab.ClientAsync(CatalogMode, true, ct);
            foreach (var id in order) await reloaded.Resume(id, ct);
            await PeerStatus(reloaded, 2, ct);
            var report = await reloaded.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            var current = report!["agents"]!.AsArray().SelectMany(agent => agent!["hosts"]!.AsArray())
                .Where(h => (bool)h!["current"]!).SelectMany(h => h!["sessions"]!.AsArray())
                .Select(s => (string)s!).ToArray();
            CollectionAssert.IsSubsetOf(order, current);
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessCatalogReloadsAfterFailedLiveReader(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, true);
        lab.ConfigureCatalog(peers: true);
        var root = sample.First;
        void Signal(string path) => File.WriteAllText(Path.Combine(sample.Home, path), "");
        Signal("break-reader");
        await lab.StartAsync(CatalogMode, ct);
        await using var control = await lab.ClientAsync(CatalogMode, false, ct);
        await using var user = await lab.ClientAsync(CatalogMode, true, ct);
        await user.Resume(root, ct);
        await PilotSend(user, root, ct);
        await LinkHarness.Until(() => PilotRunning(user, root), "running").WaitAsync(ct);
        await PeerStatus(control, 1, ct);
        Signal("break-now");
        await PeerStatus(control, 0, ct);
        await user.DisposeAsync();
        await using var fresh = await lab.ClientAsync(CatalogMode, true, ct);
        try
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fresh.Resume(root, ct));
            var busy = await CatalogManagement(control, GorynychProtocol.MethodStop, name, ct);
            Assert.IsFalse((bool)busy!["stopped"]!);
            Assert.HasCount(1, lab.Calls("session/resume"));
        }
        finally { Signal("finish-now"); }
        await WaitForHostTurnsAsync(control, ct);
        await fresh.Resume(root, ct);
        await PilotWait(fresh, root, "Amber reply 2", ct);
        await PeerStatus(fresh, 1, ct);
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        var result = await CatalogManagement(control, GorynychProtocol.MethodStop, name, ct);
        Assert.IsTrue((bool)result!["stopped"]!, result.ToJsonString());
    }

    static async Task WaitForHostTurnsAsync(ProcessReader control, CancellationToken ct)
    {
        while (true)
        {
            var status = await control.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            var hosts = status!["agents"]!.AsArray().SelectMany(agent => agent!["hosts"]!.AsArray()).ToArray();
            if (hosts.Length > 0 && hosts.All(h => (int)h!["turns"]! == 0)) break;
            await Task.Delay(50, ct);
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false, "async")]
    [DataRow(true, "async")]
    [DataRow(false, "blocking")]
    [DataRow(false, "tool")]
    [DataRow(false, "request")]
    [DataRow(false, "mixed")]
    public async Task NativeProcessCatalogRecoversWithPendingForm(bool sameRoot, string style)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        SetupPair(sample, lab, large: true);
        lab.ConfigureCatalog(peers: true);
        var root = sample.First;
        var asking = sameRoot ? root : sample.Second;
        var form = Path.Combine(sample.Home, "form-on-prompt");
        var receipts = Path.Combine(sample.Home, "form-replies.jsonl");
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Listen(ProcessReader client) => client.Rpc.RequestHandler = (req, token) =>
        {
            Assert.AreEqual("elicitation/create", req.Method);
            Assert.AreEqual(asking, (string?)req.Params!["sessionId"]);
            seen.TrySetResult();
            return answer.Task.WaitAsync(token);
        };
        void Signal(string path) => File.WriteAllText(Path.Combine(sample.Home, path), "");
        await lab.StartAsync(CatalogMode, ct);
        await using var control = await lab.ClientAsync(CatalogMode, false, ct);
        await using var owner = await lab.ClientAsync(CatalogMode, true, ct, forms: true);
        await using var first = await lab.ClientAsync(CatalogMode, true, ct, forms: true);
        var reader = sameRoot ? owner : first;
        Listen(owner);
        await reader.Resume(root, ct);
        if (!sameRoot) await owner.Resume(asking, ct);
        File.WriteAllText(form, style);
        await PilotSend(owner, asking, ct);
        await seen.Task.WaitAsync(ct);
        await owner.WaitForTurn(ct);
        File.Delete(form);
        Signal("break-reader");
        await PilotSend(reader, root, ct);
        await LinkHarness.Until(() => PilotRunning(reader, root), "running").WaitAsync(ct);
        await using var fresh = await lab.ClientAsync(CatalogMode, true, ct, forms: true);
        if (sameRoot) seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Listen(fresh);
        try
        {
            Signal("break-now");
            await PeerStatus(control, sameRoot ? 0 : 1, ct);
            // Retire the broken bridge before idle. Otherwise its automatic
            // reconnect races the one explicit replacement reader below.
            await reader.DisposeAsync();
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fresh.Resume(root, ct));
        }
        finally { Signal("finish-now"); }
        await WaitForHostTurnsAsync(control, ct);
        Assert.IsFalse(File.Exists(receipts));
        if (style != "async")
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => fresh.Resume(root, ct));
            Assert.HasCount(2, lab.Calls("session/resume"));
            return;
        }
        await fresh.Resume(root, ct);
        await PilotWait(fresh, root, sameRoot ? "Amber reply 3" : "Amber reply 2", ct);
        await PeerStatus(control, sameRoot ? 1 : 2, ct);
        await seen.Task.WaitAsync(ct);
        Assert.IsFalse(File.Exists(receipts));
        var stop = await CatalogManagement(control, GorynychProtocol.MethodStop, "codex-acp", ct);
        Assert.IsFalse((bool)stop!["stopped"]!);
        answer.SetResult(new JsonObject { ["action"] = "decline" });
        await LinkHarness.Until(() => File.Exists(receipts + ".ready"), "form answered").WaitAsync(ct);
        Assert.HasCount(1, File.ReadAllLines(receipts));
        Assert.HasCount(sameRoot ? 2 : 3, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogKeepsPlansAcrossLiveAndReplay()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        SetupPair(sample, lab, true);
        lab.ConfigureCatalog(peers: true);
        var root = sample.First;
        File.WriteAllText(Path.Combine(sample.Home, "plan-sample"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using var user = await lab.ClientAsync(CatalogMode, true, ct);
        await user.Resume(root, ct);
        await PilotSend(user, root, ct);
        await PilotWait(user, root, "Amber reply 2", ct);
        await PeerStatus(user, 1, ct);
        await using var other = await lab.ClientAsync(CatalogMode, true, ct);
        await other.Resume(root, ct);
        await PilotWait(other, root, "Amber reply 2", ct);
        foreach (var reader in new[] { user, other })
        {
            var plans = reader.Routed.Where(r => r.Address == root &&
                (string?)r.Update["sessionUpdate"] is "plan_update" or "plan_removed").Select(r => r.Update).ToArray();
            Assert.HasCount(3, plans);
            Assert.AreEqual("items", (string?)plans[0]["plan"]!["type"]);
            Assert.AreEqual("# Plan", (string?)plans[1]["plan"]!["content"]);
            Assert.AreEqual("p", (string?)plans[2]["planId"]);
        }
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogKeepsReaderAcrossPerCallTokenUsage()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        SetupPair(sample, lab, true);
        lab.ConfigureCatalog(peers: true);
        var root = sample.First;
        File.WriteAllText(Path.Combine(sample.Home, "usage-sample"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using var user = await lab.ClientAsync(CatalogMode, true, ct);
        await user.Resume(root, ct);
        await PeerStatus(user, 1, ct);
        for (var i = 1; i <= 2; i++)
        {
            await PilotSend(user, root, ct);
            await PilotWait(user, root, $"Amber reply {i + 1}", ct);
            await PeerStatus(user, 1, ct);
        }
        Assert.AreEqual(2, user.Routed.Count(r => r.Address == root &&
            (string?)r.Update["sessionUpdate"] == "usage_update" && (int?)r.Update["used"] == 1357));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }
}
