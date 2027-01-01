using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public async Task NativePermissionLossBetweenTheServiceAndAdapterBlocksTheWrite(string name, bool keyed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: keyed ? null : name, process: true, keys: keyed);
        await using var client = await lab.Connect(ct);
        if (keyed) await lab.Create(client, ct);
        else await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        lab.Answer = async (_, _) =>
        {
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "unexpected" };
        };
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        int submitted = 0;
        wire.HoldBackFromService(line => line.Contains("\"changed\""));
        wire.HoldBackFromLink(line =>
        {
            if (line.Contains("\"session/prompt\"") && Interlocked.Increment(ref submitted) == 1)
                lab.Ingress.Append(new(Session, null, FollowRow(
                    """{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"read-only"}}""")));
            return false;
        });
        try
        {
            Task sent = keyed ? NativeKeySend(client, "withdrawn", ct)
                : client.Rpc.SendRequestAsync("session/prompt", Prompt("withdrawn"), ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => sent.WaitAsync(ct));
            Assert.AreEqual(1, submitted);
            Assert.IsEmpty(lab.Calls);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativePermissionRechecksAccessAfterTheUserAnswers(string name, bool restored)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true);
        await using var client = await lab.Connect(ct);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Rpc.RequestHandler = (req, token) =>
        {
            shown.TrySetResult();
            return answer.Task.WaitAsync(token);
        };
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var request = FollowRow("""
            {"title":"Inspect example?","subject":{"type":"tool_call","toolCall":{"toolCallId":"review","title":"Review","kind":"read"}},
             "options":[{"optionId":"yes","name":"Allow once","kind":"allow_once"},{"optionId":"no","name":"Reject once","kind":"reject_once"}]}
            """);
        request["sessionId"] = Session;
        var pending = lab.Source!.SendRequestAsync("session/request_permission", request, ct);
        await shown.Task.WaitAsync(ct);
        await lab.Emit(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"read-only"}}"""));
        await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["_meta"]?["gorynych/interactivity"] == "read-only"),
            "access revoked").WaitAsync(ct);
        async Task RestoreAsync()
        {
            await lab.Emit(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"full"}}"""));
            await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["_meta"]?["gorynych/interactivity"] == "full"),
                "explicit restoration").WaitAsync(ct);
        }
        if (restored) await RestoreAsync();
        answer.TrySetResult(FollowRow("""{"outcome":{"outcome":"selected","optionId":"yes"}}"""));
        Assert.AreEqual("cancelled", (string?)(await pending.WaitAsync(ct))?["outcome"]?["outcome"]);
        Assert.IsEmpty(lab.Calls);
        if (!restored) await RestoreAsync();
        lab.Answer = async (_, _) =>
        {
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "fresh" };
        };
        var result = await client.Rpc.SendRequestAsync("session/prompt", Prompt("after restoration"), ct);
        Assert.AreEqual("fresh", (string?)result?["messageId"]);
        Assert.HasCount(1, lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", "viewer")]
    [DataRow("claude-acp", "viewer")]
    [DataRow("codex-acp", "resume")]
    [DataRow("claude-acp", "resume")]
    [DataRow("codex-acp", "update")]
    [DataRow("claude-acp", "update")]
    [DataRow("codex-acp", "created")]
    [DataRow("claude-acp", "created")]
    [DataRow("codex-acp", "created-update")]
    [DataRow("claude-acp", "created-update")]
    public async Task NativePermissionDoesNotGrantInputToAViewer(string name, string reason)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        bool created = reason is "created" or "created-update";
        await using var lab = new NativeSessionLab(name, existing: created ? null : name, process: true,
            viewer: reason == "viewer", keys: created);
        var locked = FollowRow("""
            {"gorynych/interactivity":"read-only","gorynych/interactivityReason":"Another writer holds the session."}
            """);
        if (reason == "resume") lab.ResumeMeta = locked;
        if (reason == "created") lab.Creating = (_, result) => result["_meta"] = locked;
        lab.Answer = async (_, _) =>
        {
            await lab.State("idle");
            return new JsonObject { ["messageId"] = "unexpected" };
        };
        await using var first = await lab.Connect(ct);
        int asked = 0;
        first.Rpc.RequestHandler = (req, token) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<JsonNode?>(FollowRow("""{"outcome":{"outcome":"selected","optionId":"yes"}}"""));
        };
        if (created) await lab.Create(first, ct);
        else await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        if (reason is "update" or "created-update")
        {
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "session_info_update", ["_meta"] = locked });
            await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["_meta"]?["gorynych/interactivity"] == "read-only"),
                "access changed on the wire").WaitAsync(ct);
        }

        // Even a client willing to approve everything cannot act on this connection.
        var request = FollowRow("""
            {"title":"Inspect example?","subject":{"type":"tool_call","toolCall":{"toolCallId":"review","title":"Review","kind":"read"}},
             "options":[{"optionId":"yes","name":"Allow once","kind":"allow_once"},{"optionId":"no","name":"Reject once","kind":"reject_once"}]}
            """);
        request["sessionId"] = Session;
        var answer = await lab.Source!.SendRequestAsync("session/request_permission", request, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
            first.Rpc.SendRequestAsync("session/prompt", Prompt("viewer test"), ct));
        if (created) await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(first, "viewer-key", ct));
        Assert.AreEqual("cancelled", (string?)answer?["outcome"]?["outcome"],
            $"questions shown={asked}, prompts dispatched={lab.Calls.Count}");
        Assert.AreEqual(0, asked);
        Assert.IsEmpty(lab.Calls);
        await using var second = await lab.Connect(ct);
        var result = await second.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct);
        Assert.AreEqual("read-only", (string?)result?["_meta"]?["gorynych/interactivity"]);
        if (reason != "viewer")
            Assert.AreEqual("Another writer holds the session.", (string?)result?["_meta"]?["gorynych/interactivityReason"]);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativePermissionViewerCloseRequiresTheObservedIdlePosition(string name, bool background)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true, viewer: true);
        await using var viewer = await lab.Connect(ct);
        await FollowLab.Open(viewer, ct);
        await lab.Active(1, ct);
        int requested = 0, closed = 0;
        JsonNode? privateMeta = null;
        var source = lab.Source!;
        var handler = source.RequestHandler!;
        source.RequestHandler = (req, token) =>
        {
            if (req.Method == "session/close")
            {
                Interlocked.Increment(ref closed);
                privateMeta = req.Params?["_meta"];
            }
            return handler(req, token);
        };
        var route = lab.Route;
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        wire.HoldBackFromService(line => line.Contains("\"changed\""));
        wire.HoldBackFromLink(line =>
        {
            if (line.Contains("\"session/close\"") && Interlocked.Increment(ref requested) == 1)
            {
                if (background)
                    lab.Ingress.Append(new(Session, null, FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}""")));
                lab.Ingress.Append(new(Session, null, FollowRow(background
                    ? """{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"shell"}]}"""
                    : """{"sessionUpdate":"state_update","state":"running","background":[]}""")));
            }
            return false;
        });
        try
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Close(viewer, ct));
            Assert.AreEqual(1, requested);
            Assert.AreEqual(0, closed);
            Assert.AreSame(route, lab.Route);
            await lab.Active(1, ct);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await LinkHarness.Until(() => viewer.Rows.Any(row => background
            ? row["background"] is JsonArray { Count: > 0 } : (string?)row["state"] == "running"),
            "new state delivered after refusal").WaitAsync(ct);
        await lab.State("idle");
        await LinkHarness.Until(() => !lab.Feed.HasNativeWork, "source finished").WaitAsync(ct);
        await FollowLab.Close(viewer, ct);
        Assert.AreEqual(1, closed);
        Assert.IsNull(privateMeta);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("false")]
    [DataRow("string")]
    public async Task NativePermissionOlderHostKeepsTheViewerAttached(string flag)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", process: true, viewer: true);
        await using var viewer = await lab.Connect(ct);
        await FollowLab.Open(viewer, ct);
        await lab.Active(1, ct);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        int controls = 0;
        wire.AfterWriteToLink(line =>
        {
            if (line.Contains("session/cancel") || line.Contains("session/close")) Interlocked.Increment(ref controls);
            return Task.CompletedTask;
        });
        var sampled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"through\"") && sampled.TrySetResult(line));
        try
        {
            var pending = FollowLab.Close(viewer, ct);
            var message = JsonNode.Parse(await sampled.Task.WaitAsync(ct))!;
            var page = message["result"]!["_meta"]![NativeHostRead.Key]!.AsObject();
            Assert.IsTrue(page.Remove("guardViewerClose"));
            if (flag == "false") page["guardViewerClose"] = false;
            if (flag == "string") page["guardViewerClose"] = "true";
            await wire.LinkEnd.Output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => pending);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await lab.Message("agent_message", "later", "still readable");
        await LinkHarness.Until(() => viewer.Rows.Any(row => (string?)row["messageId"] == "later"),
            "still attached").WaitAsync(ct);
        Assert.AreEqual(0, Volatile.Read(ref controls));
        await lab.Active(1, ct);
    }

    [TestMethod]
    [DataRow("codex-acp", "running")]
    [DataRow("claude-acp", "running")]
    [DataRow("codex-acp", "requires_action")]
    [DataRow("claude-acp", "requires_action")]
    [DataRow("codex-acp", "background")]
    [DataRow("claude-acp", "background")]
    public async Task NativePermissionViewerCannotStopAnObservedTask(string name, string work)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, process: true, viewer: true);
        await using var viewer = await lab.Connect(ct);
        await FollowLab.Open(viewer, ct);
        await lab.Active(1, ct);
        if (work == "background")
        {
            await lab.Emit(FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"shell"}"""));
            await lab.Emit(FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[{"type":"terminal","terminalId":"shell"}]}"""));
        }
        else await lab.State(work);
        await LinkHarness.Until(() => lab.Feed.HasNativeWork && viewer.Rows.Any(row => work == "background"
            ? row["background"] is JsonArray { Count: > 0 } : (string?)row["state"] == work), "observed work").WaitAsync(ct);
        await CheckViewerCloseAsync(lab, viewer, ct);
        await lab.State("idle");
        await LinkHarness.Until(() => !lab.Feed.HasNativeWork &&
            viewer.Rows.Count(row => (string?)row["state"] == "idle" && row["background"] is JsonArray { Count: 0 }) == 2,
            "source completed its own work").WaitAsync(ct);
        await FollowLab.Close(viewer, ct);
        Assert.IsFalse(viewer.Rpc.IsClosed);
        lab.NoJournal();
    }

    static async Task CheckViewerCloseAsync(NativeSessionLab lab, V2Wire viewer, CancellationToken ct)
    {
        int stopped = 0;
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        wire.AfterWriteToLink(line =>
        {
            if (line.Contains("session/cancel") || line.Contains("session/close")) Interlocked.Increment(ref stopped);
            return Task.CompletedTask;
        });
        // A mistaken upstream cancellation would end the task immediately.
        lab.Source!.NotificationHandler = (method, _) =>
            method == "session/cancel" ? lab.State("idle") : Task.CompletedTask;
        var epoch = lab.Feed.PromptCancelEpoch;
        await viewer.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Close(viewer, ct));
        Assert.AreEqual(JsonRpcException.InternalError, error.Code);
        Assert.AreEqual(0, Volatile.Read(ref stopped));
        Assert.AreEqual(epoch, lab.Feed.PromptCancelEpoch);
        Assert.IsTrue(lab.Feed.HasNativeWork);
        await lab.Active(1, ct);
    }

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
            await CheckViewerCloseAsync(lab, second, ct);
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
    [DataRow("claude-acp", "new")]
    [DataRow("codex-acp", "new")]
    [DataRow("claude-acp", "new-keys")]
    [DataRow("codex-acp", "new-keys")]
    [DataRow("claude-acp", PilotMode)]
    [DataRow("codex-acp", PilotMode)]
    public async Task NativePilotRejoinKeepsTheAdaptersRestrictionAndRevokesKeys(string name, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        bool pilot = mode == PilotMode;
        await using var lab = new NativeSessionLab(name, process: true, pilot: pilot, keys: mode == "new-keys");
        await using (var original = await lab.Connect(ct))
        {
            await lab.Create(original, ct);
            await lab.Active(1, ct);
            await LinkHarness.Until(() => lab.Service.VisibleSession(Session), "creation published").WaitAsync(ct);
            await lab.Emit(DeclareWorker());
            await lab.Emit(ChildMirror());
            await lab.Emit(BusyChild());
            await lab.Emit(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"read-only"}}"""));
            await LinkHarness.Until(() => lab.Feed.HasBackgroundWork && lab.Feed.NativeViewOnly,
                "adapter restricted a working session").WaitAsync(ct);
        }

        await lab.Active(0, ct);
        await using var reader = await lab.Connect(ct);
        var result = await FollowLab.Open(reader, ct);
        await lab.Active(1, ct);
        Assert.AreEqual("read-only", (string?)result?["_meta"]?["gorynych/interactivity"]);
        Assert.AreEqual(0, lab.Resumes);
        await lab.State("idle");
        await LinkHarness.Until(() => !lab.Feed.HasBackgroundWork, "worker finished").WaitAsync(ct);
        Task<JsonNode?> Send() => reader.Rpc.SendRequestAsync("session/prompt", Prompt("after the job"), ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send());

        int Updates() => reader.Rows.Count(r => (string?)r["sessionUpdate"] == "session_info_update");
        var before = Updates();
        await lab.Emit(FollowRow("""{"sessionUpdate":"session_info_update","_meta":{"gorynych/interactivity":"full"}}"""));
        await LinkHarness.Until(() => Updates() > before, "adapter allowed input").WaitAsync(ct);
        var change = reader.Rows.Last(r => (string?)r["sessionUpdate"] == "session_info_update");
        Assert.AreEqual(pilot ? "full" : "read-only", (string?)change["_meta"]?["gorynych/interactivity"]);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(reader, "no-owner", ct));
        Assert.IsEmpty(lab.Calls);
        if (pilot)
        {
            lab.Answer = async (_, _) =>
            {
                await lab.State("idle");
                return new JsonObject { ["messageId"] = "ordinary" };
            };
            Assert.AreEqual("ordinary", (string?)(await Send())?["messageId"]);
        }
        else await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send());
        Assert.AreEqual(pilot ? 1 : 0, lab.Calls.Count);
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp", "idle")]
    [DataRow("claude-acp", "idle")]
    [DataRow("codex-acp", "requires_action")]
    [DataRow("claude-acp", "requires_action")]
    [DataRow("codex-acp", "running")]
    [DataRow("claude-acp", "running")]
    public Task NativePermissionOutlivesItsLastReader(string name, string foreground) =>
        PermissionAcrossReaders(name, foreground, pilot: false);

    [TestMethod]
    [DataRow("codex-acp", "idle")]
    [DataRow("claude-acp", "idle")]
    [DataRow("codex-acp", "requires_action")]
    [DataRow("claude-acp", "requires_action")]
    [DataRow("codex-acp", "running")]
    [DataRow("claude-acp", "running")]
    public Task NativePilotRejoinsAQuestionAfterItsLastReaderLeaves(string name, string foreground) =>
        PermissionAcrossReaders(name, foreground, pilot: true);

    static async Task PermissionAcrossReaders(string name, string foreground, bool pilot)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: pilot ? null : name, process: true, pilot: pilot);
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
            if (pilot)
            {
                await lab.Create(first, ct);
                await LinkHarness.Until(() => lab.Service.VisibleSession(Session), "pilot creation published").WaitAsync(ct);
            }
            else await FollowLab.Open(first, ct);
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
        Assert.IsFalse(lab.Feed.NativeViewOnly, "A fresh active reader can answer for the published writer.");
        Assert.AreEqual("review", (string?)(await pending.Task.WaitAsync(ct))?["subject"]?["toolCall"]?["toolCallId"]);
        Assert.AreEqual("no", (string?)(await upstream.WaitAsync(ct))?["outcome"]?["optionId"]);
        Assert.AreEqual(2, copies);
        Assert.AreEqual(pilot ? 0 : 1, lab.Resumes);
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
