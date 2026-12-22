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

sealed class FakeOmp(FakeOmpStore store)
{
    public JsonRpcConnection Rpc { get; private set; } = null!;
    public HashSet<string> Open { get; } = [];
    public List<(string Method, string? Session)> Calls { get; } = [];
    public string SteeringOutcome { get; set; } = "injected";
    public bool OmitOpenFromList { get; set; }
    public bool Paginate { get; set; }
    public TaskCompletionSource? HoldOpen;
    public TaskCompletionSource OpenEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<string, Task<JsonNode?>>? ScriptPrompt;
    public TaskCompletionSource? HoldPrompt;
    public TaskCompletionSource PromptEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<string> Incoming { get; } = [];
    Stream? agentOutput;
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task EndOutputAsync() => await agentOutput!.DisposeAsync();

    public Task<AgentInstance> LaunchAsync()
    {
        var link = new DuplexLink();
        agentOutput = link.AgentEnd.Output;
        Rpc = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "fake-omp");
        Rpc.Trace = (direction, line) => { if (direction == "<") lock (Incoming) Incoming.Add(line); };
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
                case "session/fork":
                    var fork = $"s-{++store.Next}";
                    store.Cwds[fork] = store.Cwds[id!];
                    Open.Add(fork);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["sessionId"] = fork, ["configOptions"] = Options() });
                case AcpMethods.Agent.SessionSetConfigOption:
                    return Task.FromResult<JsonNode?>(new JsonObject { ["configOptions"] = Options() });
                case AcpMethods.Agent.SessionClose:
                    Open.Remove(id!);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case AcpMethods.Agent.SessionResume:
                case AcpMethods.Agent.SessionLoad:
                    if (id == "missing") throw new JsonRpcException(JsonRpcException.InternalError, "Internal error", new JsonObject { ["details"] = "ACP session not found: missing" });
                    if (HoldOpen is not null) return FinishOpenAsync(id!, HoldOpen.Task);
                    Open.Add(id!);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["configOptions"] = Options() });
                case AcpMethods.Agent.SessionPrompt:
                    if (!Open.Contains(id!)) throw new JsonRpcException(JsonRpcException.InvalidParams, "not open");
                    if (ScriptPrompt is not null) return ScriptPrompt(id!);
                    if (HoldPrompt is not null) return FinishPromptAsync(HoldPrompt.Task);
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

    async Task<JsonNode?> FinishPromptAsync(Task wait)
    {
        PromptEntered.TrySetResult();
        await wait;
        return new JsonObject { ["stopReason"] = "end_turn" };
    }

    async Task<JsonNode?> FinishOpenAsync(string id, Task wait)
    {
        OpenEntered.TrySetResult();
        await wait;
        lock (store) Open.Add(id);
        return new JsonObject { ["configOptions"] = Options() };
    }

    public static JsonArray Options() => JsonNode.Parse("""[{"id":"mode","name":"Workflow","category":"mode","type":"select","currentValue":"default","options":[{"value":"default","name":"Default"},{"value":"plan","name":"Plan"}]}]""")!.AsArray();
}

