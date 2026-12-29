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

    static async Task RunSteeringPairAsync(string sender, string? claude = null, string? codex = null)
    {
        var scripted = claude is null && codex is null;
        var target = sender == "codex-acp" ? "claude-acp" : "codex-acp";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(scripted ? 2 : 5));
        var ct = limit.Token;
        var origin = new PilotCase();
        var recipient = new PilotCase();
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        var db = MailDb();
        var box = new MailboxStore(db);
        var reports = new ReportStore(TestDirs.New(), sqliteDatabase: db);
        Console.WriteLine($"STEER sender={sender} at {origin.Home} target={target} at {recipient.Home} db={db}");
        await using var a = Prepare(sender, origin);
        await using var b = Prepare(target, recipient);
        await a.StartAsync("new", ct);
        await b.StartAsync("new", ct);
        await using var left = await a.ClientAsync("new", false, ct);
        await using var right = await b.ClientAsync("new", false, ct);
        var from = new NativePeerCoordinator.Creator(sender, a.Pipe, left.Rpc);
        var to = new NativePeerCoordinator.Creator(target, b.Pipe, right.Rpc);
        await using var bus = new NativePeerCoordinator(from, to, box, reports, pauseList: true);
        RestrictPermissions(left, from, ["send_message"]);
        RestrictPermissions(right, to, ["list_agents", "reply_message"]);
        var targetId = await to.NewAsync(b.Workspace, exe, bus.Pipe, ct);
        var senderId = await from.NewAsync(a.Workspace, exe, bus.Pipe, ct);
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
        bus.AuthorizeConversation(body, answer);
        await using var sendTool = scripted ? new IsolatedTools(bus, from) : null;
        await using var receiveTool = scripted ? new IsolatedTools(bus, to) : null;
        if (scripted)
        {
            await sendTool!.InitializeAsync(ct);
            await receiveTool!.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(recipient.Home, "await-cancel"), targetId);
        }

        var firstInput = await PilotSend(right, targetId, ct, start);
        var listing = receiveTool?.ListPeerAsync(senderId, ct);
        string sentInput;
        Task<MailboxStore.AcpClaim> dispatch;
        try
        {
            await bus.Listing.WaitAsync(TimeSpan.FromSeconds(75), ct);
            await LinkHarness.Until(() => PilotRunning(right, targetId), "active recipient", 15000).WaitAsync(ct);
            Assert.IsFalse(right.Rows.Any(TurnEnd));
            sentInput = await PilotSend(left, senderId, ct, send);
            if (scripted) await sendTool!.CallAsync(false, targetId, body, true, ct);
            await LinkHarness.Until(() => bus.LetterId is not null || !scripted && left.Rows.Any(TurnEnd),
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
        await Task.WhenAll(left.WaitForTurn(ct), right.WaitForTurn(ct));
        Assert.IsNotNull(bus.ReplyId, "The recipient did not use reply_message.");
        Assert.AreEqual(letter.Id, (string?)box.Find(bus.ReplyId)!["replyTo"]);
        var offset = left.Routed.Count;
        var result = await bus.DeliverAsync(true, ct);
        Assert.AreEqual(bus.ReplyId, result.Id);
        await LinkHarness.Until(() => left.Rows.Skip(offset).Any(TurnEnd), "sender woke", 90000).WaitAsync(ct);
        Console.WriteLine($"reply={result.Id} native={Input(result.Id)}");
        bus.Revoke();
        Check(right, route, letter.Id, firstInput, start, false);
        Check(left, back, result.Id, sentInput, send, false);
        await b.StopAsync(false);
        await a.StopAsync(false);
        box = new MailboxStore(db);
        Assert.HasCount(2, a.Calls("session/prompt"));
        Assert.HasCount(1, b.Calls("session/prompt"));
        Assert.IsEmpty(a.Calls(GorynychProtocol.MethodSteering));
        var injection = b.Calls(GorynychProtocol.MethodSteering).Single()["params"]!;
        Assert.AreEqual(targetId, (string?)injection["sessionId"]);
        Assert.AreEqual(route.Envelope(box.Find(letter.Id)!), (string?)injection["prompt"]![0]!["text"]);
        if (!scripted)
        {
            var ack = JsonNode.Parse(File.ReadLines(Path.Combine(recipient.Home, "steers.jsonl")).Single());
            Assert.AreEqual("injected", (string?)ack?["outcome"]);
            Assert.AreEqual(Input(letter.Id), (string?)ack?["id"]);
        }
        await ReadCold(recipient, route, letter.Id, firstInput, start);
        await ReadCold(origin, back, result.Id, sentInput, send);

        async Task ReadCold(PilotCase fixture, NativeMailRoute path, string key, string original, string prompt)
        {
            var address = path.Target;
            await using var reopened = new ProcessLab(address.Agent, fixture.Home, address.Root,
                scripted ? null : NativeProcessTrace(fixture.Home, Entry(address.Agent), address.Root));
            await reopened.StartAsync("read", ct);
            await using var reader = await reopened.ClientAsync("read", false, ct);
            await using (var editor = await reopened.ClientAsync("read", true, ct, requests: false))
            {
                await Task.WhenAll(reader.Resume(address.Root, ct), editor.Resume(address.Root, ct));
                foreach (var client in new[] { reader, editor }) Check(client, path, key, original, prompt, true);
            }
            await reopened.StopAsync(false);
            Assert.HasCount(1, reopened.Calls("session/resume"));
            Assert.HasCount(address == to.Address ? 1 : 2, reopened.Calls("session/prompt"));
            Assert.HasCount(address == to.Address ? 1 : 0, reopened.Calls(GorynychProtocol.MethodSteering));
            Assert.IsEmpty(reopened.Calls("session/cancel"));
            reopened.CheckDisk(word, key, from.Token, to.Token);
        }

        void Check(ProcessReader client, NativeMailRoute path, string id, string original, string prompt, bool replay)
        {
            var entry = box.Find(id)!;
            var envelope = path.Envelope(entry);
            Assert.IsTrue((bool?)entry["delivered"] == true);
            Assert.IsTrue(NativeMailboxEvidence.Matches(client.Routed, path.Target.Root, Input(id), envelope, replay));
            var rows = NativeMessages(client.Rows, trim: false);
            var users = rows.Where(m => m.Kind == "user_message").ToArray();
            Assert.HasCount(2, users);
            Assert.AreEqual(("user_message", original, prompt), users[0]);
            Assert.AreEqual(("user_message", Input(id), envelope), users[1]);
            if (!scripted)
                Assert.IsTrue(rows.Any(m => m.Kind == "agent_message" && m.Text.Contains(answer, StringComparison.Ordinal)));
        }

        string Input(string key) => (string)box.Find(key)!["acpSubmission"]!["messageId"]!;
        string Entry(string name) => Path.GetFullPath((name == "claude-acp" ? claude : codex)!);
        ProcessLab Prepare(string agent, PilotCase fixture)
        {
            if (!scripted) return new ProcessLab(agent, fixture.Home, "", NativeProcessTrace(fixture.Home, Entry(agent), ""));
            var service = fixture.Prepare(agent);
            File.WriteAllText(Path.Combine(fixture.Home, "steering"), agent == "codex-acp" ? "chunk" : "ack-first");
            return service;
        }
    }
}
