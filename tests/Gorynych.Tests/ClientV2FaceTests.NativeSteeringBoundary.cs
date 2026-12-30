using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", true)]
    public async Task NativePilotSteerRefetchWaitsForTheVisibleEndToReachTheConductor(string name, bool nextTurn)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true) { Steer = true };
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        lab.History = async () =>
        {
            for (int i = 0; i < 310; ++i) await lab.Message("agent_message", "old-" + i, "before");
            if (lab.Resumes == 1) return;
            await lab.Message("user_message", "original", "start");
            await lab.Message("user_message", "corrected", PilotText);
        };
        lab.Answer = async (_, _) =>
        {
            await lab.Message("user_message", "original", "start");
            return new JsonObject { ["messageId"] = "original" };
        };
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        var accepted = await first.Rpc.SendRequestAsync("session/prompt", Prompt("start"), ct);
        Assert.AreEqual("original", (string?)accepted?["messageId"]);
        // A prior idle snapshot cannot complete this just-acknowledged
        // prompt or make a reader wait for a turn which has yet to start.
        await lab.State("idle");
        await LinkHarness.Until(() => first.Rows.Any(TurnEnd), "stale idle").WaitAsync(ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(second, ct));
        await lab.State("running");
        await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["state"] == "running"), "running").WaitAsync(ct);
        EchoPilotCorrection(lab);
        var answer = await first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
        Assert.AreEqual("injected", (string?)answer?["outcome"]);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(second, ct));

        // The reader can see idle through an independent page before the
        // host's internal turn result releases the conductor's turn gate.
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"stopReason\"") &&
            JsonNode.Parse(line)?["result"]?["stopReason"] is not null && held.TrySetResult());
        Task reopen;
        try
        {
            if (!nextTurn) await lab.State("idle");
            else await lab.Emit(new JsonObject
            {
                ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray(),
            });
            await held.Task.WaitAsync(ct);
            await LinkHarness.Until(() => first.Rows.LastOrDefault(r => r["state"] is not null)?["state"]?.ToString() == "idle",
                "visible end of turn").WaitAsync(ct);
            Assert.IsFalse(lab.Feed.HasNativeWork);
            Assert.AreEqual(0, lab.Feed.TurnGate.CurrentCount);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var abandoned = FollowLab.Open(second, cancel.Token);
            await Pending(abandoned);
            await cancel.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => abandoned);
            await LinkHarness.Until(() => lab.Feed.NativeResume.CurrentCount == 1, "cancelled wait").WaitAsync(ct);
            Assert.AreEqual(0, lab.Feed.TurnGate.CurrentCount);

            reopen = FollowLab.Open(second, ct);
            await Pending(reopen);
            if (nextTurn)
            {
                await lab.State("running");
                await LinkHarness.Until(() => lab.Feed.HasNativeWork, "new foreground").WaitAsync(ct);
            }
        }
        finally { await wire.LetGoToServiceAsync(); }
        if (nextTurn)
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reopen);
            Assert.AreEqual(1, lab.Resumes);
            await lab.State("idle");
            await LinkHarness.Until(() => !lab.Feed.HasNativeWork, "new foreground ended").WaitAsync(ct);
            await FollowLab.Open(second, ct);
        }
        else await reopen;
        await lab.Active(2, ct);
        Assert.AreEqual(2, lab.Resumes);
        Assert.HasCount(2, lab.Calls);
        foreach (var reader in new[] { first, second })
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["messageId"] == "corrected"));
        lab.NoJournal();

        async Task Pending(Task open)
        {
            await LinkHarness.Until(() => lab.Feed.NativeResume.CurrentCount == 0 || open.IsCompleted,
                "second opening").WaitAsync(ct);
            Assert.IsFalse(open.IsCompleted);
            Assert.AreEqual(1, lab.Resumes);
        }
    }

    [TestMethod]
    [DataRow("claude-acp", false, false)]
    [DataRow("codex-acp", false, false)]
    [DataRow("claude-acp", false, true)]
    [DataRow("codex-acp", false, true)]
    [DataRow("claude-acp", true, false)]
    [DataRow("codex-acp", true, false)]
    [DataRow("claude-acp", true, true)]
    [DataRow("codex-acp", true, true)]
    public async Task NativeCloseRecognizesOnlyItsOwnPublishedTerminal(string name, bool catalog, bool created)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        // Full catalogs must discover the owner through an actual list or
        // new request. Only the original pilot can use a preselected route.
        await using var lab = new NativeSessionLab(name, existing: !catalog && !created ? name : null,
            pilot: !catalog, catalog: catalog, process: true);
        await using var reader = await lab.Connect(ct);
        if (created) await lab.Create(reader, ct);
        else await FollowLab.Open(reader, ct);
        await lab.Active(1, ct);
        var client = lab.Feed.Clients().Single();
        lab.Answer = async (count, _) =>
        {
            await lab.Message("user_message", "input-" + count, "work");
            return new JsonObject { ["messageId"] = "input-" + count };
        };

        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        int cancels = 0;
        wire.HoldBackFromLink(line =>
        {
            if (line.Contains("\"session/cancel\"")) Interlocked.Increment(ref cancels);
            return false;
        });
        await reader.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        await lab.State("running");
        await LinkHarness.Until(() => lab.Feed.HasNativeWork, "first foreground").WaitAsync(ct);

        // Delay the host's internal turn result until after the editor sees the
        // terminal page and the close path has decided whether to send cancel.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"stopReason\"") &&
            JsonNode.Parse(line)?["result"]?["stopReason"] is not null && held.TrySetResult());
        try
        {
            await lab.State("idle");
            await held.Task.WaitAsync(ct);
            await LinkHarness.Until(() => reader.Rows.Any(TurnEnd), "visible end").WaitAsync(ct);
            await lab.Feed.CancelNativeAsync(client, "service").WaitAsync(ct);
            Assert.AreEqual(0, lab.Feed.TurnGate.CurrentCount);
            Assert.AreEqual(0, Volatile.Read(ref cancels));
        }
        finally { await wire.LetGoToServiceAsync(); }

        await LinkHarness.Until(() => lab.Feed.TurnGate.CurrentCount == 1, "released prompt").WaitAsync(ct);
        await reader.Rpc.SendRequestAsync("session/prompt", Prompt("work"), ct);
        // Same route and same idle page, but the next acknowledged prompt
        // has not yet announced its foreground. Its cancel must get through.
        await lab.Feed.CancelNativeAsync(client, "service").WaitAsync(ct);
        Assert.AreEqual(1, Volatile.Read(ref cancels));
        await lab.State("running");
        await lab.State("idle");
        await LinkHarness.Until(() => lab.Feed.TurnGate.CurrentCount == 1 && reader.Rows.Count(TurnEnd) == 2,
            "second terminal").WaitAsync(ct);
        await FollowLab.Close(reader, ct);
        Assert.AreEqual(1, Volatile.Read(ref cancels));
        lab.NoJournal();
    }

    static void EchoPilotCorrection(NativeSessionLab lab)
    {
        lab.Answer = async (_, _) =>
        {
            await lab.Message("user_message", "corrected", PilotText);
            return new JsonObject
            {
                ["outcome"] = "injected", ["_meta"] = new JsonObject { [SteeringId] = "corrected" },
            };
        };
    }

    [TestMethod]
    [DataRow("codex-acp", "next")]
    [DataRow("claude-acp", "next")]
    [DataRow("codex-acp", "same")]
    [DataRow("claude-acp", "same")]
    [DataRow("codex-acp", "restricted")]
    [DataRow("claude-acp", "restricted")]
    public async Task NativePilotSteerChecksTurnUnderTheAdapterWriter(string name, string change)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true) { Steer = true };
        await using var first = await lab.Connect(ct);
        EchoPilotCorrection(lab);
        var opened = await FollowLab.Open(first, ct);
        Assert.AreEqual(true, (bool?)opened?["_meta"]?[GorynychProtocol.MetaSessionSteering]);
        await lab.Active(1, ct);
        await lab.State("running");
        await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["state"] == "running"), "active turn").WaitAsync(ct);

        // Delay the actual command, after the conductor's last current-route
        // check. The host still reads updates on the adapter's own connection.
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromLink(line =>
        {
            if (line.Contains("\"_session/steering\""))
            {
                wire.PauseLink();
                held.TrySetResult();
            }
            return false;
        });
        var steer = first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
        try
        {
            await held.Task.WaitAsync(ct);
            if (change == "next") await lab.State("idle");
            if (change == "restricted")
                await lab.Emit(new JsonObject
                {
                    ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { ["gorynych/interactivity"] = "read-only" },
                });
            await lab.State("running");
            await LinkHarness.Until(() => lab.Raw.Count(r => (string?)r["state"] == "running") == 2,
                "same visible activity at the adapter").WaitAsync(ct);
            Assert.IsEmpty(lab.Calls);
        }
        finally { wire.Go(); }

        if (change == "same")
        {
            Assert.AreEqual("injected", (string?)(await steer)?["outcome"]);
            Assert.HasCount(1, lab.Calls);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => steer);
            Assert.IsEmpty(lab.Calls);
        }
        await lab.State("idle");
        lab.NoJournal();
    }

    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativePilotSteerHonorsLateRestrictionFromCancelledReader(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, existing: name, pilot: true, process: true, ring: 8) { Steer = true };
        await using var first = await lab.Connect(ct);
        await using var second = await lab.Connect(ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.History = async () =>
        {
            for (int i = 0; i < 350; ++i) await lab.Message("agent_message", "id-" + i, "same");
            if (lab.Resumes == 2) await release.Task.WaitAsync(ct);
        };
        EchoPilotCorrection(lab);
        await FollowLab.Open(first, ct);
        await lab.Active(1, ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lab.AfterReplayAnswer = () => lab.State("running");
        lab.ResumeMeta = new JsonObject { ["gorynych/interactivity"] = "read-only" };
        var later = FollowLab.Open(second, cancel.Token);
        try
        {
            await LinkHarness.Until(() => second.Rows.Count > 10, "new reader's prefix").WaitAsync(ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => later);
            await LinkHarness.Until(() => !lab.Feed.Relaying, "cancelled reader left").WaitAsync(ct);
        }
        finally { release.TrySetResult(); }

        await LinkHarness.Until(() => first.Rows.Any(r => (string?)r["state"] == "running"), "live turn").WaitAsync(ct);
        Assert.IsTrue(lab.Feed.NativeViewOnly);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(Steer);
        Assert.IsEmpty(lab.Calls);
        await lab.Emit(new JsonObject
        {
            ["sessionUpdate"] = "session_info_update", ["_meta"] = new JsonObject { ["gorynych/interactivity"] = "full" },
        });
        await LinkHarness.Until(() => !lab.Feed.NativeViewOnly, "writable again").WaitAsync(ct);
        Assert.AreEqual("injected", (string?)(await Steer())?["outcome"]);
        Assert.HasCount(1, lab.Calls);
        Assert.AreEqual(2, lab.Resumes);
        await lab.State("idle");
        lab.NoJournal();

        Task<JsonNode?> Steer() => first.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
    }
}
