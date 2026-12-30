using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativePilotPeerInputBetweenReservationAndAdapterWriteIsLive(string adapter)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        static (JsonRpcConnection, JsonRpcConnection) Ends()
        {
            var link = new DuplexLink();
            return (new(link.ClientEnd.Input, link.ClientEnd.Output, "client"),
                new(link.AgentEnd.Input, link.AgentEnd.Output, "agent"));
        }
        var (clientRpc, localRpc) = Ends();
        var (upstreamRpc, fakeRpc) = Ends();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        var ingress = new NativeIngress(12, 4096);
        var observed = new TaskCompletionSource<NativeSessionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumes = 0;
        Task Emit(JsonObject row) => fake.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = Session, ["update"] = row,
        });
        fake.RequestHandler = async (request, _) =>
        {
            if (request.Method == "initialize") return AdapterReceiptInit();
            if (request.Method != "session/resume") throw new InvalidDataException(request.Method);
            Interlocked.Increment(ref resumes);
            await Emit(new() { ["sessionUpdate"] = "replay_complete" });
            await Emit(new() { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray() });
            return new JsonObject();
        };
        fake.Start();
        new UpstreamV2Connection(local, upstream, adapter)
        {
            Ingress = ingress,
            ObserveNative = row => { if ((string?)row.Update["state"] == "running") observed.TrySetResult(row); },
        }.Start();
        client.Start();
        await client.SendRequestAsync("initialize", FollowRow("""
            {"protocolVersion":1,"clientInfo":{"name":"peer tests","version":"1"}}
            """), ct);
        Task<JsonNode?> Load(Guid id) => client.SendRequestAsync("session/load", new JsonObject
        {
            ["sessionId"] = Session, ["cwd"] = TestDirs.New(), ["mcpServers"] = new JsonArray(),
            ["_meta"] = new JsonObject { [NativeHostRead.Key] = NativeHostRead.RelayOption(id) },
        }, ct);
        var initial = Guid.NewGuid();
        Assert.AreEqual(initial, ingress.ReserveRelay(Session, initial, ct, false));
        await Load(initial);
        ingress.ReleaseRelay(Session, ct, initial);
        var (connection, position) = ingress.Boundary();
        var cursor = new NativeIngress.Cursor(connection, Session, position);
        Assert.IsTrue(ingress.CoversInput(cursor));

        // Occupy the actual upstream writer. The adapter has received
        // no resume yet when it reports work on the original connection.
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Factory.StartNew(() => upstream.SendGuardedNotificationAsync("blocked", null, () =>
        {
            entered.SetResult();
            release.Wait(ct);
            return false;
        }), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        var repeat = Guid.NewGuid();
        Task<JsonNode?> pending;
        NativeSessionUpdate update;
        try
        {
            await entered.Task.WaitAsync(ct);
            Assert.AreEqual(repeat, ingress.ReserveRelay(Session, repeat, ct, true, cursor));
            pending = Load(repeat);
            await LinkHarness.Until(() => !ingress.CoversInput(cursor) || pending.IsCompleted,
                "reserved peer refresh").WaitAsync(ct);
            Assert.IsFalse(pending.IsCompleted);
            await Emit(new() { ["sessionUpdate"] = "state_update", ["state"] = "running", ["background"] = new JsonArray() });
            update = await observed.Task.WaitAsync(ct);
        }
        finally { release.Set(); }
        Assert.IsFalse(await writer);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => pending.WaitAsync(ct));
        Assert.IsFalse(update.History);
        Assert.AreEqual(1, resumes);
        Assert.AreEqual("running", (string?)ingress.Read(Session, cursor).Updates.Single().Update["state"]);
        ingress.ReleaseRelay(Session, ct, repeat);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task NativePilotPeerResetBindsToTheOrderedReply(bool confirmed, bool disconnect)
    {
        var ingress = new NativeIngress(12, 4096);
        using var owner = new CancellationTokenSource();
        var ct = owner.Token;
        var id = Guid.NewGuid();
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, ct, false));
        var first = ingress.StartRelay(Session, id, false);
        ingress.EndRelay(first, true);
        ingress.ReleaseRelay(Session, ct, id);
        var cursor = first.End!.Value;
        id = Guid.NewGuid();
        Assert.AreEqual(id, ingress.ReserveRelay(Session, id, ct, true, cursor));
        var repeat = ingress.StartRelay(Session, id, true);
        Assert.IsTrue(ingress.AdmitPeerRefresh(repeat));
        var reset = FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":null}""");
        await ingress.AppendAsync(new(Session, null, reset));
        var during = ingress.Read(Session, cursor);
        Assert.IsTrue(during.Updates.Single().PeerReset);
        if (disconnect) owner.Cancel();
        await ingress.AppendAsync(new(Session, null,
            FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":null}""")));
        Assert.IsFalse(ingress.CoversInput(during.Next));
        var idle = FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        if (confirmed) await ingress.AppendAsync(new(Session, null, idle));
        ingress.EndRelay(repeat, true);
        ingress.ReleaseRelay(Session, ct, id);
        if (!confirmed) await ingress.AppendAsync(new(Session, null, idle));
        Assert.IsFalse(ingress.CoversInput(cursor), "A cursor before the reset cannot authorize input.");
        var final = ingress.Read(Session, cursor);
        Assert.AreEqual(!confirmed, final.Gap);
        Assert.AreEqual(!confirmed || disconnect, repeat.Failed);
        if (confirmed) Assert.IsTrue(ingress.CoversInput(final.Next));

        // The adapter cannot claim the private transition in its payload.
        var normal = new NativeTranscript(Session, follow: true, created: true, work: true, streaming: true);
        reset["peerReset"] = true;
        Assert.ThrowsExactly<JsonRpcException>(() => normal.Project(new(Session, null, reset)));
    }

    static NativeSessionLab PeerSessionLab(params NativePeerCoordinator.Offer[] offers) =>
        new(existing: "codex-acp", pilot: true, process: true,
            peers: new(offers.Select(o => o.Pin("codex-acp", Session)))) { Steer = true };

    static Task<JsonNode?> ActivatePeers(V2Wire client, NativePeerCoordinator.Offer offer, CancellationToken ct) =>
        client.Rpc.SendRequestAsync("session/resume", offer.Resume(Session, Environment.ProcessPath!), ct);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativePilotPeerWaitsForPublicationOnTheEarlierReader(bool cancel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        await using var lab = PeerSessionLab(offer);
        var wire = new DuplexLink();
        var (input, output) = wire.AgentEnd;
        var (from, to) = wire.ClientEnd;
        await using var server = new JsonRpcConnection(input, output, "service");
        await using var editor = new JsonRpcConnection(from, to, "editor");
        var viewer = new ClientConnection(lab.Service, server);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = server.RequestHandler!;
        server.RequestHandler = (request, token) =>
        {
            if (request.Method == "session/resume") request.AfterResult(() =>
            {
                paused.TrySetResult();
                return release.Task.WaitAsync(ct);
            });
            return prior(request, token);
        };
        server.Start();
        editor.Start();
        await using var joining = await lab.Connect(ct);
        try
        {
            await editor.SendRequestAsync("initialize", FollowRow("""
                {"protocolVersion":2,"info":{"name":"editor","version":"1"},"_meta":{"gorynych/agent":"codex-acp"}}
                """), ct);
            await editor.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct);
            await paused.Task.WaitAsync(ct);
            Assert.IsEmpty(lab.Feed.Clients());
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var requested = joining.Rpc.ForwardRequestAsync("session/resume",
                offer.Resume(Session, Environment.ProcessPath!), () => true, stop.Token);
            await LinkHarness.Until(() => lab.Feed.Relaying || requested.IsCompleted,
                "dedicated connection reached the opening").WaitAsync(ct);
            Assert.AreEqual(1, lab.Resumes);
            Assert.IsFalse(requested.IsCompleted, "The reply is on the wire, but the original reader is not active yet.");
            if (cancel)
            {
                stop.Cancel();
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => requested.WaitAsync(ct));
                Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
                Assert.AreEqual(1, lab.Resumes);
            }
            release.TrySetResult();
            if (cancel)
            {
                await lab.Active(1, ct);
                await ActivatePeers(joining, offer, ct);
            }
            else await requested.WaitAsync(ct);
            await lab.Active(2, ct);
            Assert.AreEqual(2, lab.Resumes);
            Assert.IsEmpty(lab.Calls);
            lab.NoJournal();
        }
        finally
        {
            release.TrySetResult();
            lab.Feed.Detach(viewer, notify: false);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativePilotPeerCleansFailedUpstreamOpens(bool readOnly)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var offer = new NativePeerCoordinator.Offer(ToolPipe());
        var next = new NativePeerCoordinator.Offer(ToolPipe());
        await using var lab = PeerSessionLab(offer, next);
        await using var editor = await lab.Connect(ct);
        await FollowLab.Open(editor, ct);
        await lab.Active(1, ct);
        await using var owner = await lab.Connect(ct);
        if (readOnly)
            lab.ResumeMeta = new JsonObject { ["gorynych/interactivity"] = "read-only" };
        else lab.History = () => throw new JsonRpcException(-32010, "Upstream rejected the tool list.");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ActivatePeers(owner, offer, ct));
        Assert.AreEqual(2, lab.Resumes);
        Assert.IsEmpty(owner.Rows);
        lab.History = null;
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ActivatePeers(owner, offer, ct));
        Assert.AreEqual(2, lab.Resumes, "The upstream may already have applied this declaration.");
        await using var reader = await lab.Connect(ct);
        await FollowLab.Open(reader, ct);
        await lab.Active(2, ct);
        Assert.AreEqual(3, lab.Resumes, "An empty list must actually reach the adapter.");
        if (readOnly)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ActivatePeers(owner, next, ct));
            Assert.AreEqual(3, lab.Resumes);
        }
        else
        {
            await ActivatePeers(owner, next, ct);
            await lab.Active(3, ct);
            Assert.AreEqual(4, lab.Resumes);
        }
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }
}
