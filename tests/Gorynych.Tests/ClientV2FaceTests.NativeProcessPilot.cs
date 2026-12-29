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
}
