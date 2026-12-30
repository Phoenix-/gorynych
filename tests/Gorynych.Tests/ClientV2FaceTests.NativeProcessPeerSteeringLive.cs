using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPeersSteerDuringAnOpenTool(string sender) => RunSteeringPairAsync(sender);

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPeersSteeringLive()
    {
        var sender = Environment.GetEnvironmentVariable("GORYNYCH_LIVE_STEERING_PAIR");
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" || sender is not ("codex-acp" or "claude-acp") ||
            Environment.GetEnvironmentVariable("GORYNYCH_CLAUDE_PROCESSING_ENTRY") is not { Length: > 0 } claude ||
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is not { Length: > 0 } codex)
        {
            Assert.Inconclusive("Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_STEERING_PAIR and both v2 adapter entries.");
            return;
        }
        await RunSteeringPairAsync(sender, claude, codex);
    }

    static async Task RunSteeringPairAsync(string sender, string? claude = null, string? codex = null,
        bool existing = false, bool shared = false)
    {
        var scripted = claude is null && codex is null;
        Assert.IsTrue(!shared || existing);
        var target = shared ? sender : sender == "codex-acp" ? "claude-acp" : "codex-acp";
        var windows = shared && sender == "codex-acp" ? PeerWindows.Requested("codex-pair") : null;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(
            windows is not null ? 12 : scripted ? 2 : existing ? 8 : 5));
        var ct = limit.Token;
        var origin = new PilotCase();
        var recipient = shared ? origin : new PilotCase();
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        var db = MailDb();
        var box = new MailboxStore(db);
        var reports = new ReportStore(TestDirs.New(), sqliteDatabase: db);
        Console.WriteLine($"STEER sender={sender} at {origin.Home} target={target} at {recipient.Home} db={db}");
        var mode = existing ? PilotMode : "new";
        var firstOffer = existing ? new NativePeerCoordinator.Offer(ToolPipe()) : null;
        var secondOffer = existing ? new NativePeerCoordinator.Offer(firstOffer!.Pipe) : null;
        var first = existing ? await EarlierPeerTurnAsync(origin, sender, scripted ? null : Entry(sender), ct) : null;
        var second = shared && scripted ? new EarlierTurn(origin.Second, "input-1", "same question") :
            existing ? await EarlierPeerTurnAsync(recipient, target, scripted ? null : Entry(target), ct) : null;
        await using var a = Prepare(sender, origin, first, firstOffer);
        await using var separate = shared ? null : Prepare(target, recipient, second, secondOffer);
        var b = separate ?? a;
        if (shared)
        {
            Assert.AreNotEqual(first!.Root, second!.Root);
            a.PilotWriters = [first.Root, second.Root];
            a.PeerPins = [firstOffer!.Pin(sender, first.Root), secondOffer!.Pin(target, second.Root)];
        }
        await a.StartAsync(mode, ct);
        if (separate is not null) await separate.StartAsync(mode, ct);
        await using var editorA = existing ? await a.ClientAsync(mode, true, ct, requests: false) : null;
        await using var editorB = existing ? await b.ClientAsync(mode, true, ct, requests: false) : null;
        await using var left = await a.ClientAsync(mode, false, ct);
        await using var right = await b.ClientAsync(mode, false, ct);
        var from = new NativePeerCoordinator.Creator(sender, a.Pipe, left.Rpc, firstOffer);
        var to = new NativePeerCoordinator.Creator(target, b.Pipe, right.Rpc, secondOffer);
        await using var bus = new NativePeerCoordinator(from, to, box, reports, pauseList: true);
        RestrictPermissions(left, from, ["send_message"]);
        RestrictPermissions(right, to, ["list_agents", "reply_message"]);
        if (existing)
        {
            await OpenPeerRootAsync(b, second!, editorB!, to, ct);
            await OpenPeerRootAsync(a, first!, editorA!, from, ct);
        }
        else
        {
            await to.NewAsync(b.Workspace, exe, bus.Pipe, ct);
            await from.NewAsync(a.Workspace, exe, bus.Pipe, ct);
        }
        var targetId = to.Address!.Root;
        var senderId = from.Address!.Root;
        await a.CheckHostAsync(left, 1, ct);
        await b.CheckHostAsync(right, 1, ct);
        var route = new NativeMailRoute(from.Address!, to.Address!);
        var back = new NativeMailRoute(to.Address!, from.Address!);
        var word = "RECEIVED" + Guid.NewGuid().ToString("N")[..8];
        var answer = "OK-" + word;
        var body = $"The new code is {word}. Please reply with OK- followed by the new code.";
        var start = $"Authorized isolated messaging test. Use only MCP server {to.Server}. " +
            "Call list_agents once now, without arguments. During this turn an authorized peer will send a message " +
            "containing a new code. If you see it, call reply_message once with its message_id, delivery queue " +
            "and the exact requested answer, then print that answer as plain text and finish. " +
            "If there is no code after listing, print NO-CODE. No other tools, shell or files.";
        var send = $"Authorized isolated messaging test. Use only MCP server {from.Server}. " +
            $"Call send_message once with session_id {targetId}, delivery steer and this exact text (no quotes)\n{body}\n" +
            "On acceptance say only SENT and finish. When the reply arrives in your next turn repeat its " +
            "OK- code as plain text. No other calls, shell, files or messages.";
        // Optional external observer. Both roots belong to one service
        // and one workspace. Publish no MCP descriptors or message bodies.
        await using var observation = windows is null ? null : new PeerWindows.Lifetime(windows, "pilot");
        if (windows is not null)
        {
            windows.Describe("pilot", "parent", sender, a, senderId);
            windows.Describe("pilot", "child", target, b, targetId);
            await windows.PauseAsync("pilot", "open", ct);
        }
        bus.AuthorizeConversation(body, answer);
        await using var sendTool = scripted ? new IsolatedTools(bus, from) : null;
        await using var receiveTool = scripted ? new IsolatedTools(bus, to) : null;
        if (scripted)
        {
            await sendTool!.InitializeAsync(ct);
            await receiveTool!.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(recipient.Home, "await-cancel"), targetId);
        }

        // A resumed reader has already received a complete historical
        // prefix. Capture the four independent boundaries before any send.
        var starts = new Dictionary<ProcessReader, int>();
        if (existing)
            foreach (var reader in new[] { left, right, editorA!, editorB! })
            {
                var history = reader.Rows.ToArray();
                Assert.AreEqual(1, history.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                starts.Add(reader, history.Length);
            }
        var sentAt = starts.GetValueOrDefault(left);
        var receivedAt = starts.GetValueOrDefault(right);
        var firstInput = await PilotSend(right, targetId, ct, start);
        var listing = receiveTool?.ListPeerAsync(senderId, ct);
        string sentInput;
        Task<MailboxStore.AcpClaim> dispatch;
        try
        {
            await bus.Listing.WaitAsync(TimeSpan.FromSeconds(75), ct);
            await LinkHarness.Until(() => PilotRunning(right, targetId), "active recipient", 15000).WaitAsync(ct);
            Assert.IsFalse(right.Rows.Skip(receivedAt).Any(TurnEnd));
            sentInput = await PilotSend(left, senderId, ct, send);
            if (scripted) await sendTool!.CallAsync(false, targetId, body, true, ct);
            await LinkHarness.Until(() => bus.LetterId is not null || !scripted && left.Rows.Skip(sentAt).Any(TurnEnd),
                "accepted steer letter", 90000).WaitAsync(ct);
            Assert.IsNotNull(bus.LetterId, "No authenticated send_message.");
            Assert.IsEmpty(b.Calls(GorynychProtocol.MethodSteering));
            dispatch = bus.DeliverAsync(false, ct);
            await LinkHarness.Until(() => dispatch.IsCompleted || b.Calls(GorynychProtocol.MethodSteering).Length > 0,
                "adapter received the steer", 30000).WaitAsync(ct);
            if (dispatch.IsFaulted) await dispatch;
        }
        finally { bus.ResumeListing(); }
        if (listing is not null) await listing;
        var letter = await dispatch;
        Assert.AreEqual(bus.LetterId, letter.Id);
        Console.WriteLine($"letter={letter.Id} native={Input(letter.Id)}");
        if (scripted) await receiveTool!.CallAsync(true, letter.Id, answer, false, ct);
        await LinkHarness.Until(() => left.Rows.Skip(sentAt).Any(TurnEnd) && right.Rows.Skip(receivedAt).Any(TurnEnd),
            "both turns completed", 90000).WaitAsync(ct);
        Assert.IsNotNull(bus.ReplyId, "The recipient did not use reply_message.");
        Assert.AreEqual(letter.Id, (string?)box.Find(bus.ReplyId)!["replyTo"]);
        var offset = left.Routed.Count;
        var result = await bus.DeliverAsync(true, ct);
        Assert.AreEqual(bus.ReplyId, result.Id);
        await LinkHarness.Until(() => left.Rows.Skip(offset).Any(TurnEnd), "sender woke", 90000).WaitAsync(ct);
        Console.WriteLine($"reply={result.Id} native={Input(result.Id)}");
        bus.Revoke();
        if (windows is not null) await windows.PauseAsync("pilot", "done", ct);
        Check(right, route, letter.Id, firstInput, start, false);
        Check(left, back, result.Id, sentInput, send, false);
        if (existing)
        {
            await LinkHarness.Until(() => editorA!.Rows.Skip(starts[editorA]).Count(TurnEnd) >= 2 &&
                editorB!.Rows.Skip(starts[editorB]).Any(TurnEnd),
                "both editors observed completion", 30000).WaitAsync(ct);
            Check(editorB!, route, letter.Id, firstInput, start, false);
            Check(editorA!, back, result.Id, sentInput, send, false);
            await DetachPeerRootAsync(b, second!, right, to, ct);
            await DetachPeerRootAsync(a, first!, left, from, ct);
            await editorB!.DisposeAsync();
            await editorA!.DisposeAsync();
        }
        if (separate is not null) await separate.StopAsync(false);
        await a.StopAsync(false);
        box = new MailboxStore(db);
        Assert.HasCount(2, Prompts(a, senderId));
        Assert.HasCount(1, Prompts(b, targetId));
        if (!shared) Assert.IsEmpty(a.Calls(GorynychProtocol.MethodSteering));
        var injection = b.Calls(GorynychProtocol.MethodSteering).Single()["params"]!;
        Assert.AreEqual(targetId, (string?)injection["sessionId"]);
        Assert.AreEqual(route.Envelope(box.Find(letter.Id)!), (string?)injection["prompt"]![0]!["text"]);
        if (!scripted)
        {
            var ack = JsonNode.Parse(File.ReadLines(Path.Combine(recipient.Home, "steers.jsonl")).Single());
            Assert.AreEqual(targetId, (string?)ack?["sessionId"]);
            Assert.AreEqual("injected", (string?)ack?["outcome"]);
            Assert.AreEqual(Input(letter.Id), (string?)ack?["id"]);
        }
        if (shared)
            await ReadCold(origin, (route, letter.Id, firstInput, start), (back, result.Id, sentInput, send));
        else
        {
            await ReadCold(recipient, (route, letter.Id, firstInput, start));
            await ReadCold(origin, (back, result.Id, sentInput, send));
        }

        static JsonObject[] Prompts(ProcessLab lab, string root) => lab.Calls("session/prompt")
            .Where(c => (string?)c["params"]?["sessionId"] == root).ToArray();

        async Task ReadCold(PilotCase fixture, params (NativeMailRoute Path, string Key, string Original, string Prompt)[] turns)
        {
            var address = turns[0].Path.Target;
            var read = shared ? PilotMode : "read";
            // Keep the trace split by native address in both processes,
            // even when we reopen the recipient before the sender.
            var primary = shared ? senderId : address.Root;
            await using var reopened = new ProcessLab(address.Agent, fixture.Home, primary,
                scripted ? null : NativeProcessTrace(fixture.Home, Entry(address.Agent), primary, shared ? targetId : null));
            if (shared) reopened.PilotViewers = [senderId, targetId];
            await reopened.StartAsync(read, ct);
            await using var reader = await reopened.ClientAsync(read, false, ct);
            await using (var editor = await reopened.ClientAsync(read, true, ct, requests: false))
                foreach (var (path, key, original, prompt) in turns)
                {
                    var id = path.Target.Root;
                    await Task.WhenAll(reader.Resume(id, ct), editor.Resume(id, ct));
                    await reopened.CheckHostAsync(reader, 1, ct);
                    foreach (var client in new[] { reader, editor }) Check(client, path, key, original, prompt, true);
                }
            await reopened.StopAsync(false);
            foreach (var (path, key, _, _) in turns)
            {
                var receiving = path.Target == to.Address;
                if (existing)
                    CollectionAssert.AreEqual(new[] { "", receiving ? to.Server : from.Server, "", "" },
                        OpenServers(reopened, path.Target.Root));
                else Assert.HasCount(1, reopened.Calls("session/resume"));
                Assert.HasCount(receiving ? 1 : 2, Prompts(reopened, path.Target.Root));
                reopened.CheckDisk(word, key, from.Token, to.Token);
            }
            Assert.HasCount(shared ? 3 : address == to.Address ? 1 : 2, reopened.Calls("session/prompt"));
            Assert.HasCount(shared || address == to.Address ? 1 : 0, reopened.Calls(GorynychProtocol.MethodSteering));
            Assert.IsEmpty(reopened.Calls("session/cancel"));
        }

        void Check(ProcessReader client, NativeMailRoute path, string id, string original, string prompt, bool replay)
        {
            var entry = box.Find(id)!;
            var envelope = path.Envelope(entry);
            Assert.IsTrue((bool?)entry["delivered"] == true);
            var skip = replay ? 0 : starts.GetValueOrDefault(client);
            var events = client.Routed.ToArray();
            Assert.IsFalse(events.Take(skip).Any(e => e.Address == path.Target.Root &&
                (string?)e.Update["messageId"] == Input(id)));
            Assert.IsTrue(NativeMailboxEvidence.Matches(events.Skip(skip), path.Target.Root, Input(id), envelope, replay));
            var rows = NativeMessages(events.Where(e => e.Address == path.Target.Root).Select(e => e.Update), trim: false);
            Assert.IsFalse(NativeMessages(events.Where(e => e.Address == path.Sender.Root).Select(e => e.Update), trim: false)
                .Any(m => m.Kind == "user_message" && m.Text == envelope));
            var users = rows.Where(m => m.Kind == "user_message").ToArray();
            Assert.HasCount(existing ? 3 : 2, users);
            if (existing)
            {
                var old = path.Target == to.Address ? second! : first!;
                Assert.AreEqual(("user_message", old.Input, old.Text), users[0]);
            }
            Assert.AreEqual(("user_message", original, prompt), users[^2]);
            Assert.AreEqual(("user_message", Input(id), envelope), users[^1]);
            if (!scripted)
                Assert.IsTrue(rows.Any(m => m.Kind == "agent_message" && m.Text.Contains(answer, StringComparison.Ordinal)));
        }

        string Input(string key) => (string)box.Find(key)!["acpSubmission"]!["messageId"]!;
        string Entry(string name) => Path.GetFullPath((name == "claude-acp" ? claude : codex)!);
        ProcessLab Prepare(string agent, PilotCase fixture, EarlierTurn? prior, NativePeerCoordinator.Offer? offer)
        {
            var id = prior?.Root ?? "";
            var service = scripted ? fixture.Prepare(agent) :
                new ProcessLab(agent, fixture.Home, id, NativeProcessTrace(fixture.Home, Entry(agent), id, shared ? second!.Root : null));
            if (scripted)
                File.WriteAllText(Path.Combine(fixture.Home, "steering"), agent == "codex-acp" ? "chunk" : "ack-first");
            if (prior is not null)
            {
                service.PilotViewers = [];
                service.PilotWriters = [id];
                service.PeerPins = [offer!.Pin(agent, id)];
            }
            return service;
        }
    }
}
