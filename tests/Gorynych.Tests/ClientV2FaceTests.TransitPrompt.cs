using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One ordinary text prompt on a dedicated ACP v2 connection. No queue,
    // retry key, local command, child, mailbox, report or secondary producer.
    // The test owns both RPC links. There is no client switch for this path.
    sealed class TransitAttempt(SessionFeed feed, JsonRpcConnection upstream, CancellationToken lifetime)
    {
        internal readonly TaskCompletionSource Entered = Signal(), Echo = Signal(), Accepted = Signal(),
            Publish = Signal(), Published = Signal(), Respond = Signal(), Finished = Signal(), CancelSeen = Signal();
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        int started;
        bool cancelled, dispatched;
        readonly object admission = new();

        internal async Task CancelAsync(string method, JsonNode? parameters)
        {
            if (method != AcpMethods.Agent.SessionCancel || (string?)parameters?["sessionId"] != feed.SessionId) return;
            bool forward;
            lock (admission)
            {
                cancelled = true;
                forward = dispatched;
            }
            CancelSeen.TrySetResult();
            if (!forward) return;
            await feed.ForwardGate.WaitAsync(lifetime);
            try { await upstream.SendNotificationAsync(method, parameters!.DeepClone()); }
            finally { feed.ForwardGate.Release(); }
        }

        internal Task ObserveAsync(string method, JsonNode? parameters)
        {
            // A user echo alone cannot settle this attempt, even if its text matches.
            if (method == AcpMethods.Client.SessionUpdate && (string?)parameters?["sessionId"] == feed.SessionId &&
                (string?)parameters?["update"]?["sessionUpdate"] == "user_message_chunk")
                Echo.TrySetResult();
            return Task.CompletedTask;
        }

        internal async Task<JsonNode?> SubmitAsync(JsonRpcRequest request, CancellationToken caller)
        {
            if (request.Method != AcpMethods.Agent.SessionPrompt || request.Params is not JsonObject p ||
                (string?)p["sessionId"] != feed.SessionId || p["idempotencyKey"] != null ||
                p["prompt"] is not JsonArray { Count: 1 } blocks || (string?)blocks[0]?["type"] != "text" ||
                Interlocked.Exchange(ref started, 1) != 0)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "Expected a single unkeyed text prompt");
            try
            {
                Entered.SetResult();
                Task<JsonNode?> response;
                await feed.ForwardGate.WaitAsync(caller);
                try
                {
                    lock (admission)
                    {
                        caller.ThrowIfCancellationRequested();
                        if (cancelled) throw new OperationCanceledException();
                        dispatched = true;
                    }
                    // A caller disconnect after dispatch cannot withdraw the request.
                    response = await upstream.StartRequestAsync(request.Method, new JsonObject
                    {
                        ["sessionId"] = feed.SessionId, ["prompt"] = blocks.DeepClone()
                    }, lifetime);
                }
                finally { feed.ForwardGate.Release(); }

                var reply = await response;
                if (reply is not JsonObject result || result["messageId"] is not JsonValue key ||
                    !key.TryGetValue<string>(out var id) || string.IsNullOrWhiteSpace(id))
                    throw new JsonRpcException(JsonRpcException.InternalError, "Adapter insertion is uncertain");
                Accepted.SetResult();
                await Publish.Task.WaitAsync(lifetime);
                var chunk = new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                    ["content"] = blocks[0]!.DeepClone()
                };
                await feed.PublishV2PromptAsync([chunk], () => { }, new SessionFeed.V2Insertion(),
                    () => false, lifetime);
                Published.SetResult();
                await Respond.Task.WaitAsync(lifetime);
                return new JsonObject { ["messageId"] = id };
            }
            finally { Finished.SetResult(); }
        }
    }

    [TestMethod]
    [DataRow("cancel-before")]
    [DataRow("cancel-after")]
    [DataRow("cancel-in-flight")]
    [DataRow("lost-after-publish")]
    [DataRow("early-echo")]
    [DataRow("late-echo")]
    [DataRow("lost-upstream")]
    [DataRow("lost-client")]
    [DataRow("injected-only")]
    [DataRow("blank-id")]
    public async Task TransitPromptAcceptance(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "transit-test", AcpV2 = true
        }, [agent]);
        await using var viewer = await ConnectAsync(service, 2, ct);
        var created = await viewer.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var root = (string)created!["sessionId"]!;
        var feed = service.Feed(root);
        var downstream = new DuplexLink();
        var upstream = new DuplexLink();
        static JsonRpcConnection Open((Stream Input, Stream Output) end) => new(end.Input, end.Output, "transit");
        await using var client = Open(downstream.ClientEnd);
        await using var relay = Open(downstream.AgentEnd);
        await using var caller = Open(upstream.ClientEnd);
        await using var adapter = Open(upstream.AgentEnd);
        var attempt = new TransitAttempt(feed, caller, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        const string id = "adapter-issued-id";
        Task EchoAsync() => adapter.SendNotificationAsync(AcpMethods.Client.SessionUpdate, new JsonObject
        {
            ["sessionId"] = root, ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same" }
            }
        });
        adapter.RequestHandler = async (request, _) =>
        {
            Interlocked.Increment(ref sends);
            Assert.AreEqual(AcpMethods.Agent.SessionPrompt, request.Method);
            Assert.IsNull(request.Params?["_meta"]?[GorynychProtocol.MetaMessageId]);
            if (scenario != "late-echo") await EchoAsync();
            await release.Task.WaitAsync(ct);
            if (scenario == "injected-only") return new JsonObject { ["outcome"] = "injected" };
            return new JsonObject { ["messageId"] = scenario == "blank-id" ? " " : id };
        };
        adapter.NotificationHandler = (method, _) =>
        {
            if (method == AcpMethods.Agent.SessionCancel) stopped.TrySetResult();
            return Task.CompletedTask;
        };
        caller.NotificationHandler = attempt.ObserveAsync;
        relay.RequestHandler = attempt.SubmitAsync;
        relay.NotificationHandler = attempt.CancelAsync;
        adapter.Start();
        caller.Start();
        relay.Start();
        client.Start();
        var prompt = Prompt("same", root);
        prompt["_meta"] = new JsonObject { [GorynychProtocol.MetaMessageId] = "untrusted" };
        Task Cancel() => client.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = root });
        string?[] Inputs() => feed.Journal.CaptureReplay().Events(root).Where(e => e.IsInput).Select(e => e.MessageId).ToArray();
        void Unpublished()
        {
            Assert.IsEmpty(Inputs());
            Assert.IsFalse(viewer.Rows.Any(r => (string?)r["sessionUpdate"] is "user_message" or "user_message_chunk"));
        }
        if (scenario == "cancel-before") await feed.ForwardGate.WaitAsync(ct);
        var answer = await client.StartRequestAsync(AcpMethods.Agent.SessionPrompt, prompt, ct);
        await attempt.Entered.Task.WaitAsync(ct);
        if (scenario == "cancel-before")
        {
            try
            {
                await Cancel();
                await attempt.CancelSeen.Task.WaitAsync(ct);
                Unpublished();
            }
            finally { feed.ForwardGate.Release(); }
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => answer);
            Assert.AreEqual(JsonRpcException.RequestCancelled, error.Code);
            Assert.AreEqual(0, sends);
            Unpublished();
            return;
        }

        if (scenario != "late-echo") await attempt.Echo.Task.WaitAsync(ct);
        Assert.IsFalse(answer.IsCompleted);
        Unpublished();
        if (scenario == "cancel-in-flight")
        {
            await Cancel();
            await stopped.Task.WaitAsync(ct);
            Assert.IsFalse(answer.IsCompleted);
            Unpublished();
        }
        if (scenario == "lost-upstream") await adapter.DisposeAsync();
        release.TrySetResult();
        if (scenario is "lost-upstream" or "injected-only" or "blank-id")
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => answer);
            Assert.AreEqual(JsonRpcException.InternalError, error.Code);
            Assert.IsFalse(attempt.Accepted.Task.IsCompleted);
            Assert.AreEqual(1, sends);
            Unpublished();
            return;
        }
        await attempt.Accepted.Task.WaitAsync(ct);
        if (scenario == "cancel-after")
        {
            await Cancel();
            await stopped.Task.WaitAsync(ct);
        }
        async Task DisconnectAsync()
        {
            await client.DisposeAsync();
            await relay.Completion.WaitAsync(ct);
        }
        if (scenario == "lost-client") await DisconnectAsync();
        attempt.Publish.SetResult();
        await attempt.Published.Task.WaitAsync(ct);
        Assert.AreEqual(id, Inputs().Single());
        if (scenario == "lost-after-publish")
        {
            Assert.IsFalse(answer.IsCompleted);
            await DisconnectAsync();
        }
        if (scenario == "late-echo")
        {
            await EchoAsync();
            await attempt.Echo.Task.WaitAsync(ct);
        }
        attempt.Respond.SetResult();
        await attempt.Finished.Task.WaitAsync(ct);
        if (scenario is "lost-client" or "lost-after-publish") await Assert.ThrowsAsync<IOException>(() => answer);
        else Assert.AreEqual(id, (string?)(await answer)!["messageId"]);
        Assert.AreEqual(id, Inputs().Single());
        await LinkHarness.Until(() => viewer.Rows.Any(r => (string?)r["sessionUpdate"] == "user_message_chunk"),
            "published confirmed input").WaitAsync(ct);
        Assert.AreEqual(id, (string?)viewer.Rows.Single(r => (string?)r["sessionUpdate"] == "user_message_chunk")["messageId"]);
        await using var reader = await ConnectAsync(service, 2, ct);
        await reader.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(root, Path.GetTempPath()), ct);
        Assert.AreEqual(id, (string?)reader.Rows.Single(r => (string?)r["sessionUpdate"] == "user_message_chunk")["messageId"]);
        Assert.AreEqual(1, sends);
        Assert.IsEmpty(agent.Prompts);
    }
}
