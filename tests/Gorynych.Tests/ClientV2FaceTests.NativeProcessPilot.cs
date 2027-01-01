using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string PilotMode = "pilot";
    const string PilotText = "the same pilot input";

    [TestMethod]
    public void NativePilotSelectionIsExplicitAndVolatile()
    {
        string[] options = ["--pipe", "gyn207-" + Guid.NewGuid().ToString("N"), "--data", TestDirs.New(),
            "--agents", "codex-acp", "--hosts", "on", "--upstream-acp-v2", "codex-acp", "--no-peers"];
        static NativeProcessExperiment Read(string[] args)
        {
            var line = CommandLine.Parse(args);
            return NativeProcessExperiment.Read(line, ServiceSettings.FromCommandLine(line))!;
        }

        string[] command = ["--native-test-mode", PilotMode, "--native-test-root", "watch",
            "--native-test-write-root", "W", "--native-test-write-root", "W,opaque"];
        string[] launch = ["acp", "--agent", "codex-acp", .. options, .. command];
        List<string> args = [];
        Read(launch).ForwardToService(args);
        CollectionAssert.AreEqual(command, args);
        var profile = Read(["serve", .. options, .. args]);
        Assert.IsTrue(profile is { Continue: true, Keys: false, Discovery.Pilot: true });
        var choice = profile.Discovery!;
        Assert.IsTrue(choice.Contains("watch") && !choice.CanWrite("watch") && choice.CanWrite("W,opaque"));
        Assert.IsFalse(choice.Contains("w") || choice.CanWrite("w"));
        Assert.IsFalse(ServiceSettings.FromCommandLine(CommandLine.Parse(launch)).PersistentServiceArguments()
            .Any(a => a.Contains("native-test") || a.Contains("W,opaque") || a.Contains("watch")));
        foreach (var mode in new[] { "new", "new-keys", "read", "continue", "read-many" })
            Assert.ThrowsExactly<UsageException>(() => Read([.. options, "--native-test-mode", mode, "--native-test-write-root", "W"]));
        foreach (string[] invalid in new string[][]
        {
            ["--native-test-write-root", "W"],
            [.. command, "--native-test-write-root", "watch"], [.. command, "--native-test-root", "W"],
            [.. command, "--native-test-write-root", "W,opaque"], [.. command, "--native-test-write-root", "   "],
            [.. command, "--native-test-write-root"],
            [.. command, .. Enumerable.Range(1, 6).SelectMany(i => new[] { "--native-test-write-root", i.ToString() })],
        })
            Assert.ThrowsExactly<UsageException>(() => Read([.. options, .. invalid]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativePilotRechecksCapacityOnHostArrival(bool full)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(process: true, pilot: true);
        await using var client = await lab.Connect(ct);
        Assert.AreEqual(0, lab.Hosts.Launches);
        // Model the returning host's publication while the first session/new
        // is awaiting OpenTargetAsync. Closed tabs still count in its report.
        int count = NativeDiscovery.Limit - (full ? 0 : 1);
        var ids = new JsonArray();
        for (int i = 0; i < count; i++) ids.Add(JsonValue.Create("previous-" + i));
        lab.Hosts.TakingHost = _ =>
        {
            lab.Service.RestorePilot(lab.Name, new JsonObject
            {
                ["scope"] = new NativeDiscovery(lab.Name, [], []).Scope, ["published"] = ids,
            });
            return Task.CompletedTask;
        };
        if (full)
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lab.Create(client, ct));
        else
            Assert.AreEqual(Session, (string?)(await lab.Create(client, ct))?["sessionId"]);
        Assert.IsTrue(lab.Service.VisibleSession("previous-" + (count - 1)));
        Assert.AreEqual(full ? 0 : 1, lab.New, "The adapter must not create a ninth session.");
        Assert.IsEmpty(lab.Calls);
        lab.NoJournal();
    }

    [TestMethod]
    public void NativePilotOnlyVetoesPreviouslyListedIdsWithinBounds()
    {
        static JsonArray Page(params string[] ids) =>
            new(ids.Select(id => (JsonNode)new JsonObject { ["sessionId"] = id }).ToArray());

        var pages = new NativePilotListings(maxIds: 2, maxBytes: 4);
        pages.Remember(Page("X", "X"));
        var before = pages.BeforeNew();
        pages.Remember(Page("x"));
        Assert.IsTrue(before.Contains("X"));
        Assert.IsFalse(before.Contains("x"), "A concurrent list may already include the new ID.");
        Assert.AreEqual(2, pages.BeforeNew().Count);
        pages.Remember(Page("X", "x"));
        Assert.AreEqual(2, pages.BeforeNew().Count);
        pages.Remember(Page("z"));
        Assert.ThrowsExactly<JsonRpcException>(() => pages.BeforeNew());
        pages.Remember(Page("X"));
        Assert.ThrowsExactly<JsonRpcException>(() => pages.BeforeNew(), "No evictions or resets on a later page.");

        var size = new NativePilotListings(maxIds: 4, maxBytes: 6);
        size.Remember(Page("abc"));
        Assert.IsTrue(size.BeforeNew().Contains("abc"));
        size.Remember(Page("d"));
        Assert.ThrowsExactly<JsonRpcException>(() => size.BeforeNew());
    }

    sealed class PilotCase
    {
        internal readonly string Home = TestDirs.New();
        internal readonly string First = Guid.NewGuid().ToString();
        internal readonly string Second = Guid.NewGuid().ToString();
        internal readonly string Watch = Guid.NewGuid().ToString();
        internal readonly string Outside = Guid.NewGuid().ToString();

        internal ProcessLab Prepare(string name)
        {
            var lab = new ProcessLab(name, Home, First) { PilotWriters = [First, Second], PilotViewers = [Watch] };
            File.WriteAllText(Path.Combine(Home, "root.txt"), First);
            var catalog = new JsonArray();
            using var file = File.CreateText(Path.Combine(Home, "pilot-events.jsonl"));
            foreach (var (id, title) in new[] { (First, "Amber"), (Second, "Blue"), (Watch, "Locked"), (Outside, "Outside") })
            {
                catalog.Add(new JsonObject { ["sessionId"] = id, ["cwd"] = lab.Workspace, ["title"] = title });
                void Seed(string kind, string key, string text) => file.WriteLine(new JsonObject
                {
                    ["sessionId"] = id,
                    ["update"] = new JsonObject { ["sessionUpdate"] = kind, ["messageId"] = key,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) },
                }.ToJsonString());
                Seed("user_message", "input-1", "same question");
                Seed("agent_message", "answer-1", title + " reply 1");
            }
            File.WriteAllText(Path.Combine(Home, "pilot.json"), catalog.ToJsonString());
            Console.WriteLine($"PILOT {name} evidence={Home}");
            return lab;
        }
    }

    static async Task<string> PilotSend(ProcessReader client, string root, CancellationToken ct, string text = PilotText)
    {
        var result = await client.Rpc.SendRequestAsync("session/prompt", Prompt(text, root), ct);
        return (string)result!["messageId"]!;
    }

    static string[] PilotAnswers(ProcessReader reader, string root) => reader.Routed
        .Where(r => r.Address == root && (string?)r.Update["sessionUpdate"] == "agent_message")
        .Select(r => (string)r.Update["content"]![0]!["text"]!).ToArray();

    static async Task PilotWait(ProcessReader reader, string root, string answer, CancellationToken ct) =>
        await LinkHarness.Until(() => PilotAnswers(reader, root).Contains(answer), "addressed pilot answer", 15000).WaitAsync(ct);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotStartsEmptyAndRetainsClosedTabs(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.PilotViewers = lab.PilotWriters = [];
        var service = await lab.StartAsync(PilotMode, ct);
        List<string> roots = [];
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            async Task CheckList()
            {
                var page = await DiscoveryList(user, null, ct);
                CollectionAssert.AreEquivalent(roots, page["sessions"]!.AsArray()
                    .Select(s => (string)s!["sessionId"]!).ToArray());
            }
            await CheckList();
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(sample.First, ct));
            for (int i = 0; i < NativeDiscovery.Limit; i++)
            {
                var created = await PilotNew(user, lab.Workspace, ct);
                CollectionAssert.DoesNotContain(roots, created);
                roots.Add(created);
                if (i >= 2) await DiscoveryClose(user, created, ct);
            }
            await lab.CheckHostAsync(user, 1, ct);
            await CheckList();

            async Task SendPair(int number)
            {
                for (int i = 0; i < 2; i++)
                {
                    Assert.AreEqual("input-" + number, await PilotSend(user, roots[i], ct));
                    await PilotWait(user, roots[i], $"New sample {i + 5} reply {number}", ct);
                    await LinkHarness.Until(() => user.Routed.Count(r => r.Address == roots[i] &&
                        (string?)r.Update["stopReason"] == "end_turn") == number, "pilot turn ended").WaitAsync(ct);
                }
            }

            await SendPair(1);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => roots.Take(2).All(id => PilotAnswers(user, id).Length == 2),
                "two new dialogs on the returning host", 25000).WaitAsync(ct);
            var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreNotEqual(service, (int)status!["processId"]!);
            await lab.CheckHostAsync(user, 1, ct);
            await CheckList();
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, lab.Workspace, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, roots[2], ct));
            await SendPair(2);
            await user.Resume(roots[2], ct);
            foreach (var id in roots.Take(3)) await DiscoveryClose(user, id, ct);
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(NativeDiscovery.Limit, lab.Calls("session/new"));
        Assert.HasCount(4, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        CollectionAssert.AreEquivalent(roots.Take(3).ToArray(), lab.Calls("session/resume")
            .Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        lab.CheckDisk(PilotText, "New sample");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotTwoWritersAndAViewer(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, bridge, ct))
        await using (var observer = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            var page = await DiscoveryList(user, null, ct);
            var choices = page["sessions"]!.AsArray().ToDictionary(s => (string)s!["sessionId"]!,
                s => (string?)s!["_meta"]?["gorynych/interactivity"]);
            Assert.HasCount(3, choices);
            Assert.AreEqual("read-only", choices[sample.Watch]);
            Assert.AreNotEqual("read-only", choices[sample.First]);
            Assert.AreNotEqual("read-only", choices[sample.Second]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(sample.Outside, ct));
            await Task.WhenAll(user.Resume(sample.First, ct), user.Resume(sample.Second, ct), user.Resume(sample.Watch, ct));
            await observer.Resume(sample.Second, ct);
            await observer.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.Watch, ct));
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = sample.Watch });
            foreach (var session in new[] { sample.First, sample.Second, sample.Watch })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Rpc.SendRequestAsync("session/prompt",
                    Keyed(session, "pilot-key", PilotText), ct));
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            var answers = await Task.WhenAll(PilotSend(user, sample.First, ct), PilotSend(user, sample.Second, ct));
            CollectionAssert.AreEqual(new[] { "input-2", "input-2" }, answers);
            foreach (var client in new[] { user, observer })
            {
                await PilotWait(client, sample.First, "Amber reply 2", ct);
                await PilotWait(client, sample.Second, "Blue reply 2", ct);
                CollectionAssert.AreEqual(new[] { "Amber reply 1", "Amber reply 2" }, PilotAnswers(client, sample.First));
                CollectionAssert.AreEqual(new[] { "Blue reply 1", "Blue reply 2" }, PilotAnswers(client, sample.Second));
            }
            CollectionAssert.AreEqual(new[] { "Locked reply 1" }, PilotAnswers(user, sample.Watch));
            await DiscoveryClose(user, sample.First, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.First, ct));
            Assert.AreEqual("input-3", await PilotSend(user, sample.Second, ct));
            await PilotWait(observer, sample.Second, "Blue reply 3", ct);
            Assert.AreEqual("input-3", await PilotSend(observer, sample.First, ct));
            await PilotWait(observer, sample.First, "Amber reply 3", ct);
            Assert.HasCount(2, PilotAnswers(user, sample.First));
            Assert.HasCount(3, lab.Calls("session/resume"));
        }
        await lab.StopAsync(restart: false);
        var inputs = lab.Calls("session/prompt");
        Assert.HasCount(4, inputs);
        foreach (var id in lab.PilotWriters) Assert.AreEqual(2, inputs.Count(c => (string?)c["params"]!["sessionId"] == id));
        Assert.IsTrue(inputs.All(c => c["params"]!["_meta"] is null && c["params"]!["idempotencyKey"] is null));
        lab.CheckDisk(PilotText, "Amber reply", "Blue reply", "pilot-key");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotClosesIdleTabsWithoutCancellingAnActiveNeighbor(string name, bool explicitCancel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Watch, ct);
            var active = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), active);
            Assert.AreEqual("input-1", await PilotSend(user, active, ct));
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == active && (string?)r.Update["state"] == "running"),
                "acknowledged pilot prompt still running").WaitAsync(ct);
            await DiscoveryClose(user, sample.First, ct);
            await DiscoveryClose(user, sample.Watch, ct);
            Assert.IsEmpty(lab.Calls("session/cancel"));
            if (explicitCancel)
            {
                await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = active });
                await LinkHarness.Until(() => Cancelled() == 1, "explicit pilot cancel").WaitAsync(ct);
            }
            await DiscoveryClose(user, active, ct);
            int Cancelled() => user.Routed.Count(r => r.Address == active && (string?)r.Update["stopReason"] == "cancelled");
            Assert.AreEqual(1, Cancelled());
            Assert.AreEqual(active, (string?)lab.Calls("session/cancel").Single()["params"]!["sessionId"]);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(3, lab.Calls("session/close"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        lab.CheckDisk(PilotText);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotLimitsCreationAndPreservesEarlierGrants(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        await using (var watcher = await lab.ClientAsync(PilotMode, false, ct))
        {
            // The configured viewer must stay protected even before discovery.
            var duplicate = Path.Combine(sample.Home, "repeat-id");
            File.WriteAllText(duplicate, sample.Watch);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(watcher, lab.Workspace, ct));
            Assert.IsEmpty(lab.Calls("session/list"));
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            var initial = await DiscoveryList(watcher, null, ct);
            Assert.HasCount(3, initial["sessions"]!.AsArray());
            Assert.IsFalse(initial.ToJsonString().Contains(sample.Outside, StringComparison.Ordinal));
            foreach (var id in new[] { sample.First, sample.Outside })
            {
                File.WriteAllText(duplicate, id);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(watcher, lab.Workspace, ct));
            }
            File.Delete(duplicate);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => watcher.Resume(sample.Outside, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(watcher, sample.Outside, ct));
            Assert.IsFalse(user.ListChanges.Any(r => (string?)r["sessionId"] == sample.Outside));
            Assert.IsFalse((await DiscoveryList(watcher, null, ct)).ToJsonString().Contains(sample.Outside, StringComparison.Ordinal));
            await watcher.Resume(sample.Watch, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(watcher, sample.Watch, ct));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);

            HashSet<string> expected = [sample.First, sample.Second, sample.Watch];
            while (expected.Count < NativeDiscovery.Limit)
            {
                var created = await PilotNew(user, lab.Workspace, ct);
                Assert.IsTrue(expected.Add(created));
                await LinkHarness.Until(() => watcher.ListChanges.Any(change =>
                    (string?)change["sessionId"] == created && (string?)change["change"] == "added"),
                    "pilot publication", 5000).WaitAsync(ct);
            }
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, lab.Workspace, ct));
            var page = await DiscoveryList(watcher, null, ct);
            CollectionAssert.AreEquivalent(expected.ToArray(), page["sessions"]!.AsArray()
                .Select(s => (string)s!["sessionId"]!).ToArray());
            Assert.AreEqual("input-3", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 3", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(8, lab.Calls("session/new"));
        Assert.IsTrue(lab.Calls("session/list").All(c => c["params"]?["_meta"] is null));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "New sample", "Amber reply");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotRemembersExcludedIdsOnTheSurvivingHost(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        {
            var listed = await DiscoveryList(user, null, ct);
            Assert.IsFalse(listed.ToJsonString().Contains(sample.Outside, StringComparison.Ordinal));
            var first = await PilotNew(user, lab.Workspace, ct);
            await LinkHarness.Until(() => user.ListChanges.Any(r => (string?)r["sessionId"] == first),
                "published before replacement", 10000).WaitAsync(ct);
            await lab.CheckHostAsync(user, 1, ct);
        }
        await lab.StopAsync(restart: true);
        await lab.StartAsync(PilotMode, ct);
        await using (var next = await lab.ClientAsync(PilotMode, false, ct))
        {
            await lab.CheckHostAsync(next, 1, ct);
            // The replacement service has no catalog. It must not issue
            // another list or accept an old ID as a newly writable root.
            var duplicate = Path.Combine(sample.Home, "repeat-id");
            File.WriteAllText(duplicate, sample.Outside);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(next, lab.Workspace, ct));
            File.Delete(duplicate);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => next.Resume(sample.Outside, ct));
            Assert.IsFalse(next.ListChanges.Any(r => (string?)r["sessionId"] == sample.Outside));
            var fresh = await PilotNew(next, lab.Workspace, ct);
            Assert.AreNotEqual(sample.Outside, fresh);
            Assert.AreEqual("input-1", await PilotSend(next, fresh, ct));
            await PilotWait(next, fresh, "New sample 6 reply 1", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/list"));
        Assert.HasCount(3, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "New sample", sample.Outside);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotReopensCreatedAndSelectedTabs(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var service = await lab.StartAsync(PilotMode, ct);
        string created;
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            // The very first tab after initialize did not exist in the
            // bridge arguments. Only the original host knows its origin.
            created = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual("input-1", await PilotSend(user, created, ct));
            await PilotWait(user, created, "New sample 5 reply 1", ct);
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Watch, ct);
            string[] roots = [created, sample.First, sample.Watch];
            int States(string id) => user.Routed.Count(r => r.Address == id &&
                (string?)r.Update["sessionUpdate"] == "state_update" && (string?)r.Update["state"] == "idle");
            await LinkHarness.Until(() => roots.All(id => States(id) > 0) &&
                user.Routed.Any(r => r.Address == created && (string?)r.Update["stopReason"] == "end_turn"),
                "all three tabs idle").WaitAsync(ct);
            var prior = roots.ToDictionary(id => id, States);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => roots.All(id => States(id) > prior[id]),
                "three pilot tabs on the original host", 25000).WaitAsync(ct);
            var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreNotEqual(service, (int)status!["processId"]!);
            await lab.CheckHostAsync(user, 1, ct);
            await using var observer = await lab.ClientAsync(PilotMode, false, ct);
            await observer.Resume(created, ct);
            CollectionAssert.AreEqual(new[] { "New sample 5 reply 1" }, PilotAnswers(observer, created));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.Watch, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => observer.Rpc.SendRequestAsync("session/prompt",
                Keyed(created, "pilot-key", PilotText), ct));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.AreEqual("input-2", await PilotSend(user, created, ct));
            await PilotWait(observer, created, "New sample 5 reply 2", ct);
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == sample.First &&
                (string?)r.Update["stopReason"] == "end_turn"), "idle before closing the restored tabs").WaitAsync(ct);
            foreach (var id in roots) await DiscoveryClose(user, id, ct);
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(3, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.HasCount(5, lab.Calls("session/resume"));
        lab.CheckDisk(PilotText, "New sample", "pilot-key");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotRequiresItsHostAndSelection(string name, bool replaceHost)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string created;
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        {
            created = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual("input-1", await PilotSend(user, created, ct));
            await PilotWait(user, created, "New sample 5 reply 1", ct);
        }
        await lab.StopAsync(restart: !replaceHost);
        if (!replaceHost)
        {
            // Same IDs, different rights. No previous creation may leak.
            lab.PilotWriters = [sample.First];
            lab.PilotViewers = [sample.Watch, sample.Second];
        }

        await lab.StartAsync(PilotMode, ct);
        await using (var second = await lab.ClientAsync(PilotMode, false, ct))
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Resume(created, ct));
            var page = await DiscoveryList(second, null, ct);
            await lab.CheckHostAsync(second, replaceHost ? 2 : 1, ct);
            Assert.IsFalse(page.ToJsonString().Contains(created, StringComparison.Ordinal));
            var status = await second.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.IsFalse(status!.ToJsonString().Contains(created, StringComparison.Ordinal), "private host inventory");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Resume(created, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(second, created, ct));
            Assert.IsEmpty(lab.Calls("session/resume"));
        }
        await lab.StopAsync(restart: false);
        lab.PilotViewers = [.. lab.PilotViewers, created];
        await lab.StartAsync(PilotMode, ct);
        await using (var viewer = await lab.ClientAsync(PilotMode, true, ct))
        {
            await viewer.Resume(created, ct);
            await lab.CheckHostAsync(viewer, replaceHost ? 3 : 2, ct);
            CollectionAssert.AreEqual(new[] { "New sample 5 reply 1" }, PilotAnswers(viewer, created));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(viewer, created, ct));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        Assert.IsNull(lab.Calls("session/new").Single()["params"]?["_meta"]?["gorynych/nativeRead"]);
        lab.CheckDisk(PilotText, "New sample");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true, "no", false)]
    [DataRow("claude-acp", false, "yes", false)]
    [DataRow("codex-acp", false, "no", true)]
    [DataRow("claude-acp", true, "yes", true)]
    public async Task NativeProcessPilotRetakesAQuestionOnACreatedTab(string name, bool crash, string choice, bool siblings)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var decision = Path.Combine(sample.Home, "decision.json");
        var work = Path.Combine(sample.Home, "work.txt");
        File.WriteAllText(work, "permission");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            var question = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int asked = 0;
            user.Rpc.RequestHandler = (req, token) =>
            {
                Interlocked.Increment(ref asked);
                if (req.Method == "session/request_permission") question.TrySetResult(req.Params);
                return answer.Task.WaitAsync(token);
            };
            if (siblings)
            {
                await user.Resume(sample.First, ct);
                await user.Resume(sample.Watch, ct);
            }
            var created = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            try
            {
                Assert.AreEqual("input-1", await PilotSend(user, created, ct));
                var request = await question.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.AreEqual(created, (string?)request?["sessionId"]);
                Assert.AreEqual("review", (string?)request?["subject"]?["toolCall"]?["toolCallId"]);
                int RequiresAction() => user.Routed.Count(r => r.Address == created &&
                    (string?)r.Update["state"] == "requires_action");
                await LinkHarness.Until(() => RequiresAction() == 1, "original question").WaitAsync(ct);
                if (crash) await lab.CrashServiceAsync();
                else await lab.StopAsync(restart: true);
                await LinkHarness.Until(() => RequiresAction() == 2 || File.Exists(decision),
                    "retained pilot permission", 20000).WaitAsync(ct);
                Assert.IsFalse(File.Exists(decision), "No automatic choice on reconnect.");
                await lab.CheckHostAsync(user, 1, ct);
                await using var observer = await lab.ClientAsync(PilotMode, false, ct, requests: false);
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => DiscoveryList(observer, null, ct));
                await observer.Resume(created, ct);
                Assert.AreEqual(1, observer.Routed.Count(r => r.Address == created &&
                    (string?)r.Update["toolCallId"] == "review" && (string?)r.Update["status"] == "pending"));
                Assert.AreEqual(1, asked);
                Assert.HasCount(siblings ? 1 : 0, lab.Calls("session/list"));
                Assert.HasCount(siblings ? 2 : 0, lab.Calls("session/resume"));
                if (siblings)
                {
                    foreach (var id in new[] { sample.First, sample.Watch })
                        Assert.AreEqual(2, user.Routed.Count(r => r.Address == id && (string?)r.Update["state"] == "idle"),
                            "Each sibling rejoins without asking the blocked agent for another replay.");
                    await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.Watch, ct));
                }
                answer.SetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = choice } });
                await PilotWait(user, created, "New sample 5 reply 1", ct);
                await PilotWait(observer, created, "New sample 5 reply 1", ct);
                Assert.AreEqual(choice, (string?)JsonNode.Parse(File.ReadAllText(decision))!["result"]?["outcome"]?["optionId"]);
                Assert.AreEqual(1, asked);
                File.Delete(work);
                Assert.AreEqual("input-2", await PilotSend(observer, created, ct));
                await PilotWait(user, created, "New sample 5 reply 2", ct);
                if (siblings)
                {
                    Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
                    await PilotWait(user, sample.First, "Amber reply 2", ct);
                }
            }
            finally
            {
                answer.TrySetResult(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } });
            }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(siblings ? 3 : 2, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "New sample", "Review sample report");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotCreationCannotClaimAChild(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        // A live child must be protected even if no list ever mentioned it.
        string child = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(sample.Home, "announce-child"), child);
        File.WriteAllText(Path.Combine(sample.Home, "repeat-id"), child);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual(1, user.Routed.Count(r => r.Address == child &&
                (string?)r.Update["sessionUpdate"] == "replay_complete"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, lab.Workspace, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(child, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, child, ct));
            Assert.IsFalse(user.ListChanges.Any(r => (string?)r["sessionId"] == child));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            Assert.IsFalse(user.Routed.Any(r => r.Address == child && (string?)r.Update["messageId"] == "input-2"));
            await PilotWait(user, child, "Child continues", ct);
            CollectionAssert.AreEqual(new[] { "Child answer", "Child continues" }, PilotAnswers(user, child));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        lab.CheckDisk(PilotText, "Amber reply");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotRequiresOriginalSelectionBeforeDispatchingNew(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string previous;
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        {
            previous = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.AreEqual("input-1", await PilotSend(user, previous, ct));
            await PilotWait(user, previous, "New sample 5 reply 1", ct);
        }
        await lab.StopAsync(restart: true);
        // Every live ID is selected, but the original grant has changed.
        lab.PilotViewers = [sample.Watch, previous];
        await lab.StartAsync(PilotMode, ct);
        await using (var next = await lab.ClientAsync(PilotMode, false, ct))
        {
            await next.Resume(previous, ct);
            await lab.CheckHostAsync(next, 1, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(next, previous, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(next, lab.Workspace, ct));
            Assert.HasCount(1, lab.Calls("session/new"));
            await next.Resume(sample.Second, ct);
            Assert.AreEqual("input-2", await PilotSend(next, sample.Second, ct));
            await PilotWait(next, sample.Second, "Blue reply 2", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "New sample");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotDistinguishesAChildAcrossTheCreationReply(string name, bool early)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var child = sample.Outside;
        File.WriteAllText(Path.Combine(sample.Home, early ? "before-child" : "after-child"), child);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        await using (var observer = await lab.ClientAsync(PilotMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            if (early)
            {
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, lab.Workspace, ct));
                Assert.HasCount(3, (await DiscoveryList(observer, null, ct))["sessions"]!.AsArray());
                Assert.IsEmpty(PilotAnswers(user, child));
            }
            else
            {
                var created = await PilotNew(user, lab.Workspace, ct);
                await PilotWait(user, child, "Live child", ct);
                await LinkHarness.Until(() => observer.ListChanges.Any(r => (string?)r["sessionId"] == created),
                    "published creation").WaitAsync(ct);
                await observer.Resume(created, ct);
                CollectionAssert.AreEqual(new[] { "Live child" }, PilotAnswers(observer, child));
                Assert.AreEqual(1, observer.Routed.Count(r => r.Address == child &&
                    (string?)r.Update["sessionUpdate"] == "replay_complete"));
                Assert.AreEqual("input-1", await PilotSend(user, created, ct));
                await PilotWait(observer, created, "New sample 5 reply 1", ct);
            }
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => observer.Resume(child, ct));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, sample.First, "Amber reply 2", ct);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(early ? 1 : 2, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        lab.CheckDisk(PilotText, "Live child");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotRejoinsAWorkingTabAfterItsLastReaderLeaves(string name, bool created)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        File.WriteAllText(Marker("work.txt"), "background");
        File.WriteAllText(Marker("hold-work"), "");
        var service = await lab.StartAsync(PilotMode, ct);
        string root;
        try
        {
            await using (var original = await lab.ClientAsync(PilotMode, false, ct))
            {
                root = created ? await PilotNew(original, lab.Workspace, ct) : sample.First;
                if (!created) await original.Resume(root, ct);
                await lab.CheckHostAsync(original, 1, ct);
                Assert.AreEqual(created ? "input-1" : "input-2", await PilotSend(original, root, ct));
                await LinkHarness.Until(() => File.Exists(Marker("paused")) &&
                    original.Rows.Any(r => r["background"] is JsonArray { Count: 2 }),
                    "work held past the creator's disconnect", 15000).WaitAsync(ct);
            }

            // The original process, host and stream all survive. A different
            // client needs a fresh subscription to the published writer.
            await using var returning = await lab.ClientAsync(PilotMode, true, ct);
            await lab.CheckHostAsync(returning, 1, ct);
            var status = await returning.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreEqual(service, (int)status!["processId"]!);
            var resume = await returning.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            Assert.IsTrue(returning.Rows.Any(r => r["background"] is JsonArray { Count: 2 }));
            File.WriteAllText(Marker("release"), "");
            await LinkHarness.Until(() => returning.Rows.Any(r => (string?)r["terminalId"] == "report-term" &&
                    (int?)r["exitStatus"]?["exitCode"] == 0) &&
                returning.Rows.Last(r => r["background"] is JsonArray)["background"] is JsonArray { Count: 0 },
                "background work finished for the new reader", 15000).WaitAsync(ct);
            File.Delete(Marker("work.txt"));
            Assert.AreNotEqual("read-only", (string?)resume?["_meta"]?["gorynych/interactivity"]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => returning.Rpc.SendRequestAsync("session/prompt",
                Keyed(root, "no-owner", PilotText), ct));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.AreEqual(created ? "input-2" : "input-3", await PilotSend(returning, root, ct));
            await PilotWait(returning, root, created ? "New sample 5 reply 2" : "Amber reply 3", ct);
        }
        finally { File.WriteAllText(Marker("release"), ""); }
        await lab.StopAsync(false);
        Assert.HasCount(created ? 1 : 0, lab.Calls("session/new"));
        Assert.HasCount(created ? 0 : 1, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "no-owner", "report-term");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotRetakesNeighborsOfABackgroundJob(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string Marker(string path) => Path.Combine(sample.Home, path);
        File.WriteAllText(Marker("work.txt"), "background");
        File.WriteAllText(Marker("hold-work"), "");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Watch, ct);
            var active = await PilotNew(user, lab.Workspace, ct);
            await lab.CheckHostAsync(user, 1, ct);
            int Jobs() => user.Routed.Count(r => r.Address == active && (string?)r.Update["state"] == "idle" &&
                r.Update["background"] is JsonArray { Count: 2 });
            try
            {
                Assert.AreEqual("input-1", await PilotSend(user, active, ct));
                await LinkHarness.Until(() => Jobs() == 1 && File.Exists(Marker("paused")),
                    "pilot background started", 15000).WaitAsync(ct);
                if (crash) await lab.CrashServiceAsync();
                else await lab.StopAsync(restart: true);
                await LinkHarness.Until(() => (Jobs() == 2 && PilotAnswers(user, sample.First).Length == 2 &&
                    PilotAnswers(user, sample.Watch).Length == 2) ||
                    lab.Calls("session/resume").Length > 2 || lab.Calls("session/list").Length > 1,
                    "three tabs after background reconnect", 20000).WaitAsync(ct);
                Assert.HasCount(2, lab.Calls("session/resume"), "No request to the occupied adapter.");
                await lab.CheckHostAsync(user, 1, ct);
                await using var observer = await lab.ClientAsync(PilotMode, false, ct);
                await observer.Resume(sample.First, ct);
                await observer.Resume(sample.Watch, ct);
                await observer.Resume(active, ct);
                CollectionAssert.AreEqual(new[] { "Amber reply 1" }, PilotAnswers(observer, sample.First));
                CollectionAssert.AreEqual(new[] { "Locked reply 1" }, PilotAnswers(observer, sample.Watch));
                Assert.AreEqual(1, observer.Routed.Count(r => r.Address == active &&
                    r.Update["background"] is JsonArray { Count: 2 }));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(observer, sample.Watch, ct));
                Assert.HasCount(1, lab.Calls("session/list"));
                Assert.HasCount(1, lab.Calls("session/prompt"));
                File.WriteAllText(Marker("release"), "");
                foreach (var reader in new[] { user, observer })
                    await LinkHarness.Until(() => reader.Routed.Any(r => r.Address == active &&
                        (string?)r.Update["terminalId"] == "report-term" && (int?)r.Update["exitStatus"]?["exitCode"] == 0),
                        "original terminal finished").WaitAsync(ct);
                File.Delete(Marker("work.txt"));
                Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
                await PilotWait(observer, sample.First, "Amber reply 2", ct);
            }
            finally { File.WriteAllText(Marker("release"), ""); }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("session/new"));
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(2, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "report-term");
    }

    static async Task<string> PilotNew(ProcessReader client, string cwd, CancellationToken ct)
    {
        var result = await client.Rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = cwd, ["mcpServers"] = new JsonArray(),
        }, ct);
        return (string)result!["sessionId"]!;
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessPilotCreateAndContinueBesideExistingTabs(string name, bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, bridge, ct))
        await using (var observer = await lab.ClientAsync(PilotMode, !bridge, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Watch, ct);
            await lab.CheckHostAsync(user, 1, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, "relative", ct));
            var first = await PilotNew(user, lab.Workspace, ct);
            Assert.AreEqual("input-1", await PilotSend(user, first, ct));
            await PilotWait(user, first, "New sample 5 reply 1", ct);
            await observer.Resume(first, ct);
            var second = await PilotNew(observer, lab.Workspace, ct);
            Assert.AreNotEqual(first, second);
            Assert.AreEqual("input-1", await PilotSend(observer, second, ct));
            await PilotWait(observer, second, "New sample 6 reply 1", ct);
            await user.Resume(second, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, sample.Watch, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Rpc.SendRequestAsync("session/prompt",
                Keyed(first, "pilot-key", PilotText), ct));
            var page = await DiscoveryList(observer, null, ct);
            var ids = page["sessions"]!.AsArray().Select(s => (string)s!["sessionId"]!).ToArray();
            CollectionAssert.AreEquivalent(new[] { sample.First, sample.Second, sample.Watch, first, second }, ids);
            await DiscoveryClose(observer, first, ct);
            Assert.IsEmpty(lab.Calls("session/close"));
            await DiscoveryClose(user, first, ct);
            await user.Resume(first, ct);
            Assert.AreEqual("input-2", await PilotSend(user, first, ct));
            Assert.AreEqual("input-2", await PilotSend(user, second, ct));
            Assert.AreEqual("input-2", await PilotSend(user, sample.First, ct));
            await PilotWait(user, first, "New sample 5 reply 2", ct);
            await PilotWait(observer, second, "New sample 6 reply 2", ct);
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            Assert.IsTrue(PilotAnswers(user, first).All(t => t.StartsWith("New sample 5 ", StringComparison.Ordinal)));
            Assert.IsTrue(PilotAnswers(user, second).All(t => t.StartsWith("New sample 6 ", StringComparison.Ordinal)));
            await lab.CheckHostAsync(observer, 1, ct);
            Assert.HasCount(3, lab.Calls("session/resume"));
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(2, lab.Calls("session/new"));
        Assert.HasCount(5, lab.Calls("session/prompt"));
        lab.CheckDisk(PilotText, "New sample", "Amber reply", "pilot-key");
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessPilotAnswersSiblingWhileCreating(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        File.WriteAllText(Path.Combine(sample.Home, "answer-during-new"), "");
        File.WriteAllText(Path.Combine(sample.Home, "hold-new"), "");
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        await using (var observer = await lab.ClientAsync(PilotMode, false, ct))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            var submitted = PilotSend(user, sample.First, ct);
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "ack-held")), "sibling request").WaitAsync(ct);
            var creation = PilotNew(observer, lab.Workspace, ct);
            try
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")), "entered creation").WaitAsync(ct);
                var catalog = JsonNode.Parse(File.ReadAllText(Path.Combine(sample.Home, "pilot.json")))!.AsArray();
                var unknown = (string)catalog.Last()!["sessionId"]!;
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(unknown, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotSend(user, unknown, ct));
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PilotNew(user, lab.Workspace, ct));
                Assert.HasCount(1, lab.Calls("session/new"));
                var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                Assert.AreEqual(sample.First, (string?)status!["sessionDetails"]?.AsArray().Single()?["sessionId"]);
                Assert.IsFalse(status.ToJsonString().Contains(unknown, StringComparison.Ordinal));
                Assert.IsFalse(creation.IsCompleted);
                Assert.IsFalse(user.ListChanges.Any(r => (string?)r["sessionId"] == unknown));
                Assert.AreEqual("input-2", await submitted.WaitAsync(TimeSpan.FromSeconds(10), ct));
                await PilotWait(user, sample.First, "Amber reply 2", ct);
                Assert.IsFalse(creation.IsCompleted);
                Assert.HasCount(1, lab.Calls("session/resume"));
            }
            finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
            var created = await creation;
            // Another connection learns the ID on publication. Only the
            // creator can act at the exact response delimiter.
            await LinkHarness.Until(() => user.ListChanges.Any(r => (string?)r["sessionId"] == created &&
                (string?)r["change"] == "added"), "creator's answer published", 10000).WaitAsync(ct);
            await user.Resume(created, ct);
            Assert.AreEqual("input-1", await PilotSend(user, created, ct));
            await PilotWait(observer, created, "New sample 5 reply 1", ct);
            Assert.HasCount(2, lab.Calls("session/prompt"));
        }
        await lab.StopAsync(restart: false);
        lab.CheckDisk(PilotText);
    }
}
