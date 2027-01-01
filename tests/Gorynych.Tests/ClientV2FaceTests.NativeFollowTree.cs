using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string WorkerId = "nested-worker", HelperId = "nested-helper";

    static List<(string SessionId, JsonObject Update)> NativeNestedRows()
    {
        static JsonObject Marker() => new() { ["sessionUpdate"] = "replay_complete" };
        return
        [
            (Session, new() { ["sessionUpdate"] = "subagent_update", ["sessionId"] = WorkerId, ["title"] = "Work" }),
            (Session, FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"shared","content":[{"type":"session","sessionId":"nested-worker"}]}""")),
            (Session, FollowRow("""{"sessionUpdate":"agent_message","messageId":"m","content":[]}""")),
            (WorkerId, new() { ["sessionUpdate"] = "subagent_update", ["sessionId"] = HelperId, ["title"] = "Help" }),
            (WorkerId, FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"shared","content":[{"type":"session","sessionId":"nested-helper"}]}""")),
            (Session, Marker()),
            (Session, FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"root"}}""")),
            (WorkerId, FollowRow("""{"sessionUpdate":"agent_message","messageId":"m","content":[]}""")),
            (WorkerId, FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"child"}}""")),
            (HelperId, Marker()), // An explicitly empty child history.
            (WorkerId, Marker()),
            (Session, FollowRow("""{"sessionUpdate":"state_update","state":"running","background":[]}""")),
            (WorkerId, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""")),
            (HelperId, FollowRow("""{"sessionUpdate":"state_update","state":"unknown","background":[]}""")),
        ];
    }

    [TestMethod]
    public async Task NativeFollowNestedRoutesKeepLocalIdsAndRootActivity()
    {
        var rows = NativeNestedRows();
        var frames = rows.Select(r => RecordingFrame(r.SessionId, r.Update)).ToArray();
        var (service, adapter, journal) = RecordedService("codex-acp", Session, frames);
        await using var release = service;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var first = await ConnectAsync(service, 2, ct);
        await using var second = await ConnectAsync(service, 2, ct);
        await FollowLab.Open(first, ct);
        var original = first.RoutedRows.ToArray();
        Assert.HasCount(rows.Count, original);
        for (int i = 0; i < original.Length; i++)
            Assert.IsTrue(rows[i].SessionId == original[i].SessionId &&
                JsonNode.DeepEquals(rows[i].Update, original[i].Update), $"Different frame at {i}.");

        var chunk = FollowRow("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"helper"}}""");
        await SendRecordedUpdate(adapter, HelperId, chunk);
        await LinkHarness.Until(() => first.RoutedRows.Count > original.Length, "nested live update").WaitAsync(ct);
        await FollowLab.Open(second, ct);
        var joined = second.RoutedRows.ToArray();
        foreach (var (session, text, state) in new[]
            { (Session, "root", "running"), (WorkerId, "child", "idle"), (HelperId, "helper", "unknown") })
        {
            var local = joined.Where(r => r.SessionId == session).Select(r => r.Update).ToArray();
            Assert.AreEqual(1, local.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
            var messages = local.Where(m => (string?)m["messageId"] == "m").ToArray();
            Assert.HasCount(2, messages);
            Assert.AreEqual("agent_message", (string?)messages[0]["sessionUpdate"]);
            Assert.IsTrue(messages[0]["content"] is JsonArray { Count: 0 });
            Assert.AreEqual(text, (string?)messages[1]["content"]?["text"]);
            Assert.AreEqual("replay_complete", (string?)local[^2]["sessionUpdate"]);
            Assert.AreEqual(state, (string?)local[^1]["state"]);
        }
        foreach (var id in new[] { WorkerId, HelperId })
        {
            int announcement = Array.FindIndex(joined, x => (string?)x.Update["sessionUpdate"] == "subagent_update" &&
                (string?)x.Update["sessionId"] == id);
            Assert.IsTrue(announcement >= 0 && announcement < Array.FindIndex(joined, x => x.SessionId == id));
            Assert.AreEqual(1, joined.Count(x => x.Update["content"] is JsonArray a && a.Any(y =>
                (string?)y?["type"] == "session" && (string?)y?["sessionId"] == id)));
        }

        // A child's later idle cannot close the parent's foreground interval.
        var feed = service.Feed(Session);
        await LinkHarness.Until(() => feed.Clients().Length == 2, "both readers active").WaitAsync(ct);
        var closing = FollowLab.Close(second, ct);
        await LinkHarness.Until(() => feed.Clients().Any(client => client.IsClosingV2(Session)),
            "client started session/close").WaitAsync(ct);
        var last = FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        await SendRecordedUpdate(adapter, WorkerId, last);
        await LinkHarness.Until(() => second.RoutedRows.Count > joined.Length, "second child idle").WaitAsync(ct);
        Assert.IsFalse(closing.IsCompleted);
        await SendRecordedUpdate(adapter, Session, last);
        await closing.WaitAsync(ct);
        Assert.AreEqual(joined.Length + 2, second.RoutedRows.Count);
        Assert.AreEqual(Session, second.RoutedRows.Last().SessionId);
        Assert.IsTrue(JsonNode.DeepEquals(last, second.RoutedRows.Last().Update));
        Assert.HasCount(1, feed.Clients());
        Assert.IsFalse(File.Exists(journal));
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("duplicate")]
    [DataRow("cycle")]
    [DataRow("root-cycle")]
    [DataRow("changed-parent")]
    [DataRow("tool-before-child")]
    [DataRow("session-link")]
    [DataRow("foreign-participants")]
    [DataRow("switch-participants")]
    [DataRow("wrong-kind")]
    [DataRow("other-session-header")]
    [DataRow("other-session-terminal")]
    [DataRow("foreign-address")]
    [DataRow("owner")]
    [DataRow("metadata-route")]
    [DataRow("history-after-marker")]
    [DataRow("root-without-state")]
    [DataRow("late-child")]
    public void NativeFollowInvalidTreeIsUnavailable(string fault)
    {
        var items = NativeNestedRows().Select((x, i) => new NativeSessionUpdate(
            x.SessionId, x.SessionId == Session ? null : Session, x.Update) { History = i < 5 || i is 7 or 8 }).ToList();
        NativeSessionUpdate History(string target, string json) =>
            new(target, target == Session ? null : Session, FollowRow(json)) { History = true };
        switch (fault)
        {
            case "missing": items.RemoveAt(9); break;
            case "duplicate": items.Insert(10, items[9]); break;
            case "cycle": items[3].Update["sessionId"] = WorkerId; break;
            case "root-cycle": items[3].Update["sessionId"] = Session; break;
            case "changed-parent": items.Insert(4, items[3] with { SessionId = Session, OwnerSessionId = null }); break;
            case "tool-before-child": (items[0], items[1]) = (items[1], items[0]); break;
            case "session-link": items[4].Update["content"]![0]!["sessionId"] = "alien"; break;
            case "foreign-participants":
                items.Insert(5, History(Session, """{"sessionUpdate":"session_message","messageId":"m","senderSessionId":"nested-helper","recipientSessionId":"nested-worker"}"""));
                break;
            case "switch-participants":
                items.Insert(5, History(Session, """{"sessionUpdate":"session_message","messageId":"m","recipientSessionId":"nested-worker"}"""));
                items.Insert(6, History(Session, """{"sessionUpdate":"session_message","messageId":"m","recipientSessionId":"nested-helper"}"""));
                break;
            case "wrong-kind": items[8].Update["sessionUpdate"] = "session_message_chunk"; break;
            case "other-session-header": items.RemoveAt(7); break;
            case "other-session-terminal":
                items.Insert(4, History(Session, """{"sessionUpdate":"terminal_update","terminalId":"t"}"""));
                items.Insert(5, History(WorkerId, """{"sessionUpdate":"tool_call_update","toolCallId":"a","content":[{"type":"terminal","terminalId":"t"}]}"""));
                break;
            case "foreign-address": items[7] = items[7] with { SessionId = "alien" }; break;
            case "owner": items[9] = items[9] with { OwnerSessionId = WorkerId }; break;
            case "metadata-route": SubagentRouting.SetSession(items[7].Update, HelperId); break;
            case "history-after-marker": items.Add(items[7]); break;
            case "root-without-state": items.RemoveAt(11); break;
            case "late-child": items.Add(items[0] with { History = false, Update =
                FollowRow("""{"sessionUpdate":"subagent_update","sessionId":"new-child"}""") }); break;
        }
        var transcript = new NativeTranscript(Session, follow: true, work: true);
        Assert.ThrowsExactly<JsonRpcException>(() =>
        {
            foreach (var item in items) transcript.Project(item);
            transcript.ValidateOpening();
        });
    }

    [TestMethod]
    public async Task NativeFollowALateChildMarkerCannotRepairTheOpening()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new FollowLab(work: true);
        var rows = lab.Script.Source(1);
        rows.Insert(0, new() { ["sessionUpdate"] = "subagent_update", ["sessionId"] = WorkerId });
        lab.History = _ => rows;
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Hosts.HoldBack = line => line.Contains(NativeHostRead.Key) && line.Contains("\"position\"") &&
            !line.Contains("\"rows\"") && response.TrySetResult();
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        var open = FollowLab.Open(first, ct);
        try
        {
            await response.Task.WaitAsync(ct);
            await lab.Source!.SendNotificationAsync("session/update", new JsonObject
            {
                ["sessionId"] = WorkerId, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
            });
            await LinkHarness.Until(() => lab.Observed.Count > rows.Count, "child marker after reply").WaitAsync(ct);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => open.WaitAsync(ct));
        Assert.IsEmpty(first.RoutedRows);
        Assert.IsEmpty(lab.Feed.Clients());
    }

    [TestMethod]
    public void NativeFollowChildProjectionChangesOnlyWithTheOwningOpening()
    {
        var session = new UpstreamV2Session();
        Assert.IsFalse(session.NativeFollow);
        _ = session.BeginReplay(follow: true);
        Assert.IsTrue(session.NativeFollow);
        session.EndReplay(accepted: false);
        Assert.IsFalse(session.NativeFollow);
        _ = session.BeginReplay(follow: true);
        session.EndReplay();
        Assert.IsTrue(session.NativeFollow);
        _ = session.BeginReplay();
        Assert.IsFalse(session.NativeFollow);
        session.EndReplay(accepted: false);
        Assert.IsTrue(session.NativeFollow);
        _ = session.BeginReplay();
        session.EndReplay();
        Assert.IsFalse(session.NativeFollow);
    }
}
