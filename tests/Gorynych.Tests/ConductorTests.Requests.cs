using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

/// <summary>An agent's request goes to every client that takes requests; the first answer settles it (docs/service-protocol.md, "Agent requests").</summary>
public sealed partial class ConductorTests
{
    static RequestPermissionRequest Approval(string sessionId) => new()
    {
        SessionId = sessionId,
        ToolCall = new ToolCallUpdate { ToolCallId = "t1", Title = "Run tests" },
        Options =
        [
            new PermissionOption { OptionId = "yes", Name = "Allow", Kind = PermissionOptionKind.AllowOnce },
            new PermissionOption { OptionId = "no", Name = "Reject", Kind = PermissionOptionKind.RejectOnce },
        ],
    };

    /// <summary>An agent that asks one approval in its turn; <paramref name="withdraw"/> withdraws it.</summary>
    static ScriptedAdapter Asking(TaskCompletionSource<RequestPermissionOutcome> answered, TaskCompletionSource asked, CancellationToken withdraw = default) =>
        Echo(onPrompt: async (agent, p, ct) =>
        {
            var pending = agent.Rpc.RequestAsync<RequestPermissionRequest, RequestPermissionResponse>(AcpMethods.Client.SessionRequestPermission, Approval(p.SessionId),
                CancellationTokenSource.CreateLinkedTokenSource(ct, withdraw).Token);
            asked.TrySetResult();
            try { answered.TrySetResult((await pending).Outcome); }
            catch (OperationCanceledException) { answered.TrySetCanceled(); }
        });

