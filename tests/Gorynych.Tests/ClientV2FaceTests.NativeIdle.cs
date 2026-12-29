using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // The test conductor samples Hosts.Build each time it checks the link.
    sealed class MutableGeneration(IAgentAdapter adapter) : IAgentAdapter, IGenerationIdentity
    {
        public string Name => adapter.Name;
        public string DisplayName => adapter.DisplayName;
        public string? GenerationIdentity => null;
        public void RefreshGenerationIdentity() { }
        public Task<AgentInstance> StartAsync(CancellationToken ct) => adapter.StartAsync(ct);
    }

    [TestMethod]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", false, false)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", true, true)]
    public async Task NativeIdleUnloadDefersMovingAnActiveStreamToANewBuild(string name, bool viewer, bool resumed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, existing: name, process: true, viewer: viewer, idleClock: clock);
        var client = await lab.Connect(ct);
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var original = lab.Route;
        Assert.IsTrue(original.Current);
        var source = lab.Source!;
        var handler = source.RequestHandler!;
        int closed = 0;
        source.RequestHandler = (req, token) =>
        {
            if (req.Method == "session/close") Interlocked.Increment(ref closed);
            return handler(req, token);
        };
        lab.Hosts.Build = "build-2";
        Assert.IsFalse(original.Current);
        try
        {
            await lab.Service.TryMoveAsync(Session, false, ct);
            Assert.AreEqual(0, closed, "An active reader still owns this stream.");
            Assert.AreSame(original, lab.Route);
            await lab.Active(1, ct);
        }
        finally { await client.DisposeAsync(); }
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(2)) != 0, "last reader idle timer").WaitAsync(ct);
        if (resumed)
            lab.Ingress.Append(new(Session, null, FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""")));
        // Drive the periodic sweep once after detach, then the original timer.
        await lab.Service.TryMoveAsync(Session, false, ct);
        Assert.AreEqual(resumed ? 0 : 1, closed);
        clock.Advance(TimeSpan.FromMinutes(2));
        await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        Assert.AreEqual(resumed ? 0 : 1, closed);
        Assert.AreEqual(resumed, lab.Host.IsLive(Session));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", true, "idle")]
    [DataRow("claude-acp", false, "idle")]
    [DataRow("codex-acp", true, "running")]
    [DataRow("claude-acp", true, "background")]
    [DataRow("codex-acp", false, "background")]
    [DataRow("claude-acp", false, "running")]
    [DataRow("codex-acp", true, "child")]
    [DataRow("claude-acp", true, "sibling")]
    [DataRow("codex-acp", false, "evicted")]
    [DataRow("claude-acp", false, "reopened")]
    public async Task NativeIdleUnloadRechecksAnUnattendedSession(string name, bool viewer, string raced)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, existing: name, process: true, viewer: viewer, idleClock: clock);
        var first = await lab.Connect(ct);
        await FollowLab.Open(first, ct);
        var peer = await lab.Connect(ct);
        await FollowLab.Open(peer, ct);
        await lab.Active(2, ct);
        var original = lab.Route;
        var source = lab.Source!;
        var handler = source.RequestHandler!;
        int sent = 0, closed = 0;
        JsonNode? privateMeta = null;
        source.RequestHandler = (req, token) =>
        {
            if (req.Method == "session/close")
            {
                privateMeta = req.Params?["_meta"];
                Interlocked.Increment(ref closed);
            }
            return handler(req, token);
        };
        lab.Hosts.WireOf(lab.Hosts[name]).HoldBackFromLink(line =>
        {
            if (line.Contains("\"session/close\"") && Interlocked.Increment(ref sent) == 1 && raced != "idle")
            {
                var running = FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
                switch (raced)
                {
                    case "running": lab.Ingress.Append(new(Session, null, running)); break;
                    case "child": lab.Ingress.Append(new("child", Session, running)); break;
                    case "sibling": lab.Ingress.Append(new("other", null, running)); break;
                    case "evicted":
                        for (var i = 0; i < 130; ++i) lab.Ingress.Append(new("other", null, running));
                        break;
                    case "reopened": lab.Ingress.Forget(Session); break;
                    case "background":
                        lab.Ingress.Append(new(Session, null,
                            FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}""")));
                        lab.Ingress.Append(new(Session, null,
                            FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"shell"}]}""")));
                        break;
                }
            }
            return false;
        });
        await first.DisposeAsync();
        await lab.Active(1, ct);
        await Elapse(10);
        Assert.AreEqual(0, sent, "The remaining reader still holds the session.");
        await peer.DisposeAsync();
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(2)) != 0, "last reader idle timer").WaitAsync(ct);
        await Elapse(1);
        Assert.AreEqual(0, sent);
        await Elapse(1);
        Assert.AreEqual(1, sent, "Expected one conditional close at the host.");
        var quiet = raced is "idle" or "sibling";
        Assert.AreEqual(quiet ? 1 : 0, closed, "A late state change must prevent the adapter close.");
        Assert.IsNull(privateMeta);
        if (quiet)
        {
            Assert.IsFalse(lab.Host.IsLive(Session));
            await using var again = await lab.Connect(ct);
            await FollowLab.Open(again, ct);
            await lab.Active(1, ct);
            Assert.AreEqual(2, lab.Resumes);
        }
        else
        {
            Assert.AreSame(original, lab.Route);
            await Elapse(20);
            Assert.AreEqual(1, sent);
            Assert.AreEqual(1, lab.Resumes);
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();

        async Task Elapse(int seconds)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        }
    }

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativeIdleUnloadReleasesAFinishedTurnAfterTheSenderLeft(string name, bool early)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, existing: name, process: true, idleClock: clock);
        var client = await lab.Connect(ct);
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var controls = WatchAutomaticControls(lab);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "received" });
        var result = await client.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        Assert.AreEqual("received", (string?)result?["messageId"]);
        if (!early)
        {
            await lab.State("running");
            await LinkHarness.Until(() => lab.Feed.HasNativeWork, "observed running").WaitAsync(ct);
        }
        await client.DisposeAsync();
        await LinkHarness.Until(() => lab.Feed.Clients().Length == 0, "last client left").WaitAsync(ct);
        clock.Advance(TimeSpan.FromHours(2));
        await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        Assert.IsEmpty(controls);
        Assert.IsTrue(lab.Host.IsLive(Session));
        if (early) await lab.State("running");
        await lab.Message("user_message", "received", "work");
        await lab.State("idle");
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null && !lab.Feed.HasNativeWork &&
            clock.WaitingFor(TimeSpan.FromSeconds(2)) != 0, "unattended turn completed").WaitAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        Assert.IsFalse(lab.Host.IsLive(Session));
        Assert.HasCount(1, controls);
        Assert.Contains("session/close", controls.Single());
        Assert.HasCount(1, lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", true, "missing")]
    [DataRow("claude-acp", false, "missing")]
    [DataRow("codex-acp", false, "malformed")]
    [DataRow("claude-acp", true, "malformed")]
    public async Task NativeIdleUnloadCannotAssumeRejectionFromAnInvalidAnswer(string name, bool keys, string kind)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, keys: keys, process: true, idleClock: clock);
        var client = await lab.Connect(ct);
        await lab.Create(client, ct);
        await lab.Active(1, ct);
        var controls = WatchAutomaticControls(lab);
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(kind == "missing" ? new JsonObject() :
            new JsonObject { ["messageId"] = " " });
        if (keys) await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(client, "unknown", ct));
        else await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            client.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct));
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null, "failed adapter prompt").WaitAsync(ct);
        await client.DisposeAsync();
        await ElapseUnattendedAsync(lab, clock, ct);
        Assert.IsTrue(lab.Host.IsLive(Session));
        Assert.IsEmpty(controls);
        Assert.HasCount(1, lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeIdleUnloadCannotAssumeSupportForACloseGuard(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, existing: name, process: true, viewer: true, idleClock: clock);
        var client = await lab.Connect(ct);
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var controls = WatchAutomaticControls(lab);
        var reader = lab.Feed.ActiveNativeReader(lab.Feed.Clients().Single())!;
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        var sampled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"through\"") && sampled.TrySetResult(line));
        try
        {
            var pending = reader.RefreshAsync(ct);
            var message = JsonNode.Parse(await sampled.Task.WaitAsync(ct))!;
            var page = message["result"]!["_meta"]![NativeHostRead.Key]!.AsObject();
            Assert.IsTrue(page.Remove("guardViewerClose"));
            await wire.LinkEnd.Output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
            await pending;
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await client.DisposeAsync();
        await ElapseUnattendedAsync(lab, clock, ct);
        Assert.IsTrue(lab.Host.IsLive(Session));
        Assert.IsEmpty(controls);
        Assert.IsEmpty(lab.Calls);
    }

    static System.Collections.Concurrent.ConcurrentQueue<string> WatchAutomaticControls(NativeSessionLab lab)
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        lab.Hosts.WireOf(lab.Hosts[lab.Name]).AfterWriteToLink(line =>
        {
            if (line.Contains("\"session/close\"") || line.Contains("\"session/cancel\"")) requests.Enqueue(line);
            return Task.CompletedTask;
        });
        return requests;
    }

    static async Task ElapseUnattendedAsync(NativeSessionLab lab, ManualTime clock, CancellationToken ct)
    {
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(2)) != 0, "last reader idle timer").WaitAsync(ct);
        clock.Advance(TimeSpan.FromHours(12));
        await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        lab.Hosts.Build = "build-2";
        await lab.Service.TryMoveAsync(Session, false, ct);
    }

    [TestMethod]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeIdleUnloadNeedsTheEndOfAnAcknowledgedInput(string name, bool completed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var clock = new ManualTime();
        await using var lab = new NativeSessionLab(name, keys: true, process: true, idleClock: clock);
        var reader = await lab.Connect(ct);
        await lab.Create(reader, ct);
        await lab.Active(1, ct);
        var source = lab.Source!;
        int closed = 0;
        var handler = source.RequestHandler!;
        source.RequestHandler = (req, token) =>
        {
            if (req.Method == "session/close") Interlocked.Increment(ref closed);
            return handler(req, token);
        };
        lab.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["messageId"] = "early" });
        Assert.AreEqual("early", await NativeKeySend(reader, "once", ct));
        if (completed)
        {
            await lab.State("running");
            await lab.Message("user_message", "early", "the same");
            await lab.State("idle");
            await LinkHarness.Until(() => reader.Rows.Any(r => (string?)r["stopReason"] == "end_turn"),
                "acknowledged input ended").WaitAsync(ct);
        }
        await reader.DisposeAsync();
        await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(2)) != 0, "last reader idle timer").WaitAsync(ct);
        clock.Advance(TimeSpan.FromMinutes(20));
        await lab.Service.CleanupsIdleAsync().WaitAsync(ct);
        Assert.AreEqual(completed ? 1 : 0, closed);
        Assert.AreEqual(!completed, lab.Host.IsLive(Session));
        Assert.HasCount(1, lab.Calls);
        lab.NoJournal();
    }
}
