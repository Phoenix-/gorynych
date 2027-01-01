using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    sealed class PairController : IAsyncDisposable
    {
        readonly Process process;
        readonly Task<string> errors;
        internal readonly StringBuilder Output = new();

        internal PairController(PilotCase sample, ProcessLab lab, string secondCwd, string? other = null)
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var project = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName, "tools", "Gorynych.PilotPair");
            var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_PAIR_EXE") ??
                Path.Combine(project, "bin", output.Parent.Name, output.Name, TestDirs.Exe("Gorynych.PilotPair"));
            Assert.IsTrue(File.Exists(exe), exe);
            process = Process.Start(new ProcessStartInfo(exe, [
                "--service", PeerExecutable(), "--pipe", lab.Pipe,
                "--data", Path.Combine(sample.Home, "coordination"),
                "--root", sample.First, "--cwd", lab.Workspace,
                "--root", other ?? sample.Second, "--cwd", secondCwd])
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            })!;
            errors = process.StandardError.ReadToEndAsync();
        }

        internal async Task<JsonObject> Request(string? command, CancellationToken ct)
        {
            if (command is not null) await process.StandardInput.WriteLineAsync(command);
            var line = await process.StandardOutput.ReadLineAsync(ct);
            Assert.IsNotNull(line, "Pair exited before answering.");
            Output.AppendLine(line);
            var reply = JsonNode.Parse(line)!.AsObject();
            if (command is not null) Assert.IsFalse(reply.ContainsKey("pins"));
            return reply;
        }

        internal async Task<JsonObject> Expect(string? command, string state, CancellationToken ct)
        {
            var response = await Request(command, ct);
            Assert.AreEqual(state, (string?)response["state"], response.ToJsonString());
            Assert.AreEqual(true, (bool?)response["ok"], response.ToJsonString());
            return response;
        }

        internal async Task<JsonObject> Until(Func<JsonObject, bool> condition, CancellationToken ct, string state = "ready")
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            while (true)
            {
                var reply = await Request("status", timeout.Token);
                if (condition(reply)) return reply;
                Assert.AreEqual(state, (string?)reply["state"], reply.ToJsonString());
                await Task.Delay(30, timeout.Token);
            }
        }

        internal Task WriteCommand(string line) => process.StandardInput.WriteLineAsync(line);

        internal void Eof() => process.StandardInput.Close();

        internal async Task CheckExit(CancellationToken ct)
        {
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.AreEqual(0, process.ExitCode);
            Assert.IsNull(await process.StandardOutput.ReadLineAsync(ct), "Unexpected output after shutdown");
        }

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                if (!process.HasExited) Eof();
                if (!process.WaitForExit(10000)) process.Kill();
                await process.WaitForExitAsync();
                Assert.AreEqual("", await errors);
            }
        }
    }

    // Receive the synthetic declarations through a private pipe. The fake
    // writes only the redacted version to its request trace.
    sealed class PairObserver : IAsyncDisposable
    {
        readonly NamedPipeServerStream port;
        readonly CancellationTokenSource stop = new();
        internal readonly Task<Dictionary<string, JsonObject>> Servers;

        internal PairObserver(string home, int count = 2)
        {
            var id = Guid.NewGuid().ToString("N");
            port = PipeListener.Create("pair-" + id);
            File.WriteAllText(Path.Combine(home, "pair-observer"), id);
            Servers = Capture(count);
        }

        async Task<Dictionary<string, JsonObject>> Capture(int count)
        {
            var servers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            while (servers.Count < count)
            {
                await port.WaitForConnectionAsync(stop.Token);
                using var input = new StreamReader(port, leaveOpen: true);
                var frame = JsonNode.Parse((await input.ReadLineAsync(stop.Token))!)!;
                port.Disconnect();
                servers.Add((string)frame["root"]!, frame["server"]!.AsObject());
            }
            return servers;
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await Servers; } catch (OperationCanceledException) { }
            await port.DisposeAsync();
            stop.Dispose();
        }
    }

    // The opt-in size exceeds both former replay limits on each reader.
    static int PairRows => Environment.GetEnvironmentVariable("GORYNYCH_TEST_PAIR_LARGE") == "1" ? 65_540 : 288;

    static string PairContent(bool first) => new(first ? 'a' : 'b', 2048);

    static string SetupPair(PilotCase sample, ProcessLab lab, bool large)
    {
        lab.PilotViewers = [];
        var cwd = Directory.CreateDirectory(Path.Combine(sample.Home, "second workspace")).FullName;
        var catalog = Path.Combine(sample.Home, "pilot.json");
        var rows = JsonNode.Parse(File.ReadAllText(catalog))!.AsArray();
        rows.Single(row => (string?)row!["sessionId"] == sample.Second)!["cwd"] = cwd;
        File.WriteAllText(catalog, rows.ToJsonString());
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        File.WriteAllText(Path.Combine(sample.Home, "peer-refresh"), "complete");
        if (large)
        {
            File.WriteAllLines(Path.Combine(sample.Home, "past-child"), [sample.First, "idle"]);
            using var file = File.AppendText(Path.Combine(sample.Home, "pilot-events.jsonl"));
            var count = PairRows;
            foreach (var root in lab.PilotWriters)
            {
                string content = PairContent(root == sample.First);
                for (int i = 0; i < count; i++)
                    file.WriteLine(new JsonObject
                    {
                        ["sessionId"] = root,
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message", ["messageId"] = "long-" + i,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = content }),
                        },
                    }.ToJsonString());
            }
        }
        return cwd;
    }

    static IsolatedTools PairTools(JsonObject declaration)
    {
        Assert.AreEqual("stdio", (string?)declaration["type"]);
        Assert.AreEqual(Path.GetFullPath(PeerExecutable()), (string?)declaration["command"]);
        var args = declaration["args"]!.AsArray();
        Assert.HasCount(5, args);
        Assert.AreEqual("peers", (string?)args[0]);
        Assert.AreEqual("--pipe", (string?)args[1]);
        Assert.AreEqual("--token", (string?)args[3]);
        return new IsolatedTools((string)args[2]!, (string)args[4]!);
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeProcessPilotPairServesBothLongEditorsWithoutStartingATurn(bool reverse)
    {
        var count = PairRows;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(count > 288 ? 8 : 2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var cwd = SetupPair(sample, lab, true);
        await using var observer = new PairObserver(sample.Home);
        await using var pair = new PairController(sample, lab, cwd);
        lab.PeerPins = (await pair.Expect(null, "prepared", ct))["pins"]!.AsArray().Select(p => (string)p!).ToArray();
        Assert.HasCount(2, lab.PeerPins.Distinct().ToArray());
        var pid = await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(sample.First, ct);
        await editor.Resume(sample.Second, ct);
        await lab.CheckHostAsync(editor, 1, ct);
        Assert.AreEqual("not_bound", (string?)(await pair.Request("enable", ct))["error"]);
        var timer = Stopwatch.StartNew();
        var bound = await pair.Expect("attach " + pid, "bound", ct);
        Console.WriteLine($"Attached two roots with {count} extra rows each in {timer.Elapsed.TotalSeconds:F2}s");
        Assert.AreEqual(2, (int?)bound["attached"]);
        string a = reverse ? sample.Second : sample.First, b = reverse ? sample.First : sample.Second;
        var servers = await observer.Servers.WaitAsync(ct);
        await using var first = PairTools(servers[a]);
        await using var second = PairTools(servers[b]);
        await first.InitializeAsync(ct);
        await second.InitializeAsync(ct);
        const string body = "Two different working directories\nUnicode \u03a9 and two senders.";
        await first.CallAsync(false, b, body, false, ct, denied: true);
        await pair.Expect("enable", "ready", ct);
        await first.ListPeerAsync(b, ct);
        await second.ListPeerAsync(a, ct);
        await first.CallAsync(false, sample.Outside, body, false, ct, denied: true);
        await second.CallAsync(true, Guid.NewGuid().ToString("N"), body, false, ct, denied: true);
        await first.CallAsync(false, b, body, true, ct, denied: true);
        foreach (var root in lab.PilotWriters)
        {
            Assert.AreEqual(1, editor.Routed.Count(r => r.Address == root && (string?)r.Update["sessionUpdate"] == "replay_complete"));
            var content = PairContent(root == sample.First);
            int i = 0;
            foreach (var row in editor.Routed)
            {
                if (row.Address != root || (string?)row.Update["messageId"] is not { } id ||
                    !id.StartsWith("long-", StringComparison.Ordinal)) continue;
                Assert.AreEqual("long-" + i++, id);
                Assert.AreEqual(content, (string?)row.Update["content"]![0]!["text"]);
            }
            Assert.AreEqual(count, i);
            CollectionAssert.AreEqual(new[] { "", (string)servers[root]["name"]! }, OpenServers(lab, root));
        }
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method));

        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
        await PilotSend(editor, b, ct, "user initiated");
        await pair.Until(s => s["roots"]!.AsArray().Any(r => (string?)r!["id"] == b && (string?)r["activity"] == "running"), ct);
        var original = (await first.CallAsync(false, b, body, true, ct))!;
        await pair.Until(s => (int?)s["delivered"] == 1, ct);
        await first.CallAsync(true, original, body, false, ct, denied: true);
        var reply = (await second.CallAsync(true, original, "linked answer", false, ct))!;
        await pair.Until(s => (int?)s["delivered"] == 2, ct);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
        var follow = (await first.CallAsync(true, reply, body, false, ct))!;
        var last = await pair.Until(s => (int?)s["delivered"] == 3, ct);
        Assert.AreEqual(0, (int?)last["pending"]);
        Assert.AreEqual(0, (int?)last["uncertain"]);
        Assert.AreEqual(0, (int?)last["inFlight"]);
        Assert.AreNotEqual(original, follow);
        await lab.CheckHostAsync(editor, 1, ct);
        Assert.AreEqual(0, (int?)(await pair.Expect("stop", "stopped", ct))["attached"]);
        Assert.HasCount(4, lab.Calls("session/resume"));
        Assert.HasCount(3, lab.Calls("session/prompt"));
        var injection = lab.Calls(GorynychProtocol.MethodSteering).Single();
        Assert.AreEqual(b, (string?)injection["params"]!["sessionId"]);
        StringAssert.Contains((string)injection["params"]!["prompt"]![0]!["text"]!, original);
        var sent = lab.Calls("session/prompt");
        StringAssert.Contains((string)sent[1]["params"]!["prompt"]![0]!["text"]!, "reply_to " + original);
        StringAssert.Contains((string)sent[2]["params"]!["prompt"]![0]!["text"]!, "reply_to " + reply);
        Assert.IsEmpty(lab.Calls("session/cancel"));
        await lab.StopAsync(false);
        foreach (var server in servers.Values)
        {
            string token = (string)server["args"]![4]!;
            Assert.IsFalse(pair.Output.ToString().Contains(token));
            lab.CheckDisk(token);
        }
        Assert.IsFalse(pair.Output.ToString().Contains("Two different working"));
    }

    static async Task ExercisePair(Func<PilotCase, ProcessLab, ProcessReader, PairController,
        Dictionary<string, JsonObject>, CancellationToken, Task> exercise, bool soak = false, bool enable = true, int expectedCancels = 0)
    {
        using var limit = new CancellationTokenSource(soak ? ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3)
            : TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var cwd = SetupPair(sample, lab, soak);
        await using var observer = new PairObserver(sample.Home);
        await using var pair = new PairController(sample, lab, cwd);
        lab.PeerPins = (await pair.Expect(null, "prepared", ct))["pins"]!.AsArray().Select(p => (string)p!).ToArray();
        var pid = await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(sample.First, ct);
        await editor.Resume(sample.Second, ct);
        await lab.CheckHostAsync(editor, 1, ct);
        await pair.Expect("attach " + pid, "bound", ct);
        var servers = await observer.Servers.WaitAsync(ct);
        if (enable) await pair.Expect("enable", "ready", ct);
        try { await exercise(sample, lab, editor, pair, servers, ct); }
        finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
        await lab.StopAsync(false);
        foreach (var server in servers.Values)
        {
            string token = (string)server["args"]![4]!;
            Assert.IsFalse(pair.Output.ToString().Contains(token));
            lab.CheckDisk(token);
            Assert.IsFalse(File.ReadAllText(Path.Combine(sample.Home, "calls.jsonl")).Contains(token));
        }
        Assert.HasCount(expectedCancels, lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    public Task NativeProcessPilotPairSurvivesTheRealIdleDeadline()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_PAIR_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_PAIR_IDLE=1 for the ten-minute foreground pair test.");
        return ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            await using var first = PairTools(servers[sample.First]);
            await using var second = PairTools(servers[sample.Second]);
            await first.InitializeAsync(ct);
            await second.InitializeAsync(ct);
            // Remove *both* ordinary readers. Only the two private readers
            // can hold the native sessions until the operator explicitly stops.
            await DiscoveryClose(editor, sample.First, ct);
            await DiscoveryClose(editor, sample.Second, ct);
            var timer = Stopwatch.StartNew();
            await Task.Delay(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromSeconds(4), ct);
            Console.WriteLine($"Quiet time {timer.Elapsed.TotalSeconds:F2}s");
            Assert.HasCount(4, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            var status = await pair.Expect("status", "ready", ct);
            Assert.AreEqual(2, (int?)status["attached"]);
            await first.ListPeerAsync(sample.Second, ct);
            var id = await first.CallAsync(false, sample.Second, "after idle", false, ct);
            await pair.Until(s => (int?)s["delivered"] == 1, ct);
            await second.CallAsync(true, id!, "still connected", false, ct);
            await pair.Until(s => (int?)s["delivered"] == 2, ct);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.AreEqual(0, (int?)(await pair.Expect("stop", "stopped", ct))["attached"]);
            await editor.Resume(sample.First, ct);
            await editor.Resume(sample.Second, ct);
            foreach (var root in lab.PilotWriters)
                CollectionAssert.AreEqual(new[] { "", (string)servers[root]["name"]!, "" }, OpenServers(lab, root));
            await lab.CheckHostAsync(editor, 1, ct);
        }, soak: true);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("wrong-pid")]
    [DataRow("wrong-workspace")]
    [DataRow("wrong-root")]
    [DataRow("extra")]
    [DataRow("unsigned")]
    [DataRow("missing-reader")]
    [DataRow("busy")]
    [DataRow("late-idle")]
    public async Task NativeProcessPilotPairRefusesUnsafeAttachment(string reason)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var cwd = SetupPair(sample, lab, false);
        if (reason == "extra") lab.PilotViewers = [sample.Watch];
        await using var pair = new PairController(sample, lab, reason == "wrong-workspace" ? lab.Workspace : cwd,
            reason == "wrong-root" ? sample.Outside : null);
        var pins = (await pair.Expect(null, "prepared", ct))["pins"]!.AsArray();
        if (reason != "unsigned") lab.PeerPins = pins.Select(p => (string)p!).ToArray();
        if (reason == "late-idle") File.WriteAllText(Path.Combine(sample.Home, "peer-refresh"), "late");
        var pid = await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(sample.First, ct);
        if (reason != "missing-reader") await editor.Resume(sample.Second, ct);
        await lab.CheckHostAsync(editor, 1, ct);
        if (reason == "busy")
        {
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.First);
            await PilotSend(editor, sample.First, ct);
            await LinkHarness.Until(() => PilotRunning(editor, sample.First), "human turn").WaitAsync(ct);
        }
        var result = await pair.Request("attach " + (reason == "wrong-pid" ? Environment.ProcessId : pid), ct);
        Assert.AreEqual(false, (bool?)result["ok"], result.ToJsonString());
        Assert.AreEqual("faulted", (string?)result["state"], result.ToJsonString());
        Assert.AreEqual(0, (int?)result["attached"]);
        Assert.AreEqual("not_bound", (string?)(await pair.Request("enable", ct))["error"]);
        Assert.AreEqual("already_used", (string?)(await pair.Request("attach " + pid, ct))["error"]);
        await pair.Expect("stop", "stopped", ct);
        if (reason is "wrong-workspace" or "extra" or "wrong-root" or "wrong-pid" or "unsigned" or "busy")
            Assert.IsTrue(lab.Calls("session/resume").All(c => c["params"]!["mcpServers"] is null or JsonArray { Count: 0 }));
        Assert.HasCount(reason == "busy" ? 1 : 0, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        if (reason == "busy")
        {
            Assert.IsTrue(PilotRunning(editor, sample.First));
            await editor.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(sample.First, "human finish"), ct);
            await editor.WaitForTurn(ct);
        }
        await lab.StopAsync(false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("stop")]
    [DataRow("eof")]
    [DataRow("idle")]
    [DataRow("bound")]
    public Task NativeProcessPilotPairQueuesOnlyUntilIdleOrRelease(string action) =>
        ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            var a = sample.First;
            var b = sample.Second;
            await using var tools = PairTools(servers[a]);
            await tools.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
            await PilotSend(editor, b, ct, "human turn");
            await LinkHarness.Until(() => PilotRunning(editor, b), "human running").WaitAsync(ct);
            await pair.Until(s => (string?)s["roots"]![1]!["activity"] == "running", ct, action == "bound" ? "bound" : "ready");
            string? first = null;
            if (action == "bound")
            {
                Assert.AreEqual("pair_not_quiet", (string?)(await pair.Request("enable", ct))["error"]);
                await tools.CallAsync(false, b, "denied", true, ct, denied: true);
            }
            else
            {
                first = await tools.CallAsync(false, b, "queued once", false, ct);
                await tools.CallAsync(false, b, "queued twice", false, ct);
                await tools.CallAsync(false, b, "cannot jump", true, ct, denied: true);
                var queued = await pair.Expect("status", "ready", ct);
                Assert.AreEqual(2, (int?)queued["pending"]);
                Assert.AreEqual(0, (int?)queued["inFlight"]);
                Assert.AreEqual(0, (int?)queued["uncertain"]);
            }
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
            if (action == "stop" || action == "eof")
            {
                if (action == "stop")
                {
                    var end = await pair.Expect("stop", "stopped", ct);
                    Assert.AreEqual(0, (int?)end["attached"]);
                    Assert.AreEqual(2, (int?)end["pending"]);
                    Assert.AreEqual(0, (int?)end["uncertain"]);
                }
                else pair.Eof();
                await pair.CheckExit(ct);
                var saved = new MailboxStore(Path.Combine(sample.Home, "coordination", "gorynych.db")).Find(first!);
                Assert.IsNotNull(saved);
                Assert.IsNull(saved["acpSubmission"]);
                Assert.AreNotEqual(true, (bool?)saved["delivered"]);
            }
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
            Assert.IsTrue(PilotRunning(editor, b));
            await editor.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(b, "finish manually"), ct);
            await editor.WaitForTurn(ct);
            if (action == "idle")
            {
                await pair.Until(s => (int?)s["delivered"] == 2, ct);
                var calls = lab.Calls("session/prompt");
                Assert.HasCount(3, calls);
                StringAssert.Contains((string)calls[1]["params"]!["prompt"]![0]!["text"]!, "queued once");
                StringAssert.Contains((string)calls[2]["params"]!["prompt"]![0]!["text"]!, "queued twice");
                await pair.Expect("stop", "stopped", ct);
            }
            else
            {
                if (action == "bound")
                {
                    await pair.Until(s => (string?)s["roots"]![1]!["activity"] == "idle", ct, "bound");
                    await pair.Expect("enable", "ready", ct);
                    await pair.Expect("stop", "stopped", ct);
                }
                await using var next = await lab.ClientAsync(PilotMode, false, ct);
                await next.Resume(a, ct);
                await next.Resume(b, ct);
                foreach (var root in lab.PilotWriters)
                    CollectionAssert.AreEqual(new[] { "", (string)servers[root]["name"]!, "" }, OpenServers(lab, root));
                Assert.HasCount(1, lab.Calls("session/prompt"));
            }
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        }, enable: action != "bound");

    [TestMethod, DoNotParallelize]
    [DataRow("stop")]
    [DataRow("crash")]
    [DataRow("late")]
    [DataRow("wrong-id")]
    [DataRow("lost-echo")]
    public Task NativeProcessPilotPairNeverResubmitsAnUnconfirmedCorrection(string action) =>
        ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            var a = sample.First;
            var b = sample.Second;
            await using var tools = PairTools(servers[a]);
            await tools.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
            bool hold = action is "stop" or "crash" or "lost-echo";
            if (hold) File.WriteAllText(Path.Combine(sample.Home, action == "lost-echo" ? "hold-echo" : "hold-steer-reply"), "");
            File.WriteAllText(Path.Combine(sample.Home, "steering"),
                action switch { "late" or "wrong-id" => action, "lost-echo" => "ack-first", _ => "chunk" });
            await PilotSend(editor, b, ct, "human starts this turn");
            await pair.Until(s => (string?)s["roots"]![1]!["activity"] == "running", ct);
            const string text = "this letter belongs to this turn only";
            var id = await tools.CallAsync(false, b, text, true, ct);
            Assert.IsNotNull(id);
            if (hold)
            {
                await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")), "held adapter reply").WaitAsync(ct);
                var during = await pair.Expect("status", "ready", ct);
                Assert.AreEqual(1, (int?)during["inFlight"]);
                Assert.AreEqual(0, (int?)during["delivered"]);
                if (action == "crash") await lab.CrashServiceAsync();
            }
            if (action is "crash" or "late" or "wrong-id")
            {
                var off = await pair.Until(s => (string?)s["state"] == "faulted", ct);
                Assert.AreEqual(0, (int?)off["attached"]);
                Assert.AreEqual(1, (int?)off["uncertain"]);
                Assert.AreEqual(false, (bool?)off["ok"]);
            }
            var end = await pair.Expect("stop", "stopped", ct);
            Assert.AreEqual(0, (int?)end["attached"]);
            Assert.AreEqual(1, (int?)end["uncertain"]);
            Assert.AreEqual(0, (int?)end["inFlight"]);
            Assert.AreEqual(0, (int?)end["pending"]);
            Assert.AreEqual(0, (int?)end["delivered"]);
            Assert.IsFalse(pair.Output.ToString().Contains(text));
            await pair.CheckExit(ct);
            File.WriteAllText(Path.Combine(sample.Home, "release"), "");
            var stored = new MailboxStore(Path.Combine(sample.Home, "coordination", "gorynych.db")).Find(id);
            Assert.IsNotNull(stored);
            Assert.IsNotNull(stored["acpSubmission"]);
            Assert.AreNotEqual(true, (bool?)stored["delivered"]);
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("$/cancel_request"));
        });

    static async Task<JsonNode?> PairRpc(JsonObject server, string method, JsonObject request, CancellationToken ct)
    {
        var port = await ServicePipe.ConnectAsync((string)server["args"]![2]!, TimeSpan.FromSeconds(5), ct);
        Assert.IsNotNull(port);
        await using var rpc = new JsonRpcConnection(port, port, "isolated declaration");
        rpc.Start();
        await rpc.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }, ct);
        return await rpc.SendRequestAsync(method, request.DeepClone(), ct);
    }

    [TestMethod, DoNotParallelize]
    public Task NativeProcessPilotPairRestrictsBothTokensAndRecoversTheSameReceipt() =>
        ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            var a = servers[sample.First];
            var b = servers[sample.Second];
            var token = (string)a["args"]![4]!;
            var other = (string)b["args"]![4]!;
            Assert.IsFalse(token == other);
            var lookup = new JsonObject { ["token"] = token, ["paged"] = true };
            async Task Reject(string method, JsonObject frame)
            {
                var e = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => PairRpc(a, method, frame, ct));
                Assert.IsFalse(e.Message.Contains(token) || e.Message.Contains(other) || e.Message.Contains("private text"));
            }
            await Reject(GorynychProtocol.MethodPeers, new JsonObject { ["token"] = Guid.NewGuid().ToString("N") });
            await Reject("session/new", lookup);
            await Reject("session/cancel", lookup);
            await Reject("session/prompt", lookup);
            await Reject("_gorynych/start", lookup);
            foreach (var filter in new[] { sample.Second[..8], "Blue", sample.First, "Outside" })
            {
                lookup["query"] = filter;
                var list = await PairRpc(a, GorynychProtocol.MethodPeers, lookup, ct);
                var rows = list!["sessions"]!.AsArray();
                Assert.AreEqual(sample.First, (string?)list["caller"]);
                if (filter == sample.First || filter == "Outside") Assert.IsEmpty(rows);
                else Assert.AreEqual(sample.Second, (string?)rows.Single()!["session_id"]);
            }
            var id = Guid.NewGuid().ToString("N");
            var frame = new JsonObject
            {
                ["sessionId"] = sample.Second, ["text"] = "private text",
                ["_meta"] = new JsonObject
                {
                    [GorynychProtocol.MetaPeerToken] = token,
                    [GorynychProtocol.MetaMessageRequestId] = id,
                },
            };
            const string send = GorynychProtocol.MethodSendMessage;
            await Reject(send, new JsonObject { ["sessionId"] = sample.Second, ["text"] = "private text" });
            foreach (var field in new[] { "machine", "replyTo", "delivery", "agent" })
            {
                var redirected = frame.DeepClone().AsObject();
                redirected[field] = "unrelated";
                await Reject(send, redirected);
            }
            frame["_meta"]![GorynychProtocol.MetaPeerToken] = other;
            await Reject(send, frame);
            frame["_meta"]![GorynychProtocol.MetaPeerToken] = token;
            Assert.IsEmpty(lab.Calls("session/prompt"));
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.First);
            await PilotSend(editor, sample.First, ct, "human started");
            await pair.Until(s => (string?)s["roots"]![0]!["activity"] == "running", ct);

            // The stock peers process can recover an acceptance after its
            // pipe broke. This is a replay of the exact request, including ID.
            var answers = await Task.WhenAll(PairRpc(a, send, frame, ct), PairRpc(a, send, frame, ct));
            foreach (var ack in answers)
            {
                Assert.AreEqual(id, (string?)ack?["messageId"]);
                Assert.AreEqual("queue", (string?)ack?["delivery"]);
            }
            await pair.Until(s => (int?)s["delivered"] == 1, ct);
            Assert.AreEqual(id, (string?)(await PairRpc(a, send, frame, ct))?["messageId"]);
            frame["text"] = "changed";
            await Reject(send, frame);
            frame["text"] = "private text";
            frame["delivery"] = "steer";
            await Reject(send, frame);

            var replyId = Guid.NewGuid().ToString("N");
            var response = new JsonObject
            {
                ["messageId"] = id, ["text"] = "private text",
                ["_meta"] = new JsonObject
                {
                    [GorynychProtocol.MetaPeerToken] = other,
                    [GorynychProtocol.MetaMessageRequestId] = replyId,
                },
            };
            var reply = await PairRpc(b, GorynychProtocol.MethodReplyMessage, response, ct);
            Assert.AreEqual("steer", (string?)reply?["delivery"]);
            await pair.Until(s => (int?)s["delivered"] == 2, ct);
            var late = await PairRpc(b, GorynychProtocol.MethodReplyMessage, response, ct);
            Assert.IsTrue(JsonNode.DeepEquals(reply, late));
            Assert.AreEqual(replyId, (string?)late?["messageId"]);
            await pair.Expect("stop", "stopped", ct);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
            Assert.IsFalse(pair.Output.ToString().Contains("private text"));
        });

    [TestMethod, DoNotParallelize]
    [DataRow("stop")]
    [DataRow("eof")]
    public async Task NativeProcessPilotPairControllerCanLeaveDuringAttach(string how)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        var cwd = SetupPair(sample, lab, false);
        File.WriteAllText(Path.Combine(sample.Home, "hold-peer-reset"), "");
        await using var pair = new PairController(sample, lab, cwd);
        lab.PeerPins = (await pair.Expect(null, "prepared", ct))["pins"]!.AsArray().Select(p => (string)p!).ToArray();
        var pid = await lab.StartAsync(PilotMode, ct);
        await using var editor = await lab.ClientAsync(PilotMode, true, ct);
        await editor.Resume(sample.First, ct);
        await editor.Resume(sample.Second, ct);
        await lab.CheckHostAsync(editor, 1, ct);
        var attach = pair.Request("attach " + pid, ct);
        try
        {
            await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")), "held adapter opening").WaitAsync(ct);
            if (how == "eof") pair.Eof();
            else await pair.WriteCommand("stop");
            var result = await attach.WaitAsync(TimeSpan.FromSeconds(6), ct);
            Assert.AreEqual(false, (bool?)result["ok"]);
            Assert.AreEqual("attach_interrupted", (string?)result["error"]);
            if (how == "stop") await pair.Expect(null, "stopped", ct);
            await pair.CheckExit(ct);
        }
        finally { File.WriteAllText(Path.Combine(sample.Home, "release"), ""); }
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public Task NativeProcessPilotPairDoesNotWakeAStoppedRecipient(bool resume) =>
        ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            string from = sample.First, to = sample.Second;
            await using var tools = PairTools(servers[from]);
            await tools.InitializeAsync(ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), to);
            await PilotSend(editor, to, ct, "human work");
            await pair.Until(s => (string?)s["roots"]![1]!["activity"] == "running", ct);
            await tools.CallAsync(false, to, "queued before stop", false, ct);
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
            await editor.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = to });
            await editor.WaitForTurn(ct);
            var held = await pair.Until(s => (string?)s["roots"]![1]!["activity"] == "idle", ct);
            Assert.AreEqual(true, (bool?)held["roots"]![1]!["held"], held.ToJsonString());
            await tools.CallAsync(false, to, "denied after stop", false, ct, denied: true);
            await tools.CallAsync(false, to, "no correction while held", true, ct, denied: true);
            await PilotSend(editor, from, ct, "different root");
            await PilotWait(editor, from, "Amber reply 2", ct);
            var quiet = await pair.Expect("status", "ready", ct);
            Assert.AreEqual(true, (bool?)quiet["roots"]![1]!["held"]);
            Assert.AreEqual(1, (int?)quiet["pending"]);
            Assert.HasCount(2, lab.Calls("session/prompt"));
            if (resume)
            {
                await PilotSend(editor, to, ct, "human resumes the stopped root");
                var unheld = await pair.Until(s => (int?)s["delivered"] == 1, ct);
                Assert.AreEqual(false, (bool?)unheld["roots"]![1]!["held"]);
                var calls = lab.Calls("session/prompt");
                Assert.HasCount(4, calls);
                Assert.AreEqual("human resumes the stopped root", (string?)calls[2]["params"]!["prompt"]![0]!["text"]);
                StringAssert.Contains((string)calls[3]["params"]!["prompt"]![0]!["text"]!, "queued before stop");
            }
            var last = await pair.Expect("stop", "stopped", ct);
            Assert.AreEqual(!resume, (bool?)last["roots"]![1]!["held"]);
            Assert.AreEqual(resume ? 0 : 1, (int?)last["pending"]);
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));
        }, expectedCancels: 1);
}
