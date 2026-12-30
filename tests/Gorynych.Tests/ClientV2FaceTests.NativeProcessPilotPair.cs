using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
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
            var exe = Path.Combine(project, "bin", output.Parent.Name, output.Name, TestDirs.Exe("Gorynych.PilotPair"));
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

        internal async Task<JsonObject> Until(Func<JsonObject, bool> condition, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            while (true)
            {
                var reply = await Request("status", timeout.Token);
                if (condition(reply)) return reply;
                Assert.AreEqual("ready", (string?)reply["state"], reply.ToJsonString());
                await Task.Delay(30, timeout.Token);
            }
        }

        internal void Eof() => process.StandardInput.Close();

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

        internal PairObserver(string home)
        {
            var id = Guid.NewGuid().ToString("N");
            port = PipeListener.Create("pair-" + id);
            File.WriteAllText(Path.Combine(home, "pair-observer"), id);
            Servers = Capture();
        }

        async Task<Dictionary<string, JsonObject>> Capture()
        {
            var servers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            while (servers.Count < 2)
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
            foreach (var root in lab.PilotWriters)
                for (int i = 0; i < 288; i++)
                    file.WriteLine(new JsonObject
                    {
                        ["sessionId"] = root,
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message", ["messageId"] = "long-" + i,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new string('x', 2048) }),
                        },
                    }.ToJsonString());
        }
        return cwd;
    }

    static IsolatedTools PairTools(JsonObject declaration)
    {
        Assert.AreEqual("stdio", (string?)declaration["type"]);
        Assert.AreEqual(PeerExecutable(), (string?)declaration["command"]);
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
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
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
        var bound = await pair.Expect("attach " + pid, "bound", ct);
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
            Assert.AreEqual(288, editor.Routed.Count(r => r.Address == root && ((string?)r.Update["messageId"])?.StartsWith("long-") == true));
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
}
