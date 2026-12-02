using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Omp;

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

    public Task<AgentInstance> LaunchAsync()
    {
        var link = new DuplexLink();
        Rpc = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "fake-omp");
        Rpc.RequestHandler = HandleAsync;
        Rpc.Start();
        return Task.FromResult(new AgentInstance(link.ClientEnd.Input, link.ClientEnd.Output, Rpc.Completion,
            async () => await Rpc.DisposeAsync()));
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
        public AgentInstance Instance = null!;
        public JsonRpcConnection Rpc = null!;
        public async Task StartAsync()
        {
            var adapter = new OmpAdapter(new OmpAdapterOptions
            {
                DataDirectory = Data, Instructions = "Peer instructions.",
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
        CollectionAssert.AreEqual(new[] { "19.3.0" }, OmpAdapter.CheckedVersions);
        Assert.IsNull(OmpAdapter.VersionWarning("19.3.0"));
        StringAssert.Contains(OmpAdapter.VersionWarning("19.4.1")!, "19.4.1");
        StringAssert.Contains(OmpAdapter.VersionWarning(null)!, "unknown");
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
}
