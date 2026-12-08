using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Omp;
using Gorynych.Service;

namespace Gorynych.Tests;

sealed class FakeOmpStore
{
    public readonly Dictionary<string, string> Cwds = [];
    public int Next;
}

sealed class FakeOmp(FakeOmpStore store, bool full)
{
    public bool Full => full;
    public JsonRpcConnection Rpc { get; private set; } = null!;
    public HashSet<string> Open { get; } = [];
    public List<(string Method, string? Session)> Calls { get; } = [];
    public string SteeringOutcome { get; set; } = "injected";
    public bool OmitOpenFromList { get; set; }
    public bool Paginate { get; set; }
    public TaskCompletionSource? HoldOpen;
    public TaskCompletionSource OpenEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Stream? agentOutput;
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task EndOutputAsync() => await agentOutput!.DisposeAsync();

    public Task<AgentInstance> LaunchAsync()
    {
        var link = new DuplexLink();
        agentOutput = link.AgentEnd.Output;
        Rpc = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "fake-omp");
        Rpc.RequestHandler = HandleAsync;
        Rpc.Start();
        return Task.FromResult(new AgentInstance(link.ClientEnd.Input, link.ClientEnd.Output, Rpc.Completion,
            async () => { Stopped.TrySetResult(); await Rpc.DisposeAsync(); }));
    }

    Task<JsonNode?> HandleAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var id = (string?)request.Params?["sessionId"];
        lock (store)
        {
            Calls.Add((request.Method, id));
            switch (request.Method)
            {
                case AcpMethods.Agent.Initialize:
                    return Task.FromResult(JsonNode.Parse("""{"protocolVersion":1,"agentCapabilities":{},"_meta":{"steering":{"supported":true}}}"""));
                case AcpMethods.Agent.SessionNew:
                    id = $"s-{++store.Next}";
                    store.Cwds[id] = (string)request.Params!["cwd"]!;
                    Open.Add(id);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = id, ["configOptions"] = Options() });
                case AcpMethods.Agent.SessionClose:
                    Open.Remove(id!);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case AcpMethods.Agent.SessionResume:
                case AcpMethods.Agent.SessionLoad:
                    if (HoldOpen is not null) return FinishOpenAsync(id!, HoldOpen.Task);
                    Open.Add(id!);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["configOptions"] = Options() });
                case AcpMethods.Agent.SessionPrompt:
                    if (!Open.Contains(id!)) throw new JsonRpcException(JsonRpcException.InvalidParams, "not open");
                    return Task.FromResult<JsonNode?>(new JsonObject { ["stopReason"] = "end_turn" });
                case AcpMethods.Agent.SessionList:
                    var cwd = (string?)request.Params?["cwd"];
                    var sessions = store.Cwds.Where(x => (!OmitOpenFromList || !Open.Contains(x.Key)) && (cwd is null || x.Value == cwd))
                        .Select(x => (JsonNode)new JsonObject { ["sessionId"] = x.Key, ["cwd"] = x.Value }).ToArray();
                    return Task.FromResult<JsonNode?>(new JsonObject { ["sessions"] = new JsonArray(sessions), ["nextCursor"] = Paginate ? "next" : null });
                case "_session/steering":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["outcome"] = SteeringOutcome, ["reason"] = SteeringOutcome == "failed" ? "cannot steer" : null });
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
            }
        }
    }

    async Task<JsonNode?> FinishOpenAsync(string id, Task wait)
    {
        OpenEntered.TrySetResult();
        await wait;
        lock (store) Open.Add(id);
        return new JsonObject { ["configOptions"] = Options() };
    }

    static JsonArray Options() => JsonNode.Parse("""[{"id":"mode","name":"Workflow","category":"mode","type":"select","currentValue":"default","options":[{"value":"default","name":"Default"},{"value":"plan","name":"Plan"}]}]""")!.AsArray();
}

