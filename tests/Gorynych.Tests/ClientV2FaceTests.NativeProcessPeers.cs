using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPeersPassOneAssignmentOverStdio(string parent) => RunNativePeersAsync(parent);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPeersWaitForInputAndRecoverLostReceipts(string parent) =>
        RunNativePeersAsync(parent, disrupt: true);

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessPeersLive()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_PAIR") is not ("codex-acp" or "claude-acp") ||
            Environment.GetEnvironmentVariable("GORYNYCH_CLAUDE_PROCESSING_ENTRY") is not { Length: > 0 } claude ||
            Environment.GetEnvironmentVariable("GORYNYCH_CODEX_DIALOGUE_ENTRY") is not { Length: > 0 } codex)
        {
            Assert.Inconclusive("Requires an explicit live parent, both adapter entries and GORYNYCH_LIVE=1.");
            return;
        }
        await RunNativePeersAsync(Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_PAIR")!, claude, codex,
            editors: Environment.GetEnvironmentVariable("GORYNYCH_TEST_PEER_WINDOWS") is { Length: > 0 });
    }


    [TestMethod, DoNotParallelize]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task NativeProcessPeersRecheckEachCreatorAtDispatch(bool loseParent, bool atCommit)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var db = MailDb();
        var box = new MailboxStore(db);
        var reports = new ReportStore(TestDirs.New(), sqliteDatabase: db);
        const string task = "one authorized message";
        await using var a = Fresh("claude-acp");
        await using var b = Fresh("codex-acp");
        await a.StartAsync("new", ct);
        await b.StartAsync("new", ct);
        await using var first = await a.ClientAsync("new", false, ct);
        await using var second = await b.ClientAsync("new", false, ct);
        var parent = new NativePeerCoordinator.Creator("claude-acp", a.Pipe, first.Rpc);
        var child = new NativePeerCoordinator.Creator("codex-acp", b.Pipe, second.Rpc);
        await using var client = new NativePeerCoordinator(parent, child, box, reports);
        var message = new JsonObject
        {
            ["sessionId"] = b.Root, ["text"] = task,
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = parent.Token,
                [GorynychProtocol.MetaMessageRequestId] = Guid.NewGuid().ToString("N") },
        };
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        await parent.NewAsync(a.Workspace, exe, client.Pipe, ct);
        await a.CheckHostAsync(first, 1, ct);
        await child.NewAsync(b.Workspace, exe, client.Pipe, ct);
        await b.CheckHostAsync(second, 1, ct);
        await Denied(message); // both responses exist, no authority yet
        client.Authorize(task);
        foreach (var impostor in new[] { child.Token, "expired" })
        {
            var wrong = message.DeepClone().AsObject();
            wrong["_meta"]![GorynychProtocol.MetaPeerToken] = impostor;
            await Denied(wrong);
        }
        Assert.IsNull(client.AssignmentId);
        var receipt = await client.RequestAsync(GorynychProtocol.MethodSendMessage, message, ct);
        Assert.IsTrue(JsonNode.DeepEquals(receipt, await client.RequestAsync(GorynychProtocol.MethodSendMessage, message, ct)));
        Assert.HasCount(1, box.Read(child.Address!.Participant, 0, 5, true));
        var id = client.AssignmentId!;
        var previously = loseParent ? a : b;
        await using var observer = await previously.ClientAsync("new", false, ct, requests: false);
        await observer.Resume(previously.Root, ct);
        var lost = loseParent ? first : second;
        if (atCommit)
            box.SqliteForTests.AfterCommitForTests = () => lost.Rpc.DisposeAsync().AsTask().GetAwaiter().GetResult();
        else await lost.Rpc.DisposeAsync();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.DeliverAsync(false, ct));
        await Denied(message);
        await using var replacement = await previously.ClientAsync("new", false, ct);
        await replacement.Resume(previously.Root, ct);
        await Denied(message);
        Assert.IsFalse(loseParent ? parent.Active : child.Active);
        Assert.IsFalse((bool?)box.Find(id)!["delivered"] == true);
        Assert.AreEqual(atCommit, MailboxStore.AcpClaimOf(box.Find(id)!) is not null);
        Assert.IsEmpty(reports.List(parent.Address!.Participant).Items);
        await b.StopAsync(false);
        await a.StopAsync(false);
        foreach (var lab in new[] { a, b })
        {
            Assert.IsEmpty(lab.Calls("session/prompt"));
            lab.CheckDisk(id, task, parent.Token, child.Token);
        }

        Task Denied(JsonObject input) => Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            client.RequestAsync(GorynychProtocol.MethodSendMessage, input, ct));

        static ProcessLab Fresh(string name)
        {
            var home = TestDirs.New();
            var root = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(home, "root.txt"), root);
            File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
            return new ProcessLab(name, home, root);
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPeersWithdrawOnLaterCommandChange(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var home = TestDirs.New();
        var root = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(home, "root.txt"), root);
        File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
        File.WriteAllText(Path.Combine(home, "later-commands"), "");
        await using var lab = new ProcessLab(name, home, root);
        await lab.StartAsync("new", ct);
        await using var creator = await lab.ClientAsync("new", false, ct);
        await creator.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray(),
        }, ct);
        await lab.CheckHostAsync(creator, 1, ct);
        var box = new MailboxStore(MailDb());
        var route = new NativeMailRoute(MailTo(name, "parent"), MailTo(name, root));
        var seq = (long)route.Accept(box, "wait", "waiting for permission")["sequence"]!;
        await using var early = await NativeMailboxOpening.OpenAsync(box, route, MailMachine, lab.Pipe, ct);
        try { Assert.IsTrue(early.Approve("wait", seq)); }
        finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
        await LinkHarness.Until(() => early.Withdrawn, "late command update", 10000).WaitAsync(ct);
        Assert.IsNull(await early.SubmitHeadAsync(ct));
        Assert.IsNull(box.Find("wait")!["started"]);
        await using var fresh = await NativeMailboxOpening.OpenAsync(box, route, MailMachine, lab.Pipe, ct);
        Assert.IsTrue(fresh.Approve("wait", seq));
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        lab.CheckDisk("waiting for permission");
    }

    static void RestrictPermissions(ProcessReader user, NativePeerCoordinator.Creator peer, string[] tools)
    {
        user.Rpc.RequestHandler = (req, _) =>
        {
            if (req.Method != "session/request_permission")
                throw new JsonRpcException(JsonRpcException.MethodNotFound, "No client action in this experiment.");
            var args = req.Params;
            var subject = args?["subject"]?["toolCall"]?["_meta"]?["claudeCode"];
            var tool = (string?)subject?["toolName"];
            var grant = peer.Active && peer.Address!.Root == (string?)args?["sessionId"] &&
                subject?["parentToolUseId"] is null && tools.Any(name => tool == $"mcp__{peer.Server}__{name}") &&
                (subject?["mcpServer"] is null || (string?)subject["mcpServer"]?["name"] == peer.Server);
            var choice = grant && args?["options"] is JsonArray options
                ? options.FirstOrDefault(o => (string?)o?["kind"] == "allow_once")?["optionId"] : null;
            Console.WriteLine($"MCP permission for {peer.Server} allow_once={choice is not null}");
            var result = choice is null ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = choice.DeepClone() };
            return Task.FromResult<JsonNode?>(new JsonObject { ["outcome"] = result });
        };
    }

    static async Task RunNativePeersAsync(string parentAgent, string? claude = null, string? codex = null,
        bool disrupt = false, bool editors = false)
    {
        var scripted = claude is null && codex is null;
        var windows = editors ? PeerWindows.Requested(parentAgent) : null;
        var workspace = windows?.Workspace;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(windows is not null ? 25 : scripted ? 2 : 6));
        var ct = limit.Token;
        var childAgent = parentAgent == "claude-acp" ? "codex-acp" : "claude-acp";
        var parentHome = TestDirs.New();
        var childHome = TestDirs.New();
        var parentRoot = Guid.NewGuid().ToString();
        var childRoot = Guid.NewGuid().ToString();
        Console.WriteLine($"parent={parentAgent} at {parentHome} child={childAgent} at {childHome}");
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        var db = MailDb();
        var directory = TestDirs.New();
        var box = new MailboxStore(db);
        var reports = new ReportStore(directory, sqliteDatabase: db);
        var left = Random.Shared.Next(20, 50);
        var right = Random.Shared.Next(10, 40);
        var word = "PAIR" + Guid.NewGuid().ToString("N")[..6];
        var answer = word + "-" + (left + right);
        var body = $"Compute {left} + {right}. Read this assignment with read_assignment. " +
            $"Use update_assignment with outcome completed and the result as summary. " +
            $"Then reply only {word}-SUM replacing SUM with the number. No other tools.";
        await using var a = Prepare(parentAgent, parentHome, parentRoot);
        await using var b = Prepare(childAgent, childHome, childRoot);
        await using var liveEditors = windows is null ? null : new PeerWindows.Lifetime(windows, "new");
        await a.StartAsync("new", ct);
        await b.StartAsync("new", ct);
        await using var parent = await a.ClientAsync("new", false, ct);
        await using var child = await b.ClientAsync("new", false, ct);
        var leftPeer = new NativePeerCoordinator.Creator(parentAgent, a.Pipe, parent.Rpc);
        var rightPeer = new NativePeerCoordinator.Creator(childAgent, b.Pipe, child.Rpc);
        if (!scripted)
        {
            body = $"Use only MCP server {rightPeer.Server}. " + body;
            RestrictPermissions(parent, leftPeer, ["send_message", "read_report"]);
            RestrictPermissions(child, rightPeer, ["read_assignment", "update_assignment"]);
        }
        var taskWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var noticeWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sends = 0, updates = 0;
        await using var coordinator = new NativePeerCoordinator(leftPeer, rightPeer, box, reports)
        {
            BeforeReceiptForTests = disrupt ? method => method switch
            {
                GorynychProtocol.MethodSendMessage => Interlocked.Increment(ref sends) == 1,
                GorynychProtocol.MethodUpdateAssignment => Interlocked.Increment(ref updates) == 1,
                _ => false,
            } : null,
            WaitingForInputForTests = notice => (notice ? noticeWaiting : taskWaiting).TrySetResult(),
        };
        Assert.ThrowsExactly<JsonRpcException>(() => coordinator.Authorize(body));
        childRoot = await rightPeer.NewAsync(b.Workspace, exe, coordinator.Pipe, ct);
        await b.CheckHostAsync(child, 1, ct);
        Assert.ThrowsExactly<JsonRpcException>(() => coordinator.Authorize(body));
        parentRoot = await leftPeer.NewAsync(a.Workspace, exe, coordinator.Pipe, ct);
        await a.CheckHostAsync(parent, 1, ct);
        Console.WriteLine($"created parent={parentRoot} child={childRoot}");
        // Some new sessions emit no state until their first turn. Only
        // their creator may start it. The mail reader still requires idle.
        var setup = 0;
        if (!scripted && !child.Rows.Any(r => (string?)r["sessionUpdate"] == "state_update"))
        {
            await child.Rpc.SendRequestAsync("session/prompt", Prompt(
                "Isolated two-agent test. Reply only READY now. For the next assignment, use only the " +
                rightPeer.Server + " MCP tools read_assignment and update_assignment. No shell, no files.", childRoot), ct);
            await child.WaitForTurn(ct);
            setup = 1;
        }
        var childOffset = child.Routed.Count;
        var pair = new NativeMailRoute(leftPeer.Address!, rightPeer.Address!);
        var back = new NativeMailRoute(pair.Target, pair.Sender);
        var instruction = $"This is a user-authorized isolated messaging check. Use only the {leftPeer.Server} MCP server. " +
            $"Call send_message once with session_id {childRoot}, delivery queue and this exact text (no quotes):\n{body}\n" +
            "After acceptance reply only SENT and end this turn. When the report notification arrives in your next turn, " +
            "use read_report with the report ID and echo its result token. No other tools, shell, files or messages.";
        coordinator.Authorize(body);
        Assert.ThrowsExactly<JsonRpcException>(() => coordinator.Authorize(body));
        var reply = await parent.Rpc.SendRequestAsync("session/prompt", Prompt(instruction, parentRoot), ct);
        await parent.WaitForTurn(ct);
        Assert.IsNotNull(coordinator.AssignmentId, "No parent send_message.");
        var id = coordinator.AssignmentId;
        Assert.AreEqual(body, (string?)box.Find(id)!["text"]);
        var first = NativeMessages(parent.Rows);
        Assert.AreEqual(("user_message", (string)reply!["messageId"]!, instruction), first[0]);
        Assert.AreEqual("queued", (string?)box.FindAssignment(id, pair.Sender.Participant)!["delivery"]);
        Assert.IsNull(coordinator.ReportId);
        var parentOffset = parent.Routed.Count;
        await using var sendView = editors ? await PeerEditor.JoinAsync(a, "new", parentRoot, parent, ct) : null;
        await using var workView = editors ? await PeerEditor.JoinAsync(b, "new", childRoot, child, ct) : null;
        if (windows is not null)
        {
            windows.Describe("new", "parent", parentAgent, a, parentRoot);
            windows.Describe("new", "child", childAgent, b, childRoot);
            await windows.PauseAsync("new", "open", ct);
        }
        var attempt = await Dispatch(notice: false);
        Assert.AreEqual(id, attempt.Id);
        await LinkHarness.Until(() => child.Rows.Skip(childOffset).Any(TurnEnd), "child ended work turn", 90000).WaitAsync(ct);
        Assert.IsTrue(coordinator.TaskReads > 0, "No authenticated read_assignment.");
        var outcome = box.FindAssignment(id, pair.Target.Participant)!;
        Assert.AreEqual("completed", (string?)outcome["status"]);
        Assert.AreEqual(2L, (long?)outcome["revision"]);
        Assert.IsNull(coordinator.ReportId, "Completing an assignment must not publish the summary as the turn.");
        Assert.IsEmpty(reports.List(pair.Sender.Participant).Items);
        var result = coordinator.PublishTurn(child.Routed.Skip(childOffset));
        var retained = reports.Read(result, pair.Sender.Participant);
        StringAssert.Contains(retained.Text!, answer);
        if (scripted) Assert.AreNotEqual("explicit child outcome", retained.Text);
        Assert.AreEqual(0, coordinator.ReportReads);
        Assert.AreEqual(id, (string?)box.Find("report-" + result)!["replyTo"]);
        var notification = await Dispatch(notice: true);
        Assert.AreEqual("report-" + result, notification.Id);
        await LinkHarness.Until(() => parent.Rows.Skip(parentOffset).Any(TurnEnd), "parent received report", 90000).WaitAsync(ct);
        Assert.IsTrue(coordinator.ReportReads > 0, "No authenticated read_report.");
        Assert.IsTrue(NativeMessages(parent.Rows.Skip(parentOffset)).Any(m =>
            m.Kind == "agent_message" && m.Text.Contains(answer, StringComparison.Ordinal)));
        Assert.IsTrue(NativeMailboxEvidence.Matches(child.Routed, childRoot, Input(id), pair.Envelope(box.Find(id)!), false));
        Assert.IsTrue(NativeMailboxEvidence.Matches(parent.Routed.Skip(parentOffset), parentRoot, Input(notification.Id),
            back.Envelope(box.Find(notification.Id)!), false));
        Assert.AreEqual("retained", reports.GetReport(result).Status);
        if (disrupt)
        {
            Assert.AreEqual(2, sends); // original plus transport retry
            Assert.AreEqual(3, updates); // plus the explicit retry by the script
        }
        Console.WriteLine($"assignment={id} native={Input(id)} report={result} notice={Input(notification.Id)} " +
            $"taskReads={coordinator.TaskReads} reportReads={coordinator.ReportReads}");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => coordinator.DeliverAsync(false, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => coordinator.DeliverAsync(true, ct));
        coordinator.Revoke();
        if (editors)
        {
            await sendView!.CheckTurnAsync(parent, ct);
            await workView!.CheckTurnAsync(child, ct);
            if (windows is not null) await windows.PauseAsync("new", "done", ct);
            // A surviving stdio bridge can restart a service as it shuts down.
            await workView.DisposeAsync();
            await sendView.DisposeAsync();
        }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => coordinator.RequestAsync(GorynychProtocol.MethodReadReport,
            new JsonObject { ["reportId"] = result, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = leftPeer.Token } }, ct));
        await b.StopAsync(false);
        await a.StopAsync(false);
        if (scripted)
        {
            CollectionAssert.AreEqual(new[] { "-send_message", "-send_message", "-send_message", "+send_message",
                "-send_message", "-read_report", "+read_report" }, File.ReadAllLines(Path.Combine(parentHome, "tools.txt")));
            CollectionAssert.AreEqual(new[] { "-send_message", "+read_assignment", "-update_assignment", "-update_assignment",
                "+update_assignment", "+update_assignment", "-update_assignment" }, File.ReadAllLines(Path.Combine(childHome, "tools.txt")));
        }
        Assert.HasCount(2, a.Calls("session/prompt"));
        Assert.HasCount(1 + setup, b.Calls("session/prompt"));
        foreach (var lab in new[] { a, b })
        {
            if (editors) await PeerEditor.AssertStoppedAsync(lab, ct);
            Assert.IsEmpty(lab.Calls("session/cancel"));
            Assert.IsEmpty(lab.Calls("session/resume"));
            lab.CheckDisk(word, id, result, leftPeer.Token, rightPeer.Token);
        }
        var reopened = new MailboxStore(db);
        Assert.HasCount(2, reopened.Read(pair.Sender.Participant, 0, 5, false)
            .Concat(reopened.Read(pair.Target.Participant, 0, 5, false)).ToArray());
        Assert.IsTrue((bool)reopened.Find(id)!["delivered"]!);
        Assert.IsTrue((bool)reopened.Find(notification.Id)!["delivered"]!);
        Assert.AreEqual(retained.Text, new ReportStore(directory, sqliteDatabase: db).Read(result, pair.Sender.Participant).Text);

        // Replace the runtime and adapter host. The old MCP endpoint is not
        // offered to either resumed root. A read is not a request for work.
        if (editors)
            await Task.WhenAll(Cold(childAgent, childHome, childRoot, child, 1 + setup, id, pair),
                Cold(parentAgent, parentHome, parentRoot, parent, 2, notification.Id, back));
        else
        {
            await Cold(childAgent, childHome, childRoot, child, 1 + setup, id, pair);
            await Cold(parentAgent, parentHome, parentRoot, parent, 2, notification.Id, back);
        }

        async Task Cold(string agent, string home, string root, ProcessReader before, int sends,
            string key, NativeMailRoute route)
        {
            var entry = agent == "claude-acp" ? claude : codex;
            await using var lab = new ProcessLab(agent, home, root,
                scripted ? null : NativeProcessTrace(home, Path.GetFullPath(entry!), root), cwd: workspace);
            await using var coldEditors = windows is null ? null : new PeerWindows.Lifetime(windows, "read");
            await lab.StartAsync("read", ct);
            await using var original = await lab.ClientAsync("read", false, ct);
            await using var watcher = await lab.ClientAsync("read", false, ct, requests: false);
            await Task.WhenAll(original.Resume(root, ct), watcher.Resume(root, ct));
            await lab.CheckHostAsync(original, 1, ct);
            foreach (var reader in new[] { original, watcher })
            {
                Assert.IsTrue(NativeMailboxEvidence.Matches(reader.Routed, root, Input(key),
                    route.Envelope(reopened.Find(key)!), replay: true), "No matching input on native replay.");
                var replay = NativeMessages(reader.Rows.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete"));
                var expected = NativeMessages(before.Rows).Where(m => m.Kind == "user_message").ToArray();
                CollectionAssert.AreEqual(expected, replay.Where(m => m.Kind == "user_message").ToArray());
                Assert.IsTrue(replay.Any(m => m.Kind == "agent_message" && m.Text.Contains(answer, StringComparison.Ordinal)));
            }
            if (editors)
            {
                await using var view = await PeerEditor.JoinAsync(lab, "read", root, original, ct);
                if (windows is not null)
                {
                    var role = agent == parentAgent ? "parent" : "child";
                    windows.Describe("read", role, agent, lab, root);
                    await windows.PauseAsync("read", role, ct);
                }
            }
            if (scripted)
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    original.Rpc.SendRequestAsync("session/prompt", Prompt("not authorized", root), ct));
            await lab.StopAsync(false);
            if (editors) await PeerEditor.AssertStoppedAsync(lab, ct);
            Assert.AreEqual(0, lab.Calls("session/resume").Single()["params"]!["mcpServers"]!.AsArray().Count);
            Assert.HasCount(sends, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            lab.CheckDisk(word, id, result, leftPeer.Token, rightPeer.Token);
            var readers = windows is not null ? 4 : editors ? 3 : 2;
            Console.WriteLine($"cold {agent} users={sends} readers={readers} extraPrompt=0");
        }

        async Task<MailboxStore.AcpClaim> Dispatch(bool notice)
        {
            if (!disrupt) return await coordinator.DeliverAsync(notice, ct);
            var home = notice ? parentHome : childHome;
            var key = notice ? "report-" + coordinator.ReportId : id;
            File.WriteAllText(Path.Combine(home, "before-reply"), "");
            var pending = coordinator.DeliverAsync(notice, ct);
            try
            {
                var waiting = (notice ? noticeWaiting : taskWaiting).Task;
                var firstReady = await Task.WhenAny(waiting, pending).WaitAsync(TimeSpan.FromSeconds(25), ct);
                if (firstReady == pending) await pending;
                Assert.IsTrue(waiting.IsCompletedSuccessfully);
                var row = box.Find(key)!;
                Assert.IsNotNull(MailboxStore.AcpClaimOf(row));
                Assert.IsNull(row["acpSubmission"]!["messageId"]);
                Assert.IsFalse((bool?)row["delivered"] == true);
                Assert.AreEqual(0, notice ? coordinator.ReportReads : coordinator.TaskReads);
                Assert.IsFalse(pending.IsCompleted);
            }
            finally { File.WriteAllText(Path.Combine(home, "release"), ""); }
            return await pending;
        }

        string Input(string key) => (string)box.Find(key)!["acpSubmission"]!["messageId"]!;

        ProcessLab Prepare(string agent, string home, string root)
        {
            if (!scripted) return new ProcessLab(agent, home, root,
                NativeProcessTrace(home, Path.GetFullPath((agent == "claude-acp" ? claude : codex)!), ""), cwd: workspace);
            File.WriteAllText(Path.Combine(home, "root.txt"), root);
            File.WriteAllText(Path.Combine(home, "source.jsonl"), "");
            File.WriteAllText(Path.Combine(home, "pair.json"), new JsonObject
            {
                ["target"] = childRoot, ["body"] = body, ["answer"] = answer, ["cwd"] = workspace,
            }.ToJsonString());
            return new ProcessLab(agent, home, root, cwd: workspace) { ScriptedPeers = true };
        }
    }
}
