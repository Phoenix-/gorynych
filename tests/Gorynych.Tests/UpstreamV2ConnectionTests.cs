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
    [DataRow(false)]
    [DataRow(true)]
    public async Task MapsNativePromptPermissionCancelAndReplay(bool idleBeforeAcknowledgement)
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
                    return Object("""{"protocolVersion":2,"info":{"name":"fake-claude","version":"fake"},"capabilities":{"session":{"prompt":{"image":{}}}}}""");
                case "session/new":
                    Assert.AreEqual("stdio", (string?)req.Params?["mcpServers"]?[0]?["type"]);
                    return Object("""{"sessionId":"session","configOptions":[{"type":"select","configId":"mode","category":"mode","name":"Mode","currentValue":"default","options":[{"value":"default","name":"Manual"}]}]}""");
                case "session/set_config_option":
                    Assert.AreEqual("id", (string?)req.Params?["type"]);
                    Assert.AreEqual("model", (string?)req.Params?["configId"]);
                    return Object("""{"configOptions":[{"type":"select","configId":"model","category":"model","name":"Model","currentValue":"example","options":[{"value":"example","name":"Example"}]}]}""");
                case "session/prompt":
                    Interlocked.Increment(ref nativePromptCount);
                    await Update("""{"sessionUpdate":"user_message","messageId":"native-user","content":[{"type":"text","text":"work"}]}""");
                    await Update("""{"sessionUpdate":"state_update","state":"running"}""");
                    await Update("""{"sessionUpdate":"terminal_update","terminalId":"tool"}""");
                    await Update("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"pending","title":"Run tool","_meta":{"claudeCode":{"toolName":"example"}}}""");
                    var allowed = await fake.SendRequestAsync("session/request_permission",
                        Object("""{"sessionId":"session","title":"Allow?","subject":{"type":"tool_call","toolCall":{"toolCallId":"tool"}},"options":[{"optionId":"allow","name":"Allow once","kind":"allow_once"}]}"""), token);
                    Assert.AreEqual("allow", (string?)allowed?["outcome"]?["optionId"]);
                    if (idleBeforeAcknowledgement)
                    {
                        await cancelled.Task.WaitAsync(token);
                        await EndAsync();
                        await Update("""{"sessionUpdate":"state_update","state":"idle","background":null}""");
                    }
                    else
                    {
                        req.AfterResult(async () =>
                        {
                            acknowledged.TrySetResult();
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
        async Task EndAsync()
        {
            await Update("""{"sessionUpdate":"terminal_update","terminalId":"tool","output":{"data":"b2sK"},"exitStatus":{"exitCode":0}}""");
            await Update("""{"sessionUpdate":"tool_call_update","toolCallId":"tool","status":"completed"}""");
            await Update("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
        }

        fake.Start();
        new UpstreamV2Connection(local, upstream).Start();
        client.Start();
        var init = await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } }, ct);
        Assert.AreEqual(1, (int)init.ProtocolVersion);
        Assert.IsTrue(init.AgentCapabilities?.LoadSession == true);
        Assert.IsFalse(AcpSteering.Supports(init));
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
        var steer = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.SendRequestAsync(
            GorynychProtocol.MethodSteering, Object("""{"sessionId":"session"}"""), ct));
        Assert.AreEqual("notSupported", (string?)steer.ErrorData?[GorynychProtocol.MetaSteerRefused]);
        Assert.AreEqual(1, nativePromptCount);
        await client.SendNotificationAsync("session/cancel", Object("""{"sessionId":"session"}"""));
        Assert.AreEqual("cancelled", (string?)(await prompt)?["stopReason"]);
        Assert.IsFalse(seen.Any(row => (string?)row["sessionUpdate"] is "state_update" or "user_message_chunk"));
        var tools = seen.Where(row => (string?)row["toolCallId"] == "tool").ToArray();
        CollectionAssert.AreEqual(new[] { "tool_call", "tool_call_update" }, tools.Select(tool => (string?)tool["sessionUpdate"]).ToArray());
        Assert.AreEqual("ok\n", (string?)tools[1]["_meta"]?["terminal_output"]?["data"]);

        seen.Clear();
        var loaded = await client.SendRequestAsync("session/load", Object("""{"sessionId":"session"}"""), ct);
        Assert.AreEqual("session", (string?)loaded?["sessionId"]);
        CollectionAssert.AreEqual(new[] { "user_message_chunk", "tool_call" }, seen.Select(row => (string?)row["sessionUpdate"]).ToArray());
        Assert.AreEqual("legacy-user", (string?)seen.First()["messageId"]);
    }
}
