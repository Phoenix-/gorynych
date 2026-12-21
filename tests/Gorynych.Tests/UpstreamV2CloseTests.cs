using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>Closing a projected v2 agent whose host no longer reads it.</summary>
[TestClass]
public sealed class UpstreamV2CloseTests
{
    const string Name = "codex-acp";

    // A stopped host stops reading the projection (AdapterHost.RunAsync cancels its agent loop) and
    // then disposes the agent. The agent may still stream a running turn's updates meanwhile.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DisposeEndsWhileNobodyReadsTheProjection(bool steering)
    {
        const string session = "codex-unread";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var native = new ScriptedAdapter(Name, (_, req, _) => Task.FromResult<JsonNode?>(req.Method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = 2,
                ["info"] = new JsonObject { ["name"] = Name, ["version"] = "2.16.1" },
                ["capabilities"] = new JsonObject { ["session"] = new JsonObject() },
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaSteering] = new JsonObject { ["supported"] = steering } },
            },
            "session/new" => new JsonObject { ["sessionId"] = session },
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method),
        }));
        var projected = UpstreamV2Adapter.Project(await native.StartAsync(ct), Name);
        using var reader = new StreamReader(projected.Input, new UTF8Encoding(false), false, 1 << 16, leaveOpen: true);

        await Ask(1, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientInfo":{"name":"close-test","version":"1"}}}""");
        await Ask(2, new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "session/new",
            ["params"] = new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() },
        }.ToJsonString());

        // From here on nobody reads the projection, as in a host after host_stop.
        var agent = native.Current!;
        var text = new string('x', 1024);
        var flood = Task.Run(async () =>
        {
            for (var i = 0; i < 256; i++)
                await agent.Rpc.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
                {
                    ["sessionId"] = session,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m" + i,
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                    },
                });
        }, CancellationToken.None);
        // Let the projection fill its unread output.
        await Task.WhenAny(flood, Task.Delay(1000, ct));

        var dispose = projected.DisposeAsync().AsTask();
        var done = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10), ct));
        Assert.AreSame(dispose, done, "the projection did not close while its output was unread");
        await dispose;
        // Closing cuts off the agent's remaining updates.
        try { await flood.WaitAsync(ct); }
        catch (IOException) { }

        async Task Ask(int id, string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await projected.Output.WriteAsync(bytes, ct);
            await projected.Output.FlushAsync(ct);
            while (await reader.ReadLineAsync(ct) is { } got)
                if (JsonNode.Parse(got) is JsonObject m && m["id"] is JsonValue v && v.TryGetValue<int>(out var n) && n == id && m["method"] is null)
                    return;
            Assert.Fail("the projection closed during the handshake");
        }
    }
}
