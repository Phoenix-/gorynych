using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    sealed class FollowLab : IAsyncDisposable
    {
        internal readonly string Dir = TestDirs.New();
        internal readonly NativeHistoryCase Script = new("changes");
        internal readonly NativeIngress Ingress;
        internal readonly InProcessHosts Hosts;
        readonly V2Upstream adapter;
        internal Conductor Service { get; private set; }
        internal readonly ConcurrentQueue<JsonObject> Observed = new();
        internal readonly string Journal;
        internal int Resumes, Sends;
        internal volatile bool FailClose;
        internal JsonRpcConnection? Source;
        internal Func<int, List<JsonObject>> History;
        internal AgentHost Host => Service.Agent("codex-acp");
        internal SessionFeed Feed => Service.Feed(Session);
        internal HostLink Route => Host.RouteOf(Session)!;

        readonly bool work;
        internal FollowLab(int ring = 128, bool work = false)
        {
            this.work = work;
            History = Script.Source;
            Ingress = new NativeIngress(ring, 128 * 1024);
            var source = new ScriptedAdapter("codex-acp", async (peer, req, _) =>
            {
                if (req.Method == "initialize") return AdapterReceiptInit();
                if (req.Method == "session/close")
                {
                    if (FailClose) throw new JsonRpcException(JsonRpcException.InternalError, "simulated close failure");
                    return new JsonObject();
                }
                if (req.Method is "session/prompt" or "_session/steering") Interlocked.Increment(ref Sends);
                if (req.Method != "session/resume") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
                Assert.IsNull(req.Params!["_meta"]?[NativeHostRead.Key]);
                Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                Source = peer.Rpc;
                foreach (var row in History(Interlocked.Increment(ref Resumes))) await EmitAsync(row);
                return new JsonObject();
            });
            adapter = new V2Upstream(source, observe: item => Observed.Enqueue(item.Update.DeepClone().AsObject()), ingress: Ingress);
            Hosts = new InProcessHosts(_ => adapter) { Ingress = Ingress };
            Journal = Path.Combine(Dir, "journal", SessionJournal.FileNameFor(Session));
            Service = Start();
            Service.Store.Update(Session, adapter.Name, r => { r.Cwd = Dir; r.Draft = false; }, durable: true);
        }

        Conductor Start()
        {
            var service = new Conductor(new ConductorOptions
            {
                DataDirectory = Dir, ServiceId = "follow", AcpV2 = true, Hosts = Hosts, HostToken = InProcessHosts.Token,
                NativeHistoryRootForTests = Session, FollowNativeHistoryForTests = true, ReplayNativeWorkForTests = work,
                CleanupQuietPeriod = TimeSpan.Zero,
            }, [adapter]);
            Hosts.Service = service;
            return service;
        }

        internal async Task RestartAsync(List<JsonObject> offline, CancellationToken ct)
        {
            await HostTests.RestartAsync(Service);
            await HostTests.GoneAsync(Service, null, Hosts);
            var expected = Observed.Count + offline.Count;
            foreach (var row in offline) await EmitAsync(row);
            await LinkHarness.Until(() => Observed.Count >= expected, "host retained offline input").WaitAsync(ct);
            Service = Start();
            await LinkHarness.Until(() => Host.IsLive(Session), "session reattached").WaitAsync(ct);
        }

        internal Task EmitAsync(JsonObject update) => Source!.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = Session, ["update"] = update.DeepClone(),
        });

        internal static Task<JsonNode?> Open(V2Wire client, CancellationToken ct) =>
            client.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);

        internal static Task Close(V2Wire client, CancellationToken ct) =>
            client.Rpc.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = Session }, ct);

        internal async Task ActiveAsync(int count, CancellationToken ct) =>
            await LinkHarness.Until(() => Feed.Clients().Length == count &&
                Feed.Clients().All(c => Feed.HasNativeSubscription(c, Route)), "current native readers").WaitAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Assert.AreEqual(0, Sends);
        }
    }

    static JsonObject FollowRow(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow("user_message")]
    [DataRow("replay_complete")]
    [DataRow("state_update")]
    public async Task NativeFollowSharesOneOpeningAndHoldsTheLiveSuffixForEachReader(string pauseAt)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        var original = lab.Script.Source(1);
        var another = lab.Script.Source(2).GetRange(6, 3);
        var running = FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""");
        var extension = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"agent-2","content":{"type":"text","text":" continued"}}""");
        var wire = new Wire(lab.Service, "paused reader");
        await using var first = await ConnectAsync(lab.Service, 2, ct, wire: wire);
        await using var second = await ConnectAsync(lab.Service, 2, ct);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.AfterWriteToLink(async line =>
        {
            if (line.Contains(pauseAt) && sent.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        var open = FollowLab.Open(first, ct);
        Task<JsonRpcException> early;
        try
        {
            await sent.Task.WaitAsync(ct);
            Assert.IsEmpty(lab.Feed.Clients());
            // The blocked wire cannot return this error until released.
            early = Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                first.Rpc.SendRequestAsync("session/prompt", new JsonObject { ["sessionId"] = Session, ["prompt"] = new JsonArray() }, ct));
            await lab.EmitAsync(running);
            await lab.EmitAsync(extension);
            await LinkHarness.Until(() => lab.Observed.Count >= original.Count + 2, "native chunk").WaitAsync(ct);
            var answer = await FollowLab.Open(second, ct);
            Assert.IsNull(answer?["_meta"]?[NativeHostRead.Key]);
            await lab.ActiveAsync(1, ct);
            Assert.AreEqual(1, lab.Resumes);
            Assert.IsFalse(open.IsCompleted);
            var expected = new List<JsonObject> { };
            expected.AddRange(original.Take(6));
            expected.AddRange([extension, original[6], original[7], running]);
            NativeHistoryCase.Exact(second, expected);
            foreach (var row in another) await lab.EmitAsync(row);
            await lab.EmitAsync(original[^1]);
            expected.AddRange(another);
            expected.Add(original[^1]);
            await LinkHarness.Until(() => second.Rows.Count >= expected.Count, "unblocked reader").WaitAsync(ct);
            NativeHistoryCase.Exact(second, expected);
            Assert.IsFalse(open.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await open.WaitAsync(ct);
        Assert.AreEqual(-32002, (await early.WaitAsync(ct)).Code);
        await lab.ActiveAsync(2, ct);
        List<JsonObject> all = [..original, running, extension, ..another, original[^1]];
        NativeHistoryCase.Exact(first, all);

        await using var third = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(third, ct);
        await lab.ActiveAsync(3, ct);
        List<JsonObject> latest = [..original.Take(6), extension, ..another, ..original.Skip(6)];
        NativeHistoryCase.Exact(third, latest);
        Assert.AreEqual(1, lab.Resumes);
        var secondCount = second.Rows.Count;
        await FollowLab.Close(second, ct);
        await lab.ActiveAsync(2, ct);
        var final = FollowRow("""{"sessionUpdate":"user_message","messageId":"native-4","content":[{"type":"text","text":"work"}]}""");
        await lab.EmitAsync(final);
        await LinkHarness.Until(() => first.Rows.Count > all.Count && third.Rows.Count > latest.Count, "last patch").WaitAsync(ct);
        NativeHistoryCase.Exact(first, [..all, final]);
        NativeHistoryCase.Exact(third, [..latest, final]);
        Assert.AreEqual(secondCount, second.Rows.Count);
        Assert.IsFalse(File.Exists(lab.Journal));
        Assert.IsFalse(File.Exists(lab.Journal + ".prompt-receipts.json"));
        await FollowLab.Close(first, ct);
        await FollowLab.Close(third, ct);
        await lab.ActiveAsync(0, ct);
        Assert.IsFalse(third.Rpc.IsClosed);
    }

    [TestMethod]
    [DataRow("agent_message")]
    [DataRow("user_message")]
    [DataRow("agent_thought")]
    public async Task NativeFollowLiveChunkCanStartAMessageButReplayMustInitializeIt(string kind)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await using var next = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(first, ct);
        await lab.ActiveAsync(1, ct);
        var original = first.Rows.ToArray();
        JsonObject Chunk(string text) => new()
        {
            ["sessionUpdate"] = kind + "_chunk", ["messageId"] = "new-id",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        };
        var firstChunk = Chunk("first");
        var secondChunk = Chunk("second");
        await lab.EmitAsync(firstChunk);
        await lab.EmitAsync(secondChunk);
        await LinkHarness.Until(() => first.Rows.Count == original.Length + 2, "chunk-first live input").WaitAsync(ct);
        NativeHistoryCase.Exact(first, [..original, firstChunk, secondChunk]);
        await FollowLab.Open(next, ct);
        var header = new JsonObject { ["sessionUpdate"] = kind, ["messageId"] = "new-id", ["content"] = new JsonArray() };
        NativeHistoryCase.Exact(next,
            [..original.Take(6), header, firstChunk, secondChunk, ..original.Skip(6)]);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    public async Task NativeFollowStillRejectsHistoricalChunksWithoutAReset()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        lab.History = n =>
        {
            var rows = lab.Script.Source(n);
            rows.RemoveAt(1);
            return rows;
        };
        await using var reader = await ConnectAsync(lab.Service, 2, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(reader, ct));
        Assert.IsEmpty(reader.Rows);
        Assert.IsEmpty(lab.Feed.Clients());
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    [DataRow("reopened")]
    [DataRow("lost")]
    [DataRow("missing-id")]
    [DataRow("gap")]
    [DataRow("duplicate-marker")]
    public async Task NativeFollowBreaksTheSubscriptionOnLossOfProof(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await using var second = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(first, ct);
        await FollowLab.Open(second, ct);
        await lab.ActiveAsync(2, ct);
        var route = lab.Route;
        var readers = lab.Feed.Clients();
        switch (mode)
        {
            case "lost": lab.Hosts.WireOf(lab.Hosts["codex-acp"]).Break(); break;
            case "reopened":
                lab.Host.MarkClosed(Session, route.Rpc);
                lab.Host.MarkLive(Session, route.Rpc);
                Assert.AreSame(route, lab.Route);
                break;
            case "missing-id":
                lab.Ingress.Append(new(Session, null, FollowRow("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"missing"}}""")));
                break;
            case "duplicate-marker": lab.Ingress.Append(new(Session, null, new() { ["sessionUpdate"] = "replay_complete" })); break;
            default: lab.Ingress.Forget(Session); break;
        }
        await LinkHarness.Until(() => first.Rpc.IsClosed && second.Rpc.IsClosed, "disconnected readers").WaitAsync(ct);
        foreach (var reader in readers) Assert.IsFalse(lab.Feed.HasNativeSubscription(reader, route));
        Assert.AreEqual(1, lab.Resumes);
        NativeHistoryCase.Exact(first, lab.Script.Source(1));
        NativeHistoryCase.Exact(second, lab.Script.Source(1));
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    public async Task NativeFollowPagesALongOpeningOnlyOnceAcrossParallelReaders()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        await using var lab = new FollowLab(ring: 4);
        var history = lab.Script.Source(1);
        history.InsertRange(0, Enumerable.Range(0, 5000).Select(i => new JsonObject
        {
            ["sessionUpdate"] = "agent_message", ["messageId"] = "m-" + i,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new string('x', 1800) }),
        }));
        lab.History = _ => history;
        await using var a = await ConnectAsync(lab.Service, 2, ct);
        await using var b = await ConnectAsync(lab.Service, 2, ct);
        await Task.WhenAll(FollowLab.Open(a, ct), FollowLab.Open(b, ct)).WaitAsync(ct);
        await lab.ActiveAsync(2, ct);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsTrue(lab.Ingress.Read(Session).Gap);
        NativeHistoryCase.Exact(a, history);
        NativeHistoryCase.Exact(b, history);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeFollowRejectsInputBeforeReservingOrRefreshingAServiceReceipt(bool retained)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        const string oldKey = "retained-key";
        var sidecar = lab.Journal + ".prompt-receipts.json";
        byte[]? original = null;
        string? known = null;
        if (retained)
        {
            var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldKey)));
            var prior = new SessionJournal(lab.Journal, 5000);
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            known = prior.ReservePromptReceipt(key, at).MessageId;
            prior.UpdatePromptReceipt(key, known, at, SessionJournal.PromptReceiptState.Handed);
            original = File.ReadAllBytes(sidecar);
        }

        await using var wire = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(wire, ct);
        await lab.ActiveAsync(1, ct);
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var request in new[] { Keyed(Session, oldKey, "work"), Keyed(Session, "fresh", "work"), Prompt("work") })
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    wire.Rpc.SendRequestAsync("session/prompt", request, ct));
                Assert.AreEqual(pass == 0 ? JsonRpcException.InvalidParams : -32002, error.Code);
                if (original is null) Assert.IsFalse(File.Exists(sidecar));
                else CollectionAssert.AreEqual(original, File.ReadAllBytes(sidecar));
                Assert.IsFalse(File.Exists(lab.Journal));
            }
            Assert.AreEqual(known, lab.Service.LookupPromptReceipt(Session, oldKey));
            Assert.IsNull(lab.Service.LookupPromptReceipt(Session, "fresh"));
            if (pass == 0) await FollowLab.Close(wire, ct);
        }
        Assert.IsFalse(wire.Rpc.IsClosed);
        NativeHistoryCase.Exact(wire, lab.Script.Source(1));
    }

    [TestMethod]
    public async Task NativeFollowReportsCurrentInformationAndUsageAfterTheMarker()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab();
        var original = lab.Script.Source(1);
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await using var next = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(first, ct);
        await lab.ActiveAsync(1, ct);
        JsonObject[] changes =
        [
            FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"test/a":1,"test/b":2,"test/object":{"a":"old"}}}"""),
            FollowRow("""{"sessionUpdate":"usage_update","used":4,"size":128,"cost":{"amount":10,"currency":"USD"},"_meta":{"test/a":1}}"""),
            FollowRow("""{"sessionUpdate":"session_info_update","title":null,"_meta":{"test/b":null,"test/object":{"z":null}}}"""),
            FollowRow("""{"sessionUpdate":"notice","message":"transient"}"""),
            FollowRow("""{"sessionUpdate":"usage_update","used":17,"size":128,"_meta":{"test/b":3}}"""),
        ];
        foreach (var row in changes) await lab.EmitAsync(row);
        await LinkHarness.Until(() => first.Rows.Count == original.Count + changes.Length, "live metadata").WaitAsync(ct);
        NativeHistoryCase.Exact(first, [..original, ..changes]);
        await FollowLab.Open(next, ct);
        NativeHistoryCase.Exact(next,
        [
            ..original.Take(7), original[^1],
            FollowRow("""{"sessionUpdate":"session_info_update","title":null,"_meta":{"test/a":1,"test/b":null,"test/object":{"z":null}}}"""),
            FollowRow("""{"sessionUpdate":"usage_update","used":17,"size":128,"cost":{"amount":10,"currency":"USD"},"_meta":{"test/a":1,"test/b":3}}"""),
        ]);
        var clear = FollowRow("""{"sessionUpdate":"session_info_update","_meta":null}""");
        var patch = FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"test/c":"new"}}""");
        await lab.EmitAsync(clear);
        await lab.EmitAsync(patch);
        await LinkHarness.Until(() => first.Rows.Count == original.Count + changes.Length + 2, "metadata reset").WaitAsync(ct);
        await using var last = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(last, ct);
        var info = last.Rows.Where(r => (string?)r["sessionUpdate"] == "session_info_update").ToArray();
        Assert.HasCount(2, info);
        Assert.IsTrue(info[0].ContainsKey("_meta") && info[0]["_meta"] is null);
        Assert.IsTrue(JsonNode.DeepEquals(patch["_meta"], info[1]["_meta"]));
        Assert.AreEqual(1, lab.Resumes);
    }
}
