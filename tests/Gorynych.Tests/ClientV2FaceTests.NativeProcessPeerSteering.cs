using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use the ordinary stdio server with its actual receipt recovery. The
    // supervisor owns these test processes, not the existing harness roots.
    sealed class IsolatedTools : IAsyncDisposable
    {
        readonly Process server;
        readonly JsonRpcConnection rpc;
        internal IsolatedTools(NativePeerCoordinator coordinator, NativePeerCoordinator.Creator actor)
            : this(coordinator.Pipe, actor.Token) { }

        internal IsolatedTools(string pipe, string token)
        {
            var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
            server = Process.Start(new ProcessStartInfo(exe, ["peers", "--pipe", pipe, "--token", token])
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
            })!;
            rpc = new JsonRpcConnection(server.StandardOutput.BaseStream, server.StandardInput.BaseStream, "isolated peers");
            rpc.Start();
        }

        internal async Task InitializeAsync(CancellationToken ct)
        {
            await rpc.SendRequestAsync("initialize", JsonNode.Parse("""
                {"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"two-roots","version":"1"}}
                """), ct);
            await rpc.SendNotificationAsync("notifications/initialized", new JsonObject());
            var list = await rpc.SendRequestAsync("tools/list", new JsonObject(), ct);
            foreach (var name in new[] { "send_message", "reply_message" })
                Assert.IsTrue(list!["tools"]!.AsArray().Any(t => (string?)t?["name"] == name));
        }

        internal async Task ListPeerAsync(string target, CancellationToken ct)
        {
            var result = await rpc.SendRequestAsync("tools/call", new JsonObject
            {
                ["name"] = "list_agents", ["arguments"] = new JsonObject(),
            }, ct);
            Assert.AreNotEqual(true, (bool?)result?["isError"]);
            StringAssert.Contains((string)result!["content"]![0]!["text"]!, target);
        }

        internal async Task<string?> CallAsync(bool reply, string target, string body, bool steer, CancellationToken ct,
            bool denied = false, bool omitDelivery = false)
        {
            var delivery = steer ? "steer" : "queue";
            var args = new JsonObject { [reply ? "message_id" : "session_id"] = target, ["text"] = body };
            if (!omitDelivery) args["delivery"] = delivery;
            var result = await rpc.SendRequestAsync("tools/call", new JsonObject
            {
                ["name"] = reply ? "reply_message" : "send_message", ["arguments"] = args,
            }, ct);
            Assert.AreEqual(denied, (bool?)result?["isError"] == true, result?.ToJsonString());
            if (denied) return null;
            var receipt = JsonNode.Parse((string)result!["content"]![0]!["text"]!)!;
            Assert.AreEqual("accepted", (string?)receipt["status"]);
            Assert.AreEqual(delivery, (string?)receipt["delivery"]);
            return (string)receipt["messageId"]!;
        }

        public async ValueTask DisposeAsync()
        {
            try { await rpc.DisposeAsync(); }
            finally
            {
                if (!server.WaitForExit(5000)) server.Kill();
                server.Dispose();
            }
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", false, false)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", true, true)]
    [DataRow("claude-acp", true, true)]
    public Task NativeProcessPeersSteerTwoExistingRoots(string name, bool replyBySteer, bool paged) =>
        TwoExistingAsync(name, replyBySteer, paged, false);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", false, false)]
    [DataRow("codex-acp", true, true)]
    [DataRow("claude-acp", true, true)]
    public Task NativeProcessPilotPeersSteerTwoBoundRoots(string name, bool replyBySteer, bool paged) =>
        TwoExistingAsync(name, replyBySteer, paged, true);

    static async Task TwoExistingAsync(string name, bool replyBySteer, bool paged, bool bind)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        if (paged)
        {
            SeedPagedPilot(sample, sample.First);
            SeedPagedPilot(sample, sample.Second);
            File.WriteAllLines(Path.Combine(sample.Home, "past-child"),
                [sample.Second, name == "codex-acp" ? "unknown" : "idle"]);
        }
        var db = MailDb();
        var box = new MailboxStore(db);
        var reports = new ReportStore(TestDirs.New(), sqliteDatabase: db);
        const string body = "correct the current answer";
        const string answer = "correction received";
        var waiting = Path.Combine(sample.Home, "await-cancel");
        File.WriteAllText(Path.Combine(sample.Home, "steering"), name == "codex-acp" ? "chunk" : "ack-first");
        File.WriteAllText(waiting, sample.Second);
        var firstOffer = new NativePeerCoordinator.Offer(ToolPipe());
        var secondOffer = new NativePeerCoordinator.Offer(firstOffer.Pipe);
        if (bind) lab.PeerPins = [firstOffer.Pin(name, sample.First), secondOffer.Pin(name, sample.Second)];
        await lab.StartAsync(PilotMode, ct);
        NativeMailRoute route, back;
        string letter, reply;
        int sends = 0, replies = 0;
        await using (var left = await lab.ClientAsync(PilotMode, false, ct))
        await using (var right = await lab.ClientAsync(PilotMode, false, ct))
        await using (var editor = await lab.ClientAsync(PilotMode, true, ct))
        {
            var a = new NativePeerCoordinator.Creator(name, lab.Pipe, left.Rpc, bind ? firstOffer : null);
            var b = new NativePeerCoordinator.Creator(name, lab.Pipe, right.Rpc, bind ? secondOffer : null);
            await using var coordinator = new NativePeerCoordinator(a, b, box, reports)
            {
                BeforeReceiptForTests = method => method switch
                {
                    GorynychProtocol.MethodSendMessage => Interlocked.Increment(ref sends) == 1,
                    GorynychProtocol.MethodReplyMessage => Interlocked.Increment(ref replies) == 1,
                    _ => false,
                },
            };
            if (bind)
            {
                await editor.Resume(sample.Second, ct);
                await editor.Resume(sample.First, ct);
            }
            await a.ResumeAsync(sample.First, ct);
            await b.ResumeAsync(sample.Second, ct);
            if (!bind)
            {
                await editor.Resume(sample.Second, ct);
                await editor.Resume(sample.First, ct);
            }
            route = new NativeMailRoute(a.Address!, b.Address!);
            back = new NativeMailRoute(b.Address!, a.Address!);
            await using var outgoing = new IsolatedTools(coordinator, a);
            await using var incoming = new IsolatedTools(coordinator, b);
            await outgoing.InitializeAsync(ct);
            await incoming.InitializeAsync(ct);
            await outgoing.CallAsync(false, sample.Second, body, true, ct, denied: true);
            coordinator.AuthorizeConversation(body, answer, replyBySteer);
            await outgoing.CallAsync(false, sample.Watch, body, true, ct, denied: true);
            await outgoing.CallAsync(false, sample.Second, body, false, ct, denied: true);
            await incoming.CallAsync(false, sample.First, body, true, ct, denied: true);
            Assert.IsNull(coordinator.LetterId);

            // Once the replay prefix has left the service, late readers
            // cannot join an active turn. Follow before submitting the prompt.
            await using var ahead = await Watch(route);
            if (paged)
                Assert.IsTrue(editor.Routed.Any(row => row.Address == sample.Second + "-child" &&
                    (string?)row.Update["messageId"] == "input-2"));
            var original = await PilotSend(editor, sample.Second, ct);
            await LinkHarness.Until(() => PilotRunning(right, sample.Second) &&
                (ahead is null || ahead.Following(original) || ahead.Withdrawn), "target running").WaitAsync(ct);
            if (paged) Assert.IsTrue(ahead!.Following(original), "An earlier child input is unrelated to the parent turn.");
            var offset = editor.Routed.Count;
            letter = (await outgoing.CallAsync(false, sample.Second, body, true, ct))!;
            Assert.AreEqual(letter, coordinator.LetterId);
            Assert.IsNull(box.Find(letter)!["started"]);
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            await outgoing.CallAsync(false, sample.Second, body, true, ct, denied: true);
            await incoming.CallAsync(true, letter, answer, replyBySteer, ct, denied: true);
            if (ahead is not null)
            {
                long seq = (long)box.Find(letter)!["sequence"]!;
                Assert.IsFalse(ahead.Approve(letter, seq));
                Assert.IsFalse(ahead.ApproveTurn(box, back, lab.Pipe, original, letter, seq));
                Assert.IsFalse(ahead.ApproveTurn(box, route, lab.Pipe, "wrong", letter, seq));
                Assert.IsFalse(ahead.ApproveTurn(box, route, "wrong", original, letter, seq));
                Assert.IsNull(box.Find(letter)!["started"]);
            }
            var first = await coordinator.DeliverAsync(false, ct, ahead, paged ? original : null);
            Assert.AreEqual(letter, first.Id);
            await right.WaitForTurn(ct);
            await PilotWait(editor, sample.Second, "received " + Message(letter), ct);
            AssertEvidence(editor, offset, route, letter, replay: false);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => coordinator.DeliverAsync(false, ct));

            await using var returning = await Watch(back);
            string? replyTurn = null;
            if (replyBySteer)
            {
                File.WriteAllText(waiting, sample.First);
                replyTurn = await PilotSend(editor, sample.First, ct);
                await LinkHarness.Until(() => PilotRunning(left, sample.First) &&
                    (returning is null || returning.Following(replyTurn)), "sender running").WaitAsync(ct);
            }
            offset = editor.Routed.Count;
            await incoming.CallAsync(true, Message(letter), answer, replyBySteer, ct, denied: true);
            reply = (await incoming.CallAsync(true, letter, answer, replyBySteer, ct))!;
            Assert.AreEqual(reply, coordinator.ReplyId);
            Assert.AreEqual(letter, (string?)box.Find(reply)!["replyTo"]);
            Assert.AreEqual(reply, (await coordinator.DeliverAsync(true, ct, returning, paged ? replyTurn : null)).Id);
            await left.WaitForTurn(ct);
            await PilotWait(editor, sample.First, replyBySteer ? "received " + Message(reply) : "Amber reply 2", ct);
            AssertEvidence(editor, offset, back, reply, replay: false);
            coordinator.Revoke();
            await incoming.CallAsync(true, letter, answer, replyBySteer, ct, denied: true);
            Assert.AreEqual(2, sends);
            Assert.AreEqual(2, replies);
            await lab.CheckHostAsync(left, 1, ct);
        }
        await lab.StopAsync(restart: false);
        box = new MailboxStore(db);
        lab.PilotWriters = [];
        lab.PeerPins = [];
        lab.PilotViewers = [sample.First, sample.Second];
        await lab.StartAsync(PilotMode, ct);
        await using (var reader = await lab.ClientAsync(PilotMode, true, ct))
        {
            await reader.Resume(sample.First, ct);
            await reader.Resume(sample.Second, ct);
            AssertEvidence(reader, 0, route, letter, replay: true);
            AssertEvidence(reader, 0, back, reply, replay: true);
            await lab.CheckHostAsync(reader, 2, ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(replyBySteer ? 2 : 1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        // Two initial, two editor refetches, two idle observers and
        // two cold reads. No extra resume while either turn is active.
        Assert.HasCount(paged ? 8 : bind ? 6 : 4, lab.Calls("session/resume"));
        if (bind)
            foreach (var (root, offer) in new[] { (sample.First, firstOffer), (sample.Second, secondOffer) })
                CollectionAssert.AreEqual(paged ? new[] { "", offer.Server, offer.Server, "" } :
                    new[] { "", offer.Server, "" }, OpenServers(lab, root));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(body, answer, letter, reply, firstOffer.Token, secondOffer.Token);

        async Task<NativeMailboxOpening?> Watch(NativeMailRoute target) => !paged ? null :
            await NativeMailboxOpening.OpenAsync(box, target, target.Target.Machine, lab.Pipe, ct, steer: true, followNext: true);

        string Message(string id) => (string)box.Find(id)!["acpSubmission"]!["messageId"]!;
        void AssertEvidence(ProcessReader reader, int skip, NativeMailRoute path, string id, bool replay)
        {
            var row = box.Find(id)!;
            Assert.IsTrue((bool?)row["delivered"] == true);
            Assert.IsTrue(NativeMailboxEvidence.Matches(reader.Routed.Skip(skip), path.Target.Root, Message(id),
                path.Envelope(row), replay));
            var other = reader.Routed.Where(r => r.Address == path.Sender.Root).Select(r => r.Update);
            Assert.IsFalse(NativeMessages(other, trim: false).Any(m => m.Kind == "user_message" && m.Text == path.Envelope(row)));
        }
    }
}
