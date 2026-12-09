using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Dsh;

namespace Gorynych.Tests;

/// <summary>The DSH router when a switch or a process fails: the session is never left full access by mistake, nor open nowhere.</summary>
public sealed partial class DshAdapterTests
{
    static string ModesPath(string data) => Path.Combine(data, DshAdapter.ModesFile);

    /// <summary>Makes the modes file unwritable: its temporary file's name is taken by a folder.</summary>
    static DirectoryInfo Unwritable(string data) => Directory.CreateDirectory(ModesPath(data) + ".tmp");

    [TestMethod]
    public async Task LoweringTheMode_IsRefused_WhenItCannotBeSaved_AndTheSessionStaysInFullAccess()
    {
        var (service, host, data) = await StartModesAsync();
        await using var _ = service;
        var id = await NewAsync(service, Work);
        await SetModeAsync(service, id, "full-access");
        var stuck = Unwritable(data);

        var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SetModeAsync(service, id, "read-only"));

        StringAssert.Contains(refused.Message, "stays in full access");
        Assert.IsTrue(host.FullAccess.IsOpen(id));
        Assert.AreEqual(0, CallsTo(host.FullAccess, AcpMethods.Agent.SessionClose, id), "nothing was moved");
        Assert.AreEqual(DshModes.FullAccess, new DshModeStore(ModesPath(data), null).Get(id), "the file still says full access, as the client does");

