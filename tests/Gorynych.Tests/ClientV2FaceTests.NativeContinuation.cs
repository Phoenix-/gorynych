using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeContinuationKeepsOldReceiptsOutOfExistingSessionInput(string name, bool early)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name);
        const string body = "repeat the same words", oldKey = "retained-key";
        var sidecar = lab.Journal + ".prompt-receipts.json";
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldKey)));
        var prior = new SessionJournal(lab.Journal, 5000);
        var at = DateTimeOffset.UtcNow.AddMinutes(-2);
        var receipt = prior.ReservePromptReceipt(key, at).MessageId;
        prior.UpdatePromptReceipt(key, receipt, at, SessionJournal.PromptReceiptState.Handed);
        var original = File.ReadAllBytes(sidecar);
        var legacy = """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"old local copy"}}""" + "\n";
        File.WriteAllText(lab.Journal, legacy);
        lab.History = async () =>
        {
            await lab.Message("user_message", "original", body);
            await lab.Message("agent_message", "answer", "from source");
        };

        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        await Task.WhenAll(FollowLab.Open(a, ct), FollowLab.Open(b, ct));
        await lab.Active(2, ct);
        foreach (var request in new[] { Keyed(Session, oldKey, body), Keyed(Session, "fresh", body), Prompt("/command") })
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Rpc.SendRequestAsync("session/prompt", request, ct));
        Assert.IsEmpty(lab.Calls);
        var readers = new[] { a, b };
        for (int i = 1; i <= 2; i++)
        {
            var id = "accepted-" + i;
            lab.Answer = async (_, _) =>
            {
                if (early)
                {
                    await lab.State("running");
                    await lab.Message("user_message", id, body);
                }
                return new JsonObject { ["messageId"] = id };
            };
            var reply = await readers[i - 1].Rpc.SendRequestAsync("session/prompt", Prompt(body), ct);
            Assert.AreEqual(id, (string?)reply?["messageId"]);
            Assert.IsTrue(JsonNode.DeepEquals(Prompt(body), lab.Calls.Last()));
            if (!early)
            {
                await lab.State("running");
                await lab.Message("user_message", id, body);
            }
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = id });
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id,
                ["content"] = new JsonArray(new JsonObject { ["type"] = "terminal", ["terminalId"] = id }) });
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "terminal_output_chunk", ["terminalId"] = id, ["data"] = "read only" });
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "terminal_update", ["terminalId"] = id,
                ["exitStatus"] = new JsonObject { ["exitCode"] = 0 } });
            await lab.Emit(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["status"] = "completed" });
            await lab.Message("agent_message", "answer-" + i, "from source");
            await lab.State("idle");
            await LinkHarness.Until(() => readers.All(c => c.Rows.Count(r => (string?)r["state"] == "idle") == i + 1),
                "two native readers at idle").WaitAsync(ct);
        }
        foreach (var reader in readers)
        {
            NativeHistoryCase.Exact(reader, lab.Raw.ToArray());
            CollectionAssert.AreEqual(new[] { "original", "accepted-1", "accepted-2" },
                reader.Rows.Where(r => (string?)r["sessionUpdate"] == "user_message").Select(r => (string)r["messageId"]!).ToArray());
        }
        Assert.AreEqual(1, lab.Resumes);
        Assert.AreEqual(0, lab.New);
        Assert.AreEqual(2, lab.Calls.Count);
        Assert.AreEqual(1, lab.Hosts.Launches);
        Assert.AreEqual(legacy, File.ReadAllText(lab.Journal));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(sidecar));
        Assert.AreEqual(receipt, lab.Service.LookupPromptReceipt(Session, oldKey));
        Assert.IsNull(lab.Service.LookupPromptReceipt(Session, "fresh"));
    }

    [TestMethod]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeContinuationNeedsTheSelectedAdapterAndWorkReader(string selected, bool work)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: selected, work: work);
        await using var a = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct));
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeContinuationChecksTheSourceEvenIfTheWakeupIsDelayed()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        wire.HoldBackFromService(line => line.Contains("\"changed\"") && signal.TrySetResult());
        try
        {
            lab.Ingress.Forget(Session);
            await signal.Task.WaitAsync(ct);
            Assert.IsFalse(a.Rpc.IsClosed);
            try
            {
                await a.Rpc.SendRequestAsync("session/prompt", Prompt("after gap"), ct);
                Assert.Fail("Unexpected insertion after a known gap.");
            }
            catch (Exception e) when (e is IOException or JsonRpcException) { }
        }
        finally { await lab.Hosts.LetGoAsync(); }
        await LinkHarness.Until(() => a.Rpc.IsClosed, "subscriber saw the gap").WaitAsync(ct);
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public async Task NativeContinuationQueuedInputCannotTransferToTheNextReader()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp");
        await using var a = await lab.Connect(ct);
        await using var b = await lab.Connect(ct);
        await FollowLab.Open(a, ct);
        await lab.Active(1, ct);
        var sender = lab.Feed.Clients().Single();
        var before = lab.Feed.ActiveNativeReader(sender);
        Assert.IsNotNull(before);
        await FollowLab.Open(b, ct);
        await lab.Active(2, ct);
        var previousUsers = lab.Feed.Users;
        await lab.Feed.TurnGate.WaitAsync(ct);
        Task<JsonNode?> pending;
        try
        {
            pending = a.Rpc.SendRequestAsync("session/prompt", Prompt("stale"), ct);
            await LinkHarness.Until(() => lab.Feed.Users > previousUsers, "prompt waiting for turn").WaitAsync(ct);
            await FollowLab.Close(a, ct);
            await lab.Active(1, ct);
            await FollowLab.Open(a, ct);
            await lab.Active(2, ct);
            var next = lab.Feed.ActiveNativeReader(sender);
            Assert.IsNotNull(next);
            Assert.AreNotSame(before, next);
            Assert.AreSame(before.Link, next.Link);
        }
        finally { lab.Feed.TurnGate.Release(); }
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => pending);
        Assert.IsEmpty(lab.Calls);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "new", "fresh");
            return new JsonObject { ["messageId"] = "new" };
        };
        var accepted = await a.Rpc.SendRequestAsync("session/prompt", Prompt("fresh"), ct);
        Assert.AreEqual("new", (string?)accepted?["messageId"]);
        await lab.State("idle");
        await LinkHarness.Until(() => lab.Feed.PendingAdapterPrompt is null, "fresh turn ended").WaitAsync(ct);
        Assert.AreEqual(1, lab.Resumes);
        Assert.AreEqual(1, lab.Calls.Count);
        Assert.IsTrue(JsonNode.DeepEquals(Prompt("fresh"), lab.Calls.Single()));
        lab.NoJournal();
    }
}