[TestClass]
public sealed class OmpAdapterTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    sealed class Harness : IAsyncDisposable
    {
        public readonly FakeOmpStore Store = new();
        public readonly List<FakeOmp> Agents = [];
        public readonly string Data;
        public Harness(string? data = null) => Data = data ?? TestDirs.New();
        public Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlySet<string>>>? Lease;
        public Func<string?, JsonObject, string?>? PermissionPolicy;
        public Func<Task>? BeforeNativeConfigPublish;
        public string? PeerVersion;
        public bool RequestPeer;
        public JsonNode? Initialized;
        public AgentInstance Instance = null!;
        public JsonRpcConnection Rpc = null!;
        public async Task StartAsync()
        {
            var adapter = new OmpAdapter(new OmpAdapterOptions
            {
                DataDirectory = Data, Instructions = "Peer instructions.", Lease = Lease, PermissionPolicy = PermissionPolicy,
                BeforeNativeConfigPublish = BeforeNativeConfigPublish, PeerTerminalVersionForTests = PeerVersion,
                Launch = async (path, ct) =>
                {
                    Assert.AreEqual(Path.Combine(Data, "gorynych.yml"), path);
                    Assert.AreEqual(OmpLaunch.Overlay, File.ReadAllText(path));
                    var fake = new FakeOmp(Store);
                    lock (Agents) Agents.Add(fake);
                    return await fake.LaunchAsync();
                }
            });
            Instance = await adapter.StartAsync(CancellationToken.None);
            Rpc = new JsonRpcConnection(Instance.Input, Instance.Output, "test-service");
            Rpc.Start();
            Initialized = await Call(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1,
                ["_meta"] = new JsonObject { [GorynychProtocol.CapPeerTerminalReceiver] = RequestPeer } });
        }
        public Task<JsonNode?> Call(string method, JsonObject p) => Rpc.SendRequestAsync(method, p).WaitAsync(Bound);
        public async Task<string> New(string cwd) => (string)(await Call(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }))!["sessionId"]!;
        public Task<JsonNode?> Mode(string id, string value) => Call(AcpMethods.Agent.SessionSetConfigOption, new JsonObject { ["sessionId"] = id, ["configId"] = OmpModes.OptionId, ["value"] = value });
        public async ValueTask DisposeAsync() { await Instance.DisposeAsync(); await Rpc.DisposeAsync(); }
    }

    [TestMethod]
    public void LaunchModes_KeepPoliciesAndAppendPeerInstructions()
    {
        Assert.AreEqual("mcp:\n  shared: false\ndisplay:\n  shellVisualization: false\nacp:\n  asyncJobTurns: true\n", OmpLaunch.Overlay);
        Assert.IsFalse(OmpLaunch.Overlay.Contains("approval", StringComparison.Ordinal));
        var path = Path.Combine("data", "gorynych.yml");
        var asking = OmpLaunch.Arguments(path, "Peer text");
        CollectionAssert.AreEqual(new[] { "--mode", "acp", "--config", path, "--append-system-prompt", "Peer text\n\n" + OmpLaunch.PeerToolNames }, asking);
        CollectionAssert.AreEqual(new[] { "--mode", "acp", "--config", path }, OmpLaunch.Arguments(path, null));
    }

    [TestMethod]
    [DataRow("19.7.0", "accept")]
    [DataRow("19.7.0", "empty")]
    [DataRow("19.7.0", "failure")]
    [DataRow("19.7.0", "invalid-uuid")]
    [DataRow("19.6.1", "accept")]
    public async Task PeerTerminalNegotiationAndPromptEvidence(string version, string scenario)
    {
        await using var h = new Harness { PeerVersion = version, RequestPeer = true };
        await h.StartAsync();
        Assert.AreEqual(version == "19.7.0", (bool?)h.Initialized?["_meta"]?[GorynychProtocol.CapPeerTerminalAdapter]);
        var id = await h.New(h.Data);
        var trigger = Guid.NewGuid().ToString("N");
        var accepted = Guid.NewGuid().ToString("N");
        h.Agents[0].ScriptPrompt = async session =>
        {
            async Task Update(JsonObject update) => await h.Agents[0].Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = session, ["update"] = update });
            if (scenario != "empty")
            {
                var receipt = new JsonObject { ["messageId"] = accepted, ["status"] = "accepted" }.ToJsonString();
                var cmd = new JsonObject { ["tool"] = "mcp__gorynych_reply_message", ["mode"] = "execute", ["exitCode"] = scenario == "failure" ? 1 : 0,
                    ["args"] = new JsonObject { ["message_id"] = trigger, ["text"] = "hi" },
                    ["inner"] = new JsonObject { ["serverName"] = "gorynych", ["mcpToolName"] = "reply_message", ["isError"] = scenario == "failure",
                        ["rawContent"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = receipt }) } };
                JsonObject Snapshot(string status) => new() { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "call-1", ["status"] = status,
                    ["rawOutput"] = new JsonObject { ["details"] = new JsonObject { ["toolCommands"] = new JsonArray(cmd.DeepClone()) } } };
                await Update(Snapshot("in_progress"));
                await Update(Snapshot("in_progress"));
                await Update(Snapshot(scenario == "failure" ? "failed" : "completed"));
            }
            await Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = scenario == "invalid-uuid" ? "bad" : Guid.NewGuid().ToString("D"),
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "done" } });
            return new JsonObject { ["stopReason"] = "end_turn", ["_meta"] = new JsonObject
                { [GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["forged"] = true } } };
        };
        var answer = await h.Call("session/prompt", new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "prompt-1", [GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sourceMessageId"] = trigger } } });
        var proof = answer?["_meta"]?[GorynychProtocol.MetaPeerTerminal];
        if (version != "19.7.0" || scenario is "failure" or "invalid-uuid") Assert.IsNull(proof);
        else
        {
            Assert.IsNotNull(proof);
            Assert.AreEqual(trigger, (string?)proof["sourceMessageId"]);
            Assert.AreEqual(scenario == "accept" ? accepted : null, (string?)proof["acceptedMessageId"]);
        }
    }

    [TestMethod]
    public async Task OverlappingPromptsCannotProducePeerProof()
    {
        await using var h = new Harness { PeerVersion = "19.7.0", RequestPeer = true };
        await h.StartAsync();
        var id = await h.New(h.Data);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldPrompt = hold;
        var trigger = Guid.NewGuid().ToString("N");
        JsonObject Prompt() => new() { ["sessionId"] = id, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "p", [GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sourceMessageId"] = trigger } } };
        var first = h.Call("session/prompt", Prompt());
        await h.Agents[0].PromptEntered.Task.WaitAsync(Bound);
        var second = h.Call("session/prompt", Prompt());
        int PromptCount() { lock (h.Store) return h.Agents[0].Calls.Count(x => x.Method == "session/prompt"); }
        for (var n = 0; n < 100 && PromptCount() < 2; n++) await Task.Delay(20);
        Assert.AreEqual(2, PromptCount());
        await h.Agents[0].Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = id,
            ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = Guid.NewGuid().ToString("D"),
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "done" } } });
        hold.TrySetResult();
        Assert.IsNull((await first)?["_meta"]?[GorynychProtocol.MetaPeerTerminal]);
        Assert.IsNull((await second)?["_meta"]?[GorynychProtocol.MetaPeerTerminal]);
    }

    [TestMethod]
    public async Task HistoryReplayOverlappingPeerPromptCannotProduceProof()
    {
        await using var h = new Harness { PeerVersion = "19.7.0", RequestPeer = true };
        await h.StartAsync();
        var id = await h.New(h.Data);
        var promptHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldPrompt = promptHold;
        h.Agents[0].HoldOpen = loadHold;
        var prompt = h.Call("session/prompt", new JsonObject { ["sessionId"] = id,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "p", [GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sourceMessageId"] = Guid.NewGuid().ToString("N") } } });
        await h.Agents[0].PromptEntered.Task.WaitAsync(Bound);
        var load = h.Call("session/load", new JsonObject { ["sessionId"] = id, ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        await h.Agents[0].OpenEntered.Task.WaitAsync(Bound);
        await h.Agents[0].Rpc.SendNotificationAsync("session/update", new JsonObject { ["sessionId"] = id,
            ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = Guid.NewGuid().ToString("D"),
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "replay" } } });
        loadHold.TrySetResult();
        promptHold.TrySetResult();
        await load;
        Assert.IsNull((await prompt)?["_meta"]?[GorynychProtocol.MetaPeerTerminal]);
    }

    [TestMethod]
    public void VersionWarning_RecognizesOnlyCheckedVersions()
    {
        Assert.AreEqual("19.3.0", OmpAdapter.ParseVersion("omp/19.3.0\r\n"));
        Assert.IsNull(OmpAdapter.ParseVersion("19.3.0"));
        Assert.IsNull(OmpAdapter.ParseVersion("omp/19.3.0 extra"));
        CollectionAssert.AreEqual(new[] { "19.3.0", "19.4.9", "19.6.1", "19.7.0" }, OmpAdapter.CheckedVersions);
        Assert.IsNull(OmpAdapter.VersionWarning("19.3.0"));
        StringAssert.Contains(OmpAdapter.VersionWarning("19.4.1")!, "19.4.1");
        StringAssert.Contains(OmpAdapter.VersionWarning(null)!, "unknown");
    }

    [TestMethod]
    [DataRow("19.6.1", false)]
    [DataRow("19.7.0", true)]
    [DataRow("19.8.0", true)]
    [DataRow("19.7.0-rc.1", false)]
    [DataRow("unknown", false)]
    [DataRow(null, false)]
    public void PeerTerminalVersionGate_IsFailClosed(string? version, bool expected) =>
        Assert.AreEqual(expected, OmpAdapter.SupportsPeerTerminal(version));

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
    public async Task Lease_FailureFallsOpen()
    {
        await using var h = new Harness { Lease = (_, _) => throw new IOException("lease failed") };
        await h.StartAsync();
        await h.Call(AcpMethods.Agent.SessionLoad, new JsonObject { ["sessionId"] = "free", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        Assert.IsTrue(h.Agents[0].Calls.Contains((AcpMethods.Agent.SessionLoad, "free")));
    }


    static JsonObject Permission(string id) => new()
    {
        ["sessionId"] = id,
        ["toolCall"] = new JsonObject { ["toolCallId"] = "tool-1", ["title"] = "command", ["kind"] = "execute", ["status"] = "pending", ["rawInput"] = new JsonObject { ["command"] = "echo ok" } },
        ["options"] = new JsonArray(new JsonObject { ["optionId"] = "allow_once", ["kind"] = "allow_once", ["name"] = "Allow once" },
            new JsonObject { ["optionId"] = "reject_once", ["kind"] = "reject_once", ["name"] = "Reject once" })
    };

    [TestMethod]
    public async Task PermissionPolicy_ReceivesToolCallAndSelectsAnOption()
    {
        string? seenSession = null; string? seenTitle = null;
        await using var h = new Harness { PermissionPolicy = (session, request) =>
        {
            seenSession = session; seenTitle = (string?)request["toolCall"]?["title"];
            return seenTitle == "command" ? "reject_once" : null;
        } };
        await h.StartAsync(); var id = await h.New(h.Data);
        var result = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id)).WaitAsync(Bound);
        Assert.AreEqual(id, seenSession); Assert.AreEqual("command", seenTitle);
        Assert.AreEqual("reject_once", (string?)result!["outcome"]!["optionId"]);
    }

    [TestMethod]
    public async Task SwitchBeforeFirstPrompt_UsesOneProcessAndAutoAllowsOnlySelectedSession()
    {
        await using var h = new Harness(); await h.StartAsync();
        var created = await h.Call(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        var id = (string)created!["sessionId"]!; var other = await h.New(h.Data);
        var initial = created["configOptions"]![0]!;
        Assert.AreEqual("default", (string?)initial["currentValue"]);
        Assert.IsTrue((bool)initial["options"]![1]!["_meta"]![GorynychProtocol.MetaFullAccess]!);
        int forwarded = 0;
        h.Rpc.RequestHandler = (r, _) => { Interlocked.Increment(ref forwarded); return Task.FromResult<JsonNode?>(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "reject_once" } }); };
        var result = await h.Mode(id, "full-access");
        Assert.AreEqual("full-access", (string?)result!["configOptions"]![0]!["currentValue"]);
        Assert.AreEqual(1, h.Agents.Count);
        Assert.IsFalse(h.Agents[0].Calls.Any(c => c.Method is AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionResume));
        var response = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id)).WaitAsync(Bound);
        Assert.AreEqual("allow_once", (string?)response!["outcome"]!["optionId"]); Assert.AreEqual(0, forwarded);
        response = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(other)).WaitAsync(Bound);
        Assert.AreEqual("reject_once", (string?)response!["outcome"]!["optionId"]); Assert.AreEqual(1, forwarded);
        await h.Mode(id, "default");
        response = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id)).WaitAsync(Bound);
        Assert.AreEqual("reject_once", (string?)response!["outcome"]!["optionId"]); Assert.AreEqual(2, forwarded);
        await h.Call(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray() });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeConfigPublication_AfterSwitchUsesCurrentPermissionMode(bool response)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = new Harness { BeforeNativeConfigPublish = async () => { entered.TrySetResult(); await release.Task; } };
        await h.StartAsync(); var id = await h.New(h.Data);
        var updates = new List<string?>();
        var received = new SemaphoreSlim(0);
        h.Rpc.NotificationHandler = (method, p) =>
        {
            if (method == AcpMethods.Client.SessionUpdate && (string?)p?["update"]?["sessionUpdate"] == "config_option_update")
            {
                lock (updates) updates.Add((string?)p!["update"]!["configOptions"]![0]!["currentValue"]);
                received.Release();
            }
            return Task.CompletedTask;
        };
        Task<JsonNode?>? nativeResponse = null;
        try
        {
            if (response)
                nativeResponse = h.Call(AcpMethods.Agent.SessionSetConfigOption,
                    new JsonObject { ["sessionId"] = id, ["configId"] = "mode", ["value"] = "plan" });
            else
                await h.Agents[0].Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate,
                    new JsonObject { ["sessionId"] = id, ["update"] = new JsonObject
                        { ["sessionUpdate"] = "config_option_update", ["configOptions"] = FakeOmp.Options() } });
            await entered.Task.WaitAsync(Bound);
            await h.Mode(id, "full-access");
            Assert.IsTrue(await received.WaitAsync(Bound));
            release.TrySetResult();
            if (response)
                Assert.AreEqual("full-access", (string?)(await nativeResponse!)!["configOptions"]![0]!["currentValue"]);
            else
            {
                Assert.IsTrue(await received.WaitAsync(Bound));
                lock (updates) CollectionAssert.AreEqual(new[] { "full-access", "full-access" }, updates.ToArray());
            }
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task Fork_InheritsAndPersistsPermissionMode()
    {
        await using var h = new Harness(); await h.StartAsync(); var id = await h.New(h.Data);
        await h.Mode(id, "full-access");
        var fork = await h.Call("session/fork", new JsonObject { ["sessionId"] = id, ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
        var forkId = (string)fork!["sessionId"]!;
        Assert.AreEqual("full-access", (string?)fork["configOptions"]![0]!["currentValue"]);
        Assert.AreEqual("full-access", (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(h.Data, "modes.json")))![forkId]);
        await h.Mode(id, "default");
        var answer = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(forkId)).WaitAsync(Bound);
        Assert.AreEqual("allow_once", (string?)answer!["outcome"]!["optionId"]);
    }

    [TestMethod]
    public async Task ProcessEof_FailsPendingPromptAndWithdrawsPermission()
    {
        await using var h = new Harness(); await h.StartAsync(); var id = await h.New(h.Data);
        var promptRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldPrompt = promptRelease;
        h.Rpc.RequestHandler = async (_, ct) => { using var reg = ct.Register(() => withdrawn.TrySetResult()); entered.TrySetResult(); await permissionRelease.Task; return new JsonObject(); };
        var prompt = h.Call(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray() });
        Task<JsonNode?>? permission = null;
        try
        {
            await h.Agents[0].PromptEntered.Task.WaitAsync(Bound);
            permission = h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id));
            await entered.Task.WaitAsync(Bound);
            await h.Agents[0].EndOutputAsync();
            await withdrawn.Task.WaitAsync(Bound);
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => prompt);
            StringAssert.Contains(error.Message, "process stopped");
        }
        finally { promptRelease.TrySetResult(); permissionRelease.TrySetResult(); }
        if (permission is not null) try { await permission.WaitAsync(Bound); } catch (IOException) { }
    }

    [TestMethod]
    public async Task SwitchDuringPendingPermission_WithdrawsAndIgnoresLateAnswer()
    {
        await using var h = new Harness(); await h.StartAsync(); var id = await h.New(h.Data);
        var promptRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Agents[0].HoldPrompt = promptRelease;
        var prompt = h.Call(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = id, ["prompt"] = new JsonArray() });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Rpc.RequestHandler = async (request, ct) => { using var reg = ct.Register(() => cancelled.TrySetResult()); entered.TrySetResult(); await release.Task; return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "reject_once" } }; };
        h.Rpc.Trace = (direction, line) => { if (direction == ">" && line.Contains("reject_once", StringComparison.Ordinal)) lateWritten.TrySetResult(); };
        try
        {
            await h.Agents[0].PromptEntered.Task.WaitAsync(Bound);
            var permission = await h.Agents[0].Rpc.StartRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id));
            await entered.Task.WaitAsync(Bound);
            await h.Mode(id, "full-access");
            await cancelled.Task.WaitAsync(Bound);
            var answer = await permission.WaitAsync(Bound);
            Assert.AreEqual("allow_once", (string?)answer!["outcome"]!["optionId"]);
            release.TrySetResult(); await lateWritten.Task.WaitAsync(Bound);
            await h.Call(AcpMethods.Agent.SessionList, new JsonObject()); // ordered after the late answer
            List<JsonObject> responses;
            lock (h.Agents[0].Incoming) responses = h.Agents[0].Incoming.Select(x => JsonNode.Parse(x)!.AsObject())
                .Where(x => x["result"]?["outcome"]?["optionId"] is not null).ToList();
            Assert.AreEqual(1, responses.Count);
            Assert.AreEqual("allow_once", (string?)responses[0]["result"]!["outcome"]!["optionId"]);
        }
        finally { release.TrySetResult(); promptRelease.TrySetResult(); }
        await prompt;
    }

    [TestMethod]
    public async Task SavedMode_RestoredOnResumeAndLoad()
    {
        var data = TestDirs.New(); string id;
        await using (var first = new Harness(data))
        {
            await first.StartAsync(); id = await first.New(data);
            await first.Mode(id, "full-access");
            Assert.AreEqual("full-access", (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(data, "modes.json")))![id]);
        }
        await using var h = new Harness(data); await h.StartAsync();
        foreach (var method in new[] { AcpMethods.Agent.SessionResume, AcpMethods.Agent.SessionLoad })
        {
            var result = await h.Call(method, new JsonObject { ["sessionId"] = id, ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() });
            Assert.AreEqual("full-access", (string?)result!["configOptions"]![0]!["currentValue"]);
            var answer = await h.Agents[0].Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, Permission(id)).WaitAsync(Bound);
            Assert.AreEqual("allow_once", (string?)answer!["outcome"]!["optionId"]);
            await h.Call(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        }
        Assert.AreEqual(1, h.Agents.Count);
    }

    [TestMethod]
    public async Task NativeError_IncludesDetails()
    {
        await using var h = new Harness(); await h.StartAsync();
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => h.Call(AcpMethods.Agent.SessionResume,
            new JsonObject { ["sessionId"] = "missing", ["cwd"] = h.Data, ["mcpServers"] = new JsonArray() }));
        StringAssert.Contains(error.Message, "ACP session not found: missing");
        Assert.AreEqual("ACP session not found: missing", (string?)error.ErrorData?["details"]);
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
