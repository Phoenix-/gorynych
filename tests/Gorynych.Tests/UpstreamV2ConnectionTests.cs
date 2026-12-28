using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamV2ConnectionTests
{
    static (JsonRpcConnection Client, JsonRpcConnection Agent) Link()
    {
        var link = new DuplexLink();
        return (new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "client"),
            new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "agent"));
    }

    static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task KeyedReceiptCannotEnterThePlainPromptProjection(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        var calls = 0;
        var published = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.RequestHandler = (req, token) =>
        {
            if (req.Method == "initialize") return Task.FromResult<JsonNode?>(Object(
                """{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""));
            if (req.Method == "session/new") return Task.FromResult<JsonNode?>(Object("""{"sessionId":"root"}"""));
            if (req.Method != "session/prompt") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            Interlocked.Increment(ref calls);
            // The adapter retained this key. It sends its original receipt
            // without a new user update, foreground work or terminal.
            return Task.FromResult<JsonNode?>(Object("""{"messageId":"previous-input"}"""));
        };
        client.NotificationHandler = (_, args) =>
        {
            if ((string?)args?["update"]?["messageId"] is { } id) published.TrySetResult(id);
            return Task.CompletedTask;
        };
        fake.Start();
        new UpstreamV2Connection(local, upstream, name).Start();
        client.Start();
        await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } }, ct);
        await client.SendRequestAsync("session/new", new JsonObject(), ct);
        var call = client.SendRequestAsync("session/prompt", Object("""
            {"sessionId":"root","prompt":[{"type":"text","text":"different"}],"idempotencyKey":"same-key",
             "_meta":{"gorynych/promptId":"attempt","gorynych/promptAcceptance":true}}
            """), ct);
        var first = await Task.WhenAny(call, published.Task).WaitAsync(ct);
        Assert.IsFalse(published.Task.IsCompleted, "A retained receipt published the retry body as a new input.");
        Assert.AreSame(call, first);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call);
        Assert.AreEqual(JsonRpcException.InvalidParams, error.Code);
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task NativeObservationPreservesTerminalLifetimeAndReversedChildResults()
    {
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var observed = new ConcurrentQueue<NativeSessionUpdate>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.RequestHandler = (req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => Object("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}"""),
            "session/new" => Object("""{"sessionId":"root"}"""),
            _ => throw new InvalidOperationException(req.Method),
        });
        client.NotificationHandler = (_, args) =>
        {
            if ((string?)args?["update"]?["toolCallId"] == "barrier") done.TrySetResult();
            return Task.CompletedTask;
        };
        fake.Start();
        var connection = new UpstreamV2Connection(local, upstream, "claude-acp")
        {
            ObserveNative = observed.Enqueue, Ingress = new NativeIngress(64, 65536),
        };
        connection.Start();
        var ingress = connection.Ingress!;
        client.Start();
        await client.SendRequestAsync("initialize", Object("""{"protocolVersion":1,"clientInfo":{"name":"test","version":"1"},"clientCapabilities":{}}"""), ct);
        await client.SendRequestAsync("session/new", Object("""{"cwd":"test","mcpServers":[]}"""), ct);

        string[] source =
        [
            """{"sessionUpdate":"state_update","state":"running","background":[]}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"a","name":"mcp__gorynych__spawn_session","title":"spawn_session","status":"in_progress"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"b","name":"mcp__gorynych__spawn_session","title":"spawn_session","status":"in_progress"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"b","rawOutput":{"session_id":"second","assignment_id":"y"},"status":"completed"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"a","rawOutput":{"session_id":"first","assignment_id":"x"},"status":"completed"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t1","cwd":"work"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t2"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"shell","title":"Run","content":[{"type":"terminal","terminalId":"t1"}],"status":"completed"}""",
            """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","background":[{"type":"terminal","terminalId":"t1"},{"type":"terminal","terminalId":"t2"}]}""",
            """{"sessionUpdate":"terminal_output_chunk","terminalId":"t2","data":"b2sK"}""",
            """{"sessionUpdate":"terminal_update","terminalId":"t2","cwd":null,"exitStatus":{"exitCode":0}}""",
            """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"t1"}]}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"barrier","title":"Done","status":"completed"}""",
        ];
        foreach (var json in source)
            await fake.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = "root", ["update"] = Object(json),
            });
        await done.Task.WaitAsync(ct);
        var events = observed.ToArray();
        Assert.HasCount(source.Length, events);
        var retained = ingress.Read("root");
        Assert.IsFalse(retained.Gap);
        Assert.HasCount(source.Length, retained.Updates);
        Assert.IsEmpty(ingress.Read("root", retained.Next).Updates);
        for (var i = 0; i < events.Length; i++)
        {
            Assert.IsTrue(JsonNode.DeepEquals(Object(source[i]), retained.Updates[i].Update));
            Assert.AreEqual("root", events[i].SessionId);
            Assert.IsNull(events[i].OwnerSessionId);
            Assert.IsTrue(JsonNode.DeepEquals(Object(source[i]), events[i].Update), $"Native patch {i} changed");
        }
        var links = RuntimeSpawnLinks.Resolve(events, id => new SessionRecord
        {
            SessionId = id, ParentSessionId = "root", SpawnAssignmentId = id == "first" ? "x" : "y",
        });
        CollectionAssert.AreEquivalent(new[] { new SpawnLink("root", "a", "first", "x"),
            new SpawnLink("root", "b", "second", "y") }, links.ToArray());
    }

    [TestMethod]
    public void NativeReplayCutExcludesLiveTailAndRequiresRetainedSuccessfulStart()
    {
        var stream = new NativeIngress(6, 4096);
        void Emit(string kind, bool history = false, string id = "root", string? owner = null) =>
            stream.Append(new(id, owner, new JsonObject { ["sessionUpdate"] = kind }) { History = history });
        var before = stream.Read("root").Next;
        var accept = stream.BeginReplay("root");
        Emit("user_message", true);
        Emit("future", id: "other");
        Emit("replay_complete");
        Emit("state_update");
        Assert.IsNull(stream.ReadReplay("root"));
        accept();
        var slice = stream.ReadReplay("root");
        Assert.IsNotNull(slice);
        Assert.AreEqual(4L, slice.End.Position);
        Assert.HasCount(1, slice.History);
        Assert.AreEqual("state_update", (string?)stream.Read("root", slice.End).Updates.Single().Update["sessionUpdate"]);
        Assert.IsTrue(stream.Read("root", before).Gap);
        Assert.IsFalse(stream.Read("other").Gap);
        Emit("future");
        Emit("future");
        Assert.IsNull(stream.ReadReplay("root"), "start was evicted");
        Assert.IsFalse(stream.Read("root", slice.End).Gap);
        var empty = stream.BeginReplay("root");
        Emit("replay_complete");
        empty();
        Assert.IsNull(stream.ReadReplay("root"));
        var nested = stream.BeginReplay("root");
        Emit("agent_message", true, "child", "root");
        Emit("replay_complete");
        nested();
        Assert.IsNull(stream.ReadReplay("root"));
        var late = stream.BeginReplay("root");
        Emit("user_message", true);
        Emit("replay_complete");
        stream.Forget("root");
        late();
        Assert.IsNull(stream.ReadReplay("root"));
    }

    [TestMethod]
    public void NativeIngressScopesCursorsAndRejectsMissingBases()
    {
        var ingress = new NativeIngress(2, 256);
        var patch = Object("""{"sessionUpdate":"future","blocks":[null,{"text":"a"}]}""");
        var interval = Guid.NewGuid();
        ingress.Append(new("child", "root", patch) { History = true, ForegroundInterval = interval });
        patch.Clear();
        var first = ingress.Read("root");
        var child = first.Updates.Single();
        Assert.AreEqual("child", child.SessionId);
        Assert.IsTrue(child.History);
        Assert.AreEqual(interval, child.ForegroundInterval);
        Assert.IsTrue(child.Update["blocks"]![0] is null);
        child.Update.Clear();
        Assert.AreEqual("a", (string?)ingress.Read("root").Updates.Single().Update["blocks"]![1]!["text"]);
        Assert.IsEmpty(ingress.Read("other").Updates);
        Assert.IsTrue(ingress.Read("other", first.Next).Gap);
        Assert.IsTrue(new NativeIngress(2, 256).Read("root", first.Next).Gap);
        Assert.IsTrue(ingress.Read("root", first.Next with { Position = 2 }).Gap);
        ingress.Append(new("other", null, new()));
        ingress.Append(new("root", null, new()));
        Assert.IsTrue(ingress.Read("root").Gap);
        var tail = ingress.Read("root", first.Next);
        Assert.IsFalse(tail.Gap);
        Assert.HasCount(1, tail.Updates);
        ingress.Append(new("root", null, new() { ["text"] = new string('x', 300) }));
        ingress.Append(new("root", null, new()));
        var gap = ingress.Read("root", tail.Next);
        Assert.IsTrue(gap.Gap);
        Assert.IsEmpty(gap.Updates);
        Assert.IsFalse(ingress.Read("root", gap.Next).Gap);

        var limited = new NativeIngress(100, 11);
        limited.Append(new("root", null, new()));
        var cursor = limited.Read("root").Next;
        limited.Append(new("root", null, new()));
        Assert.IsTrue(limited.Read("root").Gap);
        Assert.HasCount(1, limited.Read("root", cursor).Updates);
    }

    [TestMethod]
    public void LateSpawnResultBelongsOnlyToTheOriginalCreation()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var store = new SessionStore(path) { SpawnAssignmentCapacity = 1 };
        store.Update("parent", "fake", _ => { });
        string Create(string id)
        {
            store.Update(id, "fake", r => r.ParentSessionId = "parent");
            var assignment = store.CommitSpawnAssignment(id, id);
            var generation = (string)assignment.SpawnAssignment!["generation"]!;
            store.TransitionSpawnAssignment(id, id, "parent", 1, "cancel", "cancelled", "stop", generation: generation);
            return generation;
        }
        var original = Create("child");
        Create("other");
        store.Remove("child");
        store = new SessionStore(path) { SpawnAssignmentCapacity = 1 };
        var current = Create("child");
        var proof = new SpawnToolEvidence(new("parent", "tool", "child", "child"), "root", "tool_call_update.content", original);
        Assert.AreEqual(SpawnOriginResult.Unknown, RuntimeSpawnLinks.Record(store, proof with { OriginalGeneration = null }));
        Assert.AreEqual(SpawnOriginResult.Recorded, RuntimeSpawnLinks.Record(store, proof, "execution"));
        Assert.AreEqual(SpawnOriginResult.AlreadyRecorded, RuntimeSpawnLinks.Record(store, proof));
        Assert.AreEqual(SpawnOriginResult.Conflict,
            RuntimeSpawnLinks.Record(store, proof with { ParentRoute = "another" }));
        store = new SessionStore(path);
        Assert.IsNull(RuntimeSpawnLinks.Restore(store, "child", current, "root", "parent"));
        Assert.IsNull(RuntimeSpawnLinks.Restore(store, "child", original, "other", "parent"));
        Assert.IsNull(RuntimeSpawnLinks.Restore(store, "child", original, "root", "other"));
        Assert.AreEqual(proof, RuntimeSpawnLinks.Restore(store, "child", original, "root", "parent"));
        Assert.AreEqual("execution", store.ReadSpawnOrigin("child", original)!.ParentExecutionId);
    }

    [TestMethod]
    public void SpawnLinkRequiresUniqueSuccessfulResultAndCommittedRelationship()
    {
        var child = new SessionRecord { SessionId = "c", ParentSessionId = "p", SpawnAssignmentId = "x" };
        NativeSessionUpdate Result(string id, string text, string status = "completed", string? name = GorynychProtocol.SpawnTool) =>
            new("p", null, new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["status"] = status,
                ["name"] = name, ["title"] = GorynychProtocol.SpawnTool,
                ["rawOutput"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            });
        IReadOnlyList<SpawnLink> Resolve(params NativeSessionUpdate[] rows) => RuntimeSpawnLinks.Resolve(rows, _ => child);
        const string payload = """{"session_id":"c","assignment_id":"x"}""";
        var valid = Result("t", payload);
        Assert.IsEmpty(Resolve(Result("t", """{"session_id":"c","assignment_id":"x","generation":null}""")));
        Assert.IsEmpty(Resolve(Result("t", """{"session_id":"c","assignment_id":"x","generation":" "}""")));
        Assert.IsEmpty(Resolve(Result("t", """{"session_id":"c","assignment_id":"x","generation":"a"}"""),
            Result("t", """{"session_id":"c","assignment_id":"x","generation":"b"}""")));
        Assert.AreEqual(new SpawnLink("p", "t", "c", "x"), Resolve(valid, valid).Single());
        var displayed = Result("t", payload);
        displayed.Update.Remove("rawOutput");
        displayed.Update["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = payload },
        });
        Assert.AreEqual("tool_call_update.content",
            RuntimeSpawnLinks.ResolveEvidence([displayed], _ => child).Single().ToolEvidenceSource);
        Assert.IsEmpty(Resolve(displayed, new NativeSessionUpdate("p", null,
            Object("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"t"}"""))));
        Assert.IsEmpty(Resolve(displayed, Result("t", """{"session_id":"other","assignment_id":"x"}""")));
        displayed.Update["rawOutput"] = null;
        Assert.IsEmpty(Resolve(displayed));
        displayed.Update.Remove("rawOutput");
        displayed.Update["content"]![0]!["content"]!["text"] = "message " + payload;
        Assert.IsEmpty(Resolve(displayed));
        var nested = valid with { OwnerSessionId = "root" };
        var evidence = RuntimeSpawnLinks.ResolveEvidence([nested], _ => child).Single();
        Assert.AreEqual("root", evidence.ParentRoute);
        Assert.AreEqual("p", evidence.Link.ParentId);
        Assert.AreEqual("tool_call_update.rawOutput", evidence.ToolEvidenceSource);
        Assert.IsEmpty(Resolve(valid, nested));
        var start = nested with { Update = (JsonObject)nested.Update.DeepClone() };
        start.Update.Remove("rawOutput");
        var finish = valid with { Update = (JsonObject)valid.Update.DeepClone() };
        finish.Update.Remove("name");
        Assert.IsEmpty(Resolve(start, finish));
        Assert.AreEqual(evidence.Link, Resolve(start, finish with { OwnerSessionId = "root" }).Single());
        Assert.IsEmpty(Resolve(valid, Result("another", payload)));
        Assert.IsEmpty(Resolve(Result("t", payload, "failed")));
        Assert.IsEmpty(Resolve(Result("t", payload, name: null)));
        Assert.IsEmpty(Resolve(Result("t", "message " + payload)));
        Assert.IsEmpty(Resolve(Result("t", """{"session_id":"other","session_id":"c","assignment_id":"x"}""")));
        Assert.IsEmpty(Resolve(valid with { SessionId = "different", OwnerSessionId = "p" }));
        child.PendingSpawn = true;
        Assert.IsEmpty(Resolve(valid));
        child.PendingSpawn = false;
        child.SpawnAssignmentId = "other";
        Assert.IsEmpty(Resolve(valid));
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(true, 2)]
    public async Task OptionsCapabilitySurvivesHandshakeAndPreviewUsesLegacyIds(bool preferV2, int version)
    {
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        fake.RequestHandler = (req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => Object(version == 2
                ? """{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{"options":{}}}}"""
                : """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"options":{}}}}"""),
            "session/options" => Object(version == 2
                ? """{"configOptions":[{"configId":"mode","category":"mode","type":"select","options":[]}]}"""
                : """{"configOptions":[{"id":"mode","category":"mode","type":"select","options":[]}]}"""),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method)
        });
        fake.Start();
        new UpstreamV2Connection(local, upstream, "codex-acp", preferV2: preferV2).Start();
        client.Start();
        var init = await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } });
        Assert.AreEqual(true, (bool?)init.Meta?[UpstreamAcp.OptionsCapability]);
        var preview = await client.SendRequestAsync("session/options", new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() });
        Assert.AreEqual("mode", (string?)preview?["configOptions"]?[0]?["id"]);
    }

    [TestMethod]
    public async Task NativeV2TitleCapabilityAndSetterAreProjected()
    {
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        var order = new ConcurrentQueue<string>();
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationHandler = (_, args) =>
        {
            if ((string?)args?["update"]?["title"] == "Later") { order.Enqueue("update"); later.TrySetResult(); }
            return Task.CompletedTask;
        };
        fake.RequestHandler = (req, _) =>
        {
            if (req.Method == "initialize") return Task.FromResult<JsonNode?>(Object("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{"title":{}}}}"""));
            if (req.Method == "session/set_title")
            {
                Assert.AreEqual("Requested", (string?)req.Params?["title"]);
                req.AfterResult(() => fake.SendNotificationAsync("session/update", Object("""{"sessionId":"one","update":{"sessionUpdate":"session_info_update","title":"Later"}}""")));
                return Task.FromResult<JsonNode?>(Object("""{"title":"Normalized"}"""));
            }
            throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
        };
        fake.Start();
        new UpstreamV2Connection(local, upstream, "codex-acp").Start();
        client.Start();
        var init = await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } });
        Assert.IsNotNull(init.AgentCapabilities?.SessionCapabilities?.Title);
        var response = await client.StartRequestObservedAsync("session/set_title", Object("""{"sessionId":"one","title":"Requested"}"""), () => order.Enqueue("response"));
        var result = await response;
        Assert.AreEqual("Normalized", (string?)result?["title"]);
        await later.Task.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "response", "update" }, order.ToArray());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task MapsNativePromptPermissionCancelAndReplay(bool idleBeforeAcknowledgement, bool steers)
    {
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var seen = new ConcurrentQueue<JsonObject>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nativePromptCount = 0;
        var updates = new ConcurrentQueue<NativeSessionUpdate>();
        var retention = new NativeIngress(64, 65536);
        var bindings = new ConcurrentQueue<NativePromptBinding>();
        var nativeVersions = new ConcurrentQueue<int>();
        client.NotificationHandler = (_, args) =>
        {
            seen.Enqueue((JsonObject)args!["update"]!.DeepClone());
            return Task.CompletedTask;
        };
        client.RequestHandler = (req, token) =>
        {
            Assert.AreEqual("session/request_permission", req.Method);
            Assert.AreEqual("tool", (string?)req.Params?["toolCall"]?["toolCallId"]);
            Assert.AreEqual("example", (string?)req.Params?["toolCall"]?["_meta"]?["claudeCode"]?["toolName"]);
            Assert.IsNull(req.Params?["subject"]);
            asked.TrySetResult();
            return Task.FromResult<JsonNode?>(Object("""{"outcome":{"outcome":"selected","optionId":"allow"}}"""));
        };
        fake.NotificationHandler = (method, _) =>
        {
            Assert.AreEqual("session/cancel", method);
            cancelled.TrySetResult();
            return Task.CompletedTask;
        };
        Task Update(string json) => fake.SendNotificationAsync("session/update",
            new JsonObject { ["sessionId"] = "session", ["update"] = Object(json) });

        fake.RequestHandler = async (req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    nativeVersions.Enqueue((int)req.Params!["protocolVersion"]!);
                    var initResponse = Object("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"fake"},"capabilities":{"session":{"prompt":{"image":{}}}}}""");
                    if (steers) initResponse["_meta"] = Object("""{"steering":{"supported":true}}""");
                    return initResponse;
                case GorynychProtocol.MethodSteering:
                    Assert.AreEqual("promptRequired", (string?)req.Params?["_meta"]?["steering"]?["idleBehavior"]);
                    return Object("""{"outcome":"injected"}""");
                case "session/new":
                    Assert.AreEqual("stdio", (string?)req.Params?["mcpServers"]?[0]?["type"]);
                    return Object("""{"sessionId":"session","configOptions":[{"type":"select","configId":"mode","category":"mode","name":"Mode","currentValue":"default","options":[{"value":"default","name":"Manual"}]}]}""");
                case "session/set_config_option":
                    Assert.AreEqual("id", (string?)req.Params?["type"]);
                    Assert.AreEqual("model", (string?)req.Params?["configId"]);
                    return Object("""{"configOptions":[{"type":"select","configId":"model","category":"model","name":"Model","currentValue":"example","options":[{"value":"example","name":"Example"}]}]}""");
                case "session/prompt":
                    Interlocked.Increment(ref nativePromptCount);
                    if (idleBeforeAcknowledgement)
                    {
                        await Update("""{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""");
                        await Update("""{"sessionUpdate":"state_update","state":"running"}""");
                        await AskPermissionAsync(token);
                        await cancelled.Task.WaitAsync(token);
                        await EndAsync();
                        await Update("""{"sessionUpdate":"state_update","state":"idle","background":null}""");
                    }
                    else
                    {
                        // This running/idle pair belongs to work that preceded the submission.
                        await Update("""{"sessionUpdate":"state_update","state":"running"}""");
                        await Update("""{"sessionUpdate":"state_update","state":"idle","stopReason":"max_tokens"}""");
                        req.AfterResult(async () =>
                        {
                            acknowledged.TrySetResult();
                            await Update("""{"sessionUpdate":"state_update","state":"running"}""");
                            await Update("""{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""");
                            await AskPermissionAsync(ct);
                            await cancelled.Task.WaitAsync(ct);
                            await EndAsync();
                        });
                    }
                    return Object("""{"messageId":"native-user"}""");
                case "session/resume":
                    Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
                    await Update("""{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""");
                    await Update("""{"sessionUpdate":"user_message_chunk","messageId":"native-user","content":{"type":"text","text":"work"}}""");
                    await Update("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed","title":"Run tool"}""");
                    await Update("""{"sessionUpdate":"replay_complete"}""");
                    return new JsonObject();
                default:
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        };
        async Task AskPermissionAsync(CancellationToken token)
        {
            await Update("""{"sessionUpdate":"terminal_update","terminalId":"tool"}""");
            await Update("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"pending","title":"Run tool","_meta":{"claudeCode":{"toolName":"example"}}}""");
            var allowed = await fake.SendRequestAsync("session/request_permission",
                Object("""{"sessionId":"session","title":"Allow?","subject":{"type":"tool_call","toolCall":{"toolCallId":"tool"}},"options":[{"optionId":"allow","name":"Allow once","kind":"allow_once"}]}"""), token);
            Assert.AreEqual("allow", (string?)allowed?["outcome"]?["optionId"]);
        }

        async Task EndAsync()
        {
            await Update("""{"sessionUpdate":"terminal_update","terminalId":"tool","output":{"data":"b2sK"},"exitStatus":{"exitCode":0}}""");
            await Update("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed"}""");
            await Update("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
        }

        fake.Start();
        new UpstreamV2Connection(local, upstream, "claude-acp")
        {
            ObserveNative = updates.Enqueue, ObserveBinding = bindings.Enqueue, Ingress = retention,
        }.Start();
        client.Start();
        var init = await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } }, ct);
        Assert.AreEqual(1, (int)init.ProtocolVersion);
        Assert.IsTrue(init.AgentCapabilities?.LoadSession == true);
        Assert.AreEqual(steers, AcpSteering.Supports(init));
        CollectionAssert.AreEqual(new[] { 2 }, nativeVersions.ToArray());

        var opened = await client.SendRequestAsync("session/new",
            Object("""{"mcpServers":[{"name":"example","command":"example","args":[],"env":[]}]}"""), ct);
        Assert.AreEqual("mode", (string?)opened?["configOptions"]?[0]?["id"]);
        Assert.AreEqual("default", (string?)opened?["modes"]?["currentModeId"]);
        var configured = await client.SendRequestAsync("session/set_config_option",
            Object("""{"sessionId":"session","configId":"model","value":"example"}"""), ct);
        Assert.AreEqual("example", (string?)configured?["configOptions"]?[0]?["currentValue"]);

        var prompt = client.SendRequestAsync("session/prompt",
            Object("""{"sessionId":"session","prompt":[{"type":"text","text":"work"}],"_meta":{"gorynych/messageId":"legacy-user"}}"""), ct);
        await asked.Task.WaitAsync(ct);
        if (!idleBeforeAcknowledgement) await acknowledged.Task.WaitAsync(ct);
        Assert.IsFalse(prompt.IsCompleted);
        var steer = client.SendRequestAsync(GorynychProtocol.MethodSteering, Object("""
            {"sessionId":"session","prompt":[{"type":"text","text":"adjust"}],
             "_meta":{"gorynych/messageId":"adjust-id","steering":{"idleBehavior":"promptRequired"}}}
            """), ct);
        if (steers)
            Assert.AreEqual("injected", (string?)(await steer)?["outcome"]);
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steer);
            Assert.AreEqual("notSupported", (string?)error.ErrorData?[GorynychProtocol.MetaSteerRefused]);
        }
        Assert.AreEqual(1, nativePromptCount);
        await client.SendNotificationAsync("session/cancel", Object("""{"sessionId":"session"}"""));
        Assert.AreEqual("cancelled", (string?)(await prompt)?["stopReason"]);
        Assert.IsFalse(seen.Any(row => (string?)row["sessionUpdate"] is "state_update" or "user_message_chunk"));
        var tools = seen.Where(row => (string?)row["toolCallId"] == "tool").ToArray();
        CollectionAssert.AreEqual(new[] { "tool_call", "tool_call_update", "tool_call_update" },
            tools.Select(tool => (string?)tool["sessionUpdate"]).ToArray());
        Assert.AreEqual("ok\n", (string?)tools[1]["_meta"]?["terminal_output"]?["data"]);
        Assert.IsNull(tools[1]["status"], "The terminal frame is published before the next tool update");
        Assert.AreEqual("completed", (string?)tools[2]["status"]);
        Assert.IsNull(tools[2]["_meta"]?["terminal_output"]);

        seen.Clear();
        var loaded = await client.SendRequestAsync("session/load", Object("""{"sessionId":"session"}"""), ct);
        Assert.AreEqual("session", (string?)loaded?["sessionId"]);
        CollectionAssert.AreEqual(new[] { "user_message_chunk", "tool_call" }, seen.Select(row => (string?)row["sessionUpdate"]).ToArray());
        Assert.AreEqual("legacy-user", (string?)seen.First()["messageId"]);
        var slice = retention.ReadReplay("session");
        Assert.IsNotNull(slice);
        Assert.HasCount(3, slice.History);
        Assert.AreEqual("native-user", (string?)slice.History[0].Update["messageId"]);
        Assert.IsTrue(retention.Read("session").Gap);
        Assert.IsFalse(retention.Read("session", slice.End).Gap);
        var binding = bindings.Single();
        Assert.AreEqual("legacy-user", binding.ServiceMessageId);
        Assert.AreEqual("native-user", binding.NativeMessageId);
        var foreground = updates.Where(u => (string?)u.Update["state"] == "running").ToArray();
        Assert.IsNotNull(binding.ForegroundInterval);
        Assert.AreEqual(foreground.Last().ForegroundInterval, binding.ForegroundInterval);
        if (!idleBeforeAcknowledgement)
            Assert.AreNotEqual(foreground.First().ForegroundInterval, binding.ForegroundInterval);
        Assert.IsTrue(updates.Any(u => u.History && (string?)u.Update["messageId"] == "native-user"));
        Assert.IsFalse(updates.Any(u => u.History && u.ForegroundInterval.HasValue));
    }

    [TestMethod]
    [DataRow("claude-acp", "one", "cancelled")]
    [DataRow("claude-acp", "two", "end_turn")]
    [DataRow("codex-acp", "one", "cancelled")]
    [DataRow("codex-acp", "two", "end_turn")]
    public async Task LatePromptResponseSelectsItsOwnForeground(string name, string acknowledged, string reason)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var updates = new ConcurrentQueue<NativeSessionUpdate>();
        var bindings = new ConcurrentQueue<NativePromptBinding>();
        var adapter = new ScriptedAdapter(name, async (agent, request, _) =>
        {
            if (request.Method == "initialize")
                return Object("""{"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}}}""");
            if (request.Method == "session/new") return Object("""{"sessionId":"root"}""");
            Assert.AreEqual("session/prompt", request.Method);
            Task Emit(JsonObject update) => agent.Rpc.SendNotificationAsync("session/update",
                new JsonObject { ["sessionId"] = "root", ["update"] = update });
            foreach (var id in new[] { "one", "two" })
            {
                await Emit(Object("""{"sessionUpdate":"state_update","state":"running"}"""));
                await Emit(new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                    ["content"] = Object("""{"type":"text","text":"same"}"""),
                });
                await Emit(new JsonObject
                {
                    ["sessionUpdate"] = "state_update", ["state"] = "idle",
                    ["stopReason"] = id == "one" ? "cancelled" : "end_turn",
                });
            }
            return new JsonObject { ["messageId"] = acknowledged };
        });
        await using var instance = UpstreamV2Adapter.Project(await adapter.StartAsync(ct), name,
            holder: _ => false, observeNative: updates.Enqueue, observeBinding: bindings.Enqueue);
        await using var rpc = new JsonRpcConnection(instance.Input, instance.Output, "compatibility client");
        rpc.NotificationHandler = (_, _) => Task.CompletedTask;
        rpc.Start();
        await rpc.SendRequestAsync("initialize", Object("""{"protocolVersion":1,"clientInfo":{"name":"test","version":"1"}}"""), ct);
        await rpc.SendRequestAsync("session/new", new JsonObject(), ct);
        var reply = await rpc.SendRequestAsync("session/prompt", Object("""
            {"sessionId":"root","prompt":[{"type":"text","text":"same"}],"_meta":{"gorynych/messageId":"public"}}
            """), ct);
        Assert.AreEqual(reason, (string?)reply?["stopReason"]);
        Assert.AreEqual(1, adapter.Methods.Count(m => m == "session/prompt"));
        var binding = bindings.Single();
        Assert.AreEqual("public", binding.ServiceMessageId);
        Assert.AreEqual(acknowledged, binding.NativeMessageId);
        var inputs = updates.Where(u => (string?)u.Update["sessionUpdate"] == "user_message_chunk").ToArray();
        Assert.HasCount(2, inputs);
        Assert.AreNotEqual(inputs[0].ForegroundInterval, inputs[1].ForegroundInterval);
        Assert.IsNotNull(binding.ForegroundInterval);
        Assert.AreEqual(inputs.Single(u => (string?)u.Update["messageId"] == acknowledged).ForegroundInterval, binding.ForegroundInterval);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EarlyEchoBudgetCannotBindAnUntrackedIdToLaterWork(bool largeTerminal)
    {
        var session = new UpstreamV2Session();
        var turn = session.BeginPrompt(servicePromptId: "service");
        var count = largeTerminal ? 1 : 64;
        for (var i = 0; i < count; i++) turn.ObserveInsertion($"input-{i}", true, null);
        session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"idle"}"""), largeTerminal ? 1 << 20 : 128);
        turn.ObserveInsertion("extra", true, null);
        session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"running"}"""));
        session.Accept(turn, "extra", null);
        Assert.IsNull(turn.ConfirmedRunningPrompt);
        Assert.AreEqual("extra", turn.NativeMessageId);
        Assert.IsTrue(turn.Idle.Task.IsFaulted);
        var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => turn.Idle.Task);
        Assert.AreEqual(JsonRpcException.InternalError, failure.Code);
    }

    [TestMethod]
    public async Task ExtraEchoesCannotAuthorizePeerDeliveryOrEraseAKnownOutcome()
    {
        var receipt = new UpstreamV2PeerReceipt("source");
        var session = new UpstreamV2Session();
        var turn = session.BeginPrompt("capture", receipt, "service");
        var first = Guid.NewGuid();
        turn.ObserveInsertion("first", true, first);
        var terminal = Object("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
        session.ObserveBoundary(terminal);
        for (var i = 0; i < 80; i++) turn.ObserveInsertion($"other-{i}", true, null);
        Assert.IsFalse(turn.Idle.Task.IsCompleted);
        Assert.IsNull(turn.NativeMessageId);
        Assert.IsNull(turn.ConfirmedRunningPrompt);
        session.Accept(turn, "first", null);
        Assert.IsFalse(receipt.TryGetAcceptedMessage(out _));
        Assert.IsNull(turn.CapturePromptId);
        Assert.AreEqual(first, turn.Interval);
        Assert.AreSame(terminal, await turn.Idle.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [TestMethod]
    public void EarlyForegroundEndRequiresAnAcknowledgedContinuousPrompt()
    {
        var session = new UpstreamV2Session();
        var exchange = session.BeginPrompt(servicePromptId: "service");
        session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"running"}"""));
        exchange.ObserveInsertion("native", true, null);
        Assert.IsNull(exchange.ConfirmedRunningPrompt);
        session.Accept(exchange, "native", null);
        Assert.AreEqual("service", exchange.ConfirmedRunningPrompt);
        session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"unknown"}"""));
        session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"running"}"""));
        Assert.IsNull(exchange.ConfirmedRunningPrompt);
    }

    [TestMethod]
    public void IntervalObservationSeparatesGapsAndBackgroundFromForeground()
    {
        var session = new UpstreamV2Session();
        Guid? Observe(string state) => session.ObserveInterval(new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = state,
        }, false).Interval;
        var first = Observe("running");
        Assert.IsNotNull(first);
        Assert.AreEqual(first, Observe("requires_action"));
        Assert.AreEqual(first, Observe("running"));
        Assert.IsNull(Observe("unknown"));
        var next = Observe("running");
        Assert.AreNotEqual(first, next);
        Assert.AreEqual(next, Observe("idle"));
        Assert.IsNull(Observe("idle"));
    }

    [TestMethod]
    public async Task DeclaredSubagentPermissionUsesTheOpenedRoot()
    {
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var asked = new ConcurrentQueue<string?>();
        client.RequestHandler = (req, _) =>
        {
            asked.Enqueue((string?)req.Params?["sessionId"]);
            return Task.FromResult<JsonNode?>(Object("""{"outcome":{"outcome":"selected","optionId":"allow"}}"""));
        };
        fake.RequestHandler = (req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => Object("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"fake"},"capabilities":{"session":{}}}"""),
            "session/new" => Object("""{"sessionId":"root"}"""),
            "session/close" => new JsonObject(),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        });

        fake.Start();
        new UpstreamV2Connection(local, upstream, "claude-acp").Start();
        client.Start();
        await client.SendRequestAsync("initialize", Object("""{"protocolVersion":1,"clientInfo":{"name":"test","version":"1"}}"""), ct);
        await client.SendRequestAsync("session/new", new JsonObject(), ct);

        Task Declare(string parent, string child) => fake.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = parent,
            ["update"] = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child },
        });
        Task<JsonNode?> Ask(string id)
        {
            var parameters = Object("""
                {"title":"Allow?","subject":{"type":"tool_call","toolCall":{"toolCallId":"tool"}},
                "options":[{"optionId":"allow","name":"Allow once","kind":"allow_once"}]}
                """);
            parameters["sessionId"] = id;
            return fake.SendRequestAsync("session/request_permission", parameters, ct);
        }

        await Declare("root", "child");
        await Declare("child", "grandchild");
        var selected = await Ask("grandchild");
        Assert.AreEqual("allow", (string?)selected?["outcome"]?["optionId"]);
        Assert.AreEqual("cancelled", (string?)(await Ask("undeclared"))?["outcome"]?["outcome"]);
        await client.SendRequestAsync("session/close", Object("""{"sessionId":"root"}"""), ct);
        Assert.AreEqual("cancelled", (string?)(await Ask("grandchild"))?["outcome"]?["outcome"]);
        CollectionAssert.AreEqual(new[] { "root" }, asked.ToArray());
    }

    [TestMethod]
    [DataRow("begin running user ack idle", "end_turn")]
    [DataRow("begin running ack user idle", "end_turn")]
    [DataRow("begin user running ack idle", "end_turn")]
    [DataRow("begin user ack running idle", "end_turn")]
    [DataRow("begin ack user running idle", "end_turn")]
    [DataRow("begin ack running user idle", "end_turn")]
    [DataRow("begin running ack idle user", "end_turn")]
    [DataRow("begin running user-chunk idle background ack", "end_turn")]
    [DataRow("begin user running idle ack", "end_turn")]
    [DataRow("begin background running user ack idle background", "end_turn")]
    [DataRow("begin running background ack background user running idle", "end_turn")]
    [DataRow("begin ack user background running cancelled", "cancelled")]
    [DataRow("begin running user cancelled ack", "cancelled")]
    [DataRow("begin ack requires_action cancelled", "cancelled")]
    [DataRow("running begin user ack idle", "end_turn")]
    [DataRow("running begin ack user idle", "end_turn")]
    [DataRow("requires_action begin ack user cancelled", "cancelled")]
    [DataRow("replay-start replay-complete running replay-end begin user ack idle", "end_turn")]
    [DataRow("replay-start running replay-complete replay-end begin ack background running idle", "end_turn")]
    [DataRow("running begin old-idle ack running idle", "end_turn")]
    [DataRow("running begin running old-idle ack running idle", "end_turn")]
    [DataRow("begin old-user running old-idle ack running idle", "end_turn")]
    [DataRow("begin user running old-user idle ack", "end_turn")]
    [DataRow("begin user-chunk running idle old-user ack", "end_turn")]
    [DataRow("begin running user cancelled old-user running old-idle ack", "cancelled")]
    [DataRow("begin user running old-user user-chunk idle ack", "end_turn")]
    [DataRow("begin user running idle old-user running user-chunk old-idle ack", "end_turn")]
    [DataRow("begin old-user running old-idle user requires_action ack cancelled", "cancelled")]
    public async Task PromptCompletionFollowsInsertionAndForegroundOrder(string scenario, string expected)
    {
        var session = new UpstreamV2Session();
        UpstreamV2Session.PromptExchange? turn = null;
        var acknowledged = false;
        var reachedTerminal = false;
        foreach (var step in scenario.Split(' '))
        {
            switch (step)
            {
                case "replay-start":
                    _ = session.BeginReplay();
                    break;
                case "replay-complete":
                    session.ObserveBoundary(Object("""{"sessionUpdate":"replay_complete"}"""));
                    break;
                case "replay-end":
                    session.EndReplay();
                    break;
                case "begin":
                    turn = session.BeginPrompt();
                    break;
                case "user":
                case "user-chunk":
                case "old-user":
                    session.Updates(new JsonObject
                    {
                        ["sessionUpdate"] = step == "user-chunk" ? "user_message_chunk" : "user_message",
                        ["messageId"] = step == "old-user" ? "old" : "new",
                    });
                    break;
                case "ack":
                    session.Accept(turn!, "new", "legacy");
                    acknowledged = true;
                    break;
                case "running":
                case "requires_action":
                    session.ObserveBoundary(new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = step });
                    break;
                case "background":
                    session.ObserveBoundary(Object("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
                    break;
                case "old-idle":
                case "idle":
                case "cancelled":
                    session.ObserveBoundary(new JsonObject
                    {
                        ["sessionUpdate"] = "state_update", ["state"] = "idle",
                        ["stopReason"] = step == "old-idle" ? "max_tokens" : step == "cancelled" ? "cancelled" : "end_turn",
                    });
                    if (step != "old-idle") reachedTerminal = true;
                    break;
                default:
                    Assert.Fail("Unrecognized scenario step: " + step);
                    break;
            }
            if (turn is not null && !(reachedTerminal && acknowledged))
                Assert.IsFalse(turn.Idle.Task.IsCompleted, "Completed early after " + step);
        }

        Assert.IsNotNull(turn);
        var result = UpstreamV2Projection.PromptResult(await turn.Idle.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual(expected, (string?)result["stopReason"]);
    }

    [TestMethod]
    public void UpstreamReplayFixtureProjectsTheCurrentEmptyBackground()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "UpstreamV2", "session-load-replay.jsonl");
        var session = new UpstreamV2Session();
        _ = session.BeginReplay();
        var snapshots = new List<JsonNode?>();
        foreach (var frame in File.ReadLines(path).Select(Object))
        {
            if (frame["payload"]?["update"] is not JsonObject row) continue;
            foreach (var projection in session.Updates(row))
                if (projection.Update["_meta"] is JsonObject meta && meta.ContainsKey(GorynychProtocol.MetaBackgroundWork))
                    snapshots.Add(meta[GorynychProtocol.MetaBackgroundWork]);
            session.ObserveBoundary(row);
        }
        Assert.AreEqual(1, snapshots.Count);
        Assert.IsTrue(JsonNode.DeepEquals(new JsonArray(), snapshots[0]));
    }

    [TestMethod]
    public void UpstreamGitPatchStaysVisibleInPermissionAndJournalReplay()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "UpstreamV2", "edit-with-permission.jsonl");
        var frames = File.ReadLines(path).Select(Object).ToArray();
        var native = frames[0]["payload"]!["update"]!.AsObject();
        var permission = frames[1]["payload"]!.AsObject();
        var patch = (string)native["content"]![0]!["patch"]!["text"]!;
        StringAssert.Contains(patch, "-const value = 1;");
        StringAssert.Contains(patch, "+const value = 2;");

        var session = new UpstreamV2Session();
        var tool = session.Updates(native).Single().Update;
        Assert.AreEqual(patch, (string?)tool["content"]?[0]?["content"]?["text"]);
        var journal = new SessionJournal(Path.Combine(TestDirs.New(), "journal.jsonl"), 8);
        journal.Append(tool);
        Assert.AreEqual(patch, (string?)journal.ReadAll().Single()["content"]?[0]?["content"]?["text"]);
        Assert.IsTrue(session.ProjectPermission(permission));
        Assert.AreEqual(patch, (string?)permission["toolCall"]?["content"]?[0]?["content"]?["text"]);
    }

    [TestMethod]
    public async Task TerminalFramesKeepPlainOutputAndSendDeltasOnlyToTerminalClients()
    {
        const string sessionId = "terminal-session";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var adapter = new ScriptedAdapter("claude-acp", (_, req, _) => Task.FromResult<JsonNode?>(
            req.Method == "initialize" ? ScriptedAgent.Init(load: true) : new JsonObject()));
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        service.Store.Update(sessionId, adapter.Name, record => record.Cwd = Path.GetTempPath());
        await using var terminalClient = await TestClient.ConnectAsync(service, agent: adapter.Name, terminalOutput: true);
        await using var plainClient = await TestClient.ConnectAsync(service, agent: adapter.Name);
        var load = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() };
        await terminalClient.Rpc.SendRequestAsync("session/load", load.DeepClone(), limit.Token);
        await plainClient.Rpc.SendRequestAsync("session/load", load.DeepClone(), limit.Token);

        var updates = new UpstreamV2Updates();
        var feed = service.Feed(sessionId);
        async Task PublishAsync(string json)
        {
            var update = updates.Convert(Object(json));
            Assert.IsNotNull(update);
            await feed.PublishAsync(update, except: null, () => { });
        }

        Assert.IsNull(updates.Convert(Object("""{"sessionUpdate":"terminal_update","terminalId":"tool"}""")));
        await PublishAsync("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","title":"Run"}""");
        await PublishAsync("""{"sessionUpdate":"terminal_update","terminalId":"tool","output":{"data":"b25lCg=="}}""");
        await PublishAsync("""{"sessionUpdate":"terminal_output_chunk","terminalId":"tool","data":"dHdvCg=="}""");
        Assert.IsNull(updates.Convert(Object("""{"sessionUpdate":"terminal_update","terminalId":"tool","output":{"data":"b25lCnR3bwo="}}""")));
        await PublishAsync("""{"sessionUpdate":"terminal_update","terminalId":"tool","exitStatus":{"exitCode":0}}""");

        static JsonObject[] ToolFrames(TestClient client) => client.Snapshot().Where(row => (string?)row["toolCallId"] == "tool").ToArray();
        await LinkHarness.Until(() => ToolFrames(plainClient).Length == 4 && ToolFrames(terminalClient).Length == 4,
            "both terminal projections including the exit frame");
        var plain = ToolFrames(plainClient);
        var terminal = ToolFrames(terminalClient);
        Assert.AreEqual("tool", (string?)terminal[0]["_meta"]?["terminal_info"]?["terminal_id"]);
        Assert.AreEqual("one\n", (string?)terminal[1]["_meta"]?["terminal_output"]?["data"]);
        Assert.AreEqual("two\n", (string?)terminal[2]["_meta"]?["terminal_output_delta"]?["data"]);
        Assert.AreEqual(0, (int?)terminal[3]["_meta"]?["terminal_exit"]?["exit_code"]);
        Assert.IsNull(terminal[3]["_meta"]?["terminal_output_delta"]);
        Assert.IsTrue(terminal.Skip(2).All(row => row["_meta"]?["terminal_output"] is null));
        Assert.AreEqual("```\none\n\n```", (string?)plain[1]["content"]?[0]?["content"]?["text"]);
        foreach (var frame in plain.Skip(2))
            Assert.AreEqual("```\none\ntwo\n\n```", (string?)frame["content"]?[0]?["content"]?["text"]);
        Assert.IsTrue(plain.All(row => row["_meta"]?["terminal_output_delta"] is null));
        Assert.IsTrue(plain.Concat(terminal).All(row =>
            row["_meta"] is not JsonObject meta || !meta.ContainsKey(SessionFeed.TerminalProjection)));

        var lastSaved = feed.Journal.ReadAll().Last(row => (string?)row["toolCallId"] == "tool");
        Assert.AreEqual("one\ntwo\n", (string?)lastSaved["_meta"]?["terminal_output"]?["data"]);
        Assert.IsTrue(lastSaved["_meta"]!.AsObject().ContainsKey(SessionFeed.TerminalProjection));
    }

    [TestMethod]
    public async Task PlainClientKeepsTerminalOutputOnTheFinalToolUpdateInUpstreamReplay()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "UpstreamV2", "session-load-replay.jsonl");
        var frames = File.ReadLines(path).Select(Object).ToArray();
        var (clientRpc, localRpc) = Link();
        var (upstreamRpc, fakeRpc) = Link();
        await using var client = clientRpc;
        await using var local = localRpc;
        await using var upstream = upstreamRpc;
        await using var fake = fakeRpc;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var seen = new ConcurrentQueue<JsonObject>();

        client.NotificationHandler = (_, args) =>
        {
            if (args?["update"] is JsonObject update)
            {
                SessionFeed.ProjectTerminalOutput(update, takesTerminalOutput: false);
                seen.Enqueue(update);
            }
            return Task.CompletedTask;
        };
        fake.RequestHandler = async (request, _) =>
        {
            if (request.Method == "session/resume")
            {
                Assert.AreEqual("start", (string?)request.Params?["replayFrom"]?["type"]);
                foreach (var frame in frames.Where(frame => (string?)frame["kind"] == "notification"))
                    await fake.SendNotificationAsync((string)frame["method"]!, frame["payload"]!.DeepClone());
            }
            return frames.Single(frame => (string?)frame["kind"] == "response" &&
                                          (string?)frame["method"] == request.Method)["payload"]!.DeepClone();
        };

        fake.Start();
        new UpstreamV2Connection(local, upstream, "claude-acp").Start();
        client.Start();
        await client.SendRequestAsync("initialize", Object("""{"protocolVersion":1,"clientInfo":{"name":"test","version":"1"}}"""), ct);
        await client.SendRequestAsync("session/load", Object("""{"sessionId":"<session>","cwd":"<cwd>","mcpServers":[]}"""), ct);
        var lastCall = seen.Last(row => (string?)row["toolCallId"] == "toolu_r_bash");
        Assert.AreEqual("completed", (string?)lastCall["status"]);
        Assert.AreEqual("```\napp.ts\n```", (string?)lastCall["content"]?[0]?["content"]?["text"]);
    }

    [TestMethod]
    public async Task FlagOffUnsupportedClaudeSteeringDoesNotOpenSession()
    {
        var adapter = new ScriptedAdapter("claude-acp", (_, req, _) => Task.FromResult<JsonNode?>(
            req.Method == "initialize" ? ScriptedAgent.Init(load: true) : new JsonObject()));
        await using var service = TestDirs.Conductor(TestDirs.New(), adapter);
        service.Store.Update("closed", adapter.Name, record => record.Cwd = Path.GetTempPath());
        var result = await service.InsertMessageAsync(new Conductor.InsertRequest(
            "closed", [new TextContent { Text = "steer" }], "message", new Conductor.MailboxInsertOrigin("mail"),
            Conductor.InsertIdleBehavior.PromptRequired), CancellationToken.None);

        Assert.AreEqual(Conductor.InsertOutcome.Refused, result.Outcome);
        Assert.AreEqual("notSupported", result.Reason);
        Assert.IsNull(adapter.Current, "The flag-off path must not start or load an unsupported adapter");
    }

}
