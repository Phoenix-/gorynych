using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

[TestClass]
public sealed class JsonRpcTests
{
    static (JsonRpcConnection Client, JsonRpcConnection Agent) Link()
    {
        var link = new DuplexLink();
        var (ci, co) = link.ClientEnd;
        var (ai, ao) = link.AgentEnd;
        return (new JsonRpcConnection(ci, co, "client"), new JsonRpcConnection(ai, ao, "agent"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OrderAtTheResultDelimiterDoesNotProveDelivery(bool fail)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var link = new DuplexLink();
        // Keep each write pending until this test consumes the corresponding
        // bytes. Read the body, then the line terminator, as separate writes.
        var wire = new System.IO.Pipelines.Pipe(new System.IO.Pipelines.PipeOptions(
            pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var send = link.ClientEnd.Output;
        await using var server = new JsonRpcConnection(link.AgentEnd.Input, wire.Writer.AsStream(), "observer");
        var observed = new TaskCompletionSource<JsonRpcRequest.ResultOrder>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var after = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RequestHandler = (req, token) =>
        {
            observed.TrySetResult(req.ObserveResultOrder());
            req.ResponseCompleted = (error, _) => completed.TrySetResult(error);
            req.AfterResult(() => { applied.TrySetResult(); return Task.CompletedTask; });
            return Task.FromResult<JsonNode?>(new JsonObject());
        };
        server.NotificationHandler = (method, _) =>
        {
            (method == "before" ? before : after).TrySetResult(server.NotificationSequence);
            return Task.CompletedTask;
        };
        server.Start();
        await send.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"open\"}\n"u8.ToArray(), ct);
        var order = await observed.Task.WaitAsync(ct);
        var body = await wire.Reader.ReadAsync(ct);
        Assert.IsTrue(body.Buffer.Length > 1);
        await send.WriteAsync("{\"jsonrpc\":\"2.0\",\"method\":\"before\"}\n"u8.ToArray(), ct);
        var first = await before.Task.WaitAsync(ct);
        Assert.IsFalse(order.MayPrecede(first));
        wire.Reader.AdvanceTo(body.Buffer.End);

        var delimiter = await wire.Reader.ReadAsync(ct);
        Assert.AreEqual(1L, delimiter.Buffer.Length);
        Assert.AreEqual((byte)'\n', delimiter.Buffer.FirstSpan[0]);
        await send.WriteAsync("{\"jsonrpc\":\"2.0\",\"method\":\"after\"}\n"u8.ToArray(), ct);
        Assert.IsTrue(order.MayPrecede(await after.Task.WaitAsync(ct)));
        Assert.IsFalse(order.MayPrecede(first));
        Assert.IsFalse(completed.Task.IsCompleted);
        Assert.IsFalse(applied.Task.IsCompleted);
        if (fail)
        {
            await wire.Reader.CompleteAsync(new IOException("response lost"));
            Assert.IsInstanceOfType<IOException>(await completed.Task.WaitAsync(ct));
            Assert.IsFalse(applied.Task.IsCompleted);
        }
        else
        {
            wire.Reader.AdvanceTo(delimiter.Buffer.End);
            Assert.IsNull(await completed.Task.WaitAsync(ct));
            await applied.Task.WaitAsync(ct);
            await wire.Reader.CompleteAsync();
        }
    }

    [TestMethod]
    public async Task CancelForwardQueuedBehindAnotherWrite()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        var output = new StuckStream();
        await using var rpc = new JsonRpcConnection(new DuplexLink().ClientEnd.Input, output, "client");
        rpc.Start();
        var stuck = rpc.SendNotificationAsync("stuck", null);
        await output.Writing.Task.WaitAsync(limit.Token);
        bool admitted = false;
        try
        {
            var queued = rpc.ForwardRequestAsync("prompt", null, () => admitted = true, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.IsFalse(admitted);
            Assert.IsFalse(rpc.IsClosed);
            Assert.IsFalse(stuck.IsCompleted);
        }
        finally
        {
            await rpc.DisposeAsync();
            await Assert.ThrowsExactlyAsync<IOException>(() => stuck.WaitAsync(limit.Token));
        }
    }

    [TestMethod]
    public async Task ForwardWithoutAdmissionSendsNothing()
    {
        var (client, agent) = Link();
        await using (client) await using (agent)
        {
            var sent = 0;
            client.Trace = (direction, _) => { if (direction == ">") Interlocked.Increment(ref sent); };
            client.Start();
            agent.Start();
            using var cancel = new CancellationTokenSource();
            var refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                client.ForwardRequestAsync("prompt", null, () => false, cancel.Token));
            Assert.AreEqual(JsonRpcException.InvalidRequest, refusal.Code);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                client.ForwardRequestAsync("prompt", null, () => true, cancel.Token));
            Assert.AreEqual(0, sent);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ForwardRelaysWithdrawalButOnlyThePeerDecidesWhetherItWon(bool inserted)
    {
        var (client, agent) = Link();
        await using (client) await using (agent)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancel = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            agent.RequestHandler = async (request, ct) =>
            {
                if (request.Method == "other") return JsonValue.Create("ok");
                using var registered = ct.Register(() => cancelled.TrySetResult());
                started.SetResult();
                await finish.Task.WaitAsync(limit.Token);
                if (!inserted) ct.ThrowIfCancellationRequested();
                return new JsonObject { ["messageId"] = "accepted" };
            };
            client.Start();
            agent.Start();
            var result = client.ForwardRequestAsync("prompt", null, () => true, cancel.Token);
            await started.Task.WaitAsync(limit.Token);
            cancel.Cancel();
            await cancelled.Task.WaitAsync(limit.Token);
            Assert.IsFalse(result.IsCompleted);
            Assert.AreEqual("ok", (string?)await client.ForwardRequestAsync("other", null, () => true, limit.Token));
            finish.SetResult();
            if (inserted)
                Assert.AreEqual("accepted", (string?)(await result.WaitAsync(limit.Token))?["messageId"]);
            else
                Assert.AreEqual(JsonRpcException.RequestCancelled,
                    (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => result.WaitAsync(limit.Token))).Code);
        }
    }

    [TestMethod]
    public async Task Request_ReturnsResult_AndNotificationsArriveFirst()
    {
        var (client, agent) = Link();
        var seen = new List<string>();
        agent.RequestHandler = async (req, ct) =>
        {
            Assert.AreEqual("session/prompt", req.Method);
            var sid = req.ParamsAs<PromptRequest>().SessionId;
            for (var i = 0; i < 3; i++)
                await agent.SendUpdateAsync(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = $"part{i}" } });
            return AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn });
        };
        client.NotificationHandler = (method, p) =>
        {
            var n = AcpJson.FromNode<SessionNotification>(p)!;
            seen.Add(((TextContent)((SessionUpdateAgentMessageChunk)n.Update).Content).Text);
            return Task.CompletedTask;
        };
        client.Start();
        agent.Start();
        var result = await client.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt,
            new PromptRequest { SessionId = "s1", Prompt = [new TextContent { Text = "hello" }] });
        Assert.AreEqual(StopReason.EndTurn, result.StopReason);
        CollectionAssert.AreEqual(new[] { "part0", "part1", "part2" }, seen);
        await client.DisposeAsync();
        await agent.DisposeAsync();
    }

    [TestMethod]
    public async Task ReceiptObserverPrecedesFollowingNotificationsAndDoesNotChangeResultOrErrors()
    {
        var (client, agent) = Link();
        await using (client) await using (agent)
        {
            var events = new List<string>();
            agent.RequestHandler = (request, _) =>
            {
                if (request.Method == "failure") throw new JsonRpcException(JsonRpcException.InternalError, "native error");
                request.AfterResult(() => agent.SendNotificationAsync("later", null));
                return Task.FromResult<JsonNode?>(new JsonObject { ["value"] = 42 });
            };
            client.NotificationHandler = (_, _) => { lock (events) events.Add("notification"); return Task.CompletedTask; };
            client.Start(); agent.Start();
            var pending = await client.StartRequestObservedAsync("success", null, () => { lock (events) events.Add("receipt"); throw new InvalidOperationException("observer failure"); });
            Assert.AreEqual(42, (int?)(await pending.WaitAsync(TimeSpan.FromSeconds(10)))!["value"]);
            var failed = await client.StartRequestObservedAsync("failure", null, () => { lock (events) events.Add("wrong"); });
            await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await failed.WaitAsync(TimeSpan.FromSeconds(10)));
            await LinkHarness.Until(() => { lock (events) return events.Count >= 2; }, "response and following notification").WaitAsync(TimeSpan.FromSeconds(10));
            lock (events) CollectionAssert.AreEqual(new[] { "receipt", "notification" }, events);
        }
    }

    [TestMethod]
    public async Task WhatARequestDoesAfterItsResult_ReachesThePeerAfterTheResult_AndNothingAfterAnError()
    {
        var (client, agent) = Link();
        var logs = new List<string>();
        agent.Log = s => { lock (logs) logs.Add(s); };
        agent.RequestHandler = (req, ct) =>
        {
            req.AfterResult(() => agent.SendNotificationAsync("note", new JsonObject { ["after"] = req.Method }));
            req.AfterResult(() => throw new InvalidOperationException("broken"));
            req.AfterResult(() => agent.SendNotificationAsync("note", new JsonObject { ["after"] = req.Method + " again" }));
            return req.Method == "fails"
                ? throw new JsonRpcException(JsonRpcException.InternalError, "no")
                : Task.FromResult<JsonNode?>(new JsonObject { ["done"] = req.Method });
        };
        var received = new List<string>();
        client.Trace = (way, line) =>
        {
            if (way != "<") return;
            var m = JsonNode.Parse(line)!;
            lock (received) received.Add(m["method"] is null ? $"{(m["result"] is null ? "error" : "result")} {m["id"]}" : $"note {m["params"]!["after"]}");
        };
        client.Start();
        agent.Start();

        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.SendRequestAsync("fails", null).WaitAsync(TimeSpan.FromSeconds(10)));
        await client.SendRequestAsync("works", null).WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 200; i++)
        {
            lock (received) if (received.Count >= 4) break;
            await Task.Delay(10);
        }
        await Task.Delay(50);

        lock (received) CollectionAssert.AreEqual(new[] { "error 1", "result 2", "note works", "note works again" }, received);
        lock (logs) Assert.IsTrue(logs.Any(l => l.Contains("after the result of works", StringComparison.Ordinal)), "a failing action is logged, and the next one still runs");
        await client.DisposeAsync();
        await agent.DisposeAsync();
    }

    [TestMethod]
    public async Task Errors_AndMissingMethods_ComeBackAsJsonRpcErrors()
    {
        var (client, agent) = Link();
        agent.RequestHandler = (req, ct) => req.Method == "boom"
            ? throw new JsonRpcException(JsonRpcException.ResourceNotFound, "no such session")
            : throw new JsonRpcException(JsonRpcException.MethodNotFound, "nope");
        client.Start();
        agent.Start();
        var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.SendRequestAsync("boom", null));
        Assert.AreEqual(JsonRpcException.ResourceNotFound, e.Code);
        var m = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.SendRequestAsync("other", new JsonObject()));
        Assert.AreEqual(JsonRpcException.MethodNotFound, m.Code);
        await client.DisposeAsync();
        await agent.DisposeAsync();
    }

    [TestMethod]
    public async Task Cancellation_SendsCancelRequest_AndCancelsTheHandler()
    {
        var (client, agent) = Link();
        var handlerCancelled = new TaskCompletionSource();
        agent.RequestHandler = async (req, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { handlerCancelled.TrySetResult(); throw; }
            return null;
        };
        client.Start();
        agent.Start();
        using var cts = new CancellationTokenSource();
        var call = client.SendRequestAsync("slow", null, cts.Token);
        await Task.Delay(100);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => call);
        await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.DisposeAsync();
        await agent.DisposeAsync();
    }

    [TestMethod]
    public async Task PendingRequests_FailWhenThePeerGoesAway()
    {
        var (client, agent) = Link();
        agent.RequestHandler = async (req, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        client.Start();
        agent.Start();
        var call = client.SendRequestAsync("slow", null);
        await Task.Delay(50);
        await agent.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await client.DisposeAsync();
    }

    [TestMethod]
    public async Task ACancelledRequest_CancelsTheHandler_WithTheConnectionsOwnCancelNotification()
    {
        // ACP's $/cancel_request by default; the peers server speaks MCP, whose notification is notifications/cancelled.
        foreach (var name in new[] { AcpMethods.Protocol.CancelRequest, "notifications/cancelled" })
        {
            var link = new DuplexLink();
            var (ci, co) = link.ClientEnd;
            var (ai, ao) = link.AgentEnd;
            await using var client = new JsonRpcConnection(ci, co, "client") { CancelNotification = name };
            await using var agent = new JsonRpcConnection(ai, ao, "agent") { CancelNotification = name };
            var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            agent.RequestHandler = async (req, ct) =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { handlerCancelled.TrySetResult(); throw; }
                return null;
            };
            client.Start();
            agent.Start();
            using var cts = new CancellationTokenSource();
            var call = client.SendRequestAsync("tools/call", new JsonObject());
            var cancelled = client.SendRequestAsync("tools/call", new JsonObject(), cts.Token);
            await Task.Delay(50);
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
            await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(call.IsCompleted, $"{name} cancels only the request it names");
        }
    }

    /// <summary>
    /// Every write on a connection disposed before or while it writes fails as a closed connection
    /// (an IOException), the failure callers take for "the peer is gone": the service then asks the
    /// next client, so an approval is not lost to a client that left just as it was asked
    /// (ConductorTests.PendingApproval_WaitsForTheNextClient). Not a cancellation, and not the
    /// disposed object a write met when it came after DisposeAsync had disposed its token source.
    /// </summary>
    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WritesOnADisposedConnection_FailAsAClosedConnection()
    {
        var link = new DuplexLink();
        var (ci, _) = link.ClientEnd;
        var output = new StuckStream();
        var rpc = new JsonRpcConnection(ci, output, "client");
        rpc.Start();
        var stuck = rpc.SendNotificationAsync("stuck", null);
        await output.Writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var request = rpc.SendRequestAsync("waiting", null);
        var notification = rpc.SendNotificationAsync("waiting", null);

        await rpc.DisposeAsync();

        await Assert.ThrowsExactlyAsync<IOException>(() => stuck.WaitAsync(TimeSpan.FromSeconds(10)), "cut off while writing");
        await Assert.ThrowsExactlyAsync<IOException>(() => request.WaitAsync(TimeSpan.FromSeconds(10)), "a request waiting to write");
        await Assert.ThrowsExactlyAsync<IOException>(() => notification.WaitAsync(TimeSpan.FromSeconds(10)), "a notification waiting to write");
        await Assert.ThrowsExactlyAsync<IOException>(() => rpc.SendNotificationAsync("after", null), "a notification after");
        await Assert.ThrowsExactlyAsync<IOException>(() => rpc.SendRequestAsync("after", null), "a request after");
    }

    /// <summary>An output that takes nothing: a write waits until it is cancelled.</summary>
    sealed class StuckStream : Stream
    {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writing.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
