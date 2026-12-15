using System.Text.Json.Nodes;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Codex.Protocol;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class CodexPeerReplyWitnessTests
{
    const string Accepted = "0123456789abcdef0123456789abcdef";
    static CodexThread Thread() => new("session", "cwd", new CodexMap.CodexSettings("model", "low", null, null, "user"));
    static McpToolCallThreadItem Call(string server = "gorynych", string tool = "reply_message", string trigger = "request") => new()
    {
        Id = "call-1", Server = server, Tool = tool, Arguments = new JsonObject { ["message_id"] = trigger },
        Status = McpToolCallStatus.Completed, Result = new McpToolCallResult { Content = [new JsonObject
        { ["type"] = "text", ["text"] = "{\"messageId\":\"" + Accepted + "\",\"status\":\"accepted\"}" }] },
    };

    [TestMethod]
    [DataRow("user", true)]
    [DataRow("parent", true)]
    [DataRow("other", false)]
    public void HeldReplyIsProofWithKnownHoldOwner(string owner, bool valid)
    {
        var thread = Thread(); var done = thread.Begin(1, "prompt")!; thread.Named("native");
        var call = Call();
        call.Result!.Content[0]!["text"] = new JsonObject { ["messageId"] = Accepted, ["status"] = "held", ["heldBy"] = owner, ["delivery"] = "queue", ["session_id"] = "destination" }.ToJsonString();
        thread.BeginPeerReplyEvidence("native", call);
        var witness = thread.CompletePeerReplyEvidence("native", call);
        Assert.AreEqual(valid, witness is not null);
        thread.End(done);
    }

    [TestMethod]
    public void TerminalEvidenceRequiresCompleteMatchingEdges()
    {
        var t = Thread(); var done = t.Begin(1, "prompt")!; t.Named("native");
        Assert.AreEqual((true, (string?)null), t.PeerTerminal(done, "native", "request"));
        t.BeginPeerReplyEvidence("native", Call());
        Assert.IsFalse(t.PeerTerminal(done, "native", "request").Complete);
        t.ObservePeerCompletion("native", Call());
        Assert.AreEqual((true, (string?)Accepted), t.PeerTerminal(done, "native", "request"));
        Assert.AreEqual((true, (string?)null), t.PeerTerminal(done, "native", "other"));
        t.ObservePeerCompletion("native", Call());
        Assert.IsFalse(t.PeerTerminal(done, "native", "request").Complete);
        t.End(done);
    }

    [TestMethod]
    public void OnlyExactEmptyReplyRefusalKeepsEvidenceComplete()
    {
        var trigger = Guid.NewGuid().ToString("N");
        var proof = new JsonObject { ["kind"] = "gorynych.reply.pre_accept_refusal", ["version"] = 1,
            ["messageId"] = trigger, ["reason"] = "text_required", ["error"] = "message_id and text are required" };
        foreach (var variant in new[] { "exact", "structured", "error-proof", "wrong-id", "wrong-version", "nonempty", "malformed", "extra", "other-error" })
        {
            var t = Thread(); var done = t.Begin(1, "prompt")!; t.Named("native");
            var call = Call(trigger: trigger); call.Arguments["text"] = variant == "nonempty" ? "hello" : "";
            t.BeginPeerReplyEvidence("native", call);
            var response = proof.DeepClone().AsObject();
            if (variant == "wrong-id") response["messageId"] = Guid.NewGuid().ToString("N");
            if (variant == "wrong-version") response["version"] = 2;
            if (variant == "extra") response["extra"] = true;
            call.Status = McpToolCallStatus.Failed;
            if (variant == "other-error") call.Error = new McpToolCallError { Message = "transport failed" };
            call.Result!.Content[0]!["text"] = variant == "malformed" ? "not-json" : response.ToJsonString();
            if (variant == "structured") { call.Result.StructuredContent = response; call.Result.Content.Clear(); }
            if (variant == "error-proof") { call.Error = new McpToolCallError { Message = response.ToJsonString() }; call.Result = null; }
            t.ObservePeerCompletion("native", call);
            Assert.AreEqual(variant is "exact" or "structured" or "error-proof", t.PeerTerminal(done, "native", trigger).Complete, variant);
            t.End(done);
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task FakeAppServerEmitsNegotiatedTerminalEvidence()
    {
        var fake = new FakeAppServer();
        var options = new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", HostedPeerTerminal = true,
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") };
        await using var agent = await new CodexAdapter(options).StartAsync(CancellationToken.None);
        await using var rpc = new JsonRpcConnection(agent.Input, agent.Output, "peer-terminal-test") { NotificationHandler = (_, _) => Task.CompletedTask };
        rpc.Start();
        var init = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, new JsonObject { ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(), ["_meta"] = new JsonObject { [GorynychProtocol.CapPeerTerminalReceiver] = true } });
        Assert.IsTrue((bool?)init?["_meta"]?[GorynychProtocol.CapPeerTerminalAdapter] == true);
        var session = (string)(await rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }))!["sessionId"]!;
        var result = await rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = session,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "peer-receipt" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "exact-prompt",
                [GorynychProtocol.MetaPeerTerminal] = new JsonObject { ["sourceMessageId"] = "request" } } });
        var proof = result?["_meta"]?[GorynychProtocol.MetaPeerTerminal];
        Assert.AreEqual(Accepted, (string?)proof?["acceptedMessageId"]);
        Assert.AreEqual(fake.LastTurnId, (string?)proof?["nativeUuid"]);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task LiveFakeAppServerMcpEventsKeepExactPromptAndNativeTurn()
    {
        var fake = new FakeAppServer();
        var seen = new TaskCompletionSource<CodexPeerReplyWitness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test", PeerReplyWitnessForTests = w => seen.TrySetResult(w),
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "locks") };
        await using var agent = await new CodexAdapter(options).StartAsync(CancellationToken.None);
        await using var rpc = new JsonRpcConnection(agent.Input, agent.Output, "peer-witness-test") { NotificationHandler = (_, _) => Task.CompletedTask };
        rpc.Start();
        var session = (string)(await rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }))!["sessionId"]!;
        // Synthetic accepted mailbox record; this test does not claim an actual MCP exchange.
        var box = new MailboxStore(TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json")));
        var source = box.Accept("request", "sender", session, "question");
        var turn = new PeerTurnIdentity("request", (long)source["sequence"]!, "sender", session, "exact-prompt");
        Assert.IsTrue(box.TryMarkStarted("request", session, turn.Sequence, turn)); box.MarkDelivered("request", session);
        box.Accept(Accepted, session, "sender", "answer", replyTo: "request");
        var result = await rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject { ["sessionId"] = session,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "peer-receipt" }),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = "exact-prompt" } }).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual("end_turn", (string?)result!["stopReason"]);
        var witness = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(session, witness.SessionId); Assert.AreEqual("exact-prompt", witness.PromptId);
        Assert.AreEqual(fake.LastTurnId, witness.NativeTurnId); Assert.AreEqual("request", witness.TriggerMessageId);
        Assert.AreEqual(Accepted, witness.AcceptedMessageId);
        Assert.AreEqual("explicit_reply_accepted", (string?)box.SettlePeerTurn(turn, "ended", "answer", witness.AcceptedMessageId, producerEvidenceComplete: true)["state"]);
    }

    [TestMethod]
    public void WitnessRequiresSameNamedNativeTurnAndBothItemEdges()
    {
        var t = Thread(); var done = t.Begin(1, "prompt")!; var call = Call();
        t.BeginPeerReplyEvidence("native", call);
        Assert.IsNull(t.CompletePeerReplyEvidence("native", call), "events before naming are not attributed later");
        t.Named("native"); t.BeginPeerReplyEvidence("native", call);
        Assert.IsNull(t.CompletePeerReplyEvidence("foreign", call));
        t.BeginPeerReplyEvidence("native", call);
        var witness = t.CompletePeerReplyEvidence("native", call); Assert.IsNotNull(witness);
        Assert.AreEqual("prompt", witness.PromptId); Assert.AreEqual("native", witness.NativeTurnId);
        Assert.AreEqual("request", witness.TriggerMessageId); Assert.AreEqual(Accepted, witness.AcceptedMessageId);
        Assert.IsNull(t.CompletePeerReplyEvidence("native", call), "duplicate terminal is not reissued");
        t.End(done); var next = t.Begin(2, "next")!; t.Named("later");
        Assert.IsNull(t.CompletePeerReplyEvidence("native", call), "old turn cannot attach to a new prompt"); t.End(next);
    }

    [TestMethod]
    public void OnlySuccessfulExactGorynychReplyReceiptCanBeObserved()
    {
        var t = Thread(); var done = t.Begin(1, "prompt")!; t.Named("native");
        foreach (var bad in new[] { Call("other"), Call(tool: "send_message"), Call(trigger: "other") })
        {
            t.BeginPeerReplyEvidence("native", Call());
            Assert.IsNull(t.CompletePeerReplyEvidence("native", bad));
        }
        foreach (var json in new[] { "{}", "{\"status\":\"accepted\",\"messageId\":\"bad\"}",
            "{\"status\":\"accepted\",\"status\":\"accepted\",\"messageId\":\"" + Accepted + "\"}",
            "{\"status\":3,\"messageId\":\"" + Accepted + "\"}" })
        {
            var call = Call(); call.Result!.Content[0]!["text"] = json;
            t.BeginPeerReplyEvidence("native", call); Assert.IsNull(t.CompletePeerReplyEvidence("native", call));
        }
        t.BeginPeerReplyEvidence("native", Call()); t.Stop(2);
        Assert.IsNull(t.CompletePeerReplyEvidence("native", Call()), "cancelled turn fails closed");
        t.End(done);
    }

    [TestMethod]
    [DataRow("steer", true)]
    [DataRow("queue", true)]
    [DataRow("other", false)]
    public void DeliveryReceiptPreservesExactReplyWitness(string delivery, bool valid)
    {
        var thread = Thread(); var done = thread.Begin(1, "prompt")!; thread.Named("native");
        var call = Call(); call.Result!.Content[0]!["text"] = new JsonObject
        { ["messageId"] = Accepted, ["status"] = "accepted", ["delivery"] = delivery }.ToJsonString();
        thread.BeginPeerReplyEvidence("native", call);
        Assert.AreEqual(valid, thread.CompletePeerReplyEvidence("native", call) is not null);
        thread.End(done);
    }

    [TestMethod]
    [DataRow("hold", true)]
    [DataRow("notSupported", true)]
    [DataRow("unknown", false)]
    public void QueuedReceiptReasonPreservesOnlyKnownReplyWitness(string reason, bool valid)
    {
        var thread = Thread(); var done = thread.Begin(1, "prompt")!; thread.Named("native");
        var call = Call(); call.Result!.Content[0]!["text"] = new JsonObject
        { ["messageId"] = Accepted, ["status"] = "accepted", ["delivery"] = "queue", ["queueReason"] = reason }.ToJsonString();
        thread.BeginPeerReplyEvidence("native", call);
        Assert.AreEqual(valid, thread.CompletePeerReplyEvidence("native", call) is not null);
        thread.End(done);
    }

    [TestMethod]
    public void HeldReceiptWithQueueReasonPreservesReplyWitness()
    {
        var thread = Thread(); var done = thread.Begin(1, "prompt")!; thread.Named("native");
        var call = Call(); call.Result!.Content[0]!["text"] = new JsonObject { ["messageId"] = Accepted,
            ["status"] = "held", ["heldBy"] = "user", ["delivery"] = "queue", ["queueReason"] = "hold", ["session_id"] = "recipient" }.ToJsonString();
        thread.BeginPeerReplyEvidence("native", call);
        Assert.IsNotNull(thread.CompletePeerReplyEvidence("native", call));
        thread.End(done);
    }
}
