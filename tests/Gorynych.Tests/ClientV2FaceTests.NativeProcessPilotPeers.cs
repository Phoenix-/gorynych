using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativePilotPeerPinsAreExplicitAndVolatile()
    {
        const string flag = "--native-test-peer-pin";
        const string writer = "--native-test-write-root";
        string[] process = ["--pipe", "gyn207-" + Guid.NewGuid().ToString("N"), "--data", TestDirs.New(),
            "--agents", "codex-acp", "--hosts", "on", "--upstream-acp-v2", "codex-acp", "--no-peers"];
        static NativeProcessExperiment Read(string[] values)
        {
            var line = CommandLine.Parse(values);
            return NativeProcessExperiment.Read(line, ServiceSettings.FromCommandLine(line))!;
        }

        string[] pilot = [.. process, "--native-test-mode", PilotMode];
        string[] writers = [.. pilot, writer, "test"];
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        var pin = offer.Pin("codex-acp", "test");
        string[] direct = ["serve", .. writers, flag, pin];
        var profile = Read(direct);
        Assert.IsNotNull(profile.Discovery?.Peers);
        var launch = new List<string>();
        profile.ForwardToService(launch);
        CollectionAssert.AreEqual(new[] { "--native-test-mode", PilotMode, writer, "test" }, launch);
        Assert.IsFalse(ServiceSettings.FromCommandLine(CommandLine.Parse(direct)).PersistentServiceArguments()
            .Any(s => s == flag || s.Contains(pin, StringComparison.Ordinal)));
        foreach (string[] invalid in new string[][]
        {
            ["acp", "--agent", "codex-acp", .. writers, flag, pin],
            [.. process, flag, pin], [.. pilot, "--native-test-root", "test", flag, pin],
            [.. process, "--native-test-mode", "new", flag, pin],
            [.. writers, flag], [.. writers, flag, "not-a-pin"], [.. writers, flag, new string('G', 64)],
            [.. writers, flag, pin, flag, pin],
            [.. writers, .. Enumerable.Range(0, 2 * NativeDiscovery.Limit + 1)
                .SelectMany(i => new[] { flag, i.ToString("X64") })],
        })
            Assert.ThrowsExactly<UsageException>(() => Read(invalid));
    }

    [TestMethod]
    [DataRow("root")]
    [DataRow("child")]
    [DataRow("gap")]
    [DataRow("eviction")]
    [DataRow("other")]
    [DataRow("disconnect")]
    public void NativePilotPeerRefreshRechecksIdleAtTheAdapterWriter(string change)
    {
        var ingress = new NativeIngress(4, 4096);
        using var owner = new CancellationTokenSource();
        var token = owner.Token;
        var id = Guid.NewGuid();
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, token, false));
        var first = ingress.StartRelay(Session, id, false);
        ingress.EndRelay(first, true);
        ingress.ReleaseRelay(Session, token, id);
        var cursor = first.End!.Value;
        id = Guid.NewGuid();
        Assert.IsNull(ingress.ReserveRelay(Session, id, token, true, cursor with { Root = "other" }));
        Assert.IsNull(ingress.ReserveRelay(Session, id, token, true, cursor with { Connection = Guid.NewGuid() }));
        Assert.IsNull(ingress.ReserveRelay(Session, id, token, false, cursor));
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, token, true, cursor));
        var repeat = ingress.StartRelay(Session, id, true);
        Assert.IsFalse(ingress.CoversInput(cursor));
        Assert.IsFalse(ingress.Unchanged(cursor));
        switch (change)
        {
            case "root": ingress.Append(new(Session, null, new() { ["sessionUpdate"] = "state_update", ["state"] = "running" })); break;
            case "child": ingress.Append(new("child", Session, new() { ["sessionUpdate"] = "notice" })); break;
            case "gap": ingress.Forget(Session); break;
            case "disconnect": owner.Cancel(); break;
            default:
                for (int i = 0; i < (change == "eviction" ? 5 : 1); ++i)
                    ingress.Append(new("other", null, new() { ["sessionUpdate"] = "notice" }));
                break;
        }
        Assert.AreEqual(change == "other", ingress.AdmitPeerRefresh(repeat));
        Assert.IsFalse(ingress.AdmitPeerRefresh(repeat), "A refresh can enter the adapter writer only once.");
        ingress.EndRelay(repeat, true);
        Assert.IsFalse(ingress.AdmitPeerRefresh(repeat));
        ingress.ReleaseRelay(Session, token, id);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "complete")]
    [DataRow("claude-acp", "complete")]
    [DataRow("codex-acp", "absent")]
    [DataRow("codex-acp", "late")]
    public async Task NativeProcessPilotPeersRequireConfirmedIdleAfterReset(string name, string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        string root = sample.First;
        await using var lab = sample.Prepare(name);
        lab.PeerPins = [offer.Pin(name, root)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        File.WriteAllText(Path.Combine(sample.Home, "peer-refresh"), outcome);
        File.WriteAllText(Path.Combine(sample.Home, "hold-peer-reset"), "");
        await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, false, ct);
        await editor.Resume(root, ct);
        await using var owner = await lab.ClientAsync(PilotMode, false, ct);
        var refresh = Bind(owner, root, offer, ct);
        try
        {
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")) || refresh.IsCompleted,
                "before the confirmed idle").WaitAsync(ct);
            Assert.IsFalse(refresh.IsCompleted);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(editor, root, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(owner, root, ct));
            Assert.IsEmpty(lab.Calls("session/prompt"));
        }
        finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
        if (outcome == "complete")
        {
            await refresh;
            await LinkHarness.Until(() => editor.Rows.Count(r => (string?)r["state"] == "idle") == 3,
                "all state changes on first reader").WaitAsync(ct);
            foreach (var reader in new[] { editor, owner })
            {
                var states = reader.Rows.Where(r => (string?)r["sessionUpdate"] == "state_update").TakeLast(3).ToArray();
                CollectionAssert.AreEqual(new[] { "unknown", "idle", "idle" }, states.Select(r => (string?)r["state"]).ToArray());
                Assert.IsTrue(states.Last()["background"] is JsonArray { Count: 0 });
            }
            Assert.AreEqual("input-2", await PilotSend(editor, root, ct));
            await PilotWait(editor, root, "Amber reply 2", ct);
            await PilotWait(owner, root, "Amber reply 2", ct);
            Assert.HasCount(1, lab.Calls("session/prompt"));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => refresh);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(owner, root, ct));
            Assert.IsEmpty(lab.Calls("session/prompt"));
        }
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await lab.StopAsync(false);
        lab.CheckDisk(offer.Token);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "opening")]
    [DataRow("claude-acp", "opening")]
    [DataRow("codex-acp", "binding")]
    [DataRow("claude-acp", "binding")]
    [DataRow("codex-acp", "overwritten")]
    [DataRow("claude-acp", "overwritten")]
    public async Task NativeProcessPilotPeersRequireReportedBackground(string name, string stage)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        string root = sample.First;
        await using var lab = sample.Prepare(name);
        lab.PeerPins = [offer.Pin(name, root)];
        File.WriteAllText(Path.Combine(sample.Home, "peer-background"), stage);
        await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, false, ct);
        await editor.Resume(root, ct);
        var idle = editor.Rows.Last(r => (string?)r["sessionUpdate"] == "state_update");
        Assert.AreEqual("idle", (string?)idle["state"]);
        Assert.AreEqual(stage == "opening", idle["background"] is null);
        await using var owner = await lab.ClientAsync(PilotMode, false, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => owner.Rpc.SendRequestAsync("session/resume",
            offer.Resume(root, PeerExecutable()), ct));
        CollectionAssert.AreEqual(stage == "opening" ? new[] { "" } : new[] { "", offer.Server }, OpenServers(lab, root));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(owner, root, ct));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await lab.StopAsync(false);
        lab.CheckDisk(offer.Token);
    }

    static string ToolPipe() => "gyn207-tools-" + Guid.NewGuid().ToString("N");

    static string PeerExecutable() => Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE")
        ?? BridgeTests.ServiceExe();

    static string[] OpenServers(ProcessLab lab, string root) =>
        lab.Calls("session/resume").Where(c => (string?)c["params"]?["sessionId"] == root)
            .Select(c => c["params"]?["mcpServers"] is JsonArray { Count: > 0 } list
                ? (string)list.Single()!["name"]! : "").ToArray();

    static async Task Bind(ProcessReader reader, string root, NativePeerCoordinator.Offer offer, CancellationToken ct)
    {
        var result = await reader.Rpc.SendRequestAsync("session/resume", offer.Resume(root, PeerExecutable()), ct);
        Assert.IsNotNull(result);
        Assert.AreEqual(true, (bool?)result["_meta"]?[GorynychProtocol.MetaSessionSteering]);
        Assert.IsFalse(result.ToJsonString().Contains(offer.Token, StringComparison.Ordinal));
        var updates = reader.Routed.Where(r => r.Address == root).Select(r => r.Update).ToArray();
        Assert.AreEqual(1, updates.Count(u => (string?)u["sessionUpdate"] == "replay_complete"));
        var state = updates.Last(u => (string?)u["sessionUpdate"] == "state_update");
        Assert.AreEqual("idle", (string?)state["state"]);
        Assert.IsTrue(state["background"] is JsonArray { Count: 0 });
        Assert.IsFalse(updates.Any(u => u.ToJsonString().Contains(offer.Token, StringComparison.Ordinal)));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotPeersRequireFreshIdleBinding(string name, bool paged)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        if (paged) SeedPagedPilot(sample, a);
        var first = new NativePeerCoordinator.Offer(ToolPipe());
        var next = new NativePeerCoordinator.Offer(ToolPipe());
        lab.PeerPins = [first.Pin(name, a), next.Pin(name, a)];
        await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(a, ct);
        await editor.Resume(b, ct);
        await using (var owner = await lab.ClientAsync(PilotMode, false, ct))
        {
            await Bind(owner, a, first, ct);
            CollectionAssert.AreEqual(new[] { "", first.Server }, OpenServers(lab, a));
            await using var other = await lab.ClientAsync(PilotMode, false, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(other, a, next, ct));
            Assert.IsEmpty(other.Rows);
            await other.Resume(a, ct);
            await other.Resume(b, ct);
            CollectionAssert.AreEqual(paged ? new[] { "", first.Server, first.Server } :
                new[] { "", first.Server }, OpenServers(lab, a));
            CollectionAssert.AreEqual(new[] { "" }, OpenServers(lab, b));
            await lab.CheckHostAsync(owner, 1, ct);
        }
        // A fresh history request while idle removes the old server. The
        // original editor stays subscribed and receives no replay duplicate.
        await using var detached = await lab.ClientAsync(PilotMode, false, ct);
        await detached.Resume(a, ct);
        Assert.AreEqual("", OpenServers(lab, a).Last());
        await using var renewed = await lab.ClientAsync(PilotMode, false, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(renewed, a, first, ct));
        await Bind(renewed, a, next, ct);
        Assert.AreEqual(next.Server, OpenServers(lab, a).Last());
        await lab.CheckHostAsync(editor, 1, ct);
        Assert.AreEqual(2, editor.Rows.Count(u => (string?)u["sessionUpdate"] == "replay_complete"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await editor.DisposeAsync();
        await lab.StopAsync(false);
        lab.CheckDisk(first.Token, next.Token, first.Server, next.Server);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotPeersRejectUnsignedOrMisaddressedServers(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        string a = sample.First, b = sample.Second;
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        lab.PeerPins = [offer.Pin(name, a), offer.Pin(name, sample.Watch)];
        await lab.StartAsync(PilotMode, ct);
        await using var client = await lab.ClientAsync(PilotMode, false, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(client, a, offer, ct));
        Assert.IsEmpty(lab.Calls("session/resume"), "Reading history must come first.");
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(a, ct);
        await editor.Resume(b, ct);
        await editor.Resume(sample.Watch, ct);
        await using var bridge = await lab.ClientAsync(PilotMode, true, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(bridge, a, offer, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(client, b, offer, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(client, sample.Watch, offer, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(client, a, new(ToolPipe()), ct));
        foreach (Action<JsonObject> change in new Action<JsonObject>[]
        {
            s => s["type"] = "http", s => s["command"] = PeerExecutable() + ".invalid",
            s => s["args"]![1] = "--token", s => s["args"]!.AsArray().Add(JsonValue.Create("--extra")),
            s => s["env"]!.AsArray().Add(new JsonObject { ["name"] = "UNEXPECTED", ["value"] = "1" }),
            s => s["name"] = "other", s => s["args"]![2] = ToolPipe(),
            s => s["_meta"] = new JsonObject(), s => s["url"] = "http://invalid.local/",
        })
        {
            var request = offer.Resume(a, PeerExecutable());
            change(request["mcpServers"]![0]!.AsObject());
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync("session/resume", request, ct));
        }
        Assert.HasCount(3, lab.Calls("session/resume"));
        Assert.IsEmpty(client.Rows);
        Assert.IsEmpty(bridge.Rows);
        await Bind(client, a, offer, ct);
        Assert.HasCount(4, lab.Calls("session/resume"));
        await bridge.DisposeAsync();
        await editor.DisposeAsync();
        await lab.StopAsync(false);
        lab.CheckDisk(offer.Token);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotPeersRequireOneDedicatedConnection(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        var approval = new NativePeerCoordinator.Offer(ToolPipe());
        lab.PeerPins = [approval.Pin(name, a)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(a, ct);
        await editor.Resume(b, ct);

        // A tab that closed earlier is still a regular multi-tab RPC.
        await using var regular = await lab.ClientAsync(PilotMode, false, ct);
        await regular.Resume(b, ct);
        await DiscoveryClose(regular, b, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(regular, a, approval, ct));
        await using var owner = await lab.ClientAsync(PilotMode, false, ct);
        var partial = approval.Resume(a, PeerExecutable());
        partial.Remove("replayFrom");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => owner.Rpc.SendRequestAsync("session/resume", partial, ct));

        File.WriteAllText(Path.Combine(sample.Home, "hold-peer"), "");
        var pending = Bind(owner, a, approval, ct);
        try
        {
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")) || pending.IsCompleted,
                "hold the adapter's tools reply", 15000).WaitAsync(ct);
            if (pending.IsFaulted) await pending;
            Assert.IsFalse(pending.IsCompleted);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => owner.Resume(b, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(owner, lab.Workspace, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(owner, a, ct));
            Assert.IsFalse(owner.Rpc.IsClosed);
            await regular.Resume(b, ct);
        }
        finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
        await pending;
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => owner.Resume(b, ct));
        Assert.IsFalse(owner.Routed.Any(row => row.Address != a));
        await DiscoveryClose(owner, a, ct);
        await LinkHarness.Until(() => owner.Rpc.IsClosed, "coordinator revoked after close").WaitAsync(ct);
        await using var late = await lab.ClientAsync(PilotMode, false, ct);
        await late.Resume(a, ct);
        CollectionAssert.AreEqual(new[] { "", approval.Server, "" }, OpenServers(lab, a));
        CollectionAssert.AreEqual(new[] { "" }, OpenServers(lab, b));
        Assert.IsEmpty(lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await editor.DisposeAsync();
        await lab.StopAsync(false);
        lab.CheckDisk(approval.Token);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotPeersLeaveActiveTurnAlone(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var a = sample.First;
        var approval = new NativePeerCoordinator.Offer(ToolPipe());
        lab.PeerPins = [approval.Pin(name, a)];
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "ack-first");
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), a);
        await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(a, ct);
        await PilotSend(editor, a, ct);
        await LinkHarness.Until(() => PilotRunning(editor, a), "running before enrollment").WaitAsync(ct);
        await using var direct = await lab.ClientAsync(PilotMode, false, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Bind(direct, a, approval, ct));
        CollectionAssert.AreEqual(new[] { "" }, OpenServers(lab, a));
        Assert.IsEmpty(direct.Rows);
        Assert.IsTrue(PilotRunning(editor, a));
        await editor.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(a, "finish now"), ct);
        await editor.WaitForTurn(ct);
        await Bind(direct, a, approval, ct);
        CollectionAssert.AreEqual(new[] { "", approval.Server }, OpenServers(lab, a));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await editor.DisposeAsync();
        await lab.StopAsync(false);
        lab.CheckDisk(approval.Token);
    }
}