    static async Task<string> NewSessionAsync(TestClient client) =>
        (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, New("fake"))).SessionId;

    static Task ResumeAsync(TestClient client, string sessionId) =>
        client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, AcpJson.ToNode(new ResumeSessionRequest { SessionId = sessionId, Cwd = Path.GetTempPath() }));

    static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.IsTrue(done(), $"timed out waiting for {what}");
    }

    static int ApprovalsOf(TestClient client) { lock (client.Approvals) return client.Approvals.Count; }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AnApproval_GoesToEveryClient_TheFirstAnswerWins_TheOthersAreWithdrawn_AndALateAnswerIsIgnored(int count)
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        var clients = new List<TestClient>();
        var decisions = new List<TaskCompletionSource<RequestPermissionOutcome>>();
        for (var i = 0; i < count; i++)
        {
            var client = await TestClient.ConnectAsync(conductor, $"client-{i}");
            var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Approve = _ => decision.Task;
            clients.Add(client);
            decisions.Add(decision);
        }
        try
        {
            var sessionId = await NewSessionAsync(clients[0]);
            foreach (var other in clients.Skip(1)) await ResumeAsync(other, sessionId);
            var prompting = clients[0].Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, Prompt(sessionId, "go"));
            await asked.Task.WaitAsync(Wait);
            await Until(() => clients.All(c => ApprovalsOf(c) == 1), "every client has the approval");

            // The last one answers first: it settles the approval, and each other client's copy is withdrawn.
            decisions[^1].SetResult(new SelectedPermissionOutcome { OptionId = "no" });
            Assert.AreEqual("no", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId);
            await Until(() => clients.Take(count - 1).All(c => c.Withdrawn == 1), "the others' copies withdrawn ($/cancel_request)");
            Assert.AreEqual(0, clients[^1].Withdrawn, "not the copy that was answered");

            // An answer that comes after changes nothing.
            decisions[0].SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
            await prompting.WaitAsync(Wait);
            Assert.AreEqual("no", ((SelectedPermissionOutcome)answered.Task.Result).OptionId);
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnApprovalTheAgentWithdraws_IsWithdrawnFromEveryClient()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        using var withdraw = new CancellationTokenSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked, withdraw.Token));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        first.Approve = second.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1 && ApprovalsOf(second) == 1, "both have it");

        withdraw.Cancel();
        await Until(() => first.Withdrawn == 1 && second.Withdrawn == 1, "withdrawn from both");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientThatGoes_LosesItsCopy_AndTheOtherAnswers()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        second.Approve = _ => decision.Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1 && ApprovalsOf(second) == 1, "both have it");

        await first.DisposeAsync(); // its window closes unanswered
        await Task.Delay(100);
        Assert.IsFalse(answered.Task.IsCompleted, "a client going is no answer");
        decision.SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientThatAttachesWhileAnApprovalWaits_GetsIt_AfterItsReplay_AndMayAnswerIt()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        first.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var sessionId = await NewSessionAsync(first);
        _ = first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await asked.Task.WaitAsync(Wait);
        await Until(() => ApprovalsOf(first) == 1, "the first has it");

        await using var late = await TestClient.ConnectAsync(conductor, "late");
        var updatesBefore = 0;
        late.Approve = _ =>
        {
            lock (late.Updates) updatesBefore = late.Updates.Count;
            return Task.FromResult<RequestPermissionOutcome>(new SelectedPermissionOutcome { OptionId = "yes" });
        };
        await late.Rpc.SendRequestAsync(AcpMethods.Agent.SessionLoad,
            AcpJson.ToNode(new LoadSessionRequest { SessionId = sessionId, Cwd = Path.GetTempPath(), McpServers = [] }));
        Assert.AreEqual("yes", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId, "the late one answered");
        Assert.IsTrue(updatesBefore > 0, "after its replay");
        await Until(() => first.Withdrawn == 1, "the first one's copy withdrawn");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AFormGoesToEveryClientThatShowsForms_NotToOneThatDoesNot_AndTheFirstAnswerWins()
    {
        var content = new TaskCompletionSource<string>();
        var adapter = Echo(onPrompt: async (agent, p, ct) =>
        {
            var r = await agent.Rpc.RequestAsync<CreateElicitationRequest, CreateElicitationResponse>(AcpMethods.Client.ElicitationCreate, new ElicitationFormMode
            {
                Message = "Which color?", SessionId = p.SessionId,
                RequestedSchema = new ElicitationSchema
                {
                    Type = ElicitationSchemaType.Object,
                    Properties = new() { ["q1"] = new StringPropertySchema { OneOf = [new EnumOption { Const = "Red", Title = "Red" }, new EnumOption { Const = "Blue", Title = "Blue" }] } },
                },
            }, ct);
            content.TrySetResult((string)((ElicitationAcceptAction)r).Content!["q1"]!);
        });
        await using var conductor = TestDirs.Conductor(TestDirs.New(), adapter);
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        await using var plain = await TestClient.ConnectAsync(conductor, "plain", forms: false);
        var filled = new TaskCompletionSource();
        first.Fill = form => { filled.Task.Wait(Wait); return new ElicitationAcceptAction { Content = new() { ["q1"] = "Red" } }; };
        second.Fill = _ =>
        {
            // Filled once the first client shows it too.
            SpinWait.SpinUntil(() => { lock (first.Forms) return first.Forms.Count == 1; }, Wait);
            return new ElicitationAcceptAction { Content = new() { ["q1"] = "Blue" } };
        };
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        await ResumeAsync(plain, sessionId);

        await plain.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, Prompt(sessionId, "go")).WaitAsync(Wait);
        Assert.AreEqual("Blue", await content.Task.WaitAsync(Wait), "the first answer");
        Assert.AreEqual(1, first.Forms.Count, "both form clients had it");
        Assert.AreEqual(1, second.Forms.Count);
        Assert.AreEqual(0, plain.Forms.Count + ApprovalsOf(plain), "the plain client, while a form client is there, nothing");
        await Until(() => first.Withdrawn == 1, "the other copy withdrawn");
        filled.SetResult();
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientThatLeavesTheSessionButStaysConnected_KeepsItsCopy_AndItsAnswerCounts()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Approve = _ => decision.Task;
        second.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1 && ApprovalsOf(second) == 1, "both have it");

        // The first leaves the session (as a session being deleted detaches its clients) but is still connected.
        try { await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId }).WaitAsync(Wait); }
        catch (JsonRpcException) { } // the agent may not close sessions: the client is detached all the same
        await Task.Delay(100);
        Assert.AreEqual(0, first.Withdrawn, "its card stays");
        decision.SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId, "and its answer counts");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ASessionDeletedWhileACopyIsOut_TakesItsAnswer_WithoutSpinning()
    {
        var claude = new LifecycleAgent("claude", canDelete: false);
        var outcome = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        claude.DuringPrompt = async (agent, sid) => outcome.TrySetResult(await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, AcpJson.ToNode(Approval(sid))));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "spin-test" }, [claude.Adapter]);
        await using var zed = await TestClient.ConnectAsync(conductor, "zed");
        await using var other = await TestClient.ConnectAsync(conductor, "other", forms: false);
        var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        zed.Approve = _ => decision.Task; // its person has not answered yet
        var sessionId = (string)(await zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew, new JsonObject { ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray() }))!["sessionId"]!;
        var feed = conductor.Feed(sessionId);
        _ = zed.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(zed) == 1, "Zed has it");

        // Deleted elsewhere: the copy out still takes an answer, and the wait does not turn on its own meanwhile.
        try { await other.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = sessionId }).WaitAsync(Wait); }
        catch (JsonRpcException) { } // an agent that cannot delete: the service forgets the session all the same
        await Until(() => feed.Retired, "the session gone");
        await Task.Delay(100);
        var turns = feed.AskTurns;
        await Task.Delay(500);
        Assert.IsTrue(feed.AskTurns - turns < 5, $"the wait turned {feed.AskTurns - turns} times in half a second");
        decision.SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", (string?)(await outcome.Task.WaitAsync(Wait))?["outcome"]?["optionId"]);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientsCancelled_DropsOnlyItsCopy_AndAnotherClientsAnswerSettlesIt()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first lets it go (a tab closed): cancelled, though it cancelled no turn.
        first.Approve = _ => Task.FromResult<RequestPermissionOutcome>(new RequestPermissionOutcomeCancelled());
        second.Approve = _ => decision.Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1 && ApprovalsOf(second) == 1, "both have it");
        await Task.Delay(200);
        Assert.IsFalse(answered.Task.IsCompleted, "a client's cancelled settles nothing");
        decision.SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientsCancelOfTheTurn_AnswersItCancelled_ForEveryClient()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        first.Approve = second.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1 && ApprovalsOf(second) == 1, "both have it");

        await second.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = sessionId });
        Assert.IsInstanceOfType<RequestPermissionOutcomeCancelled>(await answered.Task.WaitAsync(Wait), "the turn's cancel answers it");
        await Until(() => first.Withdrawn == 1 && second.Withdrawn == 1, "every copy withdrawn");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AClientThatAttachesAgain_GetsANewCopy_AfterItsReplay()
    {
        var answered = new TaskCompletionSource<RequestPermissionOutcome>();
        var asked = new TaskCompletionSource();
        await using var conductor = TestDirs.Conductor(TestDirs.New(), Asking(answered, asked));
        await using var first = await TestClient.ConnectAsync(conductor, "first");
        await using var second = await TestClient.ConnectAsync(conductor, "second");
        var decisions = new List<TaskCompletionSource<RequestPermissionOutcome>>();
        first.Approve = _ =>
        {
            var decision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (decisions) decisions.Add(decision);
            return decision.Task;
        };
        second.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task;
        var sessionId = await NewSessionAsync(first);
        await ResumeAsync(second, sessionId);
        _ = second.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, AcpJson.ToNode(Prompt(sessionId, "go")));
        await Until(() => ApprovalsOf(first) == 1, "the first has it");

        // It closes the session and resumes it on the same connection: asked again under a new ID, the old copy withdrawn.
        try { await first.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = sessionId }).WaitAsync(Wait); }
        catch (JsonRpcException) { }
        await ResumeAsync(first, sessionId);
        await Until(() => ApprovalsOf(first) == 2 && first.Withdrawn == 1, "a new copy, the old one withdrawn");
        lock (decisions) decisions[1].SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", ((SelectedPermissionOutcome)await answered.Task.WaitAsync(Wait)).OptionId);
    }
}
