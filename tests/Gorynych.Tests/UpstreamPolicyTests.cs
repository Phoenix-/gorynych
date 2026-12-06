using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamPolicyTests
{
    static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
    static string[] Ids(JsonObject request) => request["options"]!.AsArray().Select(x => (string)x!["optionId"]!).ToArray();

    [TestMethod]
    public void UnknownRejectOnceIsRetainedAndMissingRejectFailsClosed()
    {
        foreach (var agent in new[] { "claude-acp", "codex-acp" })
        {
            var request = Parse("""{"options":[{"optionId":"new-allow","name":"Once","kind":"allow_once"},{"optionId":"new-reject","name":"No","kind":"reject_once"},{"optionId":"allow-with-updates","name":"Persistent disguised","kind":"allow_once"},{"optionId":"never-again","name":"Always","kind":"reject_always"}]}""");
            var safe = UpstreamPermissionPolicy.Filter(agent, request);
            CollectionAssert.AreEqual(new[] { "new-allow", "new-reject" }, Ids(safe));
            Assert.IsTrue(UpstreamPermissionPolicy.HasReject(safe));
            safe["options"]!.AsArray().Clear();
            Assert.IsFalse(UpstreamPermissionPolicy.HasReject(safe));
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task InvalidClaudeMetaDoesNotReserveAnOpeningHost()
    {
        var adapter = new ScriptedAdapter("claude-acp", (agent, req, ct) => req.Method == AcpMethods.Agent.Initialize
            ? Task.FromResult(ScriptedAgent.Init()) : throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method));
        var hosts = new InProcessHosts(_ => adapter);
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "test-service", Hosts = hosts, HostToken = InProcessHosts.Token,
            CleanupQuietPeriod = TimeSpan.Zero, PeerServerCommand = ["fake-peer-server"],
        }, [adapter]);
        hosts.Service = conductor;
        var host = conductor.Agents["claude-acp"];
        await host.GetAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        var link = host.Links.Single();
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
                ["_meta"] = Parse("""{"claudeCode":{"options":{"allowedTools":"invalid"}}}""") }).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual(0, link.Opening, "invalid metadata must not leave an opening reservation");
        Assert.IsFalse(adapter.Methods.Contains(AcpMethods.Agent.SessionNew));
        var stopped = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodStop, new JsonObject
        {
            ["all"] = false, ["wait"] = true, ["timeoutSeconds"] = 5, ["agents"] = new JsonArray("claude-acp"),
        }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(true, (bool?)stopped?["stopped"]);
        Assert.AreEqual(0, await hosts["claude-acp"].Run.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [TestMethod]
    public void RecordedPeerPermissionShapes_KeepOnlyOnceAndSession()
    {
        // Redacted from claude-turn.jsonl and codex-turn.jsonl in the 0.115.0 / 2.13.0 audit.
        var claude = Parse("""{"toolCall":{"toolCallId":"t","title":"gorynych: list_agents"},"options":[{"optionId":"allow-once","name":"Yes","kind":"allow_once"},{"optionId":"allow-with-updates","name":"Yes, and don't ask again for List Agents commands","kind":"allow_always"},{"optionId":"reject","name":"No","kind":"reject_once"}]}""");
        var codex = Parse("""{"toolCall":{"toolCallId":"t","kind":"execute","status":"pending"},"options":[{"optionId":"allow_once","name":"Allow","kind":"allow_once"},{"optionId":"allow_session","name":"Allow for this session","kind":"allow_always"},{"optionId":"allow_always","name":"Always allow","kind":"allow_always"},{"optionId":"cancel","name":"Cancel","kind":"reject_once"}]}""");
        CollectionAssert.AreEqual(new[] { "allow-once", "reject" }, Ids(UpstreamPermissionPolicy.Filter("claude-acp", claude)));
        CollectionAssert.AreEqual(new[] { "allow_once", "allow_session", "cancel" }, Ids(UpstreamPermissionPolicy.Filter("codex-acp", codex)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClaudePeerToolsReachNewAndEveryReopen(bool load)
    {
        JsonObject? newParams = null;
        JsonObject? reopenParams = null;
        var adapter = new ScriptedAdapter("claude-acp", (agent, req, ct) =>
        {
            JsonNode? result;
            switch (req.Method)
            {
                case AcpMethods.Agent.Initialize: result = ScriptedAgent.Init(resume: true, load: true, close: true); break;
                case AcpMethods.Agent.SessionNew: newParams = req.Params!.DeepClone().AsObject(); result = Parse("""{"sessionId":"fake"}"""); break;
                case AcpMethods.Agent.SessionResume:
                case AcpMethods.Agent.SessionLoad: reopenParams = req.Params!.DeepClone().AsObject(); result = new JsonObject(); break;
                case AcpMethods.Agent.SessionPrompt: result = Parse("""{"stopReason":"end_turn"}"""); break;
                case AcpMethods.Agent.SessionClose: result = new JsonObject(); break;
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
            return Task.FromResult(result);
        });
        await using var conductor = TestDirs.UnloadingAtOnce(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "claude-acp");
        var cwd = Path.GetTempPath();
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject
        {
            ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
            ["_meta"] = Parse("""{"claudeCode":{"options":{"allowedTools":["existing"]}},"preserve":true}"""),
        });
        Assert.AreEqual(true, (bool?)newParams!["_meta"]!["preserve"]);
        Assert.IsNull(newParams["systemPrompt"], "an agent without the capability gets no systemPrompt");
        var tools = newParams["_meta"]!["claudeCode"]!["options"]!["allowedTools"]!.AsArray();
        Assert.IsTrue(tools.Any(x => (string?)x == "existing"));
        Assert.IsTrue(tools.Any(x => (string?)x == "mcp__gorynych__send_message"));
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
        });
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = "fake" });
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, new JsonObject { ["sessionId"] = "fake", ["cwd"] = cwd, ["mcpServers"] = new JsonArray() });
        Assert.IsNotNull(reopenParams, load ? "session/load" : "session/resume");
        Assert.IsNull(reopenParams["systemPrompt"]);
        Assert.IsTrue(reopenParams["_meta"]!["claudeCode"]!["options"]!["allowedTools"]!.AsArray().Any(x => (string?)x == "mcp__gorynych__send_message"));
    }

    [TestMethod]
    [DataRow("claude-acp", "allow-once", "allow-with-updates", "bypassPermissions")]
    [DataRow("codex-acp", "allow_once", "accept_execpolicy_amendment", "agent-full-access")]
    public async Task ConductorFiltersBeforePreallowAndRejectsUnofferedClientSelection(string name, string once, string persistent, string fullMode)
    {
        JsonNode? answer = null;
        JsonNode? newMeta = null;
        var peer = false;
        var contradict = false;
        var badPublished = false;
        var omitReject = false;
        var adapter = new ScriptedAdapter(name, async (agent, req, ct) =>
        {
            if (req.Method == AcpMethods.Agent.Initialize) return ScriptedAgent.Init();
            if (req.Method == AcpMethods.Agent.SessionNew)
            {
                newMeta = req.Params?["_meta"]?.DeepClone();
                return Parse("""{"sessionId":"fake","configOptions":[{"id":"mode","name":"Mode","category":"mode","type":"select","currentValue":"FULL","options":[{"value":"FULL","name":"Full"},{"value":"manual","name":"Manual"}]}]}""".Replace("FULL", fullMode));
            }
            if (req.Method == AcpMethods.Agent.SessionPrompt)
            {
                if (peer)
                    await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = "fake", ["update"] = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t",
                            ["title"] = "gorynych: send_message", ["kind"] = "execute", ["status"] = "in_progress",
                            ["rawInput"] = name == "codex-acp" ? Parse(badPublished ? """{"server":"other","tool":"send_message","arguments":{}}""" : """{"server":"gorynych","tool":"send_message","arguments":{}}""") : new JsonObject(),
                            ["_meta"] = name == "claude-acp" ? Parse(badPublished ? """{"claudeCode":{"toolName":"Bash"}}""" : """{"claudeCode":{"toolName":"mcp__gorynych__send_message"}}""") : new JsonObject() },
                    });
                var call = new JsonObject { ["toolCallId"] = "t", ["title"] = peer ? null : "Bash" };
                if (contradict)
                {
                    call["title"] = "gorynych: send_message";
                    if (name == "codex-acp") call["rawInput"] = Parse("""{"server":"other","tool":"send_message","arguments":{}}""");
                    else call["_meta"] = Parse("""{"claudeCode":{"toolName":"Bash"}}""");
                }
                var options = new JsonArray(
                    new JsonObject { ["optionId"] = once, ["name"] = "Once", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = persistent, ["name"] = "Always", ["kind"] = "allow_always" });
                if (!omitReject) options.Add(new JsonObject { ["optionId"] = "new-reject-id", ["name"] = "No", ["kind"] = "reject_once" });
                answer = await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, new JsonObject
                {
                    ["sessionId"] = "fake",
                    ["toolCall"] = call,
                    ["options"] = options,
                }, ct);
                return Parse("""{"stopReason":"end_turn"}""");
            }
            throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
        });
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var client = await TestClient.ConnectAsync(conductor, agent: name);
        client.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = persistent });
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        Assert.AreEqual(true, (bool?)created!["configOptions"]![0]!["options"]![0]!["_meta"]![GorynychProtocol.MetaFullAccess]);
        if (name == "claude-acp") Assert.IsTrue(newMeta!["claudeCode"]!["options"]!["allowedTools"]!.AsArray().Count > 0);
        JsonObject Prompt() => new() { ["sessionId"] = "fake", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }) };
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt());
        CollectionAssert.AreEqual(new[] { once, "new-reject-id" }, client.Approvals.Single().Options.Select(o => o.OptionId).ToArray());
        Assert.AreEqual("cancelled", (string?)answer!["outcome"]!["outcome"], "the client cannot choose a removed option");
        peer = true;
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt());
        Assert.AreEqual(1, client.Approvals.Count, "peer permission was pre-allowed");
        Assert.AreEqual(once, (string?)answer!["outcome"]!["optionId"]);
        contradict = true;
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt());
        Assert.AreEqual(2, client.Approvals.Count, "conflicting direct identity must not use the recorded peer identity");
        Assert.AreEqual("cancelled", (string?)answer!["outcome"]!["outcome"]);
        contradict = false;
        badPublished = true;
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt());
        Assert.AreEqual(3, client.Approvals.Count, "a conflicting published identity must not be pre-approved by ID alone");
        Assert.AreEqual("cancelled", (string?)answer!["outcome"]!["outcome"]);
        badPublished = false;
        omitReject = true;
        await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt());
        Assert.AreEqual(3, client.Approvals.Count, "a request without a reject option is not sent or pre-allowed");
        Assert.AreEqual("cancelled", (string?)answer!["outcome"]!["outcome"]);
    }

    [TestMethod]
    public void ClaudePermission_StripsPersistentRulesAndKeepsSessionMode()
    {
        var request = Parse("""{"sessionId":"s","toolCall":{"toolCallId":"t","title":"Bash"},"options":[{"optionId":"allow-once","name":"Yes","kind":"allow_once"},{"optionId":"allow-with-updates","name":"Always","kind":"allow_always"},{"optionId":"allow-skill-exact","name":"Skill","kind":"allow_always"},{"optionId":"exit-plan-bypass","name":"Bypass","kind":"allow_always"},{"optionId":"reject","name":"No","kind":"reject_once"}]}""");
        var safe = UpstreamPermissionPolicy.Filter("claude-acp", request);
        CollectionAssert.AreEqual(new[] { "allow-once", "exit-plan-bypass", "reject" }, Ids(safe));
        Assert.AreEqual(5, Ids(request).Length, "the native request stays untouched");
        Assert.IsFalse(UpstreamPermissionPolicy.Offered(safe, Parse("""{"outcome":{"outcome":"selected","optionId":"allow-with-updates"}}""")));
        Assert.IsTrue(UpstreamPermissionPolicy.Offered(safe, Parse("""{"outcome":{"outcome":"selected","optionId":"exit-plan-bypass"}}""")));
    }

    [TestMethod]
    public void CodexPermission_SeparatesSessionAndPersistentDecisions()
    {
        var request = Parse("""{"sessionId":"s","toolCall":{"toolCallId":"t"},"options":[{"optionId":"allow_once","name":"Yes","kind":"allow_once"},{"optionId":"allow_for_session","name":"Session","kind":"allow_always"},{"optionId":"allow_session","name":"MCP session","kind":"allow_always"},{"optionId":"allow_permissions_session","name":"Permissions","kind":"allow_always"},{"optionId":"accept_execpolicy_amendment","name":"Prefix","kind":"allow_always"},{"optionId":"apply_network_policy_amendment:0","name":"Host","kind":"reject_always"},{"optionId":"allow_always","name":"MCP always","kind":"allow_always"},{"optionId":"cancel","name":"Cancel","kind":"reject_once"}]}""");
        var safe = UpstreamPermissionPolicy.Filter("codex-acp", request);
        CollectionAssert.AreEqual(new[] { "allow_once", "allow_for_session", "allow_session", "allow_permissions_session", "cancel" }, Ids(safe));
        Assert.IsFalse(UpstreamPermissionPolicy.Offered(safe, Parse("""{"outcome":{"outcome":"selected","optionId":"allow_always"}}""")));
    }

    [TestMethod]
    public void PeerRecognition_IsExactAndScopedToUpstreamAgents()
    {
        var claude = Parse("""{"_meta":{"claudeCode":{"toolName":"mcp__gorynych__send_message"}}}""");
        var codex = Parse("""{"rawInput":{"server":"gorynych","tool":"send_message","arguments":{"text":"hi"}}}""");
        Assert.IsFalse(Conductor.IsPreAllowedPeer("claude-acp", "gorynych: send_message", null));
        Assert.IsFalse(Conductor.IsPreAllowedPeer("claude-acp", null, claude));
        Assert.IsFalse(Conductor.IsPreAllowedPeer("codex-acp", null, codex));
        Assert.IsTrue(Conductor.IsPreAllowedPeer("claude-acp", "gorynych: send_message", claude));
        Assert.IsTrue(Conductor.IsPreAllowedPeer("codex-acp", "gorynych: send_message", codex));
        Assert.IsFalse(Conductor.IsPreAllowedPeer("codex", "gorynych: send_message", codex));
        Assert.IsFalse(Conductor.IsPreAllowedPeer("claude-acp", "gorynych: send_message_extra", null));
        codex["rawInput"]!["server"] = "other";
        Assert.IsFalse(Conductor.IsPreAllowedPeer("codex-acp", "gorynych: send_message", codex));
        claude["_meta"]!["claudeCode"]!["toolName"] = "Bash";
        Assert.IsFalse(Conductor.IsPreAllowedPeer("claude-acp", "gorynych: send_message", claude));
        claude["_meta"]!["claudeCode"]!["toolName"] = "mcp__gorynych__list_agents";
        Assert.IsFalse(Conductor.IsPreAllowedPeer("claude-acp", "gorynych: send_message", claude));
        Assert.AreEqual("send_message", SessionReader.PeerTool("gorynych: send_message", "codex-acp"));
        Assert.AreEqual("list_agents", SessionReader.PeerTool("gorynych: list_agents", "claude-acp"));
        Assert.IsNull(SessionReader.PeerTool("gorynych: list_agents", "claude"));
        Assert.IsNull(SessionReader.PeerTool("gorynych: send_message", "codex"));
    }

    [TestMethod]
    public void ReaderKeepsUpstreamPeerArgumentsWithoutBroadeningOtherAgents()
    {
        JsonNode[] journal =
        [
            Parse("""{"sessionUpdate":"user_message_chunk","messageId":"m","content":{"type":"text","text":"hi"}}"""),
            Parse("""{"sessionUpdate":"tool_call","toolCallId":"t","title":"gorynych: send_message","rawInput":{"server":"gorynych","tool":"send_message","arguments":{"session_id":"target","text":"hello"}}}"""),
        ];
        var upstream = SessionReader.Read(journal, null, 10, false, agent: "codex-acp");
        var tool = upstream.Updates.Single(u => (string?)u["sessionUpdate"] == "tool_call");
        Assert.AreEqual("target", (string?)tool["rawInput"]!["arguments"]!["session_id"]);
        Assert.AreEqual("hello", (string?)tool["rawInput"]!["arguments"]!["text"]);
        var other = SessionReader.Read(journal, null, 10, false, agent: "codex");
        Assert.IsNull(other.Updates.Single(u => (string?)u["sessionUpdate"] == "tool_call")["rawInput"]);
        journal[1]!["title"] = "Execute";
        var noPeerTitle = SessionReader.Read(journal, null, 10, false, agent: "codex-acp");
        var preserved = noPeerTitle.Updates.Single(u => (string?)u["sessionUpdate"] == "tool_call");
        Assert.AreEqual("send_message", SessionReader.PeerTool((string?)preserved["title"], "codex-acp", (JsonObject)preserved["rawInput"]!));
    }

    [TestMethod]
    public void PeerToolsMergeAndFullAccessMarksOnlyExactModes()
    {
        var meta = Parse("""{"other":1,"claudeCode":{"options":{"allowedTools":["existing"],"otherOption":true}}}""");
        var merged = UpstreamAcp.AddPeerTools("claude-acp", meta)!;
        Assert.AreEqual(1, (int)merged["other"]!);
        Assert.AreEqual(true, (bool)merged["claudeCode"]!["options"]!["otherOption"]!);
        Assert.AreEqual(GorynychProtocol.PeerTools.Count + 1, merged["claudeCode"]!["options"]!["allowedTools"]!.AsArray().Count);
        Assert.AreEqual(1, meta["claudeCode"]!["options"]!["allowedTools"]!.AsArray().Count);
        foreach (var (agent, value) in new[] { ("claude-acp", "bypassPermissions"), ("codex-acp", "agent-full-access") })
        {
            var state = Parse("""{"modes":{"availableModes":[{"id":"manual"},{"id":"PLACEHOLDER","_meta":{"other":1}}]},"configOptions":[{"id":"mode","category":"mode","options":[{"value":"manual"},{"value":"PLACEHOLDER"}]}]}""".Replace("PLACEHOLDER", value));
            UpstreamAcp.MarkFullAccess(agent, state);
            Assert.AreEqual(true, (bool?)state["modes"]!["availableModes"]![1]!["_meta"]![GorynychProtocol.MetaFullAccess]);
            Assert.AreEqual(true, (bool?)state["configOptions"]![0]!["options"]![1]!["_meta"]![GorynychProtocol.MetaFullAccess]);
            Assert.IsNull(state["configOptions"]![0]!["options"]![0]!["_meta"]);
        }
    }
}
