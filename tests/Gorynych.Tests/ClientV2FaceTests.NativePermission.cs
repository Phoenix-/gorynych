using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativePermissionRejoinCannotRenewCreationInput(string name, bool foreground)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, keys: true, process: true);
        await using (var first = await lab.Connect(ct))
        {
            await lab.Create(first, ct);
            await lab.Active(1, ct);
            if (foreground)
                await lab.State("requires_action");
            else
            {
                await lab.Emit(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}"""));
                await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"shell"}]}"""));
            }
            await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["state"] == "requires_action" ||
                r["background"] is JsonArray { Count: > 0 }), "owner work is visible").WaitAsync(ct);
        }
        await lab.Active(0, ct);
        Assert.IsTrue(lab.Feed.HasNativeWork);
        Assert.AreEqual(!foreground, lab.Feed.HasBackgroundWork);
        Assert.AreEqual(foreground ? 1 : 0, lab.Feed.UsersOutsideBackground);
        Assert.AreEqual(1, lab.Feed.Users);
        await using (var second = await lab.Connect(ct))
        {
            var resumed = await second.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct);
            await lab.Active(1, ct);
            Assert.AreEqual(0, lab.Resumes);
            Assert.AreEqual(1, second.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            Assert.IsTrue(second.Rows.Any(r => (string?)r["state"] == "requires_action" ||
                r["background"] is JsonArray { Count: > 0 }));
            await lab.State("idle");
            await LinkHarness.Until(() => !lab.Feed.HasNativeWork, "source cleared the hold").WaitAsync(ct);
            Assert.IsFalse(second.Rows.Any(r => r["exitStatus"] is not null));
            lab.Answer = async (_, _) =>
            {
                await lab.State("idle");
                return new JsonObject { ["messageId"] = "unexpected" };
            };
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(second, "prior-key", ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                second.Rpc.SendRequestAsync("session/prompt", Prompt("not the creator"), ct));
            Assert.AreEqual("read-only", (string?)resumed?["_meta"]?["gorynych/interactivity"]);
            Assert.IsEmpty(lab.Calls);
            lab.NoJournal();
        }
        await lab.Active(0, ct);
        await LinkHarness.Until(() => lab.Feed.Users == 0, "source idle").WaitAsync(ct);
    }

    [TestMethod]
    [DataRow("codex-acp", "tool_call", "no", "no")]
    [DataRow("claude-acp", "command", "no", "no")]
    [DataRow("codex-acp", "command", "invisible", null)]
    [DataRow("claude-acp", "tool_call", "allow_always", null)]
    public async Task NativePermissionPreservesTheQuestionAndFiltersAnswers(string name, string kind, string option,
        string? selected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true);
        await using var first = await lab.Connect(ct);
        JsonNode? seen = null;
        first.Rpc.RequestHandler = (req, token) =>
        {
            seen = req.Params;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option },
            });
        };
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        var request = FollowRow("""
            {"title":"Inspect example?","description":"The report stays local.",
             "options":[{"optionId":"no","name":"Reject once","kind":"reject_once"},
                        {"optionId":"allow_always","name":"Persistent","kind":"allow_always"}]}
            """);
        request["sessionId"] = Session;
        request["subject"] = kind == "command" ? new JsonObject
        {
            ["type"] = "command", ["command"] = "example --report", ["cwd"] = lab.Dir,
            ["toolCallId"] = "inspect", ["terminalId"] = "info",
        } : FollowRow("""{"type":"tool_call","toolCall":{"toolCallId":"inspect","title":"Inspector","kind":"read"}}""");
        var answer = await lab.Source!.SendRequestAsync("session/request_permission", request, ct);
        Assert.IsNotNull(seen);
        Assert.AreEqual("Inspect example?", (string?)seen["title"]);
        Assert.AreEqual("The report stays local.", (string?)seen["description"]);
        Assert.IsTrue(JsonNode.DeepEquals(request["subject"], seen["subject"]));
        Assert.IsNull(seen["toolCall"]);
        Assert.HasCount(1, seen["options"]!.AsArray());
        Assert.AreEqual("no", (string?)seen["options"]![0]!["optionId"]);
        Assert.AreEqual(selected is null ? "cancelled" : "selected", (string?)answer?["outcome"]?["outcome"]);
        Assert.AreEqual(selected, (string?)answer?["outcome"]?["optionId"]);
        CollectionAssert.AreEqual(new[] { "idle" }, first.Rows.Where(r => r["state"] is not null)
            .Select(r => (string)r["state"]!).ToArray());
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", "gap")]
    [DataRow("claude-acp", "gap")]
    [DataRow("codex-acp", "idle")]
    [DataRow("claude-acp", "idle")]
    public async Task NativePermissionForegroundCanEndWithoutAReader(string name, string stop)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true);
        await using (var first = await lab.Connect(ct))
        {
            await FollowLab.Open(first, ct);
            await lab.Active(1, ct);
            await lab.Emit(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}"""));
            await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[{"type":"terminal","terminalId":"shell"}]}"""));
            await LinkHarness.Until(() => first.Rows.Any(r => r["background"] is JsonArray { Count: 1 }) &&
                lab.Feed.Users == 1, "one hold for both kinds of activity").WaitAsync(ct);
            Assert.AreEqual(1, lab.Feed.UsersOutsideBackground);
            Assert.IsTrue(lab.Feed.HasBackgroundWork);
            await lab.State("running");
            await LinkHarness.Until(() => !lab.Feed.HasBackgroundWork, "foreground remains").WaitAsync(ct);
        }
        await lab.Active(0, ct);
        Assert.IsTrue(lab.Feed.HasNativeWork);
        Assert.IsFalse(lab.Feed.HasBackgroundWork);
        await using var next = await lab.Connect(ct);
        if (stop == "gap")
        {
            lab.Ingress.Forget(Session);
            // The first pull invalidates the opening. The next reader cannot
            // start a competing resume on a route with no known terminal.
            for (int i = 0; i != 2; ++i)
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(next, ct));
            Assert.IsEmpty(next.Rows);
            Assert.AreEqual(1, lab.Resumes);
            Assert.IsTrue(lab.Feed.HasNativeWork);
            lab.Host.MarkClosed(Session, lab.Route.Rpc);
        }
        else
        {
            await lab.State("idle");
            await LinkHarness.Until(() => !lab.Feed.HasNativeWork, "source idle").WaitAsync(ct);
            await FollowLab.Open(next, ct);
            await lab.Active(1, ct);
            Assert.AreEqual(2, lab.Resumes);
        }
        await LinkHarness.Until(() => lab.Feed.Users == 0, "route released").WaitAsync(ct);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativePermissionExplicitCloseWithdrawsBeforeIdle(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true);
        await using var reader = await lab.Connect(ct);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.Rpc.RequestHandler = async (req, token) =>
        {
            reached.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { withdrawn.TrySetResult(); }
            return null;
        };
        await FollowLab.Open(reader, ct);
        await lab.Active(1, ct);
        await lab.State("requires_action");
        await LinkHarness.Until(() => reader.Rows.Any(r => (string?)r["state"] == "requires_action"),
            "agent blocked").WaitAsync(ct);
        var request = FollowRow("""
            {"title":"Inspect example?","subject":{"type":"tool_call","toolCall":{"toolCallId":"review"}},
             "options":[{"optionId":"no","name":"Reject once","kind":"reject_once"}]}
            """);
        request["sessionId"] = Session;
        var upstream = lab.Source!.SendRequestAsync("session/request_permission", request, ct);
        await reached.Task.WaitAsync(ct);
        var closing = FollowLab.Close(reader, ct);
        await withdrawn.Task.WaitAsync(ct);
        Assert.AreEqual("cancelled", (string?)(await upstream.WaitAsync(ct))?["outcome"]?["outcome"]);
        Assert.IsFalse(closing.IsCompleted);
        await lab.State("idle");
        await closing.WaitAsync(ct);
        Assert.AreEqual("idle", (string?)reader.Rows.Last()["state"]);
        Assert.IsFalse(reader.Rpc.IsClosed);
        Assert.IsEmpty(lab.Feed.Clients());
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("duplicate-option")]
    [DataRow("ambiguous")]
    [DataRow("relative")]
    [DataRow("other")]
    [DataRow("unknown")]
    [DataRow("no-reject")]
    public async Task NativePermissionRefusesAnUnsafeQuestion(string fault)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", process: true);
        await using var reader = await lab.Connect(ct);
        int asked = 0;
        reader.Rpc.RequestHandler = (req, token) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<JsonNode?>(FollowRow("""{"outcome":{"outcome":"selected","optionId":"no"}}"""));
        };
        await FollowLab.Open(reader, ct);
        await lab.Active(1, ct);
        var request = FollowRow("""
            {"title":"Inspect example?","subject":{"type":"tool_call","toolCall":{"toolCallId":"review"}},
             "options":[{"optionId":"no","name":"Reject once","kind":"reject_once"}]}
            """);
        request["sessionId"] = Session;
        switch (fault)
        {
            case "duplicate-option":
                request["options"]!.AsArray().Add(FollowRow("""{"optionId":"no","name":"Allow","kind":"allow_always"}"""));
                break;
            case "ambiguous": request["toolCall"] = FollowRow("""{"toolCallId":"another"}"""); break;
            case "relative": request["subject"] = FollowRow("""{"type":"command","command":"example","cwd":"."}"""); break;
            case "other": request["sessionId"] = "not-open"; break;
            case "unknown": request["subject"]!["type"] = "unrecognized"; break;
            case "no-reject": request["options"]![0]!["kind"] = "allow_once"; break;
        }
        var result = await lab.Source!.SendRequestAsync("session/request_permission", request, ct);
        Assert.AreEqual("cancelled", (string?)result?["outcome"]?["outcome"]);
        Assert.AreEqual(0, asked);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", "idle")]
    [DataRow("claude-acp", "idle")]
    [DataRow("codex-acp", "requires_action")]
    [DataRow("claude-acp", "requires_action")]
    [DataRow("codex-acp", "running")]
    [DataRow("claude-acp", "running")]
    public async Task NativePermissionOutlivesItsLastReader(string name, string foreground)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonNode?> upstream;
        int copies = 0;
        await using (var first = await lab.Connect(ct))
        {
            first.Rpc.RequestHandler = async (request, token) =>
            {
                if (request.Method == "session/request_permission") reached.TrySetResult();
                Interlocked.Increment(ref copies);
                await Task.Delay(Timeout.Infinite, token);
                return null;
            };
            await FollowLab.Open(first, ct);
            await lab.Active(1, ct);
            if (foreground != "idle") await lab.State("running");
            await lab.Emit(FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"review","title":"Review","status":"pending"}"""));
            if (foreground == "requires_action") await lab.State(foreground);
            await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["toolCallId"] == "review") &&
                first.Rows.Any(r => (string?)r["state"] == foreground), "first reader saw pending tool").WaitAsync(ct);
            var prompt = FollowRow("""
                {"title":"Review","subject":{"type":"tool_call","toolCall":{"toolCallId":"review"}},
                 "options":[{"optionId":"no","name":"Reject once","kind":"reject_once"}]}
                """);
            prompt["sessionId"] = Session;
            upstream = lab.Source!.SendRequestAsync("session/request_permission", prompt, ct);
            await reached.Task.WaitAsync(ct);
        }
        // End the RPC connection, not the ACP session. Nobody has chosen
        // an answer and the original host and adapter still own the request.
        await lab.Active(0, ct);
        Assert.IsFalse(upstream.IsCompleted);
        await using var next = await lab.Connect(ct);
        var pending = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        next.Rpc.RequestHandler = (req, token) =>
        {
            Interlocked.Increment(ref copies);
            pending.TrySetResult(req.Params);
            return Task.FromResult<JsonNode?>(FollowRow("""{"outcome":{"outcome":"selected","optionId":"no"}}"""));
        };
        await FollowLab.Open(next, ct);
        Assert.AreEqual("review", (string?)(await pending.Task.WaitAsync(ct))?["subject"]?["toolCall"]?["toolCallId"]);
        Assert.AreEqual("no", (string?)(await upstream.WaitAsync(ct))?["outcome"]?["optionId"]);
        Assert.AreEqual(2, copies);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsEmpty(lab.Calls);
        var snapshot = next.Rows.ToArray();
        int tool = Array.FindIndex(snapshot, r => (string?)r["toolCallId"] == "review");
        int marker = Array.FindIndex(snapshot, r => (string?)r["sessionUpdate"] == "replay_complete");
        int waiting = Array.FindIndex(snapshot, r => (string?)r["state"] == foreground);
        Assert.IsTrue(tool >= 0 && tool < marker && marker < waiting);
        await lab.Emit(FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"review","status":"failed"}"""));
        if (foreground != "idle") await lab.State("idle");
        await LinkHarness.Until(() => next.Rows.Any(r => (string?)r["status"] == "failed") &&
            (string?)next.Rows.Last(r => r["state"] is not null)["state"] == "idle", "answer settled").WaitAsync(ct);
        lab.NoJournal();
    }
}