[TestClass]
public sealed class OmpAdapterTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    sealed class Harness : IAsyncDisposable
    {
        public readonly FakeOmpStore Store = new();
        public readonly List<FakeOmp> Agents = [];
        public readonly string Data = TestDirs.New();
        public Func<Task>? BeforeResumeRegistration;
        public Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>>? Lease;
        public AgentInstance Instance = null!;
        public JsonRpcConnection Rpc = null!;
        public async Task StartAsync()
        {
            var adapter = new OmpAdapter(new OmpAdapterOptions
            {
                DataDirectory = Data, Instructions = "Peer instructions.", BeforeResumeRegistration = BeforeResumeRegistration, Lease = Lease,
                Launch = async (full, path, ct) =>
                {
                    Assert.AreEqual(Path.Combine(Data, "gorynych.yml"), path);
                    Assert.AreEqual("mcp:\n  shared: false\n", File.ReadAllText(path));
                    var fake = new FakeOmp(Store, full);
                    lock (Agents) Agents.Add(fake);
                    return await fake.LaunchAsync();
                }
            });
            Instance = await adapter.StartAsync(CancellationToken.None);
            Rpc = new JsonRpcConnection(Instance.Input, Instance.Output, "test-service");
            Rpc.Start();
            await Call(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1 });
        }
        public Task<JsonNode?> Call(string method, JsonObject p) => Rpc.SendRequestAsync(method, p).WaitAsync(Bound);
        public async Task<string> New(string cwd) => (string)(await Call(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }))!["sessionId"]!;
        public Task<JsonNode?> Mode(string id, string value) => Call(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = id, ["configId"] = OmpModes.OptionId, ["value"] = value });
        public async ValueTask DisposeAsync() { await Instance.DisposeAsync(); await Rpc.DisposeAsync(); }
    }

    [TestMethod]
    public void LaunchModes_KeepPoliciesAndAppendPeerInstructions()
    {
        Assert.AreEqual("mcp:\n  shared: false\n", OmpLaunch.Overlay);
        Assert.IsFalse(OmpLaunch.Overlay.Contains("approval", StringComparison.Ordinal));
        var path = Path.Combine("data", "gorynych.yml");
        var asking = OmpLaunch.Arguments(path, false, "Peer text");
        CollectionAssert.AreEqual(new[] { "--mode", "acp", "--config", path, "--append-system-prompt", "Peer text\n\n" + OmpLaunch.PeerToolNames }, asking);
        var full = OmpLaunch.Arguments(path, true, "Peer text");
        CollectionAssert.AreEqual(new[] { "--mode", "acp", "--config", path, "--approval-mode", "yolo", "--append-system-prompt", "Peer text\n\n" + OmpLaunch.PeerToolNames }, full);
        CollectionAssert.AreEqual(new[] { "--mode", "acp", "--config", path }, OmpLaunch.Arguments(path, false, null));
    }

    [TestMethod]
    public void VersionWarning_RecognizesOnlyCheckedVersions()
    {
        Assert.AreEqual("19.3.0", OmpAdapter.ParseVersion("omp/19.3.0\r\n"));
        Assert.IsNull(OmpAdapter.ParseVersion("19.3.0"));
        Assert.IsNull(OmpAdapter.ParseVersion("omp/19.3.0 extra"));
        CollectionAssert.AreEqual(new[] { "19.3.0", "19.4.9" }, OmpAdapter.CheckedVersions);
        Assert.IsNull(OmpAdapter.VersionWarning("19.3.0"));
        StringAssert.Contains(OmpAdapter.VersionWarning("19.4.1")!, "19.4.1");
        StringAssert.Contains(OmpAdapter.VersionWarning(null)!, "unknown");
    }

    [TestMethod]
    public async Task LoadReplay_DropsUnstableIdsOnlyForTheLoadingSession_AndAlignsHistory()
    {
        await using var h = new Harness(); await h.StartAsync();
        var received = new List<JsonObject>();
        var count = new SemaphoreSlim(0);
        h.Rpc.NotificationHandler = (method, p) =>
        {
            if (method == AcpMethods.Client.SessionUpdate && p?["update"] is JsonObject update)
            {
                lock (received) received.Add((JsonObject)update.DeepClone());
                count.Release();
            }
            return Task.CompletedTask;
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldOpen = release;
        var load = h.Call(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "loading", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        async Task Emit(string sid, string kind, string text, string id)
        {
            await h.Agents[0].Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
            {
                ["sessionId"] = sid, ["update"] = new JsonObject { ["sessionUpdate"] = kind,
                    ["messageId"] = id, ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } }
            });
            Assert.IsTrue(await count.WaitAsync(Bound));
        }
        try
        {
            await h.Agents[0].OpenEntered.Task.WaitAsync(Bound);
            await Emit("loading", "user_message_chunk", "ALPHA-ONE", Guid.NewGuid().ToString());
            await Emit("loading", "agent_thought_chunk", "thinking", Guid.NewGuid().ToString());
            await Emit("loading", "agent_message_chunk", "READY", Guid.NewGuid().ToString());
            await Emit("loading", "user_message_chunk", "BRAVO-TWO", Guid.NewGuid().ToString());
            await Emit("loading", "agent_message_chunk", "OK2", Guid.NewGuid().ToString());
            await Emit("another", "agent_message_chunk", "live other", "other-live-id");
        }
        finally { release.TrySetResult(); }
        await load;
        await Emit("loading", "agent_message_chunk", "live after", "live-id");
        Assert.IsTrue(received.Take(5).All(u => !u.ContainsKey("messageId")));
        Assert.AreEqual("other-live-id", (string?)received[5]["messageId"]);
        Assert.AreEqual("live-id", (string?)received[6]["messageId"]);
        JsonNode[] journal =
        [
            new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "user-live", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "ALPHA-ONE" } },
            new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "agent-live", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "READY" } },
        ];
        var plan = HistoryCatchUp.Make(journal, received.Take(5).ToArray(), HistoryCatchUp.Replayed.All, "Oh My Pi");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        CollectionAssert.AreEqual(new[] { "BRAVO-TWO", "OK2" }, plan.Updates.Select(u => (string?)u["content"]?["text"]).ToArray());
        Assert.AreEqual(HistoryCatchUp.Kind.Nothing, HistoryCatchUp.Make([.. journal, .. plan.Updates], received.Take(5).ToArray(), HistoryCatchUp.Replayed.All, "Oh My Pi").Kind);
    }

    [TestMethod]
    public async Task Lease_ListsBatchExcludesOwnAndRefusesHeldOpens()
    {
        var calls = new List<string[]>();
        bool held = false;
        await using var h = new Harness { Lease = (ids, _) =>
        {
            calls.Add(ids.ToArray());
            return Task.FromResult<IReadOnlySet<string>>(held ? ids.ToHashSet(StringComparer.Ordinal) : new HashSet<string>());
        } };
        await h.StartAsync();
        var a = await h.New(h.Data); var b = await h.New(h.Data); await h.Mode(b, "full-access");
        held = true;
        var answer = await h.Call(GorynychProtocol.MethodOpenElsewhere, new JsonObject
        {
            ["sessionIds"] = new JsonArray(a, b, "other")
        });
        CollectionAssert.AreEquivalent(new[] { a, b, "other" }, calls.Last());
        Assert.AreEqual("another omp process", (string?)answer!["sessions"]!["other"]);
        Assert.IsNull(answer["sessions"]![a]); Assert.IsNull(answer["sessions"]![b]);
        foreach (var method in new[] { AcpMethods.Agent.SessionLoad, AcpMethods.Agent.SessionResume })
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => h.Call(method,
                new JsonObject { ["sessionId"] = "other", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() }));
            StringAssert.Contains(error.Message, "another omp process");
            StringAssert.Contains(error.Message, "Close it there");
            Assert.IsFalse(h.Agents.Any(agent => agent.Calls.Contains((method, "other"))));
        }
    }

    [TestMethod]
    public async Task Lease_ExcludesOpenInProgress()
    {
        bool held = false;
        await using var h = new Harness { Lease = (ids, _) => Task.FromResult<IReadOnlySet<string>>(
            held ? ids.ToHashSet(StringComparer.Ordinal) : new HashSet<string>()) };
        await h.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldOpen = release;
        var opening = h.Call(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "opening", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        try
        {
            await h.Agents[0].OpenEntered.Task.WaitAsync(Bound);
            held = true;
            var answer = await h.Call(GorynychProtocol.MethodOpenElsewhere, new JsonObject { ["sessionIds"] = new JsonArray("opening", "external") });
            Assert.IsNull(answer!["sessions"]!["opening"]);
            Assert.AreEqual("another omp process", (string?)answer["sessions"]!["external"]);
        }
        finally { release.TrySetResult(); }
        await opening;
    }

    [TestMethod]
    public async Task Lease_SwitchIgnoresOwnLingeringHold()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = new Harness
        {
            Lease = (ids, _) => Task.FromResult<IReadOnlySet<string>>(ids.ToHashSet(StringComparer.Ordinal)),
            BeforeResumeRegistration = async () => { entered.TrySetResult(); await release.Task; },
        };
        await h.StartAsync();
        var id = await h.New(h.Data);
        var switching = h.Mode(id, "full-access");
        try
        {
            await entered.Task.WaitAsync(Bound);
            var answer = await h.Call(GorynychProtocol.MethodOpenElsewhere,
                new JsonObject { ["sessionIds"] = new JsonArray(id, "other") });
            Assert.IsNull(answer!["sessions"]![id]);
            Assert.AreEqual("another omp process", (string?)answer["sessions"]!["other"]);
        }
        finally { release.TrySetResult(); }
        var result = await switching;
        Assert.AreEqual("full-access", (string?)result!["configOptions"]![0]!["currentValue"]);
        Assert.IsTrue(h.Agents[1].Calls.Contains((AcpMethods.Agent.SessionResume, id)));
    }

    [TestMethod]
    public async Task Lease_FailureFallsOpen()
    {
        await using var h = new Harness { Lease = (_, _) => throw new IOException("lease failed") };
        await h.StartAsync();
        await h.Call(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "free", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        Assert.IsTrue(h.Agents[0].Calls.Contains((AcpMethods.Agent.SessionLoad, "free")));
    }

    [TestMethod]
    public async Task ModeAndRouter_MoveOnlyTheSelectedSession()
    {
        await using var h = new Harness(); await h.StartAsync();
        var created = await h.Call(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        var a = (string)created!["sessionId"]!; var b = await h.New(h.Data);
        var initial = created["configOptions"]![0]!;
        Assert.AreEqual("default", (string?)initial["currentValue"]);
        Assert.IsNull(initial["options"]![0]!["_meta"]?[GorynychProtocol.MetaFullAccess]);
        Assert.IsTrue((bool)initial["options"]![1]!["_meta"]![GorynychProtocol.MetaFullAccess]!);
        var changed = await h.Mode(b, "full-access");
        var options = changed!["configOptions"]!.AsArray();
        var permission = options.Single(x => (string?)x?["id"] == OmpModes.OptionId)!;
        Assert.AreEqual("full-access", (string?)permission["currentValue"]);
        var entries = permission["options"]!.AsArray();
        Assert.IsNull(entries[0]!["_meta"]?[GorynychProtocol.MetaFullAccess]);
        Assert.IsTrue((bool)entries[1]!["_meta"]![GorynychProtocol.MetaFullAccess]!);
        Assert.IsNull(options.Single(x => (string?)x?["id"] == "mode")!["category"]);
        Assert.AreEqual(2, h.Agents.Count);
        foreach (var id in new[] { a, b }) await h.Call(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray() });
        Assert.IsTrue(h.Agents[0].Calls.Contains((AcpMethods.Agent.SessionPrompt, a)));
        Assert.IsFalse(h.Agents[0].Calls.Contains((AcpMethods.Agent.SessionPrompt, b)));
        Assert.IsTrue(h.Agents[1].Calls.Contains((AcpMethods.Agent.SessionPrompt, b)));
        Assert.AreEqual("default", (string?)(await h.Mode(b, "default"))!["configOptions"]![0]!["currentValue"]);
    }

    [TestMethod]
    public async Task List_MergesOpenSessionsWithoutDuplicates_OnlyForCompletePage()
    {
        await using var h = new Harness(); await h.StartAsync();
        var a = await h.New(h.Data); var b = await h.New(h.Data); await h.Mode(b, "full-access");
        var complete = await h.Call(AcpMethods.Agent.SessionList, new JsonObject());
        CollectionAssert.AreEquivalent(new[] { a, b }, complete!["sessions"]!.AsArray().Select(x => (string)x!["sessionId"]!).ToArray());
        h.Agents[0].OmitOpenFromList = true;
        lock (h.Store) h.Store.Cwds.Remove(b); // model a process whose inventory has not seen the other session
        var list = await h.Call(AcpMethods.Agent.SessionList, new JsonObject());
        CollectionAssert.AreEquivalent(new[] { a, b }, list!["sessions"]!.AsArray().Select(x => (string)x!["sessionId"]!).ToArray());
        h.Agents[0].Paginate = true;
        list = await h.Call(AcpMethods.Agent.SessionList, new JsonObject());
        Assert.AreEqual(0, list!["sessions"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task Steering_NormalizesOutcomes()
    {
        await using var h = new Harness(); await h.StartAsync(); var id = await h.New(h.Data);
        async Task<JsonNode?> Steer() => await h.Call("_session/steering", new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hi" }) });
        h.Agents[0].SteeringOutcome = "promptRequired";
        Assert.AreEqual("noRunningTurn", (string?)(await Steer())!["reason"]);
        h.Agents[0].SteeringOutcome = "failed";
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(Steer);
        Assert.AreEqual(JsonRpcException.InvalidRequest, error.Code);
        Assert.AreEqual("turnNotSteerable", (string?)error.ErrorData?["gorynych/steerRefused"]);
    }
    [TestMethod]
    public void ModeStore_RefreshesAndMergesAcrossHosts()
    {
        var path = Path.Combine(TestDirs.New(), "modes.json");
        var a = new OmpModeStore(path, null); var b = new OmpModeStore(path, null);
        a.Set("session", OmpModes.FullAccess);
        Assert.AreEqual(OmpModes.FullAccess, b.Get("session"));
        a.Set("session", OmpModes.ReadOnly);
        b.Set("other", OmpModes.FullAccess); // b still has the stale snapshot
        Assert.AreEqual(OmpModes.ReadOnly, b.Get("session"));
        Assert.AreEqual(OmpModes.ReadOnly, a.Get("session"));
        Assert.AreEqual(OmpModes.FullAccess, a.Get("other"));
    }

    [TestMethod]
    public async Task MainOutputEnding_StopsTheUnderlyingAgent()
    {
        await using var h = new Harness(); await h.StartAsync();
        var main = h.Agents[0];
        await main.EndOutputAsync();
        await main.Stopped.Task.WaitAsync(Bound);
    }

    [TestMethod]
    public async Task ResumeAnswerThenEof_DoesNotRegisterTheDeadLane()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        await using var h = new Harness { BeforeResumeRegistration = async () =>
        {
            if (Interlocked.Increment(ref count) == 1) { entered.TrySetResult(); await release.Task; }
        } };
        await h.StartAsync(); var id = await h.New(h.Data);
        var switching = h.Mode(id, "full-access");
        await entered.Task.WaitAsync(Bound);
        var full = h.Agents[1]; await full.EndOutputAsync(); await full.Stopped.Task.WaitAsync(Bound);
        release.TrySetResult();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => switching);
        await h.Call(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray() });
        Assert.IsTrue(h.Agents[0].Calls.Contains((AcpMethods.Agent.SessionPrompt, id)));
        Assert.IsFalse(full.Calls.Contains((AcpMethods.Agent.SessionPrompt, id)));
    }

    [TestMethod]
    public async Task Steering_RefusedWhileSessionRequestIsPending_ThenAllowed()
    {
        await using var h = new Harness(); await h.StartAsync();
        var id = await h.New(h.Data); var other = await h.New(h.Data);
        foreach (var method in new[] { AcpMethods.Client.SessionRequestPermission, AcpMethods.Client.ElicitationCreate })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Rpc.RequestHandler = async (request, ct) => { entered.TrySetResult(); await release.Task; return new JsonObject(); };
            var dialog = h.Agents[0].Rpc.SendRequestAsync(method, new JsonObject { ["sessionId"] = id });
            await entered.Task.WaitAsync(Bound);
            Task<JsonNode?> Steer(string session) => h.Call(GorynychProtocol.MethodSteering, new JsonObject { ["sessionId"] = session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hello" }) });
            var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Steer(id));
            Assert.AreEqual(JsonRpcException.InvalidRequest, refused.Code);
            Assert.AreEqual("turnNotSteerable", (string?)refused.ErrorData?[GorynychProtocol.MetaSteerRefused]);
            Assert.IsFalse(h.Agents[0].Calls.Contains((GorynychProtocol.MethodSteering, id)));
            Assert.AreEqual("injected", (string?)(await Steer(other))!["outcome"]);
            release.TrySetResult(); await dialog.WaitAsync(Bound);
            Assert.AreEqual("injected", (string?)(await Steer(id))!["outcome"]);
            lock (h.Store) h.Agents[0].Calls.RemoveAll(x => x == (GorynychProtocol.MethodSteering, id));
        }
    }
}