        stuck.Delete();
        Assert.AreEqual("read-only", ModeIn(await SetModeAsync(service, id, "read-only")));
        Assert.AreEqual(DshModes.ReadOnly, new DshModeStore(ModesPath(data), null).Get(id));
    }

    [TestMethod]
    public async Task RaisingTheMode_WhenItCannotBeSaved_SwitchesForNow_AndOpensReadOnlyNextTime()
    {
        var log = new List<string>();
        var (service, host, data) = await StartModesAsync(log: log);
        await using var _ = service;
        var id = await NewAsync(service, Work);
        Unwritable(data);

        Assert.AreEqual("full-access", ModeIn(await SetModeAsync(service, id, "full-access")));

        Assert.IsTrue(host.FullAccess.IsOpen(id));
        lock (log) Assert.IsTrue(log.Any(l => l.Contains("opens read-only next time", StringComparison.Ordinal)), string.Join(" | ", log));
        Assert.AreEqual(DshModes.ReadOnly, new DshModeStore(ModesPath(data), null).Get(id), "nothing on disk says full access");
    }

    [TestMethod]
    public async Task AFullAccessProcessThatCannotStart_LeavesTheSessionWhereItWas()
    {
        var host = new FakeDshHost { FullAccessStarts = 0 };
        var (service, _, _) = await StartModesAsync(host: host);
        await using var _ = service;
        var id = await NewAsync(service, Work);

        var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SetModeAsync(service, id, "full-access"));

        StringAssert.Contains(failed.Message, "did not start");
        Assert.IsTrue(host.ReadOnly.IsOpen(id));
        Assert.AreEqual(0, CallsTo(host.ReadOnly, AcpMethods.Agent.SessionClose, id), "never closed");
    }

    [TestMethod]
    public async Task AFullAccessProcessThatDiesMidSwitch_LeavesNoProcess_AndTheSessionWhereItWas()
    {
        // The full-access process starts, then dies while the session is being closed, and cannot start again.
        var host = new FakeDshHost { FullAccessStarts = 1 };
        var (service, _, data) = await StartModesAsync(host: host);
        await using var _ = service;
        var id = await NewAsync(service, Work);
        host.ReadOnly.OnClose = async _ =>
        {
            var full = host.FullAccess;
            await full.Rpc.DisposeAsync();
            await full.Rpc.Completion;
            await Task.Delay(200);
        };

        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SetModeAsync(service, id, "full-access"));

        Assert.IsTrue(host.ReadOnly.IsOpen(id), "resumed where it was");
        Assert.AreEqual(1, host.FullAccessLaunches);
        Assert.IsTrue(host.FullAccess.Rpc.Completion.IsCompleted);
        Assert.IsFalse(File.Exists(ModesPath(data)) && File.ReadAllText(ModesPath(data)).Contains(id, StringComparison.Ordinal));
        host.ReadOnly.OnClose = null;
        var ran = false;
        host.ReadOnly.OnPrompt = _ => { ran = true; return Task.CompletedTask; };
        await PromptAsync(service, id);
        Assert.IsTrue(ran);
    }

    [TestMethod]
    public async Task AFullAccessProcessThatNeverAnswers_IsStoppedAfterItsStartTime()
    {
        var host = new FakeDshHost { FullAccessHangs = true };
        var (service, _, _) = await StartModesAsync(host: host, startTimeout: TimeSpan.FromMilliseconds(300));
        await using var _ = service;
        var id = await NewAsync(service, Work);

        var failed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SetModeAsync(service, id, "full-access"));

        StringAssert.Contains(failed.Message, "no answer to initialize");
        await host.FullAccess.Rpc.Completion.WaitAsync(Bound);
        Assert.IsTrue(host.ReadOnly.IsOpen(id));
        host.FullAccessHangs = false;
        Assert.AreEqual("full-access", ModeIn(await SetModeAsync(service, id, "full-access")), "the next switch starts it again");
        Assert.AreEqual(2, host.FullAccessLaunches);
    }

    [TestMethod]
    public async Task StoppingTheAdapter_WhileTheFullAccessProcessStarts_StopsItToo()
    {
        var host = new FakeDshHost { FullAccessHangs = true };
        var (service, _, _) = await StartModesAsync(host: host);
        await using var _ = service;
        var id = await NewAsync(service, Work);
        var switching = SetModeAsync(service, id, "full-access");
        await Until(() => host.FullAccessLaunches == 1, "the full-access process starting");

        await service.Instance.DisposeAsync();

        await host.FullAccess.Rpc.Completion.WaitAsync(Bound);
        await service.Instance.Exited.WaitAsync(Bound);
        await Assert.ThrowsAsync<Exception>(() => switching);
    }

    [TestMethod]
    public async Task AResumeOfASessionOpenInTheOtherProcess_GoesToThatProcess()
    {
        var (service, host, data) = await StartModesAsync();
        await using var _ = service;
        var id = await NewAsync(service, Work);
        Unwritable(data); // the kept mode stays read-only: only the open session says where it is
        await SetModeAsync(service, id, "full-access");

        var twice = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ResumeAsync(service, id, Work));

        StringAssert.Contains(twice.Message, "already active");
        Assert.AreEqual(0, CallsTo(host.ReadOnly, AcpMethods.Agent.SessionResume, id), "not opened a second time");
        Assert.IsTrue(host.FullAccess.IsOpen(id));
    }

    [TestMethod]
    public async Task AConfigUpdate_FromAProcessThatNoLongerHasTheSession_IsDropped()
    {
        var (service, host, _) = await StartModesAsync();
        await using var _ = service;
        var id = await NewAsync(service, Work);
        await SetModeAsync(service, id, "full-access");
        var update = $$"""{"sessionUpdate":"config_option_update","configOptions":[{{FakeDsh.ModelOption}}]}""";

        await host.ReadOnly.Update(id, update);
        await host.FullAccess.Update(id, update);

        await Until(() => { lock (service.Updates) return service.Updates.Any(u => (string?)u["sessionUpdate"] == "config_option_update"); }, "the update");
        await Task.Delay(100);
        JsonObject[] updates;
        lock (service.Updates) updates = service.Updates.Where(u => (string?)u["sessionUpdate"] == "config_option_update").ToArray();
        Assert.AreEqual(1, updates.Length, "only the process that has the session speaks for it");
        Assert.AreEqual("full-access", ModeIn(updates[0]));
    }

    [TestMethod]
    public async Task AFork_RunsInItsParentsProcess_AndKeepsItsMode()
    {
        var (service, host, data) = await StartModesAsync();
        await using var _ = service;
        var parent = await NewAsync(service, Work);
        await SetModeAsync(service, parent, "full-access");

        var forked = await service.Rpc.SendRequestAsync("session/fork", new JsonObject
        {
            ["sessionId"] = parent, ["cwd"] = Work, ["mcpServers"] = new JsonArray(),
        }).WaitAsync(Bound);

        var fork = (string)forked!["sessionId"]!;
        Assert.AreEqual("full-access", ModeIn(forked));
        StringAssert.Contains(File.ReadAllText(ModesPath(data)), fork);
        var ran = new List<string>();
        host.FullAccess.OnPrompt = s => { lock (ran) ran.Add(s); return Task.CompletedTask; };
        await PromptAsync(service, fork);
        CollectionAssert.AreEqual(new[] { fork }, ran);
    }

    [TestMethod]
    public async Task AFork_WhoseModeCannotBeSaved_StillRunsInItsParentsProcess()
    {
        var (service, host, data) = await StartModesAsync();
        await using var _ = service;
        var parent = await NewAsync(service, Work);
        await SetModeAsync(service, parent, "full-access");
        Unwritable(data);

        var forked = await service.Rpc.SendRequestAsync("session/fork", new JsonObject
        {
            ["sessionId"] = parent, ["cwd"] = Work, ["mcpServers"] = new JsonArray(),
        }).WaitAsync(Bound);

        var fork = (string)forked!["sessionId"]!;
        Assert.AreEqual(DshModes.ReadOnly, new DshModeStore(ModesPath(data), null).Get(fork), "not saved: it opens read-only next time");
        var ran = new List<string>();
        host.FullAccess.OnPrompt = s => { lock (ran) ran.Add("full:" + s); return Task.CompletedTask; };
        host.ReadOnly.OnPrompt = s => { lock (ran) ran.Add("read-only:" + s); return Task.CompletedTask; };
        await PromptAsync(service, fork);
        CollectionAssert.AreEqual(new[] { "full:" + fork }, ran, "open where it was made");
    }
    [TestMethod]
    public void ModeStore_RefreshesAndMergesAcrossHosts()
    {
        var path = Path.Combine(TestDirs.New(), DshAdapter.ModesFile);
        var a = new DshModeStore(path, null); var b = new DshModeStore(path, null);
        a.Set("session", DshModes.FullAccess);
        Assert.AreEqual(DshModes.FullAccess, b.Get("session"));
        a.Set("session", DshModes.ReadOnly);
        b.Set("other", DshModes.FullAccess); // b still has a stale snapshot
        Assert.AreEqual(DshModes.ReadOnly, b.Get("session"));
        Assert.AreEqual(DshModes.ReadOnly, a.Get("session"));
        Assert.AreEqual(DshModes.FullAccess, a.Get("other"));
        File.WriteAllText(path, "invalid json");
        Assert.AreEqual(DshModes.ReadOnly, a.Get("other"), "an unreadable file fails closed");
        Assert.ThrowsExactly<IOException>(() => b.Set("third", DshModes.FullAccess));
        Assert.AreEqual("invalid json", File.ReadAllText(path), "do not overwrite unreadable state");
    }

    [TestMethod]
    public async Task MainOutputEnding_StopsTheUnderlyingAgent()
    {
        var (service, host, _) = await StartModesAsync();
        await using var _ = service;
        await host.ReadOnly.EndOutputAsync();
        await host.ReadOnly.Stopped.Task.WaitAsync(Bound);
    }

    [TestMethod]
    public async Task ResumeAnswerThenEof_DoesNotRegisterTheDeadLane()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var (service, host, _) = await StartModesAsync(beforeResumeRegistration: async () =>
        {
            if (Interlocked.Increment(ref count) == 1) { entered.TrySetResult(); await release.Task; }
        });
        await using var _ = service;
        var id = await NewAsync(service, Work);
        var switching = SetModeAsync(service, id, "full-access");
        await entered.Task.WaitAsync(Bound);
        var full = host.FullAccess;
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        full.BeforeExit = () => allowExit.Task;
        try
        {
            await full.EndOutputAsync();
            await full.Stopped.Task.WaitAsync(Bound);
            Assert.IsTrue(full.IsOpen(id), "EOF leaves the target process holding the writer until it exits");
            release.SetResult();
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => switching.WaitAsync(TimeSpan.FromMilliseconds(500)),
                "the rollback must wait for the process to release its writer");
            Assert.AreEqual(0, CallsTo(host.ReadOnly, AcpMethods.Agent.SessionResume, id));
        }
        finally
        {
            release.TrySetResult();
            allowExit.TrySetResult();
        }
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => switching);
        StringAssert.Contains(error.Message, "ended after resume");
        Assert.IsTrue(host.ReadOnly.IsOpen(id));
        var ran = false;
        host.ReadOnly.OnPrompt = _ => { ran = true; return Task.CompletedTask; };
        await PromptAsync(service, id);
        Assert.IsTrue(ran, "recovered in the original process");
    }

    [TestMethod]
    public async Task RouterFailure_PreservesJsonRpcErrorData()
    {
        var count = 0;
        var (service, _, _) = await StartModesAsync(beforeResumeRegistration: () =>
        {
            if (Interlocked.Increment(ref count) == 1)
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "refused", new JsonObject { ["reason"] = "test" });
            return Task.CompletedTask;
        });
        await using var _ = service;
        var id = await NewAsync(service, Work);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SetModeAsync(service, id, "full-access"));
        Assert.AreEqual(JsonRpcException.InvalidRequest, error.Code);
        Assert.AreEqual("test", (string?)error.ErrorData?["reason"]);
    }

    [TestMethod]
    public void CheckedVersions_IncludesBothAuditedReleases() =>
        CollectionAssert.AreEqual(new[] { "0.2.2-rc.1", "0.2.2-rc.5" }, DshAdapter.CheckedVersions);

    [TestMethod]
    public async Task AnswerWrite_HoldsIdleLaneUntilTheAnswerIsSent()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (service, host, _) = await StartModesAsync(beforeAnswerToLane: async () =>
        {
            answering.TrySetResult();
            await finishAnswer.Task;
        });
        await using var _ = service;
        var id = await NewAsync(service, Work);
        await SetModeAsync(service, id, "full-access");
        var full = host.FullAccess;
        full.OnClose = async _ => { closing.TrySetResult(); await finishClose.Task; };
        service.Answer = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        var close = service.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = id });
        await closing.Task.WaitAsync(Bound);
        var question = full.Rpc.SendRequestAsync("test/question", new JsonObject { ["sessionId"] = id });
        await answering.Task.WaitAsync(Bound);
        finishClose.TrySetResult();
        await close.WaitAsync(Bound);
        Assert.IsFalse(full.Stopped.Task.IsCompleted, "the answer still needs the lane");
        finishAnswer.TrySetResult();
        Assert.IsTrue((bool)(await question.WaitAsync(Bound))!["ok"]!);
        Assert.IsFalse(full.Stopped.Task.IsCompleted, "the process stays alive to consume the forwarded answer");
    }

}
