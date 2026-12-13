using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Outside;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>
/// Who approves the gorynych tools (docs/service-protocol.md, "Approvals"). None of them asks the
/// person, with one exception the service handles the same for every agent: a session that is not
/// in full access asking one that is. The asked session's mode is the one it has when it is asked:
/// its current mode if it is loaded, else the one it is loaded in. Also the pre-allow of an
/// approval that names its tool call by ID alone (docs/adapter-contract.md, §8).
/// </summary>
[TestClass]
public sealed class CrossSessionApprovalTests
{
    static readonly string Cwd = Path.GetTempPath();

    static Conductor Conductor(params IAgentAdapter[] adapters) => Conductor(TestDirs.New(), TimeSpan.Zero, adapters); // a session its client left is unloaded at once

    static Conductor Conductor(string data, TimeSpan unloadAfter, params IAgentAdapter[] adapters) => new(new ConductorOptions
    {
        DataDirectory = data,
        ServiceId = "t",
        PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"],
        UnloadAfter = unloadAfter, CleanupQuietPeriod = TimeSpan.Zero,
    }, adapters);

    static async Task<string> NewPromptedAsync(TestClient client, string agent, string text)
    {
        var id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest
        {
            Cwd = Cwd,
            McpServers = [],
            Meta = new JsonObject { [GorynychProtocol.MetaAgent] = agent },
        })).SessionId;
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = text }] });
        return id;
    }

    /// <summary>A client picks the session's mode, <c>ask</c> or <c>full</c>.</summary>
    static Task SetModeAsync(TestClient client, string sessionId, string mode) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionSetConfigOption,
            new JsonObject { ["sessionId"] = sessionId, ["configId"] = "mode", ["value"] = mode });

    /// <summary><c>_gorynych/opinion</c> as the peers server sends it for <c>ask_agent</c>.</summary>
    static Task<JsonNode?> AskAsync(TestClient client, string token, string target) =>
        client.Rpc.SendRequestAsync("_gorynych/opinion", new JsonObject
        {
            ["sessionId"] = target,
            ["text"] = "Is it done?",
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token },
        });

    /// <summary><c>_gorynych/archive</c> as the peers server sends it for <c>archive_session</c> and <c>restore_session</c>.</summary>
    static Task<JsonNode?> ArchiveAsync(TestClient client, string token, string target, bool archived) =>
        client.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject
        {
            ["sessionId"] = target,
            ["archived"] = archived,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = token },
        });

    static async Task<bool> IsArchivedAsync(TestClient client, string sessionId)
    {
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest
        {
            Meta = new JsonObject { [GorynychProtocol.MetaIncludeArchived] = true },
        });
        return list.Sessions.Single(s => s.SessionId == sessionId).Meta?[GorynychProtocol.MetaArchived] is JsonValue v && v.GetValue<bool>();
    }

    static int PromptsOf(LifecycleAgent agent, string sessionId)
    {
        lock (agent.Prompts) return agent.Prompts.Count(p => p.SessionId == sessionId);
    }

    static Func<RequestPermissionRequest, Task<RequestPermissionOutcome>> Choose(string optionId) =>
        _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = optionId });

    static string Mode(bool full) => full ? "full" : "ask";

    // ---------------------------------------------------------------- ask_agent: the matrix

    /// <summary>
    /// Every pairing of the asking and the asked session's modes, the asked one loaded or not. A
    /// session that is not loaded is checked in the mode it is loaded in, which its agent changed
    /// since it last had it (as DSH's modes file, or a Claude session's saved choice, may differ
    /// from what the service last saw).
    /// </summary>







    [TestMethod]
    public void FullAccess_IsReadFromTheMarkOnTheCurrentModeValue()
    {
        static JsonObject Marked() => new() { [GorynychProtocol.MetaFullAccess] = true };
        static JsonObject Select(string current, JsonArray options) => new()
        {
            ["configOptions"] = new JsonArray(new JsonObject
            {
                ["id"] = "permissions", ["name"] = "Permissions", ["category"] = "mode", ["type"] = "select",
                ["currentValue"] = current, ["options"] = options.DeepClone(),
            }),
        };
        var flat = new JsonArray(
            new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
            new JsonObject { ["value"] = "full", ["name"] = "Full access", ["_meta"] = Marked() });
        Assert.IsTrue(Service.Conductor.IsFullAccess(Select("full", flat)));
        Assert.IsFalse(Service.Conductor.IsFullAccess(Select("ask", flat)));

        var grouped = new JsonArray(new JsonObject
        {
            ["group"] = "danger", ["name"] = "Danger",
            ["options"] = new JsonArray(new JsonObject { ["value"] = "yolo", ["name"] = "YOLO", ["_meta"] = Marked() }),
        });
        Assert.IsTrue(Service.Conductor.IsFullAccess(Select("yolo", grouped)), "values in groups");

        var model = Select("full", flat);
        model["configOptions"]![0]!["category"] = "model";
        Assert.IsFalse(Service.Conductor.IsFullAccess(model), "only the mode option counts");

        var legacy = new JsonObject
        {
            ["modes"] = new JsonObject
            {
                ["currentModeId"] = "yolo",
                ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "yolo", ["name"] = "YOLO", ["_meta"] = Marked() }),
            },
        };
        Assert.IsTrue(Service.Conductor.IsFullAccess(legacy), "session modes too");
        Assert.IsFalse(Service.Conductor.IsFullAccess([]), "an agent that reports no state is not in full access");
        var unmarked = Select("full", flat);
        unmarked["configOptions"]![0]!["options"]![1]!.AsObject().Remove("_meta");
        Assert.IsFalse(Service.Conductor.IsFullAccess(unmarked), "a value counts only by its mark, not by its name");
    }

    // ---------------------------------------------------------------- archive and restore

    [TestMethod]
    public async Task ArchiveAndRestore_AreNeverAsked()
    {
        var dsh = new LifecycleAgent("dsh", canDelete: false) { ReportsModes = true };
        var kimi = new LifecycleAgent("kimi", canDelete: true) { ReportsModes = true };
        await using var conductor = Conductor(dsh.Adapter, kimi.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor);
        var asker = await NewPromptedAsync(client, "dsh", "hi");
        var target = await NewPromptedAsync(client, "kimi", "hello");
        await SetModeAsync(client, target, "full");
        var token = dsh.Tokens[asker];

        await ArchiveAsync(client, token, target, archived: true);
        Assert.IsTrue(await IsArchivedAsync(client, target));
        await ArchiveAsync(client, token, target, archived: false);
        Assert.IsFalse(await IsArchivedAsync(client, target));

        Assert.AreEqual(0, client.Approvals.Count);
    }

    // ---------------------------------------------------------------- an agent that asks for MCP tools

    [TestMethod]
    [DataRow("mcp__gorynych__list_agents")]
    [DataRow("mcp__gorynych__send_message")]
    [DataRow("mcp__gorynych__archive_session")]
    [DataRow("mcp__gorynych__restore_session")]
    [DataRow("mcp__gorynych__spawn_session")]
    public async Task EveryGorynychTool_IsPreAllowed_ForAnAgentThatAsks(string tool)
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        RequestPermissionResponse? answered = null;
        kimi.BeforePrompt = async id =>
        {
            var agent = kimi.Adapter.Current!;
            answered = await agent.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(AcpMethods.Client.SessionRequestPermission, new RequestPermissionRequest
            {
                SessionId = id,
                ToolCall = new ToolCallUpdate { ToolCallId = "call-1", Title = tool },
                Options =
                [
                    new PermissionOption { OptionId = "approve", Name = "Approve once", Kind = PermissionOptionKind.AllowOnce },
                    new PermissionOption { OptionId = "approve-always", Name = "Approve for this session", Kind = PermissionOptionKind.AllowAlways },
                    new PermissionOption { OptionId = "reject", Name = "Reject", Kind = PermissionOptionKind.RejectOnce },
                ],
            });
        };
        await using var conductor = Conductor(kimi.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor);

        await NewPromptedAsync(client, "kimi", "use it");

        Assert.AreEqual("approve", ((SelectedPermissionOutcome)answered!.Outcome).OptionId);
        Assert.AreEqual(0, client.Approvals.Count);
    }

    [TestMethod]
    public async Task AnApprovalNamingItsToolCallByIdAlone_IsPreAllowed_ByThePublishedTitle()
    {
        var dsh = new LifecycleAgent("dsh", canDelete: false);
        RequestPermissionResponse? answered = null;
        dsh.BeforePrompt = async id =>
        {
            var agent = dsh.Adapter.Current!;
            await agent.Update(id, new ToolCall { ToolCallId = "call-1", Title = "mcp__gorynych__list_agents", Kind = ToolKind.Other, Status = ToolCallStatus.InProgress });
            answered = await agent.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(AcpMethods.Client.SessionRequestPermission, new RequestPermissionRequest
            {
                SessionId = id,
                ToolCall = new ToolCallUpdate { ToolCallId = "call-1" },
                Options =
                [
                    new PermissionOption { OptionId = "allow-once", Name = "Allow once", Kind = PermissionOptionKind.AllowOnce },
                    new PermissionOption { OptionId = "reject-once", Name = "Reject", Kind = PermissionOptionKind.RejectOnce },
                ],
            });
        };
        await using var conductor = Conductor(dsh.Adapter);
        await using var client = await TestClient.ConnectAsync(conductor);

        await NewPromptedAsync(client, "dsh", "list them");

        Assert.AreEqual("allow-once", ((SelectedPermissionOutcome)answered!.Outcome).OptionId);
        Assert.AreEqual(0, client.Approvals.Count, "not asked: the call was published as mcp__gorynych__list_agents");
    }
}
