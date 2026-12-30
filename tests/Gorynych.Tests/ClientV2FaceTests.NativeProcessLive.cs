using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Count requests on the adapter's own stdio. Keep the trace and the test
    // workspace outside the service directory. Never record the catalog or
    // another session. The installed package and harness are unmodified.
    static string NativeProcessTrace(string home, string entry, string root, string? otherRoot = null,
        bool readBoundaries = false)
    {
        var path = Path.Combine(home, "observer.js");
        File.WriteAllText(path, $$"""
            #!/usr/bin/env node
            const fs = require('node:fs');
            const proc = require('node:child_process');
            const readline = require('node:readline');
            let root = {{JsonValue.Create(root)!.ToJsonString()}};
            const second = {{JsonValue.Create(otherRoot)?.ToJsonString() ?? "null"}};
            const mine = id => (root && id === root) || (second && id === second);
            let creating;
            const pending = new Map();
            const steers = new Map();
            const openings = new Map();
            const counts = new Map();
            const reads = {{(readBoundaries ? "new Map()" : "null")}};
            const adapter = proc.spawn(process.execPath, [{{JsonValue.Create(entry)!.ToJsonString()}}, ...process.argv.slice(2)],
                {stdio:['pipe','pipe','inherit'], windowsHide:true});
            const append = (file, data) => fs.appendFileSync(require('node:path').join(__dirname, file), JSON.stringify(data) + '\n');
            const read = (stream, observe) => readline.createInterface({input:stream, terminal:false}).on('line', line => {
                let frame;
                try { frame = JSON.parse(line); } catch { return; }
                observe(frame);
            });
            read(process.stdin, f => {
                if (!f.method) return;
                if (!root && f.method === 'session/new') creating = f.id;
                const params = mine(f.params?.sessionId) && f.method !== 'session/new' ? f.params : undefined;
                if (reads && params?.sessionId === root && f.id != null &&
                    (f.method === 'session/resume' || f.method === 'session/close'))
                    reads.set(f.id, f.method);
                if (params && f.method === 'session/resume' && f.id != null) openings.set(f.id, params.sessionId);
                if (f.method === 'session/resume' && params?.mcpServers?.length)
                    params.mcpServers = params.mcpServers.map(s => ({name:s.name, type:s.type}));
                if (params && f.method === 'session/prompt' && f.id != null) pending.set(f.id, params.sessionId);
                if (params && f.method === '_session/steering' && f.id != null) steers.set(f.id, params.sessionId);
                append('calls.jsonl', {pid:adapter.pid, method:f.method, params});
            });
            read(adapter.stdout, f => {
                if (!root && creating != null && f.id === creating && typeof f.result?.sessionId === 'string')
                    root = f.result.sessionId;
                if (f.method === 'session/update' && mine(f.params?.sessionId)) {
                    const address = f.params.sessionId;
                    counts.set(address, (counts.get(address) || 0) + 1);
                    append(address === root ? 'source.jsonl' : 'second-source.jsonl', f.params.update);
                }
                if (!f.method && reads?.has(f.id)) {
                    append('bounds.jsonl', {method:reads.get(f.id), through:counts.get(root) || 0,
                        ok:f.result != null && !f.error});
                    reads.delete(f.id);
                }
                if (!f.method && openings.has(f.id)) {
                    const sessionId = openings.get(f.id);
                    append('opens.jsonl', {pid:adapter.pid, sessionId, through:counts.get(sessionId) || 0, error:f.error?.code});
                    openings.delete(f.id);
                }
                if (!f.method && steers.has(f.id)) {
                    append('steers.jsonl', {sessionId:steers.get(f.id), outcome:f.result?.outcome,
                        id:f.result?._meta?.['gorynych/steeringMessageId'], error:f.error?.code});
                    steers.delete(f.id);
                }
                if (!f.method && pending.has(f.id)) {
                    if (f.result?.messageId) append('acks.jsonl', {sessionId:pending.get(f.id), messageId:f.result.messageId});
                    pending.delete(f.id);
                }
            });
            process.stdin.pipe(adapter.stdin);
            adapter.stdout.pipe(process.stdout);
            adapter.stdin.on('error', () => {});
            adapter.on('close', code => { process.stdin.destroy(); process.exitCode = code ?? 1; });
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeProcessExternalConversationLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_PROCESS") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_NATIVE_PROCESS={name} and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        static string Ask(string word) => $"Reply only with the word {word}. Do not use any tools.";
        // A setup failure before the continuation should not cost another
        // external turn. Reuse only an explicitly named unfinished test.
        var fixture = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_SEED");
        var home = fixture is null ? TestDirs.New() :
            Path.Combine(Path.GetTempPath(), "gorynych-tests", Guid.ParseExact(fixture, "N").ToString("N"));
        Console.WriteLine($"{name} evidence={home}");
        var cwd = Path.Combine(home, "workspace");
        var file = Path.Combine(home, "root.txt");
        if (fixture is null)
        {
            Directory.CreateDirectory(cwd);
            var word = "seed" + Guid.NewGuid().ToString("N")[..8];
            var seed = await ExternalTurn(name, entry, cwd, Ask(word), word, ct);
            File.WriteAllLines(file, [seed.Root, cwd, name, seed.Input, word, "river" + Guid.NewGuid().ToString("N")[..8]]);
        }
        var values = File.ReadAllLines(file);
        Assert.HasCount(6, values);
        Assert.AreEqual(cwd, values[1]);
        Assert.AreEqual(name, values[2]);
        var (root, initial, first, second) = (values[0], values[3], values[4], values[5]);
        Assert.IsFalse(File.Exists(Path.Combine(home, "dispatch")));
        await using var lab = new ProcessLab(name, home, root, NativeProcessTrace(home, entry, root));
        (string Kind, string Id, string Text)[]? complete = null;
        for (int pass = 0; pass < 3; pass++)
        {
            var mode = pass == 0 ? "continue" : "read";
            var pid = await lab.StartAsync(mode, ct);
            await using (var ordinary = await lab.ClientAsync(mode, true, ct))
            await using (var direct = await lab.ClientAsync(mode, false, ct))
            {
                if (pass == 0) await lab.ListAsync(ordinary, ct);
                var readers = new[] { ordinary, direct };
                try
                {
                    await Task.WhenAll(readers.Select(client => client.Resume(root, ct)));
                    await lab.CheckHostAsync(direct, pass == 2 ? 2 : 1, ct);
                    foreach (var reader in readers)
                    {
                        Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                        var rows = NativeMessages(reader.Rows);
                        Assert.HasCount(pass == 0 ? 2 : 4, rows);
                        Assert.AreEqual(("user_message", initial, Ask(first)), rows[0]);
                        Assert.AreEqual("agent_message", rows[1].Kind);
                        Assert.AreEqual(first, rows[1].Text);
                        if (complete is not null) CollectionAssert.AreEqual(complete, rows);
                    }
                    if (pass == 0)
                    {
                        File.Open(Path.Combine(home, "dispatch"), FileMode.CreateNew).Dispose();
                        var reply = await ordinary.Rpc.SendRequestAsync("session/prompt", Prompt(Ask(second), root), ct);
                        var id = (string)reply!["messageId"]!;
                        Assert.IsFalse(string.IsNullOrWhiteSpace(id));
                        Assert.AreNotEqual(initial, id);
                        await Task.WhenAll(readers.Select(client => client.WaitForTurn(ct)));
                        complete = NativeMessages(ordinary.Rows);
                        Assert.HasCount(4, complete);
                        Assert.AreEqual(("user_message", id, Ask(second)), complete[2]);
                        Assert.AreEqual("agent_message", complete[3].Kind);
                        Assert.AreEqual(second, complete[3].Text);
                        CollectionAssert.AreEqual(complete, NativeMessages(direct.Rows));
                    }
                }
                finally
                {
                    File.WriteAllLines(Path.Combine(home, $"bridge-{pass}.jsonl"), ordinary.Rows.Select(r => r.ToJsonString()));
                    File.WriteAllLines(Path.Combine(home, $"pipe-{pass}.jsonl"), direct.Rows.Select(r => r.ToJsonString()));
                }
            }
            await lab.StopAsync(restart: pass == 0);
            var opens = lab.Calls("session/resume");
            Console.WriteLine($"pass={pass} service={pid} adapter={opens.LastOrDefault()?["pid"]} opens={opens.Length}");
            Assert.HasCount(pass + 1, opens);
            Assert.AreEqual(pass < 2 ? 1 : 2, opens.Select(r => (int)r["pid"]!).Distinct().Count());
            Assert.IsTrue(opens.All(o => (string?)o["params"]!["replayFrom"]!["type"] == "start"));
            Assert.IsEmpty(lab.Calls("session/new"));
            Assert.HasCount(1, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("_session/steering"));
            Assert.AreEqual(complete![2].Id,
                (string?)JsonNode.Parse(File.ReadAllLines(Path.Combine(home, "acks.jsonl")).Single())!["messageId"]);
        }
        CheckNativeProcessTrace(home);
        lab.CheckDisk(first, second, initial, complete![1].Id, complete[2].Id, complete[3].Id);
    }

    // Compare the wire events before reducing by ID. The final message list
    // alone could hide a second header, marker or a different chunk boundary.
    static void CheckNativeProcessTrace(string home)
    {
        IEnumerable<JsonObject> Visible(string file) => File.ReadLines(Path.Combine(home, file + ".jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .Where(r => (string?)r["sessionUpdate"] is "user_message" or "agent_message" or
                "user_message_chunk" or "agent_message_chunk" or "replay_complete");
        var expected = Visible("source").ToArray();
        Assert.AreEqual(3, expected.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
        foreach (var reader in new[] { "bridge", "pipe" })
        {
            var actual = Enumerable.Range(0, 3).SelectMany(pass => Visible($"{reader}-{pass}")).ToArray();
            Assert.HasCount(expected.Length, actual);
            for (int i = 0; i < expected.Length; i++)
                foreach (var key in new[] { "sessionUpdate", "messageId", "content" })
                    Assert.IsTrue(JsonNode.DeepEquals(expected[i][key], actual[i][key]), $"{reader} row {i} {key}");
        }
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessColdReadLive()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_NATIVE_PROCESS_COLD") is not { Length: > 0 } fixture)
        {
            Assert.Inconclusive("Requires an explicit completed native process fixture.");
            return;
        }
        var previous = Path.Combine(Path.GetTempPath(), "gorynych-tests", Guid.ParseExact(fixture, "N").ToString("N"));
        var values = File.ReadAllLines(Path.Combine(previous, "root.txt"));
        Assert.HasCount(6, values);
        var (root, cwd, name) = (values[0], values[1], values[2]);
        Assert.AreEqual(Path.Combine(previous, "workspace"), cwd);
        CheckNativeProcessTrace(previous);
        var entry = Environment.GetEnvironmentVariable(name switch
        {
            "codex-acp" => "GORYNYCH_CODEX_DIALOGUE_ENTRY",
            "claude-acp" => "GORYNYCH_CLAUDE_PROCESSING_ENTRY",
            _ => throw new AssertFailedException("Unexpected adapter."),
        });
        Assert.IsTrue(File.Exists(entry));
        var home = TestDirs.New();
        Console.WriteLine($"{name} cold={home}");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        // New empty database, direct package entry. No counting proxy here.
        await using var lab = new ProcessLab(name, home, root, entry, cwd);
        var expected = NativeMessages(File.ReadLines(Path.Combine(previous, "source.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()));
        Assert.HasCount(4, expected);
        await lab.StartAsync("read", ct);
        await using (var ordinary = await lab.ClientAsync("read", true, ct))
        await using (var direct = await lab.ClientAsync("read", false, ct))
        {
            await lab.ListAsync(ordinary, ct);
            await Task.WhenAll(ordinary.Resume(root, ct), direct.Resume(root, ct));
            await lab.CheckHostAsync(direct, 1, ct);
            Check(ordinary);
            Check(direct);
            var position = ordinary.Routed.Count;
            await lab.StopAsync(true);
            await LinkHarness.Until(() => NativeMessages(ordinary.Rows.Skip(position)).SequenceEqual(expected),
                "implicit bridge replay", 45000).WaitAsync(ct);
            await using var other = await lab.ClientAsync("read", false, ct);
            await other.Resume(root, ct);
            await lab.CheckHostAsync(other, 1, ct);
            Check(other);
            Check(ordinary);
            File.WriteAllLines(Path.Combine(home, "reconnected.jsonl"), ordinary.Rows.Select(r => r.ToJsonString()));

            void Check(ProcessReader reader)
            {
                Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                CollectionAssert.AreEqual(expected, NativeMessages(reader.Rows));
            }
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk(values[4], values[5], expected[0].Id, expected[1].Id, expected[2].Id, expected[3].Id);
    }
}
