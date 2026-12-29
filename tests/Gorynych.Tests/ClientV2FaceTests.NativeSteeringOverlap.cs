using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativePilotSteerCannotShareAnInputBetweenTwoCallers(string name, bool duplicate)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true) { Steer = true };
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        await FollowLab.Open(first, ct);
        await FollowLab.Open(second, ct);
        await lab.Active(2, ct);
        await lab.State("running");
        await LinkHarness.Until(() => new[] { first, second }.All(client =>
            client.Rows.Any(r => (string?)r["state"] == "running")), "both see a turn").WaitAsync(ct);

        // Both readers send identical content before either insertion. The
        // reply to the second RPC arrives first, after both echoes.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Answer = async (call, _) =>
        {
            if (call == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            else
            {
                await lab.Message("user_message", "first-edit", PilotText);
                if (!duplicate) await lab.Message("user_message", "second-edit", PilotText);
            }
            return new JsonObject
            {
                ["outcome"] = "injected",
                ["_meta"] = new JsonObject { [SteeringId] = call == 1 || duplicate ? "first-edit" : "second-edit" },
            };
        };
        var original = Send(first);
        try
        {
            await started.Task.WaitAsync(ct);
            Assert.AreEqual("injected", (string?)(await Send(second))?["outcome"]);
            Assert.IsFalse(original.IsCompleted);
        }
        finally { release.TrySetResult(); }
        if (duplicate)
        {
            var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => original);
            Assert.AreEqual(JsonRpcException.InternalError, failure.Code);
        }
        else Assert.AreEqual("injected", (string?)(await original)?["outcome"]);

        await lab.State("idle");
        foreach (var reader in new[] { first, second })
        {
            await LinkHarness.Until(() => reader.Rows.Any(row => (string?)row["stopReason"] == "end_turn"),
                "original turn's terminal").WaitAsync(ct);
            CollectionAssert.AreEqual(duplicate ? new[] { "first-edit" } : new[] { "first-edit", "second-edit" },
                reader.Rows.Where(row => (string?)row["sessionUpdate"] == "user_message")
                    .Select(row => (string)row["messageId"]!).ToArray());
        }
        Assert.HasCount(2, lab.Calls);
        Assert.AreEqual(1, lab.Resumes);
        lab.NoJournal();

        Task<JsonNode?> Send(V2Wire reader) => reader.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
    }

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativePilotSteerReaderCanLeaveOnEitherSideOfTheAdapterReply(string name, bool replied)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true) { Steer = true };
        await using var sender = await lab.Connect(ct);
        await using var watcher = await lab.Connect(ct);
        await FollowLab.Open(sender, ct);
        await FollowLab.Open(watcher, ct);
        await lab.Active(2, ct);
        await lab.State("running");
        await LinkHarness.Until(() => sender.Rows.Any(r => (string?)r["state"] == "running"), "active turn").WaitAsync(ct);

        int interrupts = 0;
        lab.Source!.NotificationHandler = (method, _) =>
        {
            if (method == "session/cancel") Interlocked.Increment(ref interrupts);
            return Task.CompletedTask;
        };
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Hosts.WireOf(lab.Hosts[name]).AfterWriteToService(line =>
        {
            if (line.Contains("\"injected\"")) replySent.TrySetResult();
            return Task.CompletedTask;
        });
        lab.Answer = async (_, _) =>
        {
            accepted.TrySetResult();
            if (!replied) await release.Task.WaitAsync(ct);
            return new JsonObject
            {
                ["outcome"] = "injected", ["_meta"] = new JsonObject { [SteeringId] = "one-edit" },
            };
        };
        var pending = sender.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
        try
        {
            await (replied ? replySent : accepted).Task.WaitAsync(ct);
            Assert.AreEqual(replied, replySent.Task.IsCompleted);
            Assert.IsFalse(pending.IsCompleted);
            await sender.Rpc.DisposeAsync();
            await lab.Active(1, ct);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => pending);
        await replySent.Task.WaitAsync(ct);
        await lab.Message("user_message", "one-edit", PilotText);
        await lab.State("idle");
        await LinkHarness.Until(() => watcher.Rows.Any(row => (string?)row["stopReason"] == "end_turn"),
            "other reader observed the original terminal").WaitAsync(ct);
        await using var returning = await lab.Connect(ct);
        await FollowLab.Open(returning, ct);
        await lab.Active(2, ct);
        foreach (var reader in new[] { watcher, returning })
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["messageId"] == "one-edit"));
        Assert.AreEqual(1, lab.Resumes);
        Assert.HasCount(1, lab.Calls);
        Assert.AreEqual(0, Volatile.Read(ref interrupts));
        lab.NoJournal();
    }
}
