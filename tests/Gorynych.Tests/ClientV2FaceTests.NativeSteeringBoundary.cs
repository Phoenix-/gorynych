using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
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
