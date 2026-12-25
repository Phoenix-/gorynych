using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Observation = Gorynych.Service.UpstreamV2Connection.SteeringObservation;

namespace Gorynych.Tests;

[TestClass]
public sealed class SteeringProcessingTests
{
    // One finite trace per upstream connection. Do not retain native mappings
    // across a reconnect or perform SQLite I/O on the JSON-RPC reader.
    sealed class Capture(InputChat chat, SqliteInputQueue queue)
    {
        readonly ConcurrentQueue<Observation> events = new();
        public void Observe(Observation observation) => events.Enqueue(observation);

        public void Commit()
        {
            var trace = events.Where(e => e.Session == chat.Session).ToArray();
            var items = queue.Read(chat);
            foreach (var group in trace.GroupBy(e => e.NativeId))
            {
                var ids = group.Select(e => e.ServiceId).OfType<string>().Distinct().ToArray();
                if (ids.Length != 1 || trace.Where(e => e.ServiceId == ids[0]).Any(e => e.NativeId != group.Key)) continue;
                var row = items.SingleOrDefault(r => r.Kind == InputKind.Steering && r.Claim?.ServiceMessageId == ids[0]);
                if (row?.Claim is not { } claim) continue;
                var native = group.Key.ToString("D");
                if (!queue.Handed(chat, claim.Attempt, native)) continue;
                var results = group.Select(e => e.ResultId).OfType<Guid>().Distinct().ToArray();
                if (results.Length == 1)
                    queue.ProviderConsumed(chat, claim.Attempt, claim.ServiceMessageId, $"{results[0]:D}/{native}", native);
            }
        }
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, true)]
    public async Task OnlyNegotiatedAndBoundEvidenceSettles(bool negotiate, bool confirm, bool lost)
    {
        var link = new DuplexLink();
        await using var producer = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "producer");
        await using var upstream = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "upstream");
        var native = Guid.NewGuid().ToString();
        var result = Guid.NewGuid().ToString();
        int calls = 0;
        producer.RequestHandler = async (req, token) =>
        {
            switch (req.Method)
            {
                case "initialize":
                    Assert.IsTrue((bool?)req.Params?["capabilities"]?["_meta"]?["gorynych/steeringProcessed"] == true);
                    var init = JsonNode.Parse("""
                        {"protocolVersion":2,"info":{"name":"fake","version":"2"},"capabilities":{"session":{}},
                         "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}
                        """)!;
                    init["_meta"]!["gorynych/steeringProcessed"] = negotiate;
                    return init;
                case "session/new": return new JsonObject { ["sessionId"] = "test" };
                case GorynychProtocol.MethodSteering:
                    var id = ++calls == 1 ? native : Guid.NewGuid().ToString();
                    async Task Send(string sid, string msg) => await producer.SendNotificationAsync("_gorynych/steeringProcessed",
                        new JsonObject { ["sessionId"] = sid, ["messageId"] = msg, ["resultId"] = result });
                    await Send("other", id);
                    await Send("test", "invalid");
                    if (calls == 1 && confirm) await Send("test", native);
                    if (calls == 1 && lost)
                        throw new JsonRpcException(JsonRpcException.InternalError, "Adapter lost the reply");
                    if (calls == 2 && confirm) await Send("test", native);
                    return new JsonObject { ["outcome"] = "injected", ["_meta"] = new JsonObject { ["gorynych/steeringMessageId"] = id } };
                default: throw new InvalidOperationException(req.Method);
            }
        };
        producer.Start();
        await Run(upstream, false, negotiate, confirm, lost);
        Assert.AreEqual(2, calls);
    }

    [TestMethod, TestCategory("Live")]
    [DataRow(false)]
    [DataRow(true)]
    [DoNotParallelize]
    public async Task LiveHaiku(bool cancel)
    {
        var entry = Environment.GetEnvironmentVariable("GORYNYCH_CLAUDE_PROCESSING_ENTRY");
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || string.IsNullOrEmpty(entry))
            Assert.Inconclusive("Set GORYNYCH_LIVE=1 and GORYNYCH_CLAUDE_PROCESSING_ENTRY to the prototype dist/index.js");
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = TestDirs.New(), ArgumentList = { Path.GetFullPath(entry) }
        };
        start.Environment["CLAUDE_AGENT_ACP_PROTOCOL"] = "v2";
        using var process = Process.Start(start)!;
        try
        {
            await using var upstream = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, "claude-acp");
            await Run(upstream, true, true, !cancel, false);
        }
        finally
        {
            // JsonRpcConnection already owns and closes both redirected streams.
            if (!process.WaitForExit(5000)) process.Kill(entireProcessTree: true);
        }
    }

    static async Task Run(JsonRpcConnection upstream, bool live, bool negotiate, bool confirm, bool lost)
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var queue = new SqliteInputQueue(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(live ? 110 : 15));
        var ct = timeout.Token;
        var link = new DuplexLink();
        await using var local = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "local");
        await using var client = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "client");
        var tool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaked = false;
        client.NotificationHandler = (method, args) =>
        {
            if (method == "_gorynych/steeringProcessed") leaked = true;
            if ((string?)args?["update"]?["sessionUpdate"] == "tool_call") tool.TrySetResult();
            return Task.CompletedTask;
        };
        client.RequestHandler = (req, _) =>
        {
            var allow = req.Method == "session/request_permission" &&
                (string?)req.Params?["toolCall"]?["rawInput"]?["command"] == "sleep 5";
            var id = (req.Params?["options"] as JsonArray)?.FirstOrDefault(o =>
                (string?)o?["kind"] == (allow ? "allow_once" : "reject_once"))?["optionId"];
            return Task.FromResult<JsonNode?>(new JsonObject { ["outcome"] = id == null ?
                new JsonObject { ["outcome"] = "cancelled" } :
                new JsonObject { ["outcome"] = "selected", ["optionId"] = id.DeepClone() } });
        };
        Capture? capture = null;
        new UpstreamV2Connection(local, upstream, "claude-acp") { ObserveSteering = e => capture?.Observe(e) }.Start();
        client.Start();
        var init = await client.RequestAsync<InitializeRequest, InitializeResponse>("initialize",
            new InitializeRequest { ProtocolVersion = 1, ClientInfo = new Implementation { Name = "test", Version = "1" } }, ct);
        Assert.IsNull(init.Meta?["gorynych/steeringProcessed"]);
        var opened = await client.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = TestDirs.New(), ["mcpServers"] = new JsonArray(),
            ["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""")
        }, ct);
        var session = (string)opened!["sessionId"]!;
        var chat = new InputChat(session, session, "test");
        capture = new Capture(chat, queue);
        Task<JsonNode?> Send(string method, string id, string text) => client.SendRequestAsync(method, new JsonObject
        {
            ["sessionId"] = session,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaMessageId] = id, ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" } }
        }, ct);
        Task<JsonNode?>? prompt = null;
        if (live)
        {
            prompt = Send("session/prompt", "original", "Use Bash once with the exact command sleep 5 and then say done. No other tools.");
            await Task.WhenAny(tool.Task, prompt).WaitAsync(ct);
            if (!tool.Task.IsCompleted) { await prompt; Assert.Fail("No tool call"); }
        }
        foreach (var pending in new[] { "s1", "s2" })
        {
            var item = queue.Set(chat, pending, "fixture", InputKind.Steering, "Say done.")!;
            var claim = queue.TryClaim(chat, item.Revision, item.Kind)!.Claim!;
            var steering = Send(GorynychProtocol.MethodSteering, claim.ServiceMessageId, item.Envelope);
            if (lost && pending == "s1")
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steering);
                continue;
            }
            var reply = await steering;
            Assert.AreEqual("injected", (string?)reply?["outcome"]);
            Assert.IsNull(reply?["_meta"]?["gorynych/steeringMessageId"]);
            Assert.IsTrue(queue.Handed(chat, claim.Attempt));
        }
        if (prompt != null)
        {
            if (!confirm) await client.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = session });
            var stop = await prompt.WaitAsync(ct);
            Assert.AreEqual(confirm ? "end_turn" : "cancelled", (string?)stop?["stopReason"]);
        }
        capture.Commit();
        capture.Commit();
        if (live) Console.WriteLine("Receipt trace: " + string.Join(", ", queue.Read(chat, true).Select(r =>
            $"{r.Id} {r.State} bound={r.NativeId != null} proof={r.Proof?.Kind}")));
        var rows = new SqliteInputQueue(path).Read(chat, receipts: true);
        Assert.AreEqual(2, rows.Length);
        Assert.AreEqual(lost ? InputState.Claimed : negotiate && confirm ? InputState.Consumed : InputState.Handed, rows[0].State);
        Assert.AreEqual(live && confirm ? InputState.Consumed : InputState.Handed, rows[1].State);
        Assert.IsFalse(leaked);
        if (live)
        {
            Assert.IsNotNull(rows[0].NativeId);
            Assert.IsNotNull(rows[1].NativeId);
            Assert.AreNotEqual(rows[0].NativeId, rows[1].NativeId);
            if (confirm) Assert.AreNotEqual(rows[0].Proof, rows[1].Proof);
        }
    }
}
