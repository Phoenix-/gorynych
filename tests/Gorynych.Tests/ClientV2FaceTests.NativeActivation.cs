using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("resume", "detach")]
    [DataRow("resume", "early")]
    [DataRow("new", "early")]
    [DataRow("key", "early")]
    [DataRow("resume", "scheduled")]
    [DataRow("new", "scheduled")]
    [DataRow("key", "scheduled")]
    [DataRow("resume", "prompt")]
    [DataRow("new", "prompt")]
    [DataRow("key", "prompt")]
    [DataRow("resume", "close")]
    [DataRow("new", "close")]
    [DataRow("resume", "withdraw")]
    [DataRow("key", "withdraw")]
    [DataRow("resume", "cancel")]
    [DataRow("new", "cancel")]
    [DataRow("key", "cancel")]
    public async Task NativeActivationDistinguishesTheFirstRequestAfterTheAnswer(string opening, string next)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        bool existing = opening == "resume";
        await using var lab = new NativeSessionLab(existing: existing ? "codex-acp" : null, process: true,
            keys: opening == "key", catalog: next == "detach");
        lab.Answer = async (_, _) =>
        {
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "received" };
        };
        var transport = new DuplexLink();
        var (input, output) = transport.AgentEnd;
        var (from, to) = transport.ClientEnd;
        await using var server = new JsonRpcConnection(input, output, "service");
        await using var client = new JsonRpcConnection(from, to, "client");
        var connection = new ClientConnection(lab.Service, server);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = server.RequestHandler!;
        bool early = next is "early" or "scheduled";
        server.RequestHandler = async (request, token) =>
        {
            bool open = request.Method is "session/resume" or "session/new";
            // Stall the first callback after a successful response, before
            // the reader can be activated. The early control stalls before
            // the RPC writer gets the result instead.
            if (open && !early) request.AfterResult(Pause);
            if (request.Method == "session/prompt" && next == "scheduled")
            {
                entered.TrySetResult(token);
                await activated.Task.WaitAsync(token);
            }
            var pending = handle(request, token);
            if (request.Method is "session/prompt" or "session/close") entered.TrySetResult(token);
            var result = await pending;
            if (open)
            {
                request.AfterResult(() => { activated.TrySetResult(); return Task.CompletedTask; });
                if (early) await Pause();
            }
            return result;
        };
        Task Pause()
        {
            paused.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notify = server.NotificationHandler!;
        server.NotificationHandler = (method, args) =>
        {
            var pending = notify(method, args);
            if (method == "session/cancel") cancelling.TrySetResult();
            return pending;
        };
        server.Start();
        client.Start();
        try
        {
            await client.SendRequestAsync("initialize", FollowRow("""
                {"protocolVersion":2,"info":{"name":"client","version":"1"},"_meta":{"gorynych/agent":"codex-acp"}}
                """), ct);
            var open = existing
                ? client.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct)
                : client.SendRequestAsync("session/new", new JsonObject { ["cwd"] = lab.Dir, ["mcpServers"] = new JsonArray() }, ct);
            await paused.Task.WaitAsync(ct);
            if (!early) await open.WaitAsync(ct);
            Assert.IsEmpty(lab.Feed.Clients());
            if (next == "detach")
            {
                // A bridge can disappear immediately after reading the
                // reply delimiter, before the service activates the reader.
                var link = lab.Host.RouteOf(Session)!;
                lab.Feed.Detach(connection, notify: false);
                Assert.IsNull(lab.Feed.ActiveNativeReader(connection));
                Assert.IsNull(lab.Feed.CurrentAutomatic());
                Assert.IsNotNull(lab.Feed.NativeStopPosition(link));
                Assert.IsEmpty(lab.Calls);
                return;
            }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var request = next == "close"
                ? client.SendRequestAsync("session/close", new JsonObject { ["sessionId"] = Session }, ct)
                : client.ForwardRequestAsync("session/prompt",
                    opening == "key" ? Keyed(Session, "key", "sample") : Prompt("sample"), () => true, cancel.Token);
            var incoming = await entered.Task.WaitAsync(ct);
            Assert.IsEmpty(lab.Calls);
            if (early)
            {
                if (next == "scheduled") release.TrySetResult();
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => request.WaitAsync(ct));
                Assert.AreEqual(-32002, error.Code);
            }
            if (next == "cancel")
            {
                await client.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await cancelling.Task.WaitAsync(ct);
                release.TrySetResult();
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => request.WaitAsync(ct));
                Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
            }
            if (next == "withdraw")
            {
                cancel.Cancel();
                await LinkHarness.Until(() => incoming.IsCancellationRequested || request.IsCompleted,
                    "withdrawal reached the service").WaitAsync(ct);
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => request.WaitAsync(ct));
                Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
            }
            release.TrySetResult();
            await open.WaitAsync(ct);
            await activated.Task.WaitAsync(ct);
            if (next == "prompt")
            {
                Assert.AreEqual("received", (string?)(await request.WaitAsync(ct))?["messageId"]);
                Assert.HasCount(1, lab.Calls);
            }
            else
            {
                if (next == "close") await request.WaitAsync(ct);
                Assert.IsEmpty(lab.Calls);
            }
            Assert.AreEqual(next != "close", connection.Held.Contains(Session));
            if (next != "close") await lab.Active(1, ct);
            lab.NoJournal();
        }
        finally
        {
            release.TrySetResult();
            lab.Feed.Detach(connection, notify: false);
        }
    }
}
